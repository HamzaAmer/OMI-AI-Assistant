using System.Collections.Concurrent;
using System.Security.Cryptography;

namespace Jarvis.Infrastructure.Control;

/// <summary>The device areas added by Control Expansion v1. Each has its own backend, its own locks and its own opaque references.</summary>
public enum ControlDomain
{
    Browser,
    Software,
    Media,
    Audio,
    Display,
    Network,
    Download,
    Input,
}

public enum ControlRisk
{
    /// <summary>Runs without a tap, still through Policy, Audit and the runtime.</summary>
    LowRisk,

    /// <summary>Needs the owner's approval of exactly this action.</summary>
    ApprovalRequired,

    /// <summary>Never done, whoever asks.</summary>
    Refused,
}

public sealed record ControlDecision(ControlRisk Risk, string Reason)
{
    public static ControlDecision Low(string reason) => new(ControlRisk.LowRisk, reason);

    public static ControlDecision Approval(string reason) => new(ControlRisk.ApprovalRequired, reason);

    public static ControlDecision Refuse(string reason) => new(ControlRisk.Refused, reason);
}

/// <summary>What a backend did. <see cref="Unknown"/> means the effect may or may not have happened and is never retried blindly.</summary>
public sealed record ControlResult(bool Success, string Message, object? Data = null, bool Unknown = false)
{
    public static ControlResult Ok(string message, object? data = null) => new(true, message, data);

    public static ControlResult Fail(string message) => new(false, message);

    public static ControlResult Maybe(string message) => new(false, message, null, true);
}

/// <summary>
/// One typed, validated control action. A closed set: there is no way to express a script, a shell command, a registry path or an
/// installer. The text form is what the protected invocation carries: "domain.operation" and then one argument per line. Typed text,
/// and anything typed into a form, appears in the audit trail only as its length.
/// </summary>
public sealed record ControlAction(ControlDomain Domain, string Operation, IReadOnlyList<string> Args)
{
    public const int MaxArgumentLength = 600;

    // operation -> number of arguments. This table is the whole surface.
    private static readonly Dictionary<string, int> Operations = new(StringComparer.Ordinal)
    {
        ["browser.open"] = 1, // url ("" = start page)
        ["browser.new_tab"] = 1, // url
        ["browser.close_tab"] = 1, // tab
        ["browser.switch_tab"] = 1, // tab
        ["browser.navigate"] = 2, // tab, url
        ["browser.back"] = 1,
        ["browser.forward"] = 1,
        ["browser.reload"] = 1,
        ["browser.click"] = 2, // tab, element
        ["browser.dblclick"] = 2,
        ["browser.fill"] = 3, // tab, element, text
        ["browser.select"] = 3, // tab, element, option
        ["browser.check"] = 3, // tab, element, on|off
        ["browser.scroll"] = 3, // tab, up|down|top|bottom|into-view, element ("" if none)
        ["browser.wait"] = 3, // tab, text|element, value
        ["browser.screenshot"] = 1,
        ["browser.upload"] = 3, // tab, element, file path (resolved)
        ["browser.close"] = 0,
        ["software.install"] = 1, // package id
        ["software.update"] = 1,
        ["software.uninstall"] = 1,
        ["media.play"] = 1, // session ("" = current)
        ["media.pause"] = 1,
        ["media.toggle"] = 1,
        ["media.next"] = 1,
        ["media.previous"] = 1,
        ["media.stop"] = 1,
        ["audio.set_default_output"] = 1, // device
        ["audio.set_default_input"] = 1,
        ["audio.disable"] = 1,
        ["display.set_primary"] = 1, // display
        ["display.set_resolution"] = 3, // display, width, height
        ["display.set_refresh"] = 2, // display, hz
        ["display.set_orientation"] = 2, // display, landscape|portrait|landscape-flipped|portrait-flipped
        ["display.set_topology"] = 1, // duplicate|extend
        ["network.reconnect_wifi"] = 0,
        ["download.cancel"] = 1, // download id
        ["download.rename"] = 2, // download id, new name
        ["download.move"] = 2, // download id, destination folder (resolved)
        ["download.reveal"] = 1, // download id ("" = latest)
        ["input.click"] = 4, // window, x, y, button (left|right)
        ["input.type"] = 2, // window, text
        ["input.key"] = 2, // window, key
        ["input.type_key"] = 3, // window, held text, key (typed, then one allowed key, as one approved action)
    };

    public string Key => Domain.ToString().ToLowerInvariant() + "." + Operation;

    public string Canonical => Key + string.Concat(Args.Select(a => "\n" + a));

    public string Argument(int index) => index < Args.Count ? Args[index] : string.Empty;

