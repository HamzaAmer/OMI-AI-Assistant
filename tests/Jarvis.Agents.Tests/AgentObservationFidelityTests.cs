using System.Text.Json;

namespace Jarvis.Agents.Tests;

public class AgentObservationFidelityTests
{
    // The shape fs_list returns: folder, total, folders, files, shown, more, entries (each with id, name, kind, size, modified, location).
    internal static string Listing(int total, int returned, bool more = false, string folder = "C:\\Users\\owner\\Downloads") => JsonSerializer.Serialize(new
    {
        folder,
        total,
        folders = 6,
        files = total - 6,
        shown = returned,
        more,
        entries = Enumerable.Range(1, returned).Select(i => new
        {
            id = "f-" + i,
            name = Name(i),
            folder = false,
            kind = "program",
            size = $"{300 - i * 7} MB",
            modified = "2026-08-11 13:26",
            location = folder,
        }),
    });

    internal static string Name(int i) => $"installer-{i:00}-x64-setup.exe";

    // ---- the observation itself

    [Fact]
    public void Eight_ranked_files_with_a_cap_of_six_keep_the_top_six_in_order_and_say_two_are_not_shown()
    {
        var observed = AgentEvidence.Observe(Listing(8, 8), 2400, 6, "size_desc");

        Assert.Equal(ObservationCompleteness.Partial, observed.Completeness);
        Assert.Equal(6, observed.Shown);
        Assert.Equal(8, observed.Total);
        Assert.Equal(2, observed.Omitted);
        Assert.Equal("size_desc", observed.OrderedBy);
        Assert.Contains("showing 6 of 8", observed.Text);
        Assert.Contains("ordered by size_desc", observed.Text);
        Assert.Contains("2 not shown", observed.Text);
        Assert.Contains("Do not claim these are all the results", observed.Text);
        for (var i = 1; i <= 6; i++)
        {
            Assert.Contains(Name(i), observed.Text);
        }

        Assert.DoesNotContain(Name(7), observed.Text);
        Assert.DoesNotContain(Name(8), observed.Text);
    }

    [Fact]
    public void The_ranking_is_preserved_in_the_order_the_tool_gave_it_with_each_entrys_size()
    {
        var observed = AgentEvidence.Observe(Listing(20, 20), 2400, 10, "size_desc");

        var positions = Enumerable.Range(1, 10).Select(i => observed.Text.IndexOf(Name(i), StringComparison.Ordinal)).ToList();
        Assert.All(positions, p => Assert.True(p > 0));
        Assert.Equal(positions.Order(), positions);
        Assert.Contains("1. installer-01", observed.Text);
        Assert.Contains("293 MB", observed.Text);
        Assert.Contains("286 MB", observed.Text);
    }

    [Fact]
    public void A_complete_result_is_marked_complete_and_may_support_an_exhaustive_statement()
    {
        var observed = AgentEvidence.Observe(Listing(5, 5), 2400, 25, "size_desc");

        Assert.Equal(ObservationCompleteness.Complete, observed.Completeness);
        Assert.Equal(5, observed.Shown);
        Assert.Equal(5, observed.Total);
        Assert.Equal(0, observed.Omitted);
        Assert.Contains("COMPLETE: all 5 entries", observed.Text);
    }

    [Fact]
    public void A_page_the_tool_says_is_not_the_last_keeps_its_counts_and_the_flag()
    {
        var observed = AgentEvidence.Observe(Listing(200, 100, more: true), 2400, 25, "date_desc");

        Assert.Equal(ObservationCompleteness.Partial, observed.Completeness);
        Assert.True(observed.ToolHasMore);
        Assert.Equal(200, observed.Total);
        Assert.Equal(175, observed.Omitted);
        Assert.Contains("the tool reports more results exist", observed.Text);
        Assert.Contains("a larger limit or a narrower query", observed.Text);
        Assert.Contains("showing 25 of 200", observed.Text);
    }

    [Fact]
    public void A_search_result_with_a_partial_flag_and_a_note_is_partial_and_keeps_the_note()
    {
        var json = JsonSerializer.Serialize(new
        {
            within = new[] { "C:\\Users\\owner" },
            matched = 14,
            shown = 3,
            partial = true,
            note = "The search stopped at its time or size limit; narrow it with a folder.",
            results = new[] { new { name = "a.mp4", size = "1.2 GB" }, new { name = "b.mp4", size = "900 MB" }, new { name = "c.mp4", size = "700 MB" } },
        });

        var observed = AgentEvidence.Observe(json, 2400, 25);

        Assert.Equal(ObservationCompleteness.Partial, observed.Completeness);
        Assert.Equal(14, observed.Total);
        Assert.Contains("showing 3 of 14", observed.Text);
        Assert.Contains("tool note", observed.Text);
        Assert.Contains("a.mp4", observed.Text);
    }

