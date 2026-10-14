using System.Text.RegularExpressions;
using Jarvis.Infrastructure.Computer;
using Jarvis.Infrastructure.Desktop;

namespace Jarvis.Infrastructure.Control;

/// <summary>
/// The one place that decides how a control action is authorized: standing low-risk policy, the owner's approval of exactly that
/// action, or never. It decides from the typed action and from facts remembered by the runtime about the target (what a page element
/// is and where it sits, what a package is, which window is in front), never from anything the model said about risk. It is asked
/// again at every stage (tool, bridge, Policy, runtime), so a changed target can only make the answer stricter.
/// </summary>
public static partial class ControlPolicy
{
    // The semantic words of a consequential web action: buying, paying, sending, publishing, deleting, cancelling, booking, confirming.
    // They are one signal beside the element's role, its type and the form it belongs to, never the only one.
    private static readonly string[] ConsequentialWords =
    [
        "buy", "purchase", "pay ", "payment", "checkout", "check out", "place order", "order now", "confirm", "send", "post", "publish", "tweet",
        "delete", "remove", "cancel", "unsubscribe", "subscribe", "book", "reserve", "donate", "transfer", "withdraw", "apply now", "submit",
        "sign up", "register", "close account", "deactivate", "agree and",
        "اشتر", "شراء", "ادفع", "دفع", "اطلب", "تأكيد", "تاكيد", "ارسل", "أرسل", "إرسال", "ارسال", "انشر", "نشر", "احذف", "حذف", "إلغاء",
        "الغاء", "ألغ", "احجز", "حجز", "تبرع", "حول", "اشترك", "اشتراك", "سجل", "تسجيل",
    ];

    private static readonly string[] ProtectedPackagePrefixes =
    [
        "Microsoft.Windows", "Microsoft.VCRedist", "Microsoft.VCLibs", "Microsoft.DotNet", "Microsoft.DesktopAppInstaller", "Microsoft.UI.Xaml",
        "Microsoft.WebView2", "Microsoft.Edge", "Microsoft.Defender", "Microsoft.SecurityHealth", "Microsoft.Store", "Microsoft.NET",
        "Microsoft.GameInput", "Microsoft.AppInstaller", "Microsoft.PowerShell", "Microsoft.WSL", "Microsoft.Sysinternals",
        "NVIDIA.", "Intel.", "AMD.", "Realtek.", "Qualcomm.", "Avast.", "AVG.", "Bitdefender.", "Kaspersky.", "Norton.", "McAfee.", "ESET.",
        "Malwarebytes.", "CrowdStrike.", "SentinelOne.", "Sophos.", "TrendMicro.", "Avira.", "Webroot.", "Cisco.", "Zscaler.",
    ];

    private static readonly string[] ProtectedPackageWords = ["driver", "defender", "antivirus", "firewall", "securityhealth", "runtime", "redistributable", "redist", "vcredist", "chipset", "bios", "firmware"];

