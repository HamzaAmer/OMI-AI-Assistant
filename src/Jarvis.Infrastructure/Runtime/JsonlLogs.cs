using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Jarvis.Application.Events;
using Jarvis.Application.Ports;
using Jarvis.Core.Contracts;
using Jarvis.Core.Facts;
using Jarvis.Core.Failure;
using Jarvis.Core.Identity;

namespace Jarvis.Infrastructure.Runtime;

/// <summary>An append-only JSON Lines file. Each record is flushed through to disk before the append returns.</summary>
internal sealed class JsonlFile(string path)
{
    private readonly object _gate = new();

    public string Path { get; } = System.IO.Path.GetFullPath(path);

    public void Append(JsonObject record)
    {
        var bytes = Encoding.UTF8.GetBytes(record.ToJsonString() + "\n");
        lock (_gate)
        {
            var directory = System.IO.Path.GetDirectoryName(Path);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            using var stream = new FileStream(Path, FileMode.Append, FileAccess.Write, FileShare.Read, 4096, FileOptions.WriteThrough);
            stream.Write(bytes);
            stream.Flush(true);
        }
    }
}

/// <summary>
/// The durable audit trail for protected capability execution: Audit Intent, Completion Evidence and Gap Incident records, appended
/// to a local JSON Lines file and flushed to disk before the call returns, so an Intent is durable before any effect. Records hold
/// identifiers, the capability kind and its validated target, the actor kind and the outcome. They hold no prompts, no model text and
/// no secrets. Any failure to write is reported as unavailable, never hidden.
/// </summary>
public sealed class JsonlAuditLog(string path) : ICapabilityAuditPort
{
    private readonly JsonlFile _file = new(path);

    public string Path => _file.Path;

    public Task<AuditIntentResult> RecordIntentAsync(CapabilityAuditIntent intent, CancellationToken cancellationToken = default)
    {
        if (intent.Invocation is not LocalCapabilityInvocation invocation)
        {
            return Task.FromResult<AuditIntentResult>(new AuditIntentResult.Unavailable());
        }

        var reference = $"audit-intent:{Guid.CreateVersion7():N}";
        var written = TryAppend(new JsonObject
        {
            ["record"] = "intent",
            ["ref"] = reference,
            ["at"] = intent.At.Value,
            ["taskId"] = intent.TaskId.Value,
            ["operationId"] = intent.OperationId.Value,
            ["attemptId"] = intent.AttemptId.Value,
            ["capability"] = invocation.Kind.ToString(),
            ["target"] = invocation.AuditTarget,
            ["actor"] = Describe(intent.Actor),
            ["principal"] = intent.InitiatingPrincipal.Value,
        });
        return Task.FromResult<AuditIntentResult>(written
            ? new AuditIntentResult.Recorded(EvidenceReference.Create(reference))
            : new AuditIntentResult.Unavailable());
    }

    public Task<AuditRecordResult> RecordCompletionAsync(CapabilityAuditCompletion completion, CancellationToken cancellationToken = default)
    {
        var record = new JsonObject
        {
            ["record"] = "completion",
            ["ref"] = $"audit-completion:{Guid.CreateVersion7():N}",
            ["intent"] = completion.Intent.Value,
            ["at"] = completion.At.Value,
            ["taskId"] = completion.TaskId.Value,
            ["operationId"] = completion.OperationId.Value,
            ["attemptId"] = completion.AttemptId.Value,
            ["outcome"] = completion.Outcome.ToString(),
            ["result"] = completion.Result is null ? null : Describe(completion.Result),
            ["executionEvidence"] = completion.ExecutionEvidence?.Value,
        };
        return Task.FromResult<AuditRecordResult>(TryAppend(record) ? new AuditRecordResult.Recorded() : new AuditRecordResult.Unavailable());
    }

    public Task<AuditRecordResult> RecordGapIncidentAsync(CapabilityAuditGapIncident incident, CancellationToken cancellationToken = default)
    {
        var record = new JsonObject
        {
            ["record"] = "gap",
            ["ref"] = $"audit-gap:{Guid.CreateVersion7():N}",
            ["intent"] = incident.Intent.Value,
            ["at"] = incident.At.Value,
            ["taskId"] = incident.TaskId.Value,
            ["operationId"] = incident.OperationId.Value,
            ["attemptId"] = incident.AttemptId.Value,
        };
        return Task.FromResult<AuditRecordResult>(TryAppend(record) ? new AuditRecordResult.Recorded() : new AuditRecordResult.Unavailable());
    }

    private bool TryAppend(JsonObject record)
    {
        try
        {
            _file.Append(record);
            return true;
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static string Describe(ActorIdentity actor) =>
        $"{actor.Kind}:{actor.Principal?.Value ?? actor.Agent?.Value ?? actor.Service?.Value ?? actor.ExternalSystem?.Value}";

    private static string Describe(ExecutionResult result) =>
        result.Classification?.Name ?? "SUCCESS";
}

/// <summary>Turns a Core fact into an inline JSON payload. Core facts carry no serialization; this adapter chooses JSON.</summary>
public sealed class JsonFactPayloadMaterializer : IEventPayloadMaterializer
{
    private static readonly JsonSerializerOptions Options = new()
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public Task<EventPayloadResult> MaterializeAsync(CoreFact fact, CancellationToken cancellationToken = default)
    {
        try
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(fact, fact.GetType(), Options);
            return Task.FromResult<EventPayloadResult>(new EventPayloadResult.Materialized(EnvelopePayload.Inline(bytes)));
        }
        catch (NotSupportedException)
        {
            return Task.FromResult<EventPayloadResult>(new EventPayloadResult.Failed());
        }
    }
}

/// <summary>
/// A local event sink: appends each published envelope to a JSON Lines file. It is not an event bus; delivery to anything else is
/// not implied. A write failure is thrown so the coordinator reports a publication failure.
/// </summary>
public sealed class JsonlEventLog(string path) : IEventPublisher
{
    private readonly JsonlFile _file = new(path);

    public string Path => _file.Path;

    public Task PublishAsync(ContractEnvelope envelope, CancellationToken cancellationToken = default)
    {
        _file.Append(new JsonObject
        {
            ["contractType"] = envelope.ContractType?.Value,
            ["version"] = envelope.ContractVersion?.Value,
            ["messageId"] = envelope.Id?.Value,
            ["at"] = envelope.Timestamp?.Value,
            ["taskId"] = envelope.Task?.Value,
            ["operationId"] = envelope.Operation?.Value,
            ["correlation"] = envelope.Correlation?.Value,
            ["causation"] = envelope.Causation?.Value,
            ["payload"] = envelope.Payload is { IsInline: true } inline ? JsonNode.Parse(inline.InlineContent.AsSpan()) : null,
        });
        return Task.CompletedTask;
    }
}