    [Fact]
    public void A_ten_thousand_item_result_stays_bounded_and_counts_what_it_leaves_out()
    {
        var json = "{\"items\":[" + string.Join(",", Enumerable.Range(0, 10_000).Select(i => "{\"name\":\"file" + i + "\",\"size\":\"" + i + " MB\"}")) + "]}";

        var observed = AgentEvidence.Observe(json, 2400, 25);

        Assert.True(observed.Text.Length <= 2400);
        Assert.Equal(ObservationCompleteness.Partial, observed.Completeness);
        Assert.True(observed.Shown <= 25);
        Assert.Equal(10_000 - observed.Shown, observed.Omitted);
        Assert.Contains("not shown", observed.Text);
    }

    [Fact]
    public void A_result_the_transport_cut_is_never_complete()
    {
        var observed = AgentEvidence.Observe("{\"entries\":[{\"name\":\"a\"},{\"name\":\"b", 2400, 25, cutBeforeThisPoint: true);
        var legacy = AgentEvidence.Observe("{\"entries\":[{\"name\":\"a\"}]}...[truncated]", 2400, 25);

        Assert.Equal(ObservationCompleteness.Partial, observed.Completeness);
        Assert.Equal(ObservationCompleteness.Partial, legacy.Completeness);
        Assert.Contains("cut before it reached the agent", observed.Text);
    }

    [Fact]
    public void A_plain_answer_and_a_single_object_are_complete_unless_they_had_to_be_cut()
    {
        Assert.Equal(ObservationCompleteness.Complete, AgentEvidence.Observe("{\"battery\":87,\"charging\":true}", 2400, 25).Completeness);
        Assert.Equal(ObservationCompleteness.Complete, AgentEvidence.Observe("The folder is empty.", 2400, 25).Completeness);
        Assert.Equal(ObservationCompleteness.Partial, AgentEvidence.Observe(new string('x', 5000), 2400, 25).Completeness);
    }

    [Fact]
    public void The_ordering_a_call_asked_for_is_read_from_its_arguments()
    {
        Assert.Equal("size_desc", AgentEvidence.OrderedBy("{\"path\":\"Downloads\",\"sort\":\"size\",\"order\":\"desc\"}"));
        Assert.Equal("date", AgentEvidence.OrderedBy("{\"sort\":\"date\"}"));
        Assert.Null(AgentEvidence.OrderedBy("{\"path\":\"Downloads\"}"));
        Assert.Null(AgentEvidence.OrderedBy("not json"));
    }

    [Theory]
    [InlineData("No other large files were identified in the provided data.", true)]
    [InlineData("The two largest files are A and B. No other files were found.", true)]
    [InlineData("These are all the results.", true)]
    [InlineData("Nothing else was found.", true)]
    [InlineData("There are no further entries.", true)]
    [InlineData("لا توجد ملفات أخرى.", true)]
    [InlineData("هذه هي كل الملفات.", true)]
    [InlineData("The largest files shown include A (231 MB) and B (177 MB); several look like installers.", false)]
    [InlineData("I found no files larger than 1 GB among the entries shown.", false)]
    [InlineData("أكبر الملفات الظاهرة هي A و B.", false)]
    public void Exhaustive_claims_are_recognized_and_ordinary_summaries_are_not(string text, bool exhaustive) =>
        Assert.Equal(exhaustive, AgentEvidence.ClaimsToBeExhaustive(text));

    [Fact]
    public void Removing_the_exhaustive_sentences_keeps_what_was_actually_seen()
    {
        var cleaned = AgentEvidence.WithoutExhaustiveClaims("The two biggest are A and B. No other large files were identified.");

        Assert.Equal("The two biggest are A and B.", cleaned);
        Assert.DoesNotContain("No other", AgentEvidence.WithoutExhaustiveClaims("No other files exist."));
    }

    [Fact]
    public void The_weakest_completeness_wins()
    {
        Assert.Equal(ObservationCompleteness.Partial, AgentEvidence.Weakest([ObservationCompleteness.Complete, ObservationCompleteness.Partial]));
        Assert.Equal(ObservationCompleteness.Unknown, AgentEvidence.Weakest([ObservationCompleteness.Complete, ObservationCompleteness.Unknown]));
        Assert.Equal(ObservationCompleteness.Complete, AgentEvidence.Weakest([ObservationCompleteness.Complete]));
    }

