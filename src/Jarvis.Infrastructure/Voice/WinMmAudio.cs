using System.Runtime.InteropServices;
using Jarvis.Voice;

namespace Jarvis.Infrastructure.Voice;

/// <summary>The few Windows multimedia (WinMM) calls the microphone and speaker use. No package: these ship with Windows.</summary>
internal static class WinMm
{
    public const uint WaveMapper = 0xFFFFFFFF;
    public const uint CallbackEvent = 0x00050000;
    public const uint HeaderDone = 0x00000001;
    public const int Ok = 0;

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    public struct WaveFormatEx
    {
        public ushort FormatTag;
        public ushort Channels;
        public uint SamplesPerSec;
        public uint AvgBytesPerSec;
        public ushort BlockAlign;
        public ushort BitsPerSample;
        public ushort ExtraSize;

        public static WaveFormatEx Pcm(int rate, int channels) => new()
        {
            FormatTag = 1,
            Channels = (ushort)channels,
            SamplesPerSec = (uint)rate,
            BitsPerSample = 16,
            BlockAlign = (ushort)(channels * 2),
            AvgBytesPerSec = (uint)(rate * channels * 2),
        };
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct WaveHeader
    {
        public IntPtr Data;
        public uint BufferLength;
        public uint BytesRecorded;
        public IntPtr User;
        public uint Flags;
        public uint Loops;
        public IntPtr Next;
        public IntPtr Reserved;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct WaveInCaps
    {
        public ushort Mid;
        public ushort Pid;
        public uint DriverVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string Name;
        public uint Formats;
        public ushort Channels;
        public ushort Reserved;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct WaveOutCaps
    {
        public ushort Mid;
        public ushort Pid;
        public uint DriverVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string Name;
        public uint Formats;
        public ushort Channels;
        public ushort Reserved;
        public uint Support;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    public struct MmTime
    {
        public uint Type;
        public uint Value;
        public uint Extra;
    }

    [DllImport("winmm.dll")]
    public static extern uint waveInGetNumDevs();

    [DllImport("winmm.dll", CharSet = CharSet.Unicode)]
    public static extern int waveInGetDevCaps(uint device, ref WaveInCaps caps, int size);

    [DllImport("winmm.dll")]
    public static extern int waveInOpen(out IntPtr handle, uint device, ref WaveFormatEx format, IntPtr callback, IntPtr instance, uint flags);

    [DllImport("winmm.dll")]
    public static extern int waveInPrepareHeader(IntPtr handle, IntPtr header, int size);

    [DllImport("winmm.dll")]
    public static extern int waveInUnprepareHeader(IntPtr handle, IntPtr header, int size);

    [DllImport("winmm.dll")]
    public static extern int waveInAddBuffer(IntPtr handle, IntPtr header, int size);

    [DllImport("winmm.dll")]
    public static extern int waveInStart(IntPtr handle);

    [DllImport("winmm.dll")]
    public static extern int waveInReset(IntPtr handle);

    [DllImport("winmm.dll")]
    public static extern int waveInClose(IntPtr handle);

    [DllImport("winmm.dll")]
    public static extern uint waveOutGetNumDevs();

    [DllImport("winmm.dll", CharSet = CharSet.Unicode)]
    public static extern int waveOutGetDevCaps(uint device, ref WaveOutCaps caps, int size);

    [DllImport("winmm.dll")]
    public static extern int waveOutOpen(out IntPtr handle, uint device, ref WaveFormatEx format, IntPtr callback, IntPtr instance, uint flags);

    [DllImport("winmm.dll")]
    public static extern int waveOutPrepareHeader(IntPtr handle, IntPtr header, int size);

    [DllImport("winmm.dll")]
    public static extern int waveOutUnprepareHeader(IntPtr handle, IntPtr header, int size);

    [DllImport("winmm.dll")]
    public static extern int waveOutWrite(IntPtr handle, IntPtr header, int size);

    [DllImport("winmm.dll")]
    public static extern int waveOutReset(IntPtr handle);

    [DllImport("winmm.dll")]
    public static extern int waveOutClose(IntPtr handle);

    [DllImport("winmm.dll")]
    public static extern int waveOutGetPosition(IntPtr handle, ref MmTime time, int size);

    public static List<string> InputNames()
    {
        var names = new List<string>();
        for (uint i = 0; i < waveInGetNumDevs(); i++)
        {
            var caps = new WaveInCaps();
            if (waveInGetDevCaps(i, ref caps, Marshal.SizeOf<WaveInCaps>()) == Ok)
            {
                names.Add(caps.Name);
            }
        }

        return names;
    }

    public static List<string> OutputNames()
    {
        var names = new List<string>();
        for (uint i = 0; i < waveOutGetNumDevs(); i++)
        {
            var caps = new WaveOutCaps();
            if (waveOutGetDevCaps(i, ref caps, Marshal.SizeOf<WaveOutCaps>()) == Ok)
            {
                names.Add(caps.Name);
            }
        }

        return names;
    }

    /// <summary>The device id for a name (WinMM truncates names to 31 characters), or the system mapper for null or an unknown name.</summary>
    public static uint ResolveId(IReadOnlyList<string> names, string? name)
    {
        if (name is null)
        {
            return WaveMapper;
        }

        for (var i = 0; i < names.Count; i++)
        {
            if (name.StartsWith(names[i], StringComparison.OrdinalIgnoreCase) || names[i].StartsWith(name, StringComparison.OrdinalIgnoreCase))
            {
                return (uint)i;
            }
        }

        return WaveMapper;
    }
}

/// <summary>
/// The microphone through WinMM: 16 kHz mono 16-bit, eight 20 ms buffers, one capture thread that waits on an event (no polling loop).
/// Stopping closes the device, so a muted microphone is really not open. A device that stops delivering is reported as lost.
/// </summary>
public sealed class WaveInAudioInput : IAudioInput
{
    private const int BufferCount = 8;
    private static readonly int HeaderSize = Marshal.SizeOf<WinMm.WaveHeader>();

    private readonly object _gate = new();
    private IntPtr _handle;
    private IntPtr[] _headers = [];
    private GCHandle[] _pins = [];
    private byte[][] _buffers = [];
    private Thread? _thread;
    private ManualResetEvent? _event;
    private volatile bool _stopRequested;

    public bool IsCapturing { get; private set; }

    public string? DeviceName { get; private set; }

    public event Action<byte[]>? Frame;

    public event Action? Lost;

    public IReadOnlyList<string> Devices() => WinMm.InputNames();

    public bool Start(string? device)
    {
        lock (_gate)
        {
            if (IsCapturing)
            {
                return true;
            }

            var names = WinMm.InputNames();
            if (names.Count == 0)
            {
                return false;
            }

            var id = WinMm.ResolveId(names, device);
            var format = WinMm.WaveFormatEx.Pcm(VoiceAudio.CaptureRate, 1);
            _event = new ManualResetEvent(false);
            if (WinMm.waveInOpen(out _handle, id, ref format, _event.SafeWaitHandle.DangerousGetHandle(), IntPtr.Zero, WinMm.CallbackEvent) != WinMm.Ok)
            {
                _event.Dispose();
                _event = null;
                return false;
            }

            _headers = new IntPtr[BufferCount];
            _pins = new GCHandle[BufferCount];
            _buffers = new byte[BufferCount][];
            for (var i = 0; i < BufferCount; i++)
            {
                _buffers[i] = new byte[VoiceAudio.FrameBytes];
                _pins[i] = GCHandle.Alloc(_buffers[i], GCHandleType.Pinned);
                _headers[i] = Marshal.AllocHGlobal(HeaderSize);
                var header = new WinMm.WaveHeader { Data = _pins[i].AddrOfPinnedObject(), BufferLength = (uint)VoiceAudio.FrameBytes };
                Marshal.StructureToPtr(header, _headers[i], false);
                WinMm.waveInPrepareHeader(_handle, _headers[i], HeaderSize);
                WinMm.waveInAddBuffer(_handle, _headers[i], HeaderSize);
            }

            if (WinMm.waveInStart(_handle) != WinMm.Ok)
            {
                Release();
                return false;
            }

            DeviceName = id == WinMm.WaveMapper ? null : names[(int)id];
            _stopRequested = false;
            IsCapturing = true;
            var handle = _handle;
            var headers = _headers;
            var buffers = _buffers;
            var signal = _event;
            _thread = new Thread(() => CaptureLoop(handle, headers, buffers, signal)) { IsBackground = true, Name = "jarvis-mic", Priority = ThreadPriority.AboveNormal };
            _thread.Start();
            return true;
        }
    }

    private void CaptureLoop(IntPtr handle, IntPtr[] headers, byte[][] buffers, ManualResetEvent signal)
    {
        var lastDelivery = Environment.TickCount64;
        while (!_stopRequested)
        {
            signal.WaitOne(250);
            signal.Reset();
            var delivered = false;
            for (var i = 0; i < headers.Length && !_stopRequested; i++)
            {
                var header = Marshal.PtrToStructure<WinMm.WaveHeader>(headers[i]);
                if ((header.Flags & WinMm.HeaderDone) == 0)
                {
                    continue;
                }

                delivered = true;
                var frame = new byte[Math.Min(header.BytesRecorded, (uint)buffers[i].Length)];
                Buffer.BlockCopy(buffers[i], 0, frame, 0, frame.Length);
                lock (_gate)
                {
                    if (_stopRequested || _handle != handle)
                    {
                        return;
                    }

                    WinMm.waveInAddBuffer(handle, headers[i], HeaderSize);
                }

                if (frame.Length > 0)
                {
                    Frame?.Invoke(frame);
                }
            }

            if (delivered)
            {
                lastDelivery = Environment.TickCount64;
            }
            else if (Environment.TickCount64 - lastDelivery > 1500 && !_stopRequested)
            {
                // The device stopped delivering audio (unplugged, driver reset): report it once and end this capture.
                IsCapturing = false;
                Lost?.Invoke();
                return;
            }
        }
    }

    public void Stop()
    {
        Thread? thread;
        lock (_gate)
        {
            if (_handle == IntPtr.Zero)
            {
                IsCapturing = false;
                return;
            }

            _stopRequested = true;
            _event?.Set();
            thread = _thread;
        }

        if (thread is not null && thread != Thread.CurrentThread)
        {
            thread.Join(1000);
        }

        lock (_gate)
        {
            Release();
        }
    }

    private void Release()
    {
        if (_handle != IntPtr.Zero)
        {
            WinMm.waveInReset(_handle);
            for (var i = 0; i < _headers.Length; i++)
            {
                WinMm.waveInUnprepareHeader(_handle, _headers[i], HeaderSize);
            }

            WinMm.waveInClose(_handle);
            _handle = IntPtr.Zero;
        }

        for (var i = 0; i < _headers.Length; i++)
        {
            if (_headers[i] != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(_headers[i]);
            }

            if (_pins[i].IsAllocated)
            {
                _pins[i].Free();
            }
        }

        _headers = [];
        _pins = [];
        _buffers = [];
        _event?.Dispose();
        _event = null;
        IsCapturing = false;
    }

    public void Dispose() => Stop();
}

/// <summary>
/// The speaker through WinMM. A clip is written in one piece and stopped with waveOutReset, which returns at once, so interruption is
/// immediate. The current level is read from the playback position, so the microphone can tell JARVIS own echo from the owner.
/// </summary>
public sealed class WaveOutAudioOutput : IAudioOutput
{
    private static readonly int HeaderSize = Marshal.SizeOf<WinMm.WaveHeader>();
    private readonly object _gate = new();
    private IntPtr _handle;
    private double[] _levels = [];
    private int _rate = 16_000;
    private volatile bool _stopped;

    public string? DeviceName { get; private set; }

    public bool IsAvailable => WinMm.waveOutGetNumDevs() > 0;

    public event Action? Lost;

    public IReadOnlyList<string> Devices() => WinMm.OutputNames();

    public void Select(string? device) => DeviceName = device;

    public double Level
    {
        get
        {
            lock (_gate)
            {
                if (_handle == IntPtr.Zero || _levels.Length == 0)
                {
                    return 0;
                }

                var time = new WinMm.MmTime { Type = 2 };
                if (WinMm.waveOutGetPosition(_handle, ref time, Marshal.SizeOf<WinMm.MmTime>()) != WinMm.Ok || time.Type != 2)
                {
                    return 0;
                }

                var index = (int)(time.Value * 1000L / _rate / VoiceAudio.FrameMilliseconds);
                return index >= 0 && index < _levels.Length ? _levels[index] : 0;
            }
        }
    }

    public async Task<bool> PlayAsync(AudioClip clip, double volume, CancellationToken cancellationToken)
    {
        if (!IsAvailable)
        {
            Lost?.Invoke();
            throw new VoiceProviderException(VoiceFailureKind.DeviceUnavailable, "There is no audio output device.");
        }

        var pcm = (byte[])clip.Pcm.Clone();
        ApplyVolume(pcm, volume);
        var pin = GCHandle.Alloc(pcm, GCHandleType.Pinned);
        var header = Marshal.AllocHGlobal(HeaderSize);
        var signal = new ManualResetEvent(false);
        IntPtr handle = IntPtr.Zero;
        try
        {
            var format = WinMm.WaveFormatEx.Pcm(clip.SampleRate, clip.Channels);
            var id = WinMm.ResolveId(WinMm.OutputNames(), DeviceName);
            if (WinMm.waveOutOpen(out handle, id, ref format, signal.SafeWaitHandle.DangerousGetHandle(), IntPtr.Zero, WinMm.CallbackEvent) != WinMm.Ok)
            {
                Lost?.Invoke();
                throw new VoiceProviderException(VoiceFailureKind.DeviceUnavailable, "The audio output could not be opened.");
            }

            Marshal.StructureToPtr(new WinMm.WaveHeader { Data = pin.AddrOfPinnedObject(), BufferLength = (uint)pcm.Length }, header, false);
            lock (_gate)
            {
                _stopped = false;
                _handle = handle;
                _rate = clip.SampleRate;
                _levels = Levels(pcm, clip.SampleRate, clip.Channels);
            }

            WinMm.waveOutPrepareHeader(handle, header, HeaderSize);
            WinMm.waveOutWrite(handle, header, HeaderSize);
            while (!cancellationToken.IsCancellationRequested && !_stopped)
            {
                if ((Marshal.PtrToStructure<WinMm.WaveHeader>(header).Flags & WinMm.HeaderDone) != 0)
                {
                    return true;
                }

                await Task.Delay(15, CancellationToken.None);
            }

            return false;
        }
        finally
        {
            lock (_gate)
            {
                _handle = IntPtr.Zero;
                _levels = [];
            }

            if (handle != IntPtr.Zero)
            {
                WinMm.waveOutReset(handle);
                WinMm.waveOutUnprepareHeader(handle, header, HeaderSize);
                WinMm.waveOutClose(handle);
            }

            Marshal.FreeHGlobal(header);
            pin.Free();
            signal.Dispose();
            Array.Clear(pcm);
        }
    }

    public void Stop()
    {
        _stopped = true;
        IntPtr handle;
        lock (_gate)
        {
            handle = _handle;
        }

        if (handle != IntPtr.Zero)
        {
            WinMm.waveOutReset(handle);
        }
    }

    private static void ApplyVolume(byte[] pcm, double volume)
    {
        if (Math.Abs(volume - 1.0) < 0.01)
        {
            return;
        }

        var gain = Math.Clamp(volume, 0, 2);
        for (var i = 0; i + 1 < pcm.Length; i += 2)
        {
            var sample = (short)(pcm[i] | (pcm[i + 1] << 8));
            var scaled = (short)Math.Clamp((int)(sample * gain), short.MinValue, short.MaxValue);
            pcm[i] = (byte)(scaled & 0xFF);
            pcm[i + 1] = (byte)((scaled >> 8) & 0xFF);
        }
    }

    private static double[] Levels(byte[] pcm, int rate, int channels)
    {
        var frameBytes = Math.Max(2, rate / 1000 * VoiceAudio.FrameMilliseconds * 2 * channels);
        var count = (pcm.Length + frameBytes - 1) / frameBytes;
        var levels = new double[count];
        for (var i = 0; i < count; i++)
        {
            var start = i * frameBytes;
            levels[i] = VoiceAudio.Rms(pcm.AsSpan(start, Math.Min(frameBytes, pcm.Length - start)));
        }

        return levels;
    }

    public void Dispose() => Stop();
}