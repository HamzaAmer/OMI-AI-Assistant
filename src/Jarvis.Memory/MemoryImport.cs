using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Jarvis.Memory;

/// <summary>What an import would do to one fact.</summary>
public enum ImportAction
{
    New,
    Update,
    Unchanged,
    Rejected,
    Invalid,
}

/// <summary>
/// One line of an import preview. The value is carried only for facts that passed policy (New, Update, Unchanged); a rejected or
/// invalid entry never carries what the file said, so a secret is never echoed back by the preview.
/// </summary>
public sealed record ImportEntry(MemoryCategory Category, string Key, ImportAction Action, string? Reason, string? Value, string? ExistingValue);

/// <summary>What parsing produced: the proposed facts (not yet checked by policy) and warnings, or a plain error.</summary>
public sealed record ImportParseResult(IReadOnlyList<MemoryCandidate>? Candidates, IReadOnlyList<string> Warnings, string? Error)
{
    public bool Ok => Error is null && Candidates is not null;
}

/// <summary>A read-only plan: every proposed fact classified by the same policy interactive saving uses.</summary>
public sealed record ImportPlan(IReadOnlyList<ImportEntry> Entries, IReadOnlyList<string> Warnings, IReadOnlyList<MemoryCandidate> Applicable)
{
    public int Count(ImportAction action) => Entries.Count(e => e.Action == action);

    public bool HasChanges => Applicable.Count > 0;
}

public sealed record ImportResult(int Created, int Updated, int Unchanged);

/// <summary>
/// Reads an owner profile file. One stable shape, schema 1: <c>{"schema":1,"profile":{"category":{"key":"value"}}}</c>; the Memory v1
/// export (<c>{"schema":1,"memories":[{"category","key","value"}]}</c>) is accepted as is, so an export is the migration file.
/// Nesting below the key level is flattened deterministically (path joined with underscores, at most two levels). Pure parsing: it
/// touches no storage and applies no policy.
/// </summary>
public static class MemoryImportParser
{
    public const int MaxFileCharacters = 256 * 1024;
    public const int MaxEntries = 1000;
    public const int SupportedSchema = 1;

    public static ImportParseResult Parse(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return Fail("The file is empty.");
        }

        if (json.Length > MaxFileCharacters)
        {
            return Fail("The file is too large for a memory profile.");
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(json, new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip, MaxDepth = 16 });
        }
        catch (JsonException failure)
        {
            var where = failure.LineNumber is { } line ? $" (near line {line + 1})" : string.Empty;
            return Fail("The file is not valid JSON" + where + ".");
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return Fail("The profile must be a JSON object.");
            }

            if (!root.TryGetProperty("schema", out var schema))
            {
                return Fail("The profile has no \"schema\" field. Expected schema 1.");
            }

            if (schema.ValueKind != JsonValueKind.Number || !schema.TryGetInt32(out var version) || version != SupportedSchema)
            {
                return Fail($"Unsupported profile schema. This JARVIS reads schema {SupportedSchema} only.");
            }

            var candidates = new List<MemoryCandidate>();
            var warnings = new List<string>();
            var found = false;

            if (root.TryGetProperty("profile", out var profile))
            {
                found = true;
                if (profile.ValueKind != JsonValueKind.Object)
                {
                    return Fail("\"profile\" must be an object of categories.");
                }

                foreach (var categoryProperty in profile.EnumerateObject())
                {
                    var category = CategoryOf(categoryProperty.Name, warnings);
                    if (categoryProperty.Value.ValueKind != JsonValueKind.Object)
                    {
                        warnings.Add($"Category \"{Clip(categoryProperty.Name)}\" is not an object and was skipped.");
                        continue;
                    }

                    foreach (var fact in categoryProperty.Value.EnumerateObject())
                    {
                        Flatten(category, fact.Name, fact.Value, 1, candidates, warnings);
                    }
                }
            }

            if (root.TryGetProperty("memories", out var memories))
            {
                found = true;
                if (memories.ValueKind != JsonValueKind.Array)
                {
                    return Fail("\"memories\" must be a list.");
                }

                foreach (var item in memories.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("key", out var key) || key.ValueKind != JsonValueKind.String)
                    {
                        warnings.Add("An entry without a key was skipped.");
                        continue;
                    }

                    var category = item.TryGetProperty("category", out var c) && c.ValueKind == JsonValueKind.String ? CategoryOf(c.GetString()!, warnings) : MemoryCategory.Other;
                    var value = item.TryGetProperty("value", out var v) ? Scalar(v) : null;
                    var important = item.TryGetProperty("importance", out var imp) && imp.ValueKind == JsonValueKind.String
                        && string.Equals(imp.GetString(), "high", StringComparison.OrdinalIgnoreCase);
                    DateTimeOffset? expires = item.TryGetProperty("expires", out var e) && e.ValueKind == JsonValueKind.String
                        && DateTimeOffset.TryParse(e.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed) ? parsed : null;
                    candidates.Add(new MemoryCandidate(category, key.GetString()!, value ?? string.Empty, important, expires));
                }
            }

            if (!found)
            {
                return Fail("The profile has no \"profile\" or \"memories\" section.");
            }

            if (candidates.Count > MaxEntries)
            {
                return Fail($"The profile has more than {MaxEntries} facts.");
            }

            return new ImportParseResult(candidates, warnings, null);
        }
    }

    private static ImportParseResult Fail(string message) => new(null, [], message);

    private static string Clip(string text) => text.Length <= 40 ? text : text[..40];

    private static MemoryCategory CategoryOf(string name, List<string> warnings)
    {
        if (Enum.TryParse<MemoryCategory>(name.Trim(), ignoreCase: true, out var known) && Enum.IsDefined(known))
        {
            return known;
        }

        warnings.Add($"Unknown category \"{Clip(name)}\" was filed under Other.");
        return MemoryCategory.Other;
    }

    private static string? Scalar(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => value.GetString(),
        JsonValueKind.Number => value.GetRawText(),
        JsonValueKind.True => "yes",
        JsonValueKind.False => "no",
        _ => null,
    };

    private static void Flatten(MemoryCategory category, string key, JsonElement value, int depth, List<MemoryCandidate> into, List<string> warnings)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.Object when depth < 2:
                foreach (var child in value.EnumerateObject())
                {
                    Flatten(category, key + "_" + child.Name, child.Value, depth + 1, into, warnings);
                }

                return;
            case JsonValueKind.Object:
                warnings.Add($"\"{Clip(key)}\" is nested too deeply and was skipped.");
                return;
            case JsonValueKind.Array:
                var items = value.EnumerateArray().Select(Scalar).Where(s => !string.IsNullOrWhiteSpace(s)).ToList();
                into.Add(new MemoryCandidate(category, key, string.Join(", ", items!), false));
                return;
            default:
                into.Add(new MemoryCandidate(category, key, Scalar(value) ?? string.Empty, false));
                return;
        }
    }
}

