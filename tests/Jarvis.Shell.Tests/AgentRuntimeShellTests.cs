using System.Reflection;
using Jarvis.Agents;
using Jarvis.Brain;
using Jarvis.Runtime;
using Jarvis.Shell;

namespace Jarvis.Shell.Tests;

internal sealed class QuietModel : IAgentModel
{
    public Task<AgentModelReply> CompleteAsync(AgentRequestMode mode, IReadOnlyList<AgentMessage> messages, IReadOnlyList<AgentToolSpec> tools, CancellationToken cancellationToken) =>
        throw new AgentModelUnavailableException("quiet");
}

internal sealed class QuietExecutor : IAgentToolExecutor
{
    public Task<AgentToolOutcome> ExecuteAsync(AgentToolRequest request, CancellationToken cancellationToken) =>
        Task.FromResult(new AgentToolOutcome(AgentDisposition.Succeeded, true, "{}"));
}

internal sealed class QuietCatalog : IAgentCatalog
{
    public IReadOnlyList<AgentFamily> Families { get; } = [];

    public IReadOnlyList<AgentToolSpec> ToolsOf(string familyId) => [];
}

public class AgentRuntimeCompositionTests
{
    private static (RuntimeBuild Build, ToolRegistry Registry) Compose()
    {
        var directory = Path.Combine(Path.GetTempPath(), "jarvis-agents-rt-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var build = RuntimeComposition.Build(key => key == "JARVIS_VOICE_DISABLED" ? "1" : null, directory, _ => { });
        var registry = (ToolRegistry)typeof(BrainService).GetField("_registry", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(build.Parts.Brain)!;
        return (build, registry);
    }

    [Fact]
    public void The_composed_runtime_has_an_agent_runtime_whose_catalog_has_real_members_and_the_task_tool_is_hidden_from_chat()
    {
        var (build, registry) = Compose();
        using var owned = build;
        var catalog = new BrainAgentCatalog(registry);

        Assert.NotNull(build.Parts.Tasks);
        Assert.DoesNotContain(registry.LlmDefinitions, d => d.Name == AgentTaskTools.Name);
        Assert.NotNull(registry.DefinitionOf(AgentTaskTools.Name));

        // Every agent family has real tools in the real runtime, and fits the budget.
        foreach (var family in catalog.Families)
        {
            var tools = catalog.ToolsOf(family.Id);
            Assert.True(tools.Count > 0, family.Id + " has no real tools");
            Assert.True(tools.Sum(t => t.Name.Length + t.Description.Length + t.SchemaJson.Length) <= ToolFamilies.SchemaBudgetCharacters, family.Id);
        }

        // The agent-only families are real in the composed runtime but stay out of the ordinary chat catalog.
        var names = catalog.Families.SelectMany(f => catalog.ToolsOf(f.Id)).Select(t => t.Name).ToHashSet();
        Assert.Contains("schedule_create", names);
        Assert.Contains("agent_do", names);
        Assert.Contains("memory_search", names);
        Assert.DoesNotContain(registry.LlmDefinitions, d => d.Name is "schedule_create" or "schedule_list" or "schedule_change" or "agent_do");
        Assert.DoesNotContain(names, n => n is "memory_save" or "memory_forget" or "memory_import" or AgentTaskTools.Name);
    }

    [Fact]
    public async Task A_task_started_in_the_composed_runtime_pauses_safely_without_a_model_answers_status_locally_and_can_be_cancelled()
    {
        var (build, _) = Compose();
        using var owned = build;
        var brain = build.Parts.Brain;
        var tasks = build.Parts.Tasks!;

        var started = await brain.RespondAsync("work on this task: Find the largest files in Downloads and summarize what is worth reviewing. Do not delete or move anything.");
        Assert.Equal("local", started.Route);
        var run = Assert.Single(tasks.Active());
        await ShellRig.Until(() => tasks.Get(run.Id)!.Status == RunStatus.Paused, 15);

        var status = await brain.RespondAsync("شن صار في المهمة؟");
        Assert.Equal("local", status.Route);
        Assert.Contains("موقوفة", status.Text);
        Assert.Contains("#1", status.Text);

        var cancelled = await brain.RespondAsync("cancel the task");
        Assert.Contains("Cancelled task 1", cancelled.Text);
        Assert.Equal(RunStatus.Cancelled, tasks.Get(run.Id)!.Status);
        await tasks.StopAsync();
    }
}

public class AgentRuntimeClientTests
{
    private static AgentRuntime Tasks() => new(new InMemoryAgentRunStore(), new QuietModel(), new QuietExecutor(), new QuietCatalog(), autoRun: false);

    [Fact]
    public async Task Telegram_starts_lists_pauses_resumes_and_cancels_tasks_with_plain_phrases_and_asks_which_when_there_are_several()
    {
        await using var f = RuntimeFixture.Create();
        f.Tasks = Tasks();
        f.StartRuntime();

        await f.TelegramSays("work on this task: summarize the project folder");
        Assert.Contains("Started task 1", f.LastTelegramText);
        Assert.Equal("telegram", f.Tasks.ByRef(1)!.Origin);

        await f.TelegramSays("pause the task");
        Assert.Equal(RunStatus.Paused, f.Tasks.ByRef(1)!.Status);
        await f.TelegramSays("شن صار في المهمة؟");
        Assert.Contains("موقوفة", f.LastTelegramText);
        await f.TelegramSays("كمل المهمة");
        Assert.Equal(RunStatus.Running, f.Tasks.ByRef(1)!.Status);

        await f.TelegramSays("اشتغل على ترتيب ملفات المشروع وقولي لما تخلص");
        await f.TelegramSays("وقف المهمة");
        Assert.Contains("أي مهمة", f.LastTelegramText);
        Assert.Equal(RunStatus.Running, f.Tasks.ByRef(1)!.Status);
        Assert.Equal(RunStatus.Created, f.Tasks.ByRef(2)!.Status);

        await f.TelegramSays("cancel agent task 2");
        Assert.Equal(RunStatus.Cancelled, f.Tasks.ByRef(2)!.Status);
        Assert.Empty(f.Llm.UserTexts);
    }

    [Fact]
    public async Task The_desktop_lists_the_agent_tasks_and_steers_them_through_the_runtime_which_stays_authoritative()
    {
        await using var f = RuntimeFixture.Create();
        f.Tasks = Tasks();
        f.StartRuntime();
        f.Tasks.Start("Find the largest files in Downloads", "telegram");
        var (core, runtime) = await f.OpenDesktopAsync();

        await ShellRig.Until(() => core.AgentRuns.Count == 1, 10);
        Assert.True(core.RunsEnabled);
        Assert.Contains("#1", core.AgentRuns[0].Title);
        Assert.Contains("running", core.AgentRuns[0].Detail);

        Assert.True(await ((IRunSource)runtime).ActAsync(1, "pause"));
        await ShellRig.Until(() => core.AgentRuns.Count == 1 && core.AgentRuns[0].IsPaused, 10);
        Assert.Equal(RunStatus.Paused, f.Tasks.ByRef(1)!.Status);

        Assert.True(await ((IRunSource)runtime).ActAsync(1, "resume"));
        Assert.True(await ((IRunSource)runtime).ActAsync(1, "cancel"));
        await ShellRig.Until(() => core.AgentRuns.Count == 1 && !core.AgentRuns[0].IsLive, 10);
        Assert.Equal(RunStatus.Cancelled, f.Tasks.ByRef(1)!.Status);
        Assert.False(await ((IRunSource)runtime).ActAsync(99, "pause"));
        Assert.False(await ((IRunSource)runtime).ActAsync(1, "launch_missiles"));
    }

    [Fact]
    public async Task A_desktop_that_connects_later_sees_the_runs_that_exist()
    {
        await using var f = RuntimeFixture.Create();
        f.Tasks = Tasks();
        f.StartRuntime();
        f.Tasks.Start("first goal here", "desktop");
        f.Tasks.Start("second goal here", "voice");

        var (core, _) = await f.OpenDesktopAsync();

        await ShellRig.Until(() => core.AgentRuns.Count == 2, 10);
        Assert.Contains(core.AgentRuns, r => r.Title.Contains("second goal here", StringComparison.Ordinal));
    }

    [Fact]
    public void A_partial_result_reaches_telegram_as_the_corrected_fact_based_summary_never_as_an_exhaustive_claim()
    {
        var run = new AgentRun
        {
            Id = "r", Ref = 1, Goal = "Find the largest files in Downloads", Origin = "telegram", CreatedUtc = DateTimeOffset.UtcNow, UpdatedUtc = DateTimeOffset.UtcNow,
            Steps =
            [
                new AgentStep
                {
                    Id = "s", Sequence = 1, Description = "list", Family = "files", Status = StepStatus.Succeeded, ObservationCompleteness = ObservationCompleteness.Partial,
                    Observation = "[PARTIAL: showing 25 of 61 entries, ordered by size_desc; 36 not shown. Do not claim these are all the results.]\n1. Harbor.exe | 231 MB\n2. iptvnator.exe | 177 MB",
                },
            ],
        };

        var text = AgentNoticeFormat.ToTelegram(new AgentNotice("r", 1, CommandOrigin.Telegram, RunStatus.Completed, AgentEvidence.SafeSummary(run)));

        Assert.NotNull(text);
        Assert.Contains("Harbor.exe | 231 MB", text);
        Assert.Contains("showing 25 of 61", text);
        Assert.False(AgentEvidence.ClaimsToBeExhaustive(text));
    }

    [Fact]
    public void Only_runs_started_from_telegram_or_a_schedule_are_reported_in_telegram()
    {
        AgentNotice Notice(string origin, RunStatus status = RunStatus.Completed) => new("id", 3, origin, status, "finished the listing");

        Assert.Equal("🤖 #3: finished the listing", AgentNoticeFormat.ToTelegram(Notice(CommandOrigin.Telegram)));
        Assert.NotNull(AgentNoticeFormat.ToTelegram(Notice(CommandOrigin.Scheduled)));
        Assert.Null(AgentNoticeFormat.ToTelegram(Notice(CommandOrigin.Desktop)));
        Assert.Null(AgentNoticeFormat.ToTelegram(Notice(CommandOrigin.Voice)));
        Assert.Contains("answer the task", AgentNoticeFormat.ToTelegram(Notice(CommandOrigin.Telegram, RunStatus.WaitingInput)));
    }
}
