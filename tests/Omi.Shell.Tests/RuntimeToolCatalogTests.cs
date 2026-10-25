using System.Reflection;
using Omi.Brain;
using Omi.Runtime;
using Xunit.Abstractions;

namespace Omi.Shell.Tests;

/// <summary>The tool catalog of the REAL composed runtime: every model-visible tool is in exactly one family, every family fits the budget.</summary>
public class RuntimeToolCatalogTests(ITestOutputHelper output)
{
    private sealed class Recorder(params Func<IReadOnlyList<ChatMessage>, LlmResponse>[] script) : ILlmClient
    {
        private int _next;
        public readonly List<(int Tokens, int SchemaTokens, int Tools, string Families)> Requests = [];

        public Task<LlmResponse> CompleteAsync(IReadOnlyList<ChatMessage> messages, IReadOnlyList<LlmToolDefinition> tools, CancellationToken cancellationToken = default)
        {
            Requests.Add((RequestSize.Tokens(messages, tools), RequestSize.SchemaTokens(tools), tools.Count, string.Join(",", ToolFamilies.All.Where(f => tools.Any(t => f.Owns(t.Name))).Select(f => f.Id))));
            return Task.FromResult(script[Math.Min(_next++, script.Length - 1)](messages));
        }
    }

    private sealed class DenyGate : IApprovalGate
    {
        public Task<ApprovalDecision> RequestAsync(ApprovalRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult(new ApprovalDecision(request.CallId, request.Fingerprint, false));
    }

