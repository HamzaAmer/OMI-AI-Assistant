using System.Text;
using System.Text.Json;

namespace Omi.Brain;

/// <summary>
/// How dangerous a tool is. The registry fixes it; the model never sees or chooses it. Destructive or high-risk tools are
/// deliberately not representable in this slice. Anything that is not <see cref="ReadOnlySafe"/> needs the owner's approval.
/// </summary>
public enum ToolSafety
{
    /// <summary>Inspects only. Runs automatically.</summary>
    ReadOnlySafe,

    /// <summary>Changes the machine in a reversible way. Needs explicit owner approval for each call.</summary>
    ReversibleAction,

    /// <summary>
    /// A low-risk device action (for example opening an installed ordinary application). It runs without an approval tap but its tool
    /// still hands the call to the protected execution path, which applies policy, audit and the runtime. The registry fixes this class.
    /// </summary>
    LowRiskAction,
}

public enum ToolParameterKind
{
    String,
    Integer,
}

/// <summary>
/// One declared argument. Everything else the model sends is rejected. A string never carries control characters, except that a
/// <paramref name="MultiLine"/> text (an email body) may contain line breaks and tabs.
/// </summary>
public sealed record ToolParameter(string Name, string Description, ToolParameterKind Kind, bool Required, int MaxLength = 64, int Min = 0, int Max = int.MaxValue, bool MultiLine = false);

public sealed record ToolResult(bool Success, string Content)
{
    /// <summary>Structured execution certainty of this result (not read from <see cref="Content"/>). NotApplicable until a layer that knows sets it.</summary>
    public ExecutionDisposition Disposition { get; init; }

    /// <summary>The durable reference of the execution (the Task id of a protected action), when there is one.</summary>
    public string? ExecutionRef { get; init; }

    public ToolResult With(ExecutionDisposition disposition, string? executionRef = null) =>
        this with { Disposition = disposition, ExecutionRef = executionRef ?? ExecutionRef };

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static ToolResult Ok(object value) => new(true, JsonSerializer.Serialize(value, Json));

    public static ToolResult Error(string message) => new(false, JsonSerializer.Serialize(new { error = message }, Json));
}

/// <summary>Arguments that passed validation: only declared names, correct types and bounded sizes.</summary>
public sealed class ToolArguments
{
    private readonly SortedDictionary<string, object> _values;

    internal ToolArguments(SortedDictionary<string, object> values, string? approvalFingerprint = null, string? approvalId = null)
    {
        _values = values;
        ApprovalFingerprint = approvalFingerprint;
        ApprovalId = approvalId;
    }

    /// <summary>The opaque id of the one approval that authorized this call (null if none). Lets a transport tie the outcome to that approval alone.</summary>
    public string? ApprovalId { get; }

    /// <summary>
    /// Set by the Brain, and only after the owner approved exactly this call: the fingerprint of the approved tool and arguments.
    /// An executor of a reversible action can check it to know the call really passed the approval gate. Null if it did not.
    /// </summary>
    public string? ApprovalFingerprint { get; }

    internal ToolArguments WithApproval(string fingerprint, string? approvalId = null) => new(_values, fingerprint, approvalId);

    public string? GetString(string name) => _values.TryGetValue(name, out var v) ? (string)v : null;

    public int? GetInt(string name) => _values.TryGetValue(name, out var v) ? (int)v : null;

    /// <summary>A stable text form, identical for identical arguments. Used to bind an approval to exactly one call.</summary>
    public string Canonical => JsonSerializer.Serialize(_values);

    /// <summary>A human-readable list for the approval prompt.</summary>
    public string Display => _values.Count == 0 ? "(none)" : string.Join(Environment.NewLine, _values.Select(p => $"{p.Key} = {p.Value}"));
}

