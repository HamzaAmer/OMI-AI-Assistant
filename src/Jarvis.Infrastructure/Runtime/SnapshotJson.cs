using System.Text.Json.Nodes;
using Jarvis.Core;
using Jarvis.Core.Failure;
using Jarvis.Core.Identity;
using Jarvis.Core.Lifecycle;
using Jarvis.Core.Operations;
using Jarvis.Core.Reconciliation;

namespace Jarvis.Infrastructure.Runtime;

/// <summary>
/// Stores Core values as JSON text and rebuilds them with Core's own public constructors and factories. Core stays free of any
/// storage concern; a stored value that no longer parses is reported as invalid data, never silently repaired.
/// </summary>
public static class SnapshotJson
{
    public static string ToJson(TaskSnapshot task)
    {
        var node = new JsonObject
        {
            ["id"] = task.Id.Value,
            ["state"] = task.State.Name,
            ["waitReason"] = task.WaitReason?.Name,
            ["executor"] = task.Executor?.Value,
            ["activeAttempt"] = task.ActiveAttempt?.Value,
            ["ended"] = new JsonArray([.. task.EndedAttempts.Select(e => (JsonNode)new JsonObject { ["id"] = e.Id.Value, ["termination"] = e.Termination.Name })]),
        };
        return node.ToJsonString();
    }

    public static TaskSnapshot TaskFromJson(string json)
    {
        try
        {
            var node = JsonNode.Parse(json)!.AsObject();
            var state = TaskState.TryParse(Str(node, "state"), out var s) ? s : throw Bad("task state");
            WaitReason? wait = null;
            if (Str(node, "waitReason") is { } waitName)
            {
                wait = WaitReason.TryCreate(waitName, out var w) ? w : throw Bad("wait reason");
            }

            var ended = node["ended"]!.AsArray().Select(e => new EndedExecutionAttempt(
                ExecutionAttemptId.Create(Str(e!, "id")!),
                AttemptTerminationReason.All.FirstOrDefault(r => r.Name == Str(e!, "termination")) ?? throw Bad("termination"))).ToList();
            return new TaskSnapshot(
                TaskId.Create(Str(node, "id")!),
                state!,
                wait,
                Str(node, "executor") is { } executor ? ExecutorReference.Create(executor) : null,
                Str(node, "activeAttempt") is { } active ? ExecutionAttemptId.Create(active) : null,
                ended);
        }
        catch (Exception failure) when (failure is not InvalidDataException)
        {
            throw new InvalidDataException("A stored Task could not be read.", failure);
        }
    }

    public static string ToJson(Operation operation)
    {
        var node = new JsonObject
        {
            ["taskId"] = operation.TaskId.Value,
            ["id"] = operation.Id.Value,
            ["completed"] = new JsonArray([.. operation.CompletedAttempts.Select(a => (JsonNode)new JsonObject
            {
                ["id"] = a.Id.Value,
                ["exec"] = a.ExecutionAttemptId.Value,
                ["startedAt"] = a.StartedAt.Value,
                ["completedAt"] = a.CompletedAt.Value,
                ["result"] = ResultNode(a.Result),
            })]),
            ["active"] = operation.ActiveAttempt is { } act
                ? new JsonObject { ["id"] = act.Id.Value, ["exec"] = act.ExecutionAttemptId.Value, ["startedAt"] = act.StartedAt.Value }
                : null,
            ["reconciliations"] = new JsonArray([.. operation.Reconciliations.Select(r => (JsonNode)new JsonObject
            {
                ["attempt"] = r.AttemptId.Value,
                ["disposition"] = r.Evidence.Disposition.Name,
                ["evidence"] = r.Evidence.Reference.Value,
                ["at"] = r.ReconciledAt.Value,
            })]),
        };
        return node.ToJsonString();
    }

    public static Operation OperationFromJson(string json)
    {
        try
        {
            var node = JsonNode.Parse(json)!.AsObject();
            var completed = node["completed"]!.AsArray().Select(a => new CompletedOperationAttempt(
                OperationAttemptId.Create(Str(a!, "id")!),
                ExecutionAttemptId.Create(Str(a!, "exec")!),
                new Timestamp(a!["startedAt"]!.GetValue<long>()),
                new Timestamp(a["completedAt"]!.GetValue<long>()),
                ResultFromNode(a["result"]!))).ToList();
            ActiveOperationAttempt? active = node["active"] is JsonObject act
                ? new ActiveOperationAttempt(OperationAttemptId.Create(Str(act, "id")!), ExecutionAttemptId.Create(Str(act, "exec")!), new Timestamp(act["startedAt"]!.GetValue<long>()))
                : null;
            var reconciliations = node["reconciliations"]!.AsArray().Select(r => new OperationReconciliation(
                OperationAttemptId.Create(Str(r!, "attempt")!),
                new ReconciliationDispositionEvidence(
                    ReconciliationDisposition.All.FirstOrDefault(d => d.Name == Str(r!, "disposition")) ?? throw Bad("disposition"),
                    EvidenceReference.Create(Str(r!, "evidence")!)),
                new Timestamp(r!["at"]!.GetValue<long>()))).ToList();
            return new Operation(TaskId.Create(Str(node, "taskId")!), OperationId.Create(Str(node, "id")!), completed, active, reconciliations);
        }
        catch (Exception failure) when (failure is not InvalidDataException)
        {
            throw new InvalidDataException("A stored Operation could not be read.", failure);
        }
    }

    public static string ToJson(ExecutionResult result) => ResultNode(result).ToJsonString();

    public static ExecutionResult ResultFromJson(string json) => ResultFromNode(JsonNode.Parse(json)!);

    private static JsonObject ResultNode(ExecutionResult result) => new()
    {
        ["classification"] = result.Classification?.Name,
        ["produced"] = new JsonArray([.. result.ProducedReferences.Select(p => (JsonNode)JsonValue.Create(p.Value)!)]),
        ["effect"] = result.ExternalEffect?.Value,
    };

    private static ExecutionResult ResultFromNode(JsonNode node)
    {
        var produced = node["produced"]!.AsArray().Select(p => ProducedReference.Create(p!.GetValue<string>())).ToList();
        var effect = Str(node, "effect") is { } e ? ExternalEffectStatus.Create(e) : null;
        return Str(node, "classification") is { } name
            ? ExecutionResult.Classified(FailureClass.All.FirstOrDefault(c => c.Name == name) ?? throw Bad("failure class"), produced, effect)
            : ExecutionResult.Success(produced, effect);
    }

    private static string? Str(JsonNode node, string name) => node[name]?.GetValue<string>();

    private static InvalidDataException Bad(string what) => new($"Unrecognized stored {what}.");
}
