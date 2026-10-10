using System.Reflection;
using Jarvis.Application.Ports;
using Jarvis.Core.Contracts;
using Jarvis.Core.Lifecycle;

namespace Jarvis.Application.Tests;

public class ApplicationBoundaryTests
{
    private static readonly Assembly App = typeof(IClock).Assembly;
    private static readonly Assembly Core = typeof(TaskSnapshot).Assembly;

    private static readonly string[] Allowed =
        ["System.Runtime", "System.Collections", "System.Collections.Immutable", "System.Linq", "System.Memory",
         "System.Threading", "System.Threading.Tasks", "System.Private.CoreLib", "Jarvis.Core"];

    [Fact]
    public void Publication_port_selects_no_delivery_guarantee()
    {
        var text = File.ReadAllText(Path.Combine(RepoRoot(), "src", "Jarvis.Application", "Ports", "IEventPublisher.cs"));
        Assert.DoesNotContain("at-least-once", text, StringComparison.OrdinalIgnoreCase);
    }

    private static IEnumerable<Type> Public(Assembly a) => a.GetExportedTypes();

    private static IEnumerable<Type> Signature(MethodBase m) =>
        m.GetParameters().Select(p => p.ParameterType).Append((m as MethodInfo)?.ReturnType ?? typeof(void));

    [Fact]
    public void Application_depends_on_Core() =>
        Assert.Contains(App.GetReferencedAssemblies(), r => r.Name == "Jarvis.Core");

    [Fact]
    public void Core_does_not_depend_on_Application() =>
        Assert.DoesNotContain(Core.GetReferencedAssemblies(), r => r.Name == App.GetName().Name);

    [Fact]
    public void Application_has_zero_external_packages() =>
        Assert.Empty(App.GetReferencedAssemblies().Select(r => r.Name!).Except(Allowed));

    [Fact]
    public void Application_has_no_package_references() =>
        Assert.DoesNotContain("PackageReference", File.ReadAllText(Path.Combine(RepoRoot(), "src", "Jarvis.Application", "Jarvis.Application.csproj")));

    [Fact]
    public void Core_state_never_carries_a_revision_token()
    {
        var token = typeof(StateRevisionToken);
        foreach (var t in Public(Core))
            foreach (var m in t.GetMembers(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly))
            {
                var types = m switch
                {
                    PropertyInfo p => [p.PropertyType],
                    FieldInfo f => [f.FieldType],
                    MethodBase b => Signature(b),
                    _ => [],
                };
                Assert.DoesNotContain(token, types);
            }
        Assert.DoesNotContain(typeof(TaskSnapshot).GetProperties(), p => p.PropertyType == token);
    }

    [Fact]
    public void Repository_results_and_token_live_outside_Core()
    {
        foreach (var t in new[] { typeof(StateRevisionToken), typeof(TaskSaveConflict), typeof(TaskSaved), typeof(TaskLoaded), typeof(TaskNotFound), typeof(ITaskRepository) })
            Assert.Same(App, t.Assembly);
        Assert.DoesNotContain(Public(Core), t => t.Name.Contains("Conflict") || t.Name.Contains("Revision"));
    }

    private sealed class FakeToken : StateRevisionToken
    {
    }