/// <summary>
/// A registered tool. <see cref="Precheck"/> may refuse a call before anyone is asked to approve it (unsupported application,
/// protected or ambiguous process): it must change nothing. <see cref="Execute"/> runs only for a validated, and where required
/// approved, call.
/// </summary>
public sealed record ToolDefinition(
    string Name,
    string Description,
    IReadOnlyList<ToolParameter> Parameters,
    ToolSafety Safety,
    Func<ToolArguments, CancellationToken, Task<ToolResult>> Execute,
    Func<ToolArguments, string> Describe,
    Func<ToolArguments, CancellationToken, Task<ToolResult?>>? Precheck = null,
    Func<ToolArguments, ToolSafety>? SafetyFor = null)
{
    /// <summary>
    /// The class of this particular call. Most tools have one fixed class. A tool whose risk depends on the exact target (a UI control)
    /// supplies a rule written in code by the registry's owner; <see cref="Safety"/> is then the conservative default. The model never
    /// supplies or influences it.
    /// </summary>
    public ToolSafety SafetyOf(ToolArguments arguments) => SafetyFor?.Invoke(arguments) ?? Safety;

    /// <summary>True for a tool only an application flow (not the model) may call, such as applying an import the owner just previewed.</summary>
    public bool HiddenFromModel { get; init; }

    public string SchemaJson
    {
        get
        {
            var properties = Parameters.ToDictionary(
                p => p.Name,
                p => p.Kind == ToolParameterKind.String
                    ? (object)new Dictionary<string, object> { ["type"] = "string", ["description"] = p.Description, ["maxLength"] = p.MaxLength }
                    : new Dictionary<string, object> { ["type"] = "integer", ["description"] = p.Description, ["minimum"] = p.Min, ["maximum"] = p.Max });
            return JsonSerializer.Serialize(new Dictionary<string, object>
            {
                ["type"] = "object",
                ["properties"] = properties,
                ["required"] = Parameters.Where(p => p.Required).Select(p => p.Name).ToArray(),
                ["additionalProperties"] = false,
            });
        }
    }
}

public abstract record ToolValidation
{
    private protected ToolValidation()
    {
    }

    public sealed record Valid(ToolDefinition Tool, ToolArguments Arguments) : ToolValidation;

    public sealed record Invalid(string Reason) : ToolValidation;
}

/// <summary>
/// The explicit list of tools. It owns each tool's safety class and validates every model-supplied call: the tool must exist, the
/// arguments must parse, only declared arguments are accepted, required ones must be present, and sizes are bounded. Tools are
/// found by exact name in a dictionary; nothing is resolved by reflection or by executing model text.
/// </summary>
public sealed class ToolRegistry
{
    public const int MaxResultCharacters = 6000;

    private readonly Dictionary<string, ToolDefinition> _tools = new(StringComparer.Ordinal);

    public ToolRegistry(IEnumerable<ToolDefinition> tools)
    {
        foreach (var tool in tools)
        {
            if (!_tools.TryAdd(tool.Name, tool))
            {
                throw new ArgumentException($"Duplicate tool name '{tool.Name}'.", nameof(tools));
            }
        }
    }

    public IReadOnlyCollection<ToolDefinition> Tools => _tools.Values;

    /// <summary>Adds tools at start-up, before the first command (a feature module such as personal memory contributes its own).</summary>
    public void Register(IEnumerable<ToolDefinition> tools)
    {
        foreach (var tool in tools)
        {
            if (!_tools.TryAdd(tool.Name, tool))
            {
                throw new ArgumentException($"Duplicate tool name '{tool.Name}'.", nameof(tools));
            }
        }
    }

    /// <summary>Raised when a command (one owner request) starts and ends, so layers that keep per-command state can set it up and drop it.</summary>
    public event Action<string>? CommandStarted;

    public event Action<string>? CommandEnded;

    internal void NotifyCommandStarted(string commandId) => CommandStarted?.Invoke(commandId);

    internal void NotifyCommandEnded(string commandId) => CommandEnded?.Invoke(commandId);

    public IReadOnlyList<LlmToolDefinition> LlmDefinitions =>
        [.. _tools.Values.Where(t => !t.HiddenFromModel).Select(t => new LlmToolDefinition(t.Name, t.Description, t.SchemaJson))];

    /// <summary>
    /// The definition of one registered tool, including a tool that is hidden from ordinary conversation. Only the agent-only catalog
    /// asks for these; <see cref="LlmDefinitions"/> still never includes them.
    /// </summary>
    public LlmToolDefinition? DefinitionOf(string name) =>
        _tools.TryGetValue(name, out var tool) ? new LlmToolDefinition(tool.Name, tool.Description, tool.SchemaJson) : null;

