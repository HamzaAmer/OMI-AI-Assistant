using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Text.Json;

namespace Omi.Ipc;

/// <summary>A message that breaks the contract (too large, not JSON). The connection is dropped, never "repaired".</summary>
public sealed class IpcProtocolException(string message) : Exception(message);

/// <summary>
/// Length-prefixed JSON frames over any stream (a named pipe). Each frame is bounded, writes are serialized so frames never interleave,
/// and a malformed or oversized frame is a protocol error that ends the connection.
/// </summary>
public sealed class IpcChannel(Stream stream) : IDisposable
{
    private readonly SemaphoreSlim _write = new(1, 1);

    public async Task SendAsync(IpcEnvelope envelope, CancellationToken cancellationToken = default)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(envelope, IpcProtocol.Json);
        if (bytes.Length > IpcProtocol.MaxFrameBytes)
        {
            throw new IpcProtocolException("The message is too large for the local channel.");
        }

        var header = BitConverter.GetBytes(bytes.Length);
        await _write.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await stream.WriteAsync(header, cancellationToken).ConfigureAwait(false);
            await stream.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
            await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _write.Release();
        }
    }

    /// <summary>The next message, or null when the other side closed the connection.</summary>
    public async Task<IpcEnvelope?> ReceiveAsync(CancellationToken cancellationToken = default)
    {
        var header = new byte[4];
        if (!await ReadExactAsync(header, cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        var length = BitConverter.ToInt32(header);
        if (length <= 0 || length > IpcProtocol.MaxFrameBytes)
        {
            throw new IpcProtocolException("The message size is not valid.");
        }

        var payload = new byte[length];
        if (!await ReadExactAsync(payload, cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<IpcEnvelope>(payload, IpcProtocol.Json) ?? throw new IpcProtocolException("The message is empty.");
        }
        catch (JsonException)
        {
            throw new IpcProtocolException("The message is not valid.");
        }
    }

    private async Task<bool> ReadExactAsync(byte[] buffer, CancellationToken cancellationToken)
    {
        var read = 0;
        while (read < buffer.Length)
        {
            var count = await stream.ReadAsync(buffer.AsMemory(read), cancellationToken).ConfigureAwait(false);
            if (count == 0)
            {
                return false;
            }

            read += count;
        }

        return true;
    }

    public void Dispose()
    {
        stream.Dispose();
        _write.Dispose();
    }
}

/// <summary>
/// Accepts local clients on a per-user named pipe. The pipe is created current-user-only, so another Windows account (or the
/// network) cannot even open it. Each connection is served on its own task by <paramref name="handler"/>.
/// </summary>
public sealed class IpcServer(string pipeName, Func<IpcChannel, CancellationToken, Task> handler) : IAsyncDisposable
{
    private readonly CancellationTokenSource _stop = new();
    private readonly ConcurrentDictionary<Task, byte> _connections = new();
    private Task? _accept;

    public void Start() => _accept = Task.Run(AcceptLoopAsync);

    private async Task AcceptLoopAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            var pipe = new NamedPipeServerStream(
                pipeName,
                PipeDirection.InOut,
                NamedPipeServerStream.MaxAllowedServerInstances,
                PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            try
            {
                await pipe.WaitForConnectionAsync(_stop.Token);
            }
            catch (OperationCanceledException)
            {
                pipe.Dispose();
                return;
            }
            catch (IOException)
            {
                pipe.Dispose();
                continue;
            }

            var task = Task.Run(() => ServeAsync(pipe));
            _connections[task] = 0;
            _ = task.ContinueWith(t => _connections.TryRemove(t, out _), TaskScheduler.Default);
        }
    }

    private async Task ServeAsync(NamedPipeServerStream pipe)
    {
        using var channel = new IpcChannel(pipe);
        try
        {
            await handler(channel, _stop.Token);
        }
        catch (Exception failure) when (failure is IOException or IpcProtocolException or OperationCanceledException or ObjectDisposedException)
        {
            // A client going away (or breaking the contract) ends only its own connection.
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        try
        {
            if (_accept is not null)
            {
                await _accept.WaitAsync(TimeSpan.FromSeconds(2));
            }

            await Task.WhenAll(_connections.Keys).WaitAsync(TimeSpan.FromSeconds(3));
        }
        catch (Exception failure) when (failure is TimeoutException or OperationCanceledException)
        {
            // Stopping never hangs on a stuck client.
        }

        _stop.Dispose();
    }
}

/// <summary>
/// A client connection: request/response with correlation ids, plus a stream of runtime events. When the runtime goes away every
/// waiting request fails at once and <see cref="Disconnected"/> fires; reconnecting is the caller's (bounded) decision.
/// </summary>
public sealed class IpcClient : IAsyncDisposable
{
    private readonly IpcChannel _channel;
    private readonly CancellationTokenSource _stop = new();
    private readonly ConcurrentDictionary<string, TaskCompletionSource<IpcEnvelope>> _pending = new(StringComparer.Ordinal);
    private Task? _reader;
    private int _sequence;
    private int _closed;

    // The owner's run loop and its own disposal can both close the same client; only the first does the work.
    private int _disposed;

    private IpcClient(IpcChannel channel)
    {
        _channel = channel;
    }

    public event Action<IpcEnvelope>? EventReceived;

    public event Action? Disconnected;

    public bool IsConnected => Volatile.Read(ref _closed) == 0;

    // How long one connection attempt may block its thread, and the thread-free pause between attempts.
    private const int ProbeMilliseconds = 1;
    private static readonly TimeSpan RetryPause = TimeSpan.FromMilliseconds(20);

    /// <summary>Connects to the runtime pipe, or returns null if nothing is listening within the timeout.</summary>
    /// <remarks>
    /// <see cref="NamedPipeClientStream.ConnectAsync(TimeSpan, CancellationToken)"/> is a synchronous connect loop on a thread-pool
    /// thread: while no runtime listens it holds (and spins) that thread for the whole timeout. A Desktop that keeps reconnecting would
    /// then starve the pool. So each attempt is a short probe, and the wait between attempts holds no thread.
    /// </remarks>
    public static async Task<IpcClient?> ConnectAsync(string pipeName, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            try
            {
                pipe.Connect(ProbeMilliseconds);
                var client = new IpcClient(new IpcChannel(pipe));
                client._reader = Task.Run(client.ReadLoopAsync);
                return client;
            }
            catch (Exception failure) when (failure is TimeoutException or IOException or UnauthorizedAccessException)
            {
                pipe.Dispose();
            }

            var left = timeout - clock.Elapsed;
            if (left <= TimeSpan.Zero)
            {
                return null;
            }

            await Task.Delay(left < RetryPause ? left : RetryPause, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task ReadLoopAsync()
    {
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                var message = await _channel.ReceiveAsync(_stop.Token).ConfigureAwait(false);
                if (message is null)
                {
                    break;
                }

                if (message.Type == Msg.Reply && message.Id is not null && _pending.TryRemove(message.Id, out var waiter))
                {
                    waiter.TrySetResult(message);
                }
                else if (message.Type.StartsWith("ev.", StringComparison.Ordinal))
                {
                    try
                    {
                        EventReceived?.Invoke(message);
                    }
                    catch (Exception)
                    {
                        // A handler failing never takes the connection down.
                    }
                }
            }
        }
        catch (Exception failure) when (failure is IOException or IpcProtocolException or OperationCanceledException or ObjectDisposedException)
        {
            // The runtime went away or broke the contract: the same outcome for the caller.
        }
        finally
        {
            Close();
        }
    }

    private void Close()
    {
        if (Interlocked.Exchange(ref _closed, 1) == 1)
        {
            return;
        }

        foreach (var waiter in _pending.Values)
        {
            waiter.TrySetException(new IOException("The runtime connection closed."));
        }

        _pending.Clear();
        try
        {
            Disconnected?.Invoke();
        }
        catch (Exception)
        {
            // Observers never break teardown.
        }
    }

    public async Task<IpcEnvelope> RequestAsync(string type, object? body, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        if (!IsConnected)
        {
            throw new IOException("The runtime is not connected.");
        }

        var id = Interlocked.Increment(ref _sequence).ToString();
        var waiter = new TaskCompletionSource<IpcEnvelope>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = waiter;
        try
        {
            await _channel.SendAsync(IpcEnvelope.Create(type, body, id), cancellationToken).ConfigureAwait(false);
            return await waiter.Task.WaitAsync(timeout, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _pending.TryRemove(id, out _);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1)
        {
            return;
        }

        await _stop.CancelAsync();
        _channel.Dispose();
        try
        {
            if (_reader is not null)
            {
                await _reader.WaitAsync(TimeSpan.FromSeconds(2));
            }
        }
        catch (Exception failure) when (failure is TimeoutException or OperationCanceledException)
        {
            // Never blocks on a stuck read.
        }

        Close();
        _stop.Dispose();
    }
}
