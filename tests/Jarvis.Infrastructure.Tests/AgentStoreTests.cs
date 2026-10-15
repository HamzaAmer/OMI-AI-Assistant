using Jarvis.Infrastructure.Runtime;
using Jarvis.Intelligence;

namespace Jarvis.Infrastructure.Tests;

public sealed class AgentStoreTests : IDisposable
{
    private static readonly DateTimeOffset T0 = new(2026, 10, 15, 12, 0, 0, TimeSpan.Zero);
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "jarvis-agent-" + Guid.NewGuid().ToString("N")[..8]);

    public AgentStoreTests() => Directory.CreateDirectory(_directory);

    public void Dispose()
    {
        try
        {
            Directory.Delete(_directory, true);
        }
        catch (IOException)
        {
        }
    }

    private string DatabasePath => Path.Combine(_directory, "jarvis.db");

    private PersonalAgent Open(TimeProvider? time = null) =>
        new(new SqliteAgentStore(new SqliteDatabase(DatabasePath)), time ?? new FixedTime(T0));

    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    [Fact]
    public void Projects_goals_loops_milestones_routines_and_focus_survive_a_restart()
    {
        var first = Open();
        first.Execute(new AgentCommand("project_create", "JARVIS", "personal agent"));
        first.Execute(new AgentCommand("focus_set", "JARVIS"));
        first.Execute(new AgentCommand("goal_add", Text: "Finish JARVIS v1", Priority: 1, Date: T0.AddDays(30)));
        first.Execute(new AgentCommand("loop_add", Text: "wait for the reply", Date: T0.AddDays(2)));
        first.Execute(new AgentCommand("milestone_add", "JARVIS", "Scheduling v1"));
        first.Execute(new AgentCommand("routine_add", Text: "weekly review", Other: 7));

        var second = Open();

        Assert.Equal("JARVIS", second.Focus()!.Name);
        Assert.Equal("Finish JARVIS v1", second.Goals().Single().Title);
        Assert.Equal(1, second.Goals().Single().Priority);
        Assert.Equal(T0.AddDays(2), second.Loops().Single().DueAt);
        Assert.Equal("Scheduling v1", second.Milestones().Single().Title);
        Assert.Equal(7, second.Routines().Single().CadenceDays);
        Assert.Equal("Scheduling v1", second.NextStep(second.Focus()!));
    }

    [Fact]
    public void A_stale_writer_is_refused_by_the_database()
    {
        var agent = Open();
        agent.Execute(new AgentCommand("project_create", "JARVIS"));
        var store = new SqliteAgentStore(new SqliteDatabase(DatabasePath));
        var project = store.Projects.All().Single();

        Assert.True(store.Projects.Update(project with { Summary = "a", Version = project.Version + 1 }, project.Version));
        Assert.False(store.Projects.Update(project with { Summary = "b", Version = project.Version + 1 }, project.Version));
        Assert.Equal("a", store.Projects.All().Single().Summary);
    }

    [Fact]
    public void A_surfaced_notice_is_not_repeated_after_a_restart_and_references_are_stable()
    {
        var first = Open();
        first.Execute(new AgentCommand("loop_add", Text: "call the office", Date: T0.AddHours(-2)));
        Assert.NotEmpty(first.Surface());

        var second = Open();

        Assert.Empty(second.Surface());
        Assert.Equal(1, second.Loops().Single().Ref);
        second.Execute(new AgentCommand("loop_add", Text: "another one"));
        Assert.Equal([1, 2], second.Loops().Select(l => l.Ref).ToArray());
    }

    [Fact]
    public void Export_and_import_round_trip_through_the_database_and_contain_no_conversation_or_secret_fields()
    {
        var first = Open();
        first.Execute(new AgentCommand("project_create", "JARVIS"));
        first.Execute(new AgentCommand("goal_add", Text: "Finish JARVIS v1", Project: "JARVIS"));
        var json = first.ExportJson();

        var other = new PersonalAgent(new SqliteAgentStore(new SqliteDatabase(Path.Combine(_directory, "other.db"))), new FixedTime(T0));

        Assert.Equal(2, other.ImportJson(json));
        Assert.Equal("Finish JARVIS v1", other.Goals().Single().Title);
        Assert.DoesNotContain("transcript", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("password", json, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void No_raw_conversation_text_is_stored_only_the_explicit_records_and_a_bounded_activity_list()
    {
        var agent = Open();
        agent.Execute(new AgentCommand("project_create", "JARVIS"));
        for (var i = 0; i < 40; i++)
        {
            agent.Execute(new AgentCommand("loop_add", Text: "item " + i));
        }

        Assert.True(agent.Activity().Count <= 20);
        Assert.All(agent.Activity(), a => Assert.True(a.Length <= 101));
    }

    private sealed class FakeUpcoming(params UpcomingItem[] items) : IAgentEnvironment
    {
        public IReadOnlyList<UpcomingItem> Upcoming(int max) => items;

        public IReadOnlyList<MemoryFact> Facts() => [new MemoryFact("preferred_response_style", "grouped milestones for Project A work")];

        public bool CancelSchedule(int scheduleRef) => false;
    }

    [Fact]
    public void Day_two_continues_from_day_one_after_a_restart_with_the_whole_context()
    {
        var item = new UpcomingItem(7, "review Project A tests", T0.AddHours(30), "غدوة 9:00 صباحاً", "tomorrow at 9:00 AM");
        var store = new SqliteAgentStore(new SqliteDatabase(DatabasePath));
        var day1 = new PersonalAgent(store, new FixedTime(T0), new FakeUpcoming(item));
        day1.Execute(new AgentCommand("project_create", "Project A", "the main work"));
        day1.Execute(new AgentCommand("focus_set", "Project A"));
        day1.Execute(new AgentCommand("goal_add", Text: "Ship Project A v1"));
        day1.Execute(new AgentCommand("loop_add", Text: "wait for the review"));
        day1.Execute(new AgentCommand("milestone_add", "Project A", "Design"));
        day1.Execute(new AgentCommand("milestone_add", "Project A", "Build"));
        Assert.Equal("Project A", day1.LinkScheduleToFocus(7));

        // A new process: nothing but the database carries over.
        var day2 = new PersonalAgent(new SqliteAgentStore(new SqliteDatabase(DatabasePath)), new FixedTime(T0.AddDays(1)), new FakeUpcoming(item));
        var next = day2.Execute(new AgentCommand("next"));
        var context = day2.ContextFor("كمل من وين وقفنا في Project A")!;

        Assert.Equal("Project A", day2.Focus()!.Name);
        Assert.Contains("Project A", next.English);
        Assert.Contains("wait for the review", next.English);
        Assert.Contains("Design", next.English);
        Assert.Contains("review Project A tests", context);
        Assert.Contains("Ship Project A v1", context);
        Assert.Contains("grouped milestones", context);
        Assert.True(context.Length <= PersonalAgent.ContextCharacterBudget);
        Assert.Contains("Project A", day2.Brief().English);
    }
}