    private static (RuntimeBuild Build, ToolRegistry Registry) Compose()
    {
        var directory = Path.Combine(Path.GetTempPath(), "omi-catalog-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var build = RuntimeComposition.Build(key => key == "OMI_VOICE_DISABLED" ? "1" : null, directory, _ => { });
        var registry = (ToolRegistry)typeof(BrainService).GetField("_registry", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(build.Parts.Brain)!;
        return (build, registry);
    }

    [Fact]
    public void Every_model_visible_tool_of_the_composed_runtime_is_in_exactly_one_family_and_every_family_fits_the_budget()
    {
        var (build, _) = Compose();
        using var owned = build;

        var catalog = build.Parts.Brain.ToolCatalog;
        foreach (var family in catalog.Families)
        {
            output.WriteLine($"CAT {family.FamilyId} tools={family.ToolCount} chars={family.SchemaCharacters} tokens~{family.ApproxSchemaTokens} fits={family.FitsBudget}");
        }

        output.WriteLine($"CAT total tools={catalog.TotalTools} chars={catalog.TotalSchemaCharacters}");
        Assert.Empty(catalog.Orphans);
        Assert.Empty(catalog.Duplicates);
        Assert.All(catalog.Families, f => Assert.True(f.FitsBudget, f.FamilyId));
        Assert.Equal(catalog.TotalTools, catalog.Families.Sum(f => f.ToolCount));
        Assert.True(catalog.TotalSchemaCharacters > ToolFamilies.SchemaBudgetCharacters, "the whole registry must be too big to send");
    }

    [Fact]
    public void Browser_memory_and_the_pc_families_have_their_real_members_and_hidden_tools_are_not_offered()
    {
        var (build, registry) = Compose();
        using var owned = build;
        var names = registry.LlmDefinitions.Select(t => t.Name).ToHashSet();

        Assert.True(ToolFamilies.All.First(f => f.Id == "browser").Tools.All(names.Contains));
        Assert.True(ToolFamilies.All.First(f => f.Id == "memory").Tools.All(names.Contains));
        Assert.Contains("set_volume", names);
        Assert.Contains("fs_search", names);

        // Scheduling and Personal Agent tools exist but are hidden from the model (the local router reaches them), so they have no family.
        Assert.DoesNotContain(names, n => n.StartsWith("schedule_", StringComparison.Ordinal) || n.StartsWith("agent_", StringComparison.Ordinal));
        Assert.DoesNotContain(ToolFamilies.All, f => f.Id is "scheduling" or "personal_agent");
        Assert.All(ToolFamilies.All, f => Assert.True(f.Tools.Any(names.Contains), f.Id + " has no real member"));
    }

    [Fact]
    public void The_live_info_tools_are_in_the_composed_runtime_in_the_web_family_and_the_city_setting_is_hidden()
    {
        var (build, registry) = Compose();
        using var owned = build;
        var names = registry.LlmDefinitions.Select(t => t.Name).ToHashSet();

        Assert.True(new[] { WebToolNames.Weather, WebToolNames.Price, WebToolNames.News, WebToolNames.Search }.All(names.Contains));
        Assert.DoesNotContain(WebToolNames.SetCity, names);
        Assert.NotNull(registry.DefinitionOf(WebToolNames.SetCity));
        var catalog = build.Parts.Brain.ToolCatalog;
        Assert.Equal(4, catalog.Families.Single(f => f.FamilyId == "web").ToolCount);
        Assert.Empty(catalog.Orphans);
    }

    [Fact]
    public void Every_tool_a_family_names_exists_in_the_runtime()
    {
        var (build, registry) = Compose();
        using var owned = build;
        var names = registry.LlmDefinitions.Select(t => t.Name).ToHashSet();

        Assert.All(ToolFamilies.All.SelectMany(f => f.Tools), tool => Assert.Contains(tool, names));
    }

    private static async Task<List<(int Tokens, int SchemaTokens, int Tools, string Families)>> Ask(ToolRegistry registry, string request, params Func<IReadOnlyList<ChatMessage>, LlmResponse>[] script)
    {
        var model = new Recorder(script);
        await new BrainService(model, registry, new DenyGate()).RespondAsync(request);
        return model.Requests;
    }

    private static LlmResponse Say(string text) => new(text, [], "m");

    // An argument the registry rejects before anything runs: the loop continues, nothing on this machine is read or changed.
    private static LlmResponse Rejected(string tool) => new(null, [new ToolCall("c1", tool, "{\"not_an_argument\":1}")], "m");

    [Fact]
    public async Task Request_budgets_on_the_real_registry_for_the_main_request_kinds()
    {
        var (build, registry) = Compose();
        using var owned = build;

        var knowledge = await Ask(registry, "اشرح باختصار ما هو المعالج CPU", _ => Say("a"));
        var files = await Ask(registry, "شن أكبر الملفات في Downloads؟", _ => Say("a"));
        var browser = await Ask(registry, "افتح موقع microsoft.com", _ => Say("a"));
        var pc = await Ask(registry, "ارفع الصوت", _ => Say("a"));
        var memory = await Ask(registry, "تذكر أن اسم أخي سالم", _ => Say("a"));

        foreach (var (label, requests) in new[] { ("knowledge", knowledge), ("files", files), ("browser", browser), ("pc_controls", pc), ("memory", memory) })
        {
            var r = Assert.Single(requests);
            output.WriteLine($"REQ {label} families=[{r.Families}] tools={r.Tools} schema_tok~{r.SchemaTokens} input_tok~{r.Tokens}");
            Assert.True(r.SchemaTokens * RequestSize.CharactersPerToken <= ToolFamilies.SchemaBudgetCharacters, label);
            Assert.True(r.Tokens < 6500, label);
        }

        Assert.Equal(0, knowledge[0].Tools);
        Assert.Equal("files", files[0].Families);
        Assert.Contains("browser", browser[0].Families);
        Assert.Equal("pc_controls", pc[0].Families);
        Assert.Equal("memory", memory[0].Families);
    }

    [Fact]
    public async Task A_reminder_request_that_reaches_the_model_is_never_pretended_because_scheduling_has_no_model_tools()
    {
        var (build, registry) = Compose();
        using var owned = build;

        // "remind me" is answered by the local router in the real runtime; if it ever reaches the model, nothing is offered and no success is claimed.
        var model = new Recorder(_ => Say("{\"needs_tools\": false, \"families\": []}"), _ => Say("Okay, I set the reminder."));
        var reply = await new BrainService(model, registry, new DenyGate()).RespondAsync("ذكرني بعد ساعة بالدواء");

        Assert.DoesNotContain("reminder", reply.Text);
        Assert.Equal(BrainService.PlanningUnavailableArabic, reply.Text);
    }

    [Fact]
    public async Task The_three_turn_largest_files_workflow_uses_the_files_family_only_on_the_real_registry()
    {
        var (build, registry) = Compose();
        using var owned = build;

        var requests = await Ask(registry, "Find the largest files in Downloads and tell me which ones are worth reviewing.",
            _ => Rejected("fs_search"), _ => Rejected("fs_info"), _ => Say("Review the installers first."));

        Assert.Equal(3, requests.Count);
        for (var i = 0; i < requests.Count; i++)
        {
            output.WriteLine($"SIM files turn {i + 1} families=[{requests[i].Families}] tools={requests[i].Tools} schema_tok~{requests[i].SchemaTokens} input_tok~{requests[i].Tokens}");
        }

        Assert.All(requests, r =>
        {
            Assert.Equal("files", r.Families);
            Assert.True(r.SchemaTokens * RequestSize.CharactersPerToken <= ToolFamilies.SchemaBudgetCharacters);
            Assert.True(r.Tools < registry.LlmDefinitions.Count);
        });
    }

    [Fact]
    public async Task The_browser_workflow_on_the_real_registry_selects_bounded_applications_and_browser_families()
    {
        var (build, registry) = Compose();
        using var owned = build;

        var requests = await Ask(registry, "Open the browser and find the official .NET 10 documentation.",
            _ => Rejected("browser_do"), _ => Rejected("browser_page"), _ => Say("Found it."));

        Assert.Equal(3, requests.Count);
        for (var i = 0; i < requests.Count; i++)
        {
            output.WriteLine($"SIM browser turn {i + 1} families=[{requests[i].Families}] tools={requests[i].Tools} schema_tok~{requests[i].SchemaTokens} input_tok~{requests[i].Tokens}");
        }

        Assert.All(requests, r =>
        {
            Assert.Contains("browser", r.Families);
            Assert.DoesNotContain("windows_ui", r.Families);
            Assert.True(r.SchemaTokens * RequestSize.CharactersPerToken <= ToolFamilies.SchemaBudgetCharacters);
        });
    }
}