    [Fact]
    public void Token_is_fully_opaque()
    {
        var t = typeof(StateRevisionToken);
        Assert.True(t.IsAbstract);
        Assert.Empty(t.GetConstructors());
        Assert.Empty(t.GetFields(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static));
        Assert.Empty(t.GetProperties(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static));
        Assert.Empty(t.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly));
        Assert.Same(typeof(object), t.BaseType);
    }

    [Fact]
    public void Token_is_carried_unchanged_by_results()
    {
        var token = new FakeToken();
        Assert.Same(token, new TaskSaved(token).NewRevision);
        Assert.Same(token, new TaskLoaded(TaskSnapshot.NewTask(Jarvis.Core.Identity.TaskId.Create("t")), token).Revision);
    }
    [Fact]
    public void Repository_load_and_save_signatures_carry_tokens_and_snapshots()
    {
        var save = typeof(ITaskRepository).GetMethod(nameof(ITaskRepository.SaveAsync))!;
        Assert.Contains(save.GetParameters(), p => p.ParameterType == typeof(StateRevisionToken));
        Assert.Contains(save.GetParameters(), p => p.ParameterType == typeof(TaskSnapshot));
        Assert.Equal(typeof(Task<TaskSaveResult>), save.ReturnType);
        Assert.Equal(typeof(Task<TaskLoadResult>), typeof(ITaskRepository).GetMethod(nameof(ITaskRepository.LoadAsync))!.ReturnType);
        var create = typeof(ITaskRepository).GetMethod(nameof(ITaskRepository.CreateAsync))!;
        Assert.DoesNotContain(create.GetParameters(), p => p.ParameterType == typeof(StateRevisionToken));
    }

    [Fact]
    public void Results_are_closed_hierarchies()
    {
        Assert.Empty(typeof(TaskLoadResult).GetConstructors());
        Assert.Empty(typeof(TaskSaveResult).GetConstructors());
    }

    [Fact]
    public void Clock_and_identity_ports_are_application_owned_and_Core_has_none()
    {
        Assert.Same(App, typeof(IClock).Assembly);
        Assert.Same(App, typeof(IIdentityGenerator).Assembly);
        Assert.Equal(typeof(Jarvis.Core.Timestamp), typeof(IClock).GetMethod("Now")!.ReturnType);
        Assert.DoesNotContain(Public(Core), t => t.IsInterface && (t.Name.Contains("Clock") || t.Name.Contains("Generator")));
    }

    [Fact]
    public void Identity_port_generates_all_required_identities()
    {
        var returned = typeof(IIdentityGenerator).GetMethods().Select(m => m.ReturnType.Name).ToHashSet();
        foreach (var n in new[] { "TaskId", "ExecutionAttemptId", "OperationId", "OperationAttemptId", "MessageId", "EventId", "CorrelationId", "CausationId" })
            Assert.Contains(n, returned);
        Assert.All(typeof(IIdentityGenerator).GetMethods(), m =>
        {
            Assert.Empty(m.GetParameters());
            Assert.Equal("Jarvis.Core.Identity", m.ReturnType.Namespace);
        });
    }

    [Fact]
    public void Event_publication_port_accepts_envelopes_and_is_only_a_contract()
    {
        var m = Assert.Single(typeof(IEventPublisher).GetMethods());
        Assert.Equal(typeof(ContractEnvelope), m.GetParameters()[0].ParameterType);
        Assert.Equal(typeof(Task), m.ReturnType);
        Assert.True(typeof(IEventPublisher).IsInterface);
    }

    [Fact]
    public void Application_contains_only_ports_and_the_task_control_workflow_and_no_implementations()
    {
        Assert.All(Public(App), t => Assert.Contains(t.Namespace, new[] { "Jarvis.Application.Ports", "Jarvis.Application.TaskControl", "Jarvis.Application.Events", "Jarvis.Application.TaskWorkflows", "Jarvis.Application.OperationWorkflows" }));
        var ports = Public(App).Where(t => t.IsInterface).ToArray();
        Assert.Equal(["IAuditPort", "ICapabilityAuditPort", "ICapabilityPolicyDecisionPort", "ICapabilityRuntimePort", "IClock", "IEventPayloadMaterializer", "IEventPublisher", "IIdentityGenerator", "IOperationAttemptResultPort", "IOperationCapabilityIntentPort", "IOperationOutcomeReconciliationPort", "IOperationRepository", "IOperationRequirementQueryPort", "IOperationRetryPolicyPort", "IOperationRetrySafetyPort", "IOperationTaskCommitPort", "IPolicyDecisionPort", "ITaskControlBoundaryPort", "ITaskExecutorAssignmentPort", "ITaskReadinessDecisionPort", "ITaskRepository"], ports.Select(p => p.Name).Order().ToArray());
        Assert.All(ports, p => Assert.Equal("Jarvis.Application.Ports", p.Namespace));
        Assert.DoesNotContain(App.GetTypes(), t => t.IsClass && !t.IsAbstract && ports.Any(p => p.IsAssignableFrom(t)));
    }

    [Fact]
    public void Policy_and_audit_ports_exist_only_in_Application_and_Core_knows_neither()
    {
        Assert.Same(App, typeof(IPolicyDecisionPort).Assembly);
        Assert.Same(App, typeof(IAuditPort).Assembly);
        Assert.DoesNotContain(Public(Core), t => t.Name.Contains("Audit") || t.Name.Contains("PolicyDecision") || t.Name.Contains("Policy") && t.IsInterface);
    }

    [Fact]
    public void No_infrastructure_namespaces_exist()
    {
        Assert.DoesNotContain(App.GetTypes().Concat(Core.GetTypes()), t =>
            (t.Namespace ?? "").Split('.').Any(s => s is "Infrastructure" or "Persistence" or "Messaging" or "Sql" or "Http"));
    }

    private static string RepoRoot()
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d is not null && !File.Exists(Path.Combine(d.FullName, "Jarvis.sln"))) d = d.Parent;
        return d!.FullName;
    }
}