    [Fact]
    public void A_digest_keeps_the_header_and_whole_lines_and_says_when_lines_were_left_out()
    {
        var text = "[PARTIAL: showing 25 of 61]\n" + string.Join("\n", Enumerable.Range(1, 40).Select(i => $"{i}. entry number {i}"));

        var digest = AgentEvidence.Digest(text, 300);

        Assert.StartsWith("[PARTIAL: showing 25 of 61]", digest);
        Assert.True(digest.Length < 400);
        Assert.EndsWith("[digest: further lines left out]", digest);
        Assert.Equal(text, AgentEvidence.Digest(text, 10_000));
    }

    [Fact]
    public void Consecutive_reasoning_steps_in_a_plan_become_one()
    {
        var plan = AgentPlanParser.Parse(
            "{\"steps\":[{\"description\":\"list\",\"family\":\"files\"},{\"description\":\"sort them\",\"family\":\"none\"},{\"description\":\"pick extensions\",\"family\":\"none\"},{\"description\":\"compose\",\"family\":\"none\"}]}",
            new FakeCatalog(), 10);

        Assert.Equal(2, plan.Plan!.Steps.Count);
        Assert.Null(plan.Plan.Steps[1].Family);
        Assert.Contains("sort them", plan.Plan.Steps[1].Description);
        Assert.Contains("compose", plan.Plan.Steps[1].Description);
    }
}

public class AgentFinalSummaryTests
{
    private static string RankedCall => "{\"path\":\"Downloads\",\"sort\":\"size\",\"order\":\"desc\",\"limit\":100}";

    private static Rig OwnerRig(string listing, string finalText)
    {
        var rig = new Rig();
        rig.Executor.Behavior = _ => Task.FromResult(new AgentToolOutcome(AgentDisposition.Succeeded, true, listing));
        rig.Model.Behavior = (mode, messages, tools, call) => mode switch
        {
            AgentRequestMode.Plan => new AgentModelReply(ScriptModel.PlanJson(("list the largest files in Downloads", "files"), ("decide what is worth reviewing", null)), []),
            AgentRequestMode.ToolSelect => new AgentModelReply(null, [new AgentToolCall("c1", "fs_search", RankedCall)]),
            AgentRequestMode.SummarizeObservation => new AgentModelReply("Several installers are worth reviewing. No other large files exist.", []),
            _ => new AgentModelReply(finalText, []),
        };
        return rig;
    }

    [Fact]
    public async Task The_owners_sixty_one_entry_listing_does_not_become_only_two_files()
    {
        var rig = OwnerRig(AgentObservationFidelityTests.Listing(61, 61), "The largest files include installer-01, installer-02 and installer-03.");

        var run = await Rig.Run(rig.Runtime());

        var step = run.Steps[0];
        Assert.Equal(ObservationCompleteness.Partial, step.ObservationCompleteness);
        Assert.Equal(25, step.ObservationShown);
        Assert.Equal(61, step.ObservationTotal);
        Assert.Equal(36, step.ObservationOmitted);
        Assert.Equal("size_desc", step.ObservationOrderedBy);
        for (var i = 1; i <= 8; i++)
        {
            Assert.Contains(AgentObservationFidelityTests.Name(i), step.Observation);
        }

        Assert.Contains("showing 25 of 61", step.Observation);
    }

    [Fact]
    public async Task A_summary_that_claims_nothing_else_exists_from_partial_evidence_is_replaced_by_a_summary_from_the_facts()
    {
        var rig = OwnerRig(AgentObservationFidelityTests.Listing(61, 61), "The two largest are installer-01 and installer-02. No other large files were identified in the provided data.");

        var run = await Rig.Run(rig.Runtime());

        Assert.Equal(RunStatus.Completed, run.Status);
        Assert.True(run.Result!.BasedOnPartialData);
        Assert.DoesNotContain("No other large files", run.Result.Summary);
        Assert.Contains("Summary based only on what was observed", run.Result.Summary);
        Assert.Contains("PARTIAL: showing 25 of 61", run.Result.Summary);
        Assert.Contains(AgentObservationFidelityTests.Name(8), run.Result.Summary);
        Assert.Contains("Nothing was changed, deleted or moved", run.Result.Summary);
    }

    [Fact]
    public async Task An_honest_summary_of_partial_evidence_is_kept_and_discloses_what_it_rests_on()
    {
        var rig = OwnerRig(AgentObservationFidelityTests.Listing(61, 61), "The largest files shown are installer-01 (293 MB), installer-02 (286 MB) and installer-03 (279 MB); they look like installers.");

        var run = await Rig.Run(rig.Runtime());

        Assert.StartsWith("The largest files shown are installer-01", run.Result!.Summary);
        Assert.Contains("25 of 61", run.Result.Summary);
        Assert.Contains("not necessarily all", run.Result.Summary);
    }

