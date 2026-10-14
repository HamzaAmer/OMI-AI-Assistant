using System.Text.Json;
using Jarvis.Memory;

namespace Jarvis.Brain;

/// <summary>Owner-facing wording for memory: friendly names for known keys, categories and values, in Arabic or English.</summary>
public static class MemoryWords
{
    private static readonly Dictionary<string, (string Arabic, string English)> Keys = new(StringComparer.Ordinal)
    {
        ["preferred_language"] = ("اللغة المفضلة", "preferred language"),
        ["preferred_response_style"] = ("أسلوب الردود", "response style"),
        ["preferred_name"] = ("الاسم المفضل", "preferred name"),
        ["main_project"] = ("المشروع الرئيسي", "main project"),
        ["primary_device"] = ("الجهاز الأساسي", "primary device"),
        ["preferred_browser"] = ("المتصفح المفضل", "preferred browser"),
    };

    public static string Label(string key, bool arabic) =>
        Keys.TryGetValue(key, out var known) ? (arabic ? known.Arabic : known.English) : key.Replace('_', ' ');

    public static string Category(MemoryCategory category, bool arabic) => category switch
    {
        MemoryCategory.Identity => arabic ? "الهوية" : "Identity",
        MemoryCategory.Preferences => arabic ? "التفضيلات" : "Preferences",
        MemoryCategory.Projects => arabic ? "المشاريع" : "Projects",
        MemoryCategory.Devices => arabic ? "الأجهزة" : "Devices",
        MemoryCategory.Routines => arabic ? "الروتين" : "Routines",
        MemoryCategory.Relationships => arabic ? "العلاقات" : "Relationships",
        MemoryCategory.Goals => arabic ? "الأهداف" : "Goals",
        MemoryCategory.Aliases => arabic ? "الاختصارات" : "Aliases",
        _ => arabic ? "أخرى" : "Other",
    };

    public static string Value(string key, string value, bool arabic)
    {
        if (!arabic)
        {
            return value;
        }

        return (key, value) switch
        {
            ("preferred_language", "Arabic") => "العربية",
            ("preferred_language", "English") => "الإنجليزية",
            ("preferred_response_style", "concise") => "مختصرة",
            ("preferred_response_style", "detailed") => "مفصلة",
            _ => value,
        };
    }
}

/// <summary>
/// The small, typed tool surface Personal Memory exposes to the Brain: save, forget, search, list and export. The model cannot reach
/// storage, paths or SQL; every call is validated by the registry and decided by <see cref="MemoryPolicy"/>. Memory values are data:
/// nothing stored here is ever executed or read as an instruction.
/// </summary>
public static class MemoryTools
{
    public const string Save = "memory_save";
    public const string Forget = "memory_forget";
    public const string Search = "memory_search";
    public const string List = "memory_list";
    public const string Export = "memory_export";
    public const string Import = "memory_import";

    public const string NoMatch = "No matching memory was found.";
    public const string AmbiguousPrefix = "Several memories match: ";