    public ToolValidation Validate(ToolCall call)
    {
        ArgumentNullException.ThrowIfNull(call);
        if (!_tools.TryGetValue(call.Name ?? string.Empty, out var tool))
        {
            return new ToolValidation.Invalid($"Unknown tool '{Clip(call.Name)}'. Use only the tools you were given.");
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(string.IsNullOrWhiteSpace(call.ArgumentsJson) ? "{}" : call.ArgumentsJson);
        }
        catch (JsonException)
        {
            return new ToolValidation.Invalid("The arguments are not valid JSON.");
        }

        using (document)
        {
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return new ToolValidation.Invalid("The arguments must be a JSON object.");
            }

            var known = tool.Parameters.ToDictionary(p => p.Name, StringComparer.Ordinal);
            var values = new SortedDictionary<string, object>(StringComparer.Ordinal);
            foreach (var property in document.RootElement.EnumerateObject())
            {
                if (!known.TryGetValue(property.Name, out var parameter))
                {
                    return new ToolValidation.Invalid($"Unexpected argument '{Clip(property.Name)}'.");
                }

                switch (parameter.Kind)
                {
                    case ToolParameterKind.String when property.Value.ValueKind == JsonValueKind.String:
                        var text = property.Value.GetString()!;
                        if (text.Length > parameter.MaxLength)
                        {
                            return new ToolValidation.Invalid($"Argument '{parameter.Name}' is longer than {parameter.MaxLength} characters.");
                        }

                        if (text.Any(c => char.IsControl(c) && !(parameter.MultiLine && c is '\n' or '\r' or '\t')))
                        {
                            return new ToolValidation.Invalid($"Argument '{parameter.Name}' contains control characters.");
                        }

                        values[parameter.Name] = text;
                        break;
                    case ToolParameterKind.Integer when property.Value.ValueKind == JsonValueKind.Number && property.Value.TryGetInt32(out var number):
                        if (number < parameter.Min || number > parameter.Max)
                        {
                            return new ToolValidation.Invalid($"Argument '{parameter.Name}' must be between {parameter.Min} and {parameter.Max}.");
                        }

                        values[parameter.Name] = number;
                        break;
                    default:
                        return new ToolValidation.Invalid($"Argument '{parameter.Name}' has the wrong type.");
                }
            }

            var missing = tool.Parameters.FirstOrDefault(p => p.Required && !values.ContainsKey(p.Name));
            return missing is not null
                ? new ToolValidation.Invalid($"Missing required argument '{missing.Name}'.")
                : new ToolValidation.Valid(tool, new ToolArguments(values));
        }
    }

    /// <summary>
    /// Rebuilds a reversible call the owner already approved but whose Brain turn no longer exists (a durable approval that outlived
    /// the process). It is re-validated like any call and stamped as approved only if the stored fingerprint matches exactly;
    /// otherwise null. The model is not involved.
    /// </summary>
    public ToolValidation.Valid? RestoreApproved(string toolName, string canonicalArguments, string approvedFingerprint)
    {
        if (Validate(new ToolCall("restored", toolName, canonicalArguments)) is not ToolValidation.Valid valid || valid.Tool.SafetyOf(valid.Arguments) != ToolSafety.ReversibleAction)
        {
            return null;
        }

        var fingerprint = ApprovalFingerprint.Of(valid.Tool.Name, valid.Arguments);
        return string.Equals(fingerprint, approvedFingerprint, StringComparison.Ordinal)
            ? new ToolValidation.Valid(valid.Tool, valid.Arguments.WithApproval(fingerprint))
            : null;
    }

    /// <summary>Bounds a tool result so no tool can flood the model or the log.</summary>
    public static ToolResult Bound(ToolResult result) =>
        result.Content.Length <= MaxResultCharacters
            ? result
            : result with { Content = result.Content[..MaxResultCharacters] + "...[truncated]" };

    private static string Clip(string? text)
    {
        var value = text ?? string.Empty;
        var builder = new StringBuilder(value.Length > 40 ? value[..40] : value);
        for (var i = 0; i < builder.Length; i++)
        {
            if (char.IsControl(builder[i]))
            {
                builder[i] = '?';
            }
        }

        return builder.ToString();
    }
}
