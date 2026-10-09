using Jarvis.Core.Facts;

namespace Jarvis.Core.Tests;

/// <summary>
/// Maps the frozen Core modules (RFC-0003 section 7, the domain facts of the design, and the shared primitives) to the
/// implementation, so a missing module is detected, and so is a public type that no module accounts for.
/// </summary>
public sealed class CoreModuleMapTests
{
    private sealed record Module(string Name, string Namespace, string[] Types);

    private static readonly Module[] Modules =
    [
        new("Identity", "Jarvis.Core.Identity",
        [
            "TaskId", "ExecutionAttemptId", "OperationId", "OperationAttemptId", "EventId", "CorrelationId", "CausationId",
            "PrincipalId", "AgentId", "ServiceId", "ExternalSystemId", "CapabilityReference", "ResourceReference",
            "PolicyReference", "ApprovalReference", "DelegationReference", "EnvironmentReference",
            "MessageId", "ExecutorReference", "EvidenceReference",
        ]),
        new("Task Lifecycle", "Jarvis.Core.Lifecycle",
        [
            "TaskState", "WaitReason", "TaskSnapshot", "TransitionContext", "TaskLifecycle", "TaskTransition",
            "TransitionDecision", "TransitionAccepted", "TransitionRejected", "Violation", "ViolationCategory", "CreatedTask",
            // Task Execution Attempt semantics and Attempt Termination live with the Task.
            "EndedExecutionAttempt", "AttemptTerminationReason", "ExecutionAttemptStarted", "ExecutionAttemptEnded", "ExecutorHandoffRecorded",
            // Task lifecycle facts.
            "TaskCreated", "TaskStateChanged",
            // Control / Safety semantics (pause, resume, cancel) live with the lifecycle rules they govern.
            "ControlCommand", "ControlActionAccepted",
        ]),
        new("Execution Model (Operation / Operation Attempt)", "Jarvis.Core.Operations",
        [
            "Operation", "ActiveOperationAttempt", "CompletedOperationAttempt", "OperationReconciliation", "OperationExecution",
            "OperationTaskConsistency", "RegisterOperationContext", "StartAttemptContext", "CompleteAttemptContext", "ReconcileContext",
            "OperationDecision", "OperationAccepted", "OperationRejected", "OperationChange", "OperationViolation",
            "OperationViolationCategory", "RequiredTaskTransition",
            "TaskExecutionResultAssociation", "TaskExecutionResultDecision", "TaskExecutionResultAccepted", "TaskExecutionResultRejected",
            "OperationRegistered", "OperationAttemptStarted", "OperationAttemptConcluded", "UnknownOutcomeRecorded", "OutcomeReconciliationRecorded",
        ]),
        new("Contract Model", "Jarvis.Core.Contracts",
        [
            "ContractEnvelope", "ContractValidator", "ContractDefinition", "ContractType", "ContractVersion", "PayloadReference",
            "EnvelopePayload", "ActorIdentity", "ActorKind", "EnvelopeDecision", "EnvelopeAccepted", "EnvelopeRejected",
            "ContractViolation", "ContractViolationCategory",
        ]),
        new("Failure Model", "Jarvis.Core.Failure", ["FailureClass", "ExecutionResult", "TaskExecutionResult", "ProducedReference", "ExternalEffectStatus"]),
        new("Reconciliation (shared Outcome Reconciliation vocabulary)", "Jarvis.Core.Reconciliation",
            ["ReconciliationDisposition", "ReconciliationDispositionEvidence"]),
        new("Domain facts", "Jarvis.Core.Facts", ["CoreFact"]),
        new("Shared primitives", "Jarvis.Core", ["Timestamp"]),
    ];

    private static readonly (string Module, Type Type, string Member)[] RequiredEntryPoints =
    [
        ("Task Lifecycle", typeof(Lifecycle.TaskLifecycle), nameof(Lifecycle.TaskLifecycle.Decide)),
        ("Task Lifecycle", typeof(Lifecycle.TaskLifecycle), nameof(Lifecycle.TaskLifecycle.Create)),
        ("Control / Safety", typeof(Lifecycle.TaskLifecycle), nameof(Lifecycle.TaskLifecycle.ControlCommandFor)),
        ("Execution Model", typeof(Operations.OperationExecution), nameof(Operations.OperationExecution.Register)),
        ("Execution Model", typeof(Operations.OperationExecution), nameof(Operations.OperationExecution.StartAttempt)),
        ("Execution Model", typeof(Operations.OperationExecution), nameof(Operations.OperationExecution.CompleteAttempt)),
        ("Execution Model", typeof(Operations.OperationExecution), nameof(Operations.OperationExecution.RecordReconciliation)),
        ("Execution Model", typeof(Operations.OperationTaskConsistency), nameof(Operations.OperationTaskConsistency.Validate)),
        ("Execution Model", typeof(Operations.TaskExecutionResultAssociation), nameof(Operations.TaskExecutionResultAssociation.Associate)),
        ("Failure Model", typeof(Failure.TaskExecutionResult), nameof(Failure.TaskExecutionResult.Classified)),
        ("Contract Model", typeof(Contracts.ContractValidator), nameof(Contracts.ContractValidator.Validate)),
        ("Failure Model", typeof(Failure.ExecutionResult), nameof(Failure.ExecutionResult.Classified)),
    ];

    private static Type[] Exported => typeof(CoreFact).Assembly.GetExportedTypes();