    public static IReadOnlyList<ToolDefinition> Create(PersonalMemory memory, string exportDirectory, TimeProvider? time = null)
    {
        ArgumentNullException.ThrowIfNull(memory);
        var clock = time ?? TimeProvider.System;

        static string Source() => CommandOrigin.Current ?? "local";
        static MemoryCategory? ParseCategory(string? text) =>
            Enum.TryParse<MemoryCategory>(text, ignoreCase: true, out var category) && Enum.IsDefined(category) ? category : null;
        static bool HasArabic(string? text) => text is not null && text.Any(c => c is >= '؀' and <= 'ۿ');

        MemoryForgetPlan PlanOf(ToolArguments args) =>
            memory.PlanForget(ParseCategory(args.GetString("category")), args.GetString("key"), args.GetString("query"));

        IReadOnlyList<MemoryRecord> Hits(ToolArguments args)
        {
            if (args.GetString("key") is { Length: > 0 } key)
            {
                return memory.Get(key) is { } one ? [one] : [];
            }

            return memory.Search(args.GetString("query") ?? string.Empty, ParseCategory(args.GetString("category")));
        }

        static bool All(ToolArguments args) => args.GetString("all") is "yes" or "true";

        static string Labels(MemoryForgetPlan plan) =>
            string.Join(", ", plan.Matches.Take(6).Select(m => m.Key));

        static object Shape(MemoryRecord r) => new { category = r.Category.ToString().ToLowerInvariant(), key = r.Key, value = r.Value };

        return
        [
            new ToolDefinition(
                Save,
                "Save ONE durable fact about the owner to personal memory. Only when the owner explicitly asks to remember or save something " +
                "(احفظ / تذكر / remember). Never save passwords, keys, tokens or secrets, never infer facts, never save transient chatter. " +
                "category: identity, preferences, projects, devices, routines, relationships, goals, aliases or other. " +
                "key: a short snake_case name (preferred_language, preferred_response_style, main_project, primary_device ...). value: the fact, brief.",
                [
                    new ToolParameter("category", "identity, preferences, projects, devices, routines, relationships, goals, aliases or other.", ToolParameterKind.String, true, 16),
                    new ToolParameter("key", "Short snake_case name of the fact.", ToolParameterKind.String, true, MemoryPolicy.MaxKeyLength),
                    new ToolParameter("value", "The fact itself, brief.", ToolParameterKind.String, true, MemoryPolicy.MaxValueLength),
                    new ToolParameter("important", "yes only if the owner said it is important.", ToolParameterKind.String, false, 5),
                ],
                ToolSafety.LowRiskAction,
                (args, _) =>
                {
                    var category = ParseCategory(args.GetString("category")) ?? MemoryCategory.Other;
                    var key = args.GetString("key") ?? string.Empty;
                    var value = args.GetString("value") ?? string.Empty;
                    var result = memory.Save(new MemoryCandidate(category, key, value, args.GetString("important") is "yes" or "true"), Source());
                    var arabic = HasArabic(key) || HasArabic(value);
                    return Task.FromResult(result.Outcome switch
                    {
                        MemoryOutcome.RefusedSecret => ToolResult.Error(arabic ? MemoryPolicy.SecretRefusalArabic : MemoryPolicy.SecretRefusalEnglish),
                        MemoryOutcome.RefusedSensitive => ToolResult.Error(arabic ? MemoryPolicy.SensitiveRefusalArabic : MemoryPolicy.SensitiveRefusalEnglish),
                        MemoryOutcome.RefusedLimit => ToolResult.Error("Personal memory is full for that category; forget something first."),
                        MemoryOutcome.RefusedInvalid => ToolResult.Error("That can't be saved as a memory (empty, too long or invalid)."),
                        _ => ToolResult.Ok(new
                        {
                            status = result.Outcome == MemoryOutcome.Created ? "saved" : result.Outcome == MemoryOutcome.Updated ? "updated" : "unchanged",
                            category = result.Record!.Category.ToString().ToLowerInvariant(),
                            key = result.Record.Key,
                            value = result.Record.Value,
                        }),
                    });
                },
                _ => "Save to personal memory"),

            new ToolDefinition(
                Forget,
                "Forget stored memories. Give key (exact fact name), or query (words describing it), or category with all=yes. By default exactly " +
                "one memory must match; if several match, ask the owner which. all=yes removes every match and needs the owner's approval when more than one.",
                [
                    new ToolParameter("key", "Exact fact name, for example preferred_language.", ToolParameterKind.String, false, MemoryPolicy.MaxKeyLength),
                    new ToolParameter("query", "Words describing the memory to forget.", ToolParameterKind.String, false, 80),
                    new ToolParameter("category", "A category, to forget its memories (with all=yes).", ToolParameterKind.String, false, 16),
                    new ToolParameter("all", "yes to forget every match (bulk).", ToolParameterKind.String, false, 5),
                ],
                ToolSafety.ReversibleAction,
                (args, _) =>
                {
                    var plan = PlanOf(args);
                    if (plan.IsEmpty)
                    {
                        return Task.FromResult(ToolResult.Error(NoMatch));
                    }

                    if (plan.Matches.Count > 1 && !All(args))
                    {
                        return Task.FromResult(ToolResult.Error(AmbiguousPrefix + Labels(plan)));
                    }

                    if (plan.Matches.Count > 1 && args.ApprovalFingerprint is null)
                    {
                        return Task.FromResult(ToolResult.Error("Not executed: forgetting several memories needs the owner's approval."));
                    }

                    var removed = memory.Forget(plan, Source());
                    return Task.FromResult(ToolResult.Ok(new { status = "forgotten", count = removed }));
                },
                args =>
                {
                    // Category and count only: the approval never lists what the memories say.
                    var plan = PlanOf(args);
                    var what = args.GetString("category") ?? args.GetString("query") ?? args.GetString("key") ?? "memory";
                    return plan.Matches.Count > 1 ? $"Forget {plan.Matches.Count} memories ({what})?" : "Forget a memory";
                },
                (args, _) =>
                {
                    var plan = PlanOf(args);
                    if (plan.IsEmpty)
                    {
                        return Task.FromResult<ToolResult?>(ToolResult.Error(NoMatch));
                    }

                    // Only "nothing matches" is refused here (so the model can take the request); "several match" is answered by Execute.
                    return Task.FromResult<ToolResult?>(null);
                },
                args =>
                {
                    // Only removing more than one memory needs the owner; one specific memory is a plain change the owner can simply restate.
                    var plan = PlanOf(args);
                    return plan.Matches.Count > 1 && All(args) ? ToolSafety.ReversibleAction : ToolSafety.LowRiskAction;
                }),

            new ToolDefinition(
                Search,
                "Look up what is stored about the owner for a topic (words), optionally within a category. Read-only.",
                [
                    new ToolParameter("query", "Words describing what to look for.", ToolParameterKind.String, false, 80),
                    new ToolParameter("category", "Optional category filter.", ToolParameterKind.String, false, 16),
                    new ToolParameter("key", "Exact fact name (preferred_language, main_project ...), instead of a query.", ToolParameterKind.String, false, MemoryPolicy.MaxKeyLength),
                ],
                ToolSafety.ReadOnlySafe,
                (args, _) =>
                {
                    var hits = Hits(args);
                    return Task.FromResult(ToolResult.Ok(new { count = hits.Count, memories = hits.Select(Shape) }));
                },
                _ => "Search personal memory",
                (args, _) =>
                {
                    return Task.FromResult<ToolResult?>(Hits(args).Count > 0 ? null : ToolResult.Error(NoMatch));
                }),

            new ToolDefinition(
                List,
                "List everything stored about the owner, optionally one category. Read-only.",
                [new ToolParameter("category", "Optional category.", ToolParameterKind.String, false, 16)],
                ToolSafety.ReadOnlySafe,
                (args, _) =>
                {
                    var all = memory.List(ParseCategory(args.GetString("category")));
                    return Task.FromResult(ToolResult.Ok(new { count = all.Count, memories = all.Select(Shape) }));
                },
                _ => "Read personal memory"),

            new ToolDefinition(
                Import,
                "Applies a previewed memory profile import. Only the application's import flow calls this.",
                [new ToolParameter("token", "The preview token.", ToolParameterKind.String, true, 40)],
                ToolSafety.ReversibleAction,
                (args, _) =>
                {
                    if (args.ApprovalFingerprint is null)
                    {
                        return Task.FromResult(ToolResult.Error("Not executed: importing memory needs the owner's approval."));
                    }

                    try
                    {
                        var result = memory.ApplyStaged(args.GetString("token") ?? string.Empty, Source());
                        return Task.FromResult(ToolResult.Ok(new
                        {
                            status = "imported",
                            created = result.Created,
                            updated = result.Updated,
                            unchanged = result.Unchanged,
                            message = $"تم استيراد الملف: {result.Created} جديدة، {result.Updated} محدّثة، {result.Unchanged} بدون تغيير. · Imported: {result.Created} new, {result.Updated} updated, {result.Unchanged} unchanged.",
                        }));
                    }
                    catch (InvalidOperationException)
                    {
                        return Task.FromResult(ToolResult.Error("The import preview has expired. Choose the file again."));
                    }
                },
                args =>
                {
                    var plan = memory.Staged(args.GetString("token") ?? string.Empty);
                    return plan is null
                        ? "Import a profile into personal memory"
                        : $"Import a profile into personal memory: {plan.Count(ImportAction.New)} new, {plan.Count(ImportAction.Update)} updates (values not shown)";
                },
                (args, _) => Task.FromResult<ToolResult?>(memory.Staged(args.GetString("token") ?? string.Empty) is null
                    ? ToolResult.Error("The import preview has expired. Choose the file again.")
                    : null))
            {
                HiddenFromModel = true,
            },

            new ToolDefinition(
                Export,
                "Export the owner's active memories to a readable JSON file in JARVIS's data folder (for moving to another device). Needs approval.",
                [],
                ToolSafety.ReversibleAction,
                (args, _) =>
                {
                    if (args.ApprovalFingerprint is null)
                    {
                        return Task.FromResult(ToolResult.Error("Not executed: exporting memory needs the owner's approval."));
                    }

                    Directory.CreateDirectory(exportDirectory);
                    var name = $"jarvis-memory-{clock.GetUtcNow():yyyyMMdd-HHmmss}.json";
                    File.WriteAllText(Path.Combine(exportDirectory, name), memory.ExportJson());
                    return Task.FromResult(ToolResult.Ok(new { status = "exported", file = name, count = memory.List().Count }));
                },
                _ => "Export personal memory to a file in the JARVIS data folder"),
        ];
    }
}