public sealed partial class PersonalMemory
{
    private const int StageLimit = 4;
    private static readonly TimeSpan StageLifetime = TimeSpan.FromMinutes(15);

    private readonly Dictionary<string, (ImportPlan Plan, DateTimeOffset Expires)> _staged = [];

    /// <summary>
    /// Classifies every proposed fact with the same rules as an interactive save. Read-only: nothing is stored. Later duplicates of one
    /// canonical fact win (with a warning); limits count the facts already stored.
    /// </summary>
    public ImportPlan PlanImport(IReadOnlyList<MemoryCandidate> candidates, IReadOnlyList<string>? warnings = null)
    {
        ArgumentNullException.ThrowIfNull(candidates);
        var notes = new List<string>(warnings ?? []);
        var entries = new List<ImportEntry>();
        var applicable = new List<MemoryCandidate>();
        lock (_gate)
        {
            var active = Active(_time.GetUtcNow());
            var perCategory = active.GroupBy(r => r.Category).ToDictionary(g => g.Key, g => g.Count());
            var total = active.Count;

            // One canonical fact appears once; the last statement in the file wins.
            var order = new List<(MemoryCategory Category, string Key)>();
            var last = new Dictionary<(MemoryCategory, string), MemoryCandidate>();
            var duplicates = 0;
            foreach (var candidate in candidates)
            {
                var id = MemoryPolicy.Canonical(candidate.Category, candidate.Key ?? string.Empty);
                if (id.Key.Length == 0)
                {
                    entries.Add(new ImportEntry(candidate.Category, "(no name)", ImportAction.Invalid, "the fact has no usable name", null, null));
                    continue;
                }

                if (last.ContainsKey(id))
                {
                    duplicates++;
                }
                else
                {
                    order.Add(id);
                }

                last[id] = candidate;
            }

            if (duplicates > 0)
            {
                notes.Add($"{duplicates} repeated fact(s) collapsed into one; the last value was used.");
            }

            foreach (var id in order)
            {
                var candidate = last[id];
                var value = Regex.Replace((candidate.Value ?? string.Empty).Trim(), @"\s+", " ");
                if (value.Length == 0 || value.Length > MemoryPolicy.MaxValueLength || value.Any(char.IsControl))
                {
                    entries.Add(new ImportEntry(id.Category, id.Key, ImportAction.Invalid, value.Length == 0 ? "the value is empty" : "the value is too long or has control characters", null, null));
                    continue;
                }

                if (MemoryPolicy.LooksSecret(id.Key) || MemoryPolicy.LooksSecret(value))
                {
                    entries.Add(new ImportEntry(id.Category, id.Key, ImportAction.Rejected, "looks like a password, key or other secret", null, null));
                    continue;
                }

                if (MemoryPolicy.LooksHighlySensitive(id.Key) || MemoryPolicy.LooksHighlySensitive(value))
                {
                    entries.Add(new ImportEntry(id.Category, id.Key, ImportAction.Rejected, "highly sensitive personal data is not kept in memory", null, null));
                    continue;
                }

                value = MemoryPolicy.CanonicalValue(id.Key, value);
                var existing = active.FirstOrDefault(r => r.Category == id.Category && r.Key == id.Key);
                if (existing is not null && string.Equals(existing.Value, value, StringComparison.Ordinal))
                {
                    entries.Add(new ImportEntry(id.Category, id.Key, ImportAction.Unchanged, null, value, existing.Value));
                    continue;
                }

                if (existing is null)
                {
                    perCategory.TryGetValue(id.Category, out var inCategory);
                    if (total >= MemoryPolicy.MaxTotal || inCategory >= MemoryPolicy.MaxPerCategory)
                    {
                        entries.Add(new ImportEntry(id.Category, id.Key, ImportAction.Rejected, "the memory limit for this category is reached", null, null));
                        continue;
                    }

                    perCategory[id.Category] = inCategory + 1;
                    total++;
                }

                entries.Add(new ImportEntry(id.Category, id.Key, existing is null ? ImportAction.New : ImportAction.Update, null, value, existing?.Value));
                applicable.Add(new MemoryCandidate(id.Category, id.Key, value, candidate.Important, candidate.ExpiresAt));
            }
        }

        return new ImportPlan(entries, notes, applicable);
    }