    private static readonly HashSet<string> BlockedInputProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "consent", "logonui", "lockapp", "securityhealthsystray", "windowsdefender", "msmpeng", "regedit", "mmc", "services", "secpol", "gpedit",
        "taskmgr", "cmd", "powershell", "pwsh", "windowsterminal", "wt", "conhost", "powershell_ise", "wsl", "bash", "msconfig", "control",
        "systemsettings", "winlogon", "credentialuibroker", "useraccountcontrolsettings", "msiexec", "wuauclt", "setup", "installer",
        "lusrmgr", "compmgmt", "eventvwr", "devmgmt", "diskmgmt", "perfmon", "resmon", "wmic", "cscript", "wscript", "mshta", "rundll32",
        "keepass", "keepassxc", "1password", "bitwarden", "lastpass", "dashlane", "enpass",
    };

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9._+\-]{1,95}$")]
    private static partial Regex PackageIdPattern();

    public static bool IsValidPackageId(string? id) => id is not null && PackageIdPattern().IsMatch(id) && !id.Contains("..", StringComparison.Ordinal);

    /// <summary>Why a package may never be installed, updated or removed by JARVIS, or null.</summary>
    public static string? ProtectedPackageReason(string id)
    {
        if (ProtectedPackagePrefixes.Any(p => id.StartsWith(p, StringComparison.OrdinalIgnoreCase)))
        {
            return "This is a system, security, driver or runtime component, so JARVIS will not change it.";
        }

        var lowered = id.ToLowerInvariant();
        return ProtectedPackageWords.Any(lowered.Contains)
            ? "This looks like a driver, security or runtime component, so JARVIS will not change it."
            : null;
    }

    /// <summary>Only plain web addresses: no file, script, data, browser-internal or other scheme.</summary>
    public static bool IsAllowedUrl(string? url, out string normalized)
    {
        normalized = string.Empty;
        if (string.IsNullOrWhiteSpace(url))
        {
            return false;
        }

        var candidate = url.Trim();
        if (!candidate.Contains(':', StringComparison.Ordinal))
        {
            candidate = "https://" + candidate;
        }

        if (!Uri.TryCreate(candidate, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https") || uri.Host.Length == 0
            || !string.IsNullOrEmpty(uri.UserInfo))
        {
            return false;
        }

        normalized = uri.AbsoluteUri;
        return true;
    }

    public static bool IsConsequentialName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return false;
        }

        var lowered = name.ToLowerInvariant();
        return ConsequentialWords.Any(lowered.Contains);
    }

    /// <summary>Is this window one where blind input would reach a system, security, console or password-manager surface?</summary>
    public static bool IsBlockedInputTarget(WindowInfo window) =>
        BlockedInputProcesses.Contains(window.ProcessName) || BlockedInputProcesses.Contains(Path.GetFileNameWithoutExtension(window.ProcessName));

    public static ControlDecision Classify(ControlAction action, ControlSuite suite)
    {
        switch (action.Domain)
        {
            case ControlDomain.Browser:
                return Browser(action, suite);
            case ControlDomain.Software:
                {
                    var id = action.Argument(0);
                    if (!IsValidPackageId(id))
                    {
                        return ControlDecision.Refuse("That is not a valid package id.");
                    }

                    return ProtectedPackageReason(id) is { } reason
                        ? ControlDecision.Refuse(reason)
                        : ControlDecision.Approval(action.Operation == "uninstall" ? "Uninstalling needs your approval." : "Installing or updating software needs your approval.");
                }

            case ControlDomain.Media:
                return ControlDecision.Low("A media key.");
            case ControlDomain.Audio:
                return suite.Refs.Resolve(action.Argument(0), "a") is null
                    ? ControlDecision.Refuse("That audio device isn't available right now.")
                    : action.Operation == "disable"
                        ? ControlDecision.Approval("Disabling an audio device needs your approval.")
                        : ControlDecision.Low("Switching the default audio device.");
            case ControlDomain.Display:
                return action.Operation != "set_topology" && suite.Refs.Resolve(action.Argument(0), "d") is null
                    ? ControlDecision.Refuse("That display isn't available right now.")
                    : ControlDecision.Approval("Changing the display can blank or rearrange the screen, so it needs your approval.");
            case ControlDomain.Network:
                return ControlDecision.Low("Reconnecting Wi-Fi.");
            case ControlDomain.Download:
                return action.Operation == "move"
                    ? ControlDecision.Approval("Moving a file needs your approval.")
                    : ControlDecision.Low("Managing a JARVIS download.");
            case ControlDomain.Input:
                return Input(action, suite);
            default:
                return ControlDecision.Refuse("Unsupported action.");
        }
    }

    private static ControlDecision Browser(ControlAction action, ControlSuite suite)
    {
        var refs = suite.Refs;
        switch (action.Operation)
        {
            case "open":
            case "new_tab":
                return action.Argument(0).Length == 0 || IsAllowedUrl(action.Argument(0), out _)
                    ? ControlDecision.Low("Opening a web page.")
                    : ControlDecision.Refuse("Only http and https addresses can be opened.");
            case "navigate":
                if (refs.Resolve(action.Argument(0), "t") is null)
                {
                    return ControlDecision.Refuse("That tab isn't available any more.");
                }

                return IsAllowedUrl(action.Argument(1), out _)
                    ? ControlDecision.Low("Navigating.")
                    : ControlDecision.Refuse("Only http and https addresses can be opened.");
            case "close":
                return ControlDecision.Low("Closing the JARVIS browser.");
            case "close_tab" or "switch_tab" or "back" or "forward" or "reload" or "screenshot" or "wait" or "scroll":
                return refs.Resolve(action.Argument(0), "t") is null
                    ? ControlDecision.Refuse("That tab isn't available any more.")
                    : ControlDecision.Low("A tab or reading operation.");
            case "click" or "dblclick" or "fill" or "select" or "check" or "upload":
                break;
            default:
                return ControlDecision.Refuse("Unsupported browser action.");
        }

        if (refs.Resolve(action.Argument(0), "t") is null || refs.Element(action.Argument(1)) is not { } element
            || refs.Resolve(action.Argument(1), "w") is null)
        {
            return ControlDecision.Refuse("That page element isn't available any more; look at the page again.");
        }

        switch (action.Operation)
        {
            case "fill":
                // A password is never typed by JARVIS and never read: the owner signs in themselves, once, in the JARVIS profile.
                if (suite.Refs.Held(action.Argument(2)) is null)
                {
                    return ControlDecision.Refuse("The text has expired; ask again.");
                }

                return element.IsPassword
                    ? ControlDecision.Refuse("JARVIS does not type into password fields; sign in yourself in the JARVIS browser window.")
                    : element.IsFileInput
                        ? ControlDecision.Refuse("That field takes a file, not text.")
                        : ControlDecision.Low("Filling a form field.");
            case "select" or "check":
                return ControlDecision.Low("Setting a form option.");
            case "upload":
                return !element.IsFileInput
                    ? ControlDecision.Refuse("That page element doesn't take a file.")
                    : UploadDecision(suite.Refs.Held(action.Argument(2)), suite);
            default:
                return ClickDecision(element);
        }
    }

    /// <summary>Whether clicking this element could do something that matters, from what it is and where it sits, not from one label.</summary>
    public static ControlDecision ClickDecision(WebElementInfo element)
    {
        if (element.IsSubmit && (element.FormHasPassword || element.FormHasPayment))
        {
            return ControlDecision.Approval("This submits a sign-in or payment form, so it needs your approval.");
        }

        if (IsConsequentialName(element.Name))
        {
            return ControlDecision.Approval("This looks like a purchase, a message, a post, a deletion or a confirmation, so it needs your approval.");
        }

        if (element.IsSubmit && !element.FormIsSearch)
        {
            return ControlDecision.Approval("This submits a form, so it needs your approval.");
        }

        return ControlDecision.Low("Clicking a page element.");
    }

    private static ControlDecision UploadDecision(string? path, ControlSuite suite)
    {
        if (path is null)
        {
            return ControlDecision.Refuse("The file choice has expired; ask again.");
        }

        var computer = suite.Computer;
        if (computer.Policy.Evaluate(path, PathUse.Read) != PathVerdict.Allowed)
        {
            return ControlDecision.Refuse("That file can't be uploaded.");
        }

        // Only files JARVIS itself produced (its downloads and screenshots) go without a tap: everything else is the owner's data.
        var own = PathPolicy.IsUnder(path, suite.DownloadDirectory) || PathPolicy.IsUnder(path, computer.Environment.ScreenshotDirectory);
        return own
            ? ControlDecision.Low("Uploading a file JARVIS produced.")
            : ControlDecision.Approval("Uploading one of your files to a website needs your approval.");
    }

    public static readonly HashSet<string> AllowedKeys = new(StringComparer.Ordinal)
    {
        "Enter", "Tab", "Escape", "Up", "Down", "Left", "Right", "PageUp", "PageDown", "Home", "End", "Backspace", "Delete", "Space",
    };

    private static ControlDecision Input(ControlAction action, ControlSuite suite)
    {
        var window = suite.Desktop.WindowById(action.Argument(0));
        if (window is null)
        {
            return ControlDecision.Refuse("I couldn't find that window.");
        }

        if (IsBlockedInputTarget(window))
        {
            return ControlDecision.Refuse("JARVIS will not send mouse or keyboard input to a system, security, console or password-manager window.");
        }

        switch (action.Operation)
        {
            case "click":
                return int.TryParse(action.Argument(1), out var x) && int.TryParse(action.Argument(2), out var y) && x >= 0 && y >= 0
                       && action.Argument(3) is "left" or "right"
                    ? ControlDecision.Approval("A click by position cannot be checked first, so it needs your approval.")
                    : ControlDecision.Refuse("Not a valid position.");
            case "type":
                return suite.Refs.Held(action.Argument(1)) is { Length: > 0 and <= 300 }
                    ? ControlDecision.Approval("Typing by keyboard cannot be checked first, so it needs your approval.")
                    : ControlDecision.Refuse("The text is empty or too long.");
            case "type_key":
                return suite.Refs.Held(action.Argument(1)) is { Length: > 0 and <= 300 } && AllowedKeys.Contains(action.Argument(2))
                    ? ControlDecision.Approval("Typing and pressing a key cannot be checked first, so it needs your approval.")
                    : ControlDecision.Refuse("The text is empty or too long, or the key is not supported.");
            case "key":
                return AllowedKeys.Contains(action.Argument(1))
                    ? ControlDecision.Approval("A key press cannot be checked first, so it needs your approval.")
                    : ControlDecision.Refuse("That key is not supported.");
            default:
                return ControlDecision.Refuse("Unsupported input action.");
        }
    }
}