    /// <summary>The logical resource this action changes. Same key: take turns. Different keys: run side by side.</summary>
    public string ResourceKey => Domain switch
    {
        ControlDomain.Browser when Operation is "open" or "close" => "browser:session",
        ControlDomain.Browser when Operation == "new_tab" => "browser:session",
        ControlDomain.Browser => "browser:tab:" + Argument(0),
        ControlDomain.Software => "package:management",
        ControlDomain.Media => "media:" + (Argument(0).Length == 0 ? "current" : Argument(0)),
        ControlDomain.Audio => "audio:devices",
        ControlDomain.Display => "display:config",
        ControlDomain.Network => "network:adapter",
        ControlDomain.Download => "download:" + (Argument(0).Length == 0 ? "latest" : Argument(0)),
        _ => "input:foreground",
    };

    /// <summary>What the audit trail records: the action and its targets, with typed text, form values and file paths reduced to a length.</summary>
    public string AuditText => Key switch
    {
        "browser.fill" => $"browser.fill {Argument(0)} {Argument(1)} (text of {ControlRefs.HeldLength(Argument(2))} characters)",
        "browser.select" => $"browser.select {Argument(0)} {Argument(1)} (option of {ControlRefs.HeldLength(Argument(2))} characters)",
        "browser.upload" => $"browser.upload {Argument(0)} {Argument(1)} (one chosen file)",
        "input.type" => $"input.type {Argument(0)} (text of {ControlRefs.HeldLength(Argument(1))} characters)",
        "input.type_key" => $"input.type_key {Argument(0)} (text of {ControlRefs.HeldLength(Argument(1))} characters, then {Argument(2)})",
        "browser.navigate" => $"browser.navigate {Argument(0)} {UrlAudit(Argument(1))}",
        "browser.open" or "browser.new_tab" => Key + " " + UrlAudit(Argument(0)),
        "download.move" => $"download.move {Argument(0)} (to a chosen folder)",
        _ => Key + string.Concat(Args.Select(a => " " + (a.Length > 80 ? a[..80] + "…" : a))),
    };

    /// <summary>The host of a link, never its path or query (which can carry tokens).</summary>
    public static string UrlAudit(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri.Scheme + "://" + uri.Host : url.Length == 0 ? "(start page)" : "(address)";

    public static ControlAction? TryParse(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return null;
        }

        var lines = text.Split('\n');
        if (!Operations.TryGetValue(lines[0], out var arity) || lines.Length - 1 != arity)
        {
            return null;
        }

        var dot = lines[0].IndexOf('.');
        if (!Enum.TryParse<ControlDomain>(lines[0][..dot], true, out var domain))
        {
            return null;
        }

        var args = lines.Skip(1).ToList();
        if (args.Any(a => a.Length > MaxArgumentLength || a.Any(char.IsControl)))
        {
            return null;
        }

        return new ControlAction(domain, lines[0][(dot + 1)..], args);
    }

    public static ControlAction? Create(string key, params string[] args) => TryParse(key + string.Concat(args.Select(a => "\n" + a)));

    public string Describe => Key switch
    {
        "browser.open" => "Open the browser",
        "browser.new_tab" => "Open a new tab",
        "browser.close_tab" => "Close a browser tab",
        "browser.switch_tab" => "Switch browser tab",
        "browser.navigate" => "Go to a web address",
        "browser.back" => "Go back in the browser",
        "browser.forward" => "Go forward in the browser",
        "browser.reload" => "Reload the page",
        "browser.click" => "Click a page element",
        "browser.dblclick" => "Double-click a page element",
        "browser.fill" => "Fill a page field",
        "browser.select" => "Choose an option on the page",
        "browser.check" => "Tick or untick a page option",
        "browser.scroll" => "Scroll the page",
        "browser.wait" => "Wait for the page",
        "browser.screenshot" => "Take a screenshot of the page",
        "browser.upload" => "Upload a file to the page",
        "browser.close" => "Close the JARVIS browser",
        "software.install" => $"Install {Argument(0)}",
        "software.update" => $"Update {Argument(0)}",
        "software.uninstall" => $"Uninstall {Argument(0)}?",
        "media.play" => "Play media",
        "media.pause" => "Pause media",
        "media.toggle" => "Play or pause media",
        "media.next" => "Next track",
        "media.previous" => "Previous track",
        "media.stop" => "Stop media",
        "audio.set_default_output" => "Switch the default speakers",
        "audio.set_default_input" => "Switch the default microphone",
        "audio.disable" => "Disable an audio device?",
        "display.set_primary" => "Make a display the primary one?",
        "display.set_resolution" => $"Change a display to {Argument(1)}x{Argument(2)}?",
        "display.set_refresh" => $"Change a display refresh rate to {Argument(1)} Hz?",
        "display.set_orientation" => $"Rotate a display ({Argument(1)})?",
        "display.set_topology" => $"Set the displays to {Argument(0)}?",
        "network.reconnect_wifi" => "Reconnect Wi-Fi",
        "download.cancel" => "Cancel a download",
        "download.rename" => "Rename a downloaded file",
        "download.move" => "Move a downloaded file",
        "download.reveal" => "Show a download in its folder",
        "input.click" => "Click at a position in a window",
        "input.type" => "Type text into a window",
        "input.type_key" => $"Type text into a window, then press {Argument(2)}",
        "input.key" => "Press a key in a window",
        _ => "A control action",
    };
}