    /// <summary>Keeps a plan for the owner's decision. Nothing is stored; the token is the only handle and expires.</summary>
    public string Stage(ImportPlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        lock (_gate)
        {
            var now = _time.GetUtcNow();
            foreach (var stale in _staged.Where(s => s.Value.Expires <= now).Select(s => s.Key).ToList())
            {
                _staged.Remove(stale);
            }

            while (_staged.Count >= StageLimit)
            {
                _staged.Remove(_staged.OrderBy(s => s.Value.Expires).First().Key);
            }

            var token = Guid.NewGuid().ToString("N");
            _staged[token] = (plan, now + StageLifetime);
            return token;
        }
    }

    public ImportPlan? Staged(string token)
    {
        lock (_gate)
        {
            return _staged.TryGetValue(token ?? string.Empty, out var entry) && entry.Expires > _time.GetUtcNow() ? entry.Plan : null;
        }
    }

    public void Discard(string token)
    {
        lock (_gate)
        {
            _staged.Remove(token ?? string.Empty);
        }
    }

    /// <summary>
    /// Applies a staged plan exactly once, in one transaction. The staged facts are planned again against what is stored now, so policy
    /// and limits are enforced at the moment of writing, not only at preview time.
    /// </summary>
    public ImportResult ApplyStaged(string token, string source)
    {
        ImportPlan plan;
        lock (_gate)
        {
            if (!_staged.TryGetValue(token ?? string.Empty, out var entry) || entry.Expires <= _time.GetUtcNow())
            {
                throw new InvalidOperationException("The import is no longer available.");
            }

            _staged.Remove(token!);
            plan = entry.Plan;
        }

        var fresh = PlanImport(plan.Applicable);
        MemoryStoreWrite[] writes;
        lock (_gate)
        {
            var items = fresh.Applicable
                .Select(c => new MemoryUpsert(c.Category, c.Key, c.Value, MemoryPolicy.ImportanceOf(c.Category, c.Key, c.Important), c.ExpiresAt))
                .ToList();
            writes = [.. _store.UpsertMany(items, source, _time.GetUtcNow())];
        }

        if (writes.Any(w => w.Outcome is MemoryOutcome.Created or MemoryOutcome.Updated))
        {
            RaiseChanged();
        }

        return new ImportResult(
            writes.Count(w => w.Outcome == MemoryOutcome.Created),
            writes.Count(w => w.Outcome == MemoryOutcome.Updated),
            fresh.Count(ImportAction.Unchanged) + writes.Count(w => w.Outcome == MemoryOutcome.Unchanged));
    }
}