    /// <summary>The names a module lists that the assembly does not provide in the module's namespace or one that it names.</summary>
    private static IEnumerable<string> MissingFrom(Module[] modules, IEnumerable<Type> exported)
    {
        var names = exported.Select(type => type.Name).ToHashSet(StringComparer.Ordinal);
        return modules.SelectMany(module => module.Types.Where(name => !names.Contains(name)).Select(name => $"{module.Name}: {name}"));
    }

    [Fact]
    public void Every_frozen_core_module_is_implemented()
    {
        // RFC-0003 section 7: six Core modules. Control / Safety is realized inside the lifecycle namespace.
        string[] frozenModuleNames = ["Identity", "Task Lifecycle", "Execution Model", "Contract Model", "Failure Model", "Control / Safety"];
        Assert.All(frozenModuleNames, frozen =>
            Assert.True(
                Modules.Any(module => module.Name.StartsWith(frozen, StringComparison.Ordinal)) || RequiredEntryPoints.Any(entry => entry.Module == frozen),
                $"module {frozen} has no implementation mapping"));

        Assert.Empty(MissingFrom(Modules, Exported));
    }

    [Fact]
    public void Each_modules_types_are_in_its_namespace()
    {
        foreach (var module in Modules)
        {
            // Lifecycle also hosts execution-attempt and control semantics; Operations hosts Operation facts.
            var inNamespace = Exported.Where(type => type.Namespace == module.Namespace).Select(type => type.Name).ToHashSet();
            Assert.All(module.Types, name => Assert.Contains(name, inNamespace));
        }
    }

    [Fact]
    public void Every_public_type_belongs_to_exactly_one_module()
    {
        var mapped = Modules.SelectMany(module => module.Types).ToList();
        Assert.Equal(mapped.Count, mapped.Distinct().Count());

        var unaccounted = Exported.Select(type => type.Name).Where(name => !mapped.Contains(name)).ToList();
        Assert.Empty(unaccounted);

        // Every public type lives in a namespace that some module owns.
        var namespaces = Modules.Select(module => (string?)module.Namespace).ToHashSet();
        Assert.All(Exported, type => Assert.Contains(type.Namespace, namespaces));
    }

    [Fact]
    public void Every_fact_type_is_accounted_for_by_a_module()
    {
        var factNames = Exported.Where(type => typeof(CoreFact).IsAssignableFrom(type) && type != typeof(CoreFact)).Select(type => type.Name).ToList();
        var mapped = Modules.SelectMany(module => module.Types).ToHashSet();

        Assert.Equal(11, factNames.Count);
        Assert.All(factNames, name => Assert.Contains(name, mapped));
    }

    [Fact]
    public void The_required_entry_points_exist()
    {
        foreach (var (module, type, member) in RequiredEntryPoints)
        {
            Assert.True(
                type.GetMember(member, System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static).Length > 0,
                $"{module}: {type.Name}.{member} is missing");
        }
    }

    [Fact]
    public void The_detector_reports_a_missing_module_and_an_unaccounted_type()
    {
        // A module that lists a type the assembly lacks is reported.
        Module[] withMissing = [.. Modules, new Module("Hypothetical Module", "Jarvis.Core.Hypothetical", ["HypotheticalType"])];
        Assert.Equal(["Hypothetical Module: HypotheticalType"], MissingFrom(withMissing, Exported));

        // A public type that no module lists is reported as unaccounted.
        var mapped = Modules.SelectMany(module => module.Types).Where(name => name != "Timestamp").ToHashSet();
        Assert.Equal(["Timestamp"], Exported.Select(type => type.Name).Where(name => !mapped.Contains(name)).ToList());
    }

    [Fact]
    public void No_module_namespace_depends_on_a_namespace_that_would_make_the_dependency_direction_cyclic()
    {
        // Allowed dependency direction: primitives <- identity <- {reconciliation, failure, contracts, facts} <- lifecycle <- operations.
        var allowed = new Dictionary<string, string[]>
        {
            ["Jarvis.Core"] = [],
            ["Jarvis.Core.Identity"] = ["Jarvis.Core"],
            ["Jarvis.Core.Reconciliation"] = ["Jarvis.Core", "Jarvis.Core.Identity"],
            ["Jarvis.Core.Failure"] = ["Jarvis.Core", "Jarvis.Core.Identity"],
            ["Jarvis.Core.Contracts"] = ["Jarvis.Core", "Jarvis.Core.Identity"],
            ["Jarvis.Core.Facts"] = ["Jarvis.Core", "Jarvis.Core.Identity"],
            ["Jarvis.Core.Lifecycle"] = ["Jarvis.Core", "Jarvis.Core.Identity", "Jarvis.Core.Reconciliation", "Jarvis.Core.Facts"],
            ["Jarvis.Core.Operations"] = ["Jarvis.Core", "Jarvis.Core.Identity", "Jarvis.Core.Reconciliation", "Jarvis.Core.Failure", "Jarvis.Core.Facts", "Jarvis.Core.Lifecycle"],
        };

        foreach (var (ns, permitted) in allowed)
        {
            var referenced = Exported.Where(type => type.Namespace == ns)
                .SelectMany(Fixtures.MemberTypes)
                .Select(type => type.Namespace)
                .Where(name => name is not null && name.StartsWith("Jarvis.Core", StringComparison.Ordinal) && name != ns)
                .Distinct()
                .ToList();

            Assert.All(referenced, name => Assert.Contains(name, permitted));
        }
    }
}