/// <summary>What a view (a read) returns, for the model and for the owner.</summary>
public sealed record ControlRead(bool Success, string Message, object? Data = null)
{
    public static ControlRead Ok(object data) => new(true, string.Empty, data);

    public static ControlRead Fail(string message) => new(false, message);
}

/// <summary>One backend per domain. Reads return data and change nothing; executes change something and are only called by the capability runtime.</summary>
public interface IControlBackend
{
    ControlDomain Domain { get; }

    Task<ControlRead> ReadAsync(string view, IReadOnlyList<string> args, CancellationToken cancellationToken);

    Task<ControlResult> ExecuteAsync(ControlAction action, CancellationToken cancellationToken);
}

/// <summary>What the classifier needs to know about one page element, remembered when the page was inspected. Never page content.</summary>
public sealed record WebElementInfo(
    string Tab, string Role, string Name, string Type, bool InForm, bool IsSubmit, bool FormIsSearch, bool FormHasPassword, bool FormHasPayment,
    bool IsPassword, bool IsFileInput, string Host);

/// <summary>
/// Opaque, runtime-scoped, expiring references (b-, t-, w-, m-, a-, d-, n-, dl-). A reference means nothing outside this runtime: it is
/// not a handle, an id of the browser, a device path or a file path, and it stops resolving after its lifetime or a restart.
/// </summary>
public sealed class ControlRefs(TimeProvider? time = null, TimeSpan? lifetime = null)
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly TimeSpan _lifetime = lifetime ?? TimeSpan.FromMinutes(45);
    private readonly ConcurrentDictionary<string, (string Payload, DateTimeOffset Expires)> _items = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, WebElementInfo> _elements = new(StringComparer.Ordinal);

    // Per-runtime random salt: a reference is not a hash of its payload that anyone could test a guess against.
    private readonly string _salt = Guid.NewGuid().ToString("N");

    /// <summary>
    /// Holds a value that must not travel in the protected invocation (which is stored): typed form text, a chosen file or folder. Only
    /// "p-xxxxxxxx-length" is stored and audited; the value itself lives in this runtime's memory for a short while.
    /// </summary>
    public string Hold(string value) => Issue("p", value) + "-" + value.Length.ToString(System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>The value behind a held reference, or null (unknown, expired after a restart, or tampered).</summary>
    public string? Held(string? reference)
    {
        var cut = reference?.LastIndexOf('-') ?? -1;
        return reference is not null && cut > 2 ? Resolve(reference[..cut], "p") : null;
    }

    /// <summary>The length recorded in a held reference (what the audit trail shows instead of the value).</summary>
    public static int HeldLength(string reference)
    {
        var cut = reference.LastIndexOf('-');
        return cut > 0 && int.TryParse(reference[(cut + 1)..], out var length) ? length : 0;
    }

    /// <summary>A stable reference for a payload: the same payload yields the same reference while it is alive.</summary>
    public string Issue(string prefix, string payload)
    {
        Sweep();
        var digest = SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(_salt + "|" + prefix + "|" + payload));
        var reference = prefix + "-" + Convert.ToHexString(digest, 0, 4).ToLowerInvariant();
        _items[reference] = (payload, _time.GetUtcNow() + _lifetime);
        return reference;
    }

    public string? Resolve(string? reference, string prefix)
    {
        if (reference is null || !reference.StartsWith(prefix + "-", StringComparison.Ordinal))
        {
            return null;
        }

        return _items.TryGetValue(reference, out var item) && item.Expires > _time.GetUtcNow() ? item.Payload : null;
    }

    public void RememberElement(string reference, WebElementInfo info)
    {
        _elements[reference] = info;
        if (_elements.Count > 2_000)
        {
            _elements.Clear();
        }
    }

    public WebElementInfo? Element(string? reference) => reference is not null && _elements.TryGetValue(reference, out var info) ? info : null;

    public void Forget(string prefix)
    {
        foreach (var key in _items.Keys.Where(k => k.StartsWith(prefix + "-", StringComparison.Ordinal)))
        {
            _items.TryRemove(key, out _);
        }

        if (prefix == "w")
        {
            _elements.Clear();
        }
    }

    private void Sweep()
    {
        if (_items.Count < 1_000)
        {
            return;
        }

        var now = _time.GetUtcNow();
        foreach (var pair in _items.Where(p => p.Value.Expires <= now).ToList())
        {
            _items.TryRemove(pair.Key, out _);
        }
    }
}

/// <summary>The detail of the last results by operation id, handed from the capability runtime to the bridge that answers the owner.</summary>
public sealed class ControlResults
{
    private readonly ConcurrentDictionary<string, ControlResult> _results = new(StringComparer.Ordinal);

    public void Put(string operationId, ControlResult result)
    {
        if (_results.Count > 200)
        {
            _results.Clear();
        }

        _results[operationId] = result;
    }

    public ControlResult? Take(string operationId) => _results.TryRemove(operationId, out var result) ? result : null;
}