    [Fact]
    public async Task A_complete_result_may_make_an_exhaustive_statement_and_gets_no_partial_disclosure()
    {
        var rig = OwnerRig(AgentObservationFidelityTests.Listing(5, 5), "Only these five entries exist. No other files are in the folder.");

        var run = await Rig.Run(rig.Runtime());

        Assert.False(run.Result!.BasedOnPartialData);
        Assert.Equal("Only these five entries exist. No other files are in the folder.", run.Result.Summary);
        Assert.Equal(ObservationCompleteness.Complete, run.Steps[0].ObservationCompleteness);
    }

    [Fact]
    public async Task When_no_model_can_write_the_summary_the_fallback_is_honest_about_partial_evidence()
    {
        var rig = OwnerRig(AgentObservationFidelityTests.Listing(61, 61), string.Empty);
        rig.Model.Behavior = (mode, messages, tools, call) => mode switch
        {
            AgentRequestMode.Finalize => throw new AgentModelUnavailableException("down"),
            AgentRequestMode.Plan => new AgentModelReply(ScriptModel.PlanJson(("list the largest files", "files")), []),
            AgentRequestMode.ToolSelect => new AgentModelReply(null, [new AgentToolCall("c1", "fs_search", RankedCall)]),
            _ => ScriptModel.Default(mode, messages, tools, call),
        };

        var run = await Rig.Run(rig.Runtime());

        Assert.Equal(RunStatus.Completed, run.Status);
        Assert.Contains("PARTIAL", run.Result!.Summary);
        Assert.Contains("showing 25 of 61", run.Result.Summary);
        Assert.Contains("Nothing was changed", run.Result.Summary);
        Assert.DoesNotContain("No other", run.Result.Summary);
    }

    [Fact]
    public async Task A_reasoning_step_over_partial_data_cannot_launder_an_exhaustive_claim_into_the_next_step()
    {
        var rig = OwnerRig(AgentObservationFidelityTests.Listing(61, 61), "ok");

        var run = await Rig.Run(rig.Runtime());

        var reasoning = run.Steps[1];
        Assert.Equal(ObservationCompleteness.Partial, reasoning.ObservationCompleteness);
        Assert.DoesNotContain("No other large files", reasoning.Observation);
        Assert.Contains("Several installers are worth reviewing", reasoning.Observation);
    }

    [Fact]
    public async Task What_the_models_are_given_carries_the_completeness_the_counts_and_the_ordering()
    {
        var rig = OwnerRig(AgentObservationFidelityTests.Listing(61, 61), "The largest files shown are installer-01 and installer-02.");
        var seen = new List<string>();
        var inner = rig.Model.Behavior;
        rig.Model.Behavior = (mode, messages, tools, call) =>
        {
            seen.Add(mode + ":" + string.Join("\n", messages.Select(m => m.Text)));
            return inner(mode, messages, tools, call);
        };

        await Rig.Run(rig.Runtime());

        var finalize = seen.Single(s => s.StartsWith("Finalize:", StringComparison.Ordinal));
        Assert.Contains("PARTIAL", finalize);
        Assert.Contains("\"shown\":25", finalize);
        Assert.Contains("\"total\":61", finalize);
        Assert.Contains("size_desc", finalize);
        Assert.Contains(AgentObservationFidelityTests.Name(8), finalize);
        Assert.Contains("\"any_partial\":true", finalize);
        var reasoning = seen.Single(s => s.StartsWith("SummarizeObservation:", StringComparison.Ordinal));
        Assert.Contains(AgentObservationFidelityTests.Name(5), reasoning);
    }

    [Fact]
    public async Task The_notice_that_reaches_the_owner_is_the_corrected_result()
    {
        var rig = OwnerRig(AgentObservationFidelityTests.Listing(61, 61), "The two largest are installer-01 and installer-02. No other large files were identified.");

        var run = await Rig.Run(rig.Runtime());

        var notice = rig.Notices[^1];
        Assert.Equal(RunStatus.Completed, notice.Status);
        Assert.Equal(run.Result!.Summary, notice.Text);
        Assert.False(AgentEvidence.ClaimsToBeExhaustive(notice.Text));
    }

    [Fact]
    public async Task A_result_cut_by_the_transport_is_partial_and_the_summary_says_so()
    {
        var rig = OwnerRig("unused", "No other files exist.");
        var cut = AgentObservationFidelityTests.Listing(61, 61)[..3000];
        rig.Executor.Behavior = _ => Task.FromResult(new AgentToolOutcome(AgentDisposition.Succeeded, true, cut, null, Truncated: true));

        var run = await Rig.Run(rig.Runtime());

        Assert.Equal(ObservationCompleteness.Partial, run.Steps[0].ObservationCompleteness);
        Assert.DoesNotContain("No other files exist", run.Result!.Summary);
    }
}
