using System.Text;

namespace Jarvis.Infrastructure.Desktop;

public sealed record UiDecision(ActionClass Class, string Reason);

/// <summary>
/// The deterministic risk model for UI actions. It looks only at the element's own accessible facts (name, id, control type,
/// supported pattern, surrounding context), never at anything the model says about it. The default is conservative: an action is
/// low-risk only when it matches a small list of navigation and media-control controls and nothing that could send, buy, save,
/// delete, install, change an account or confirm something. Anything unrecognized needs the owner's approval; password, credential,
/// terminal and security surfaces are denied.
/// </summary>
public static class UiRiskPolicy
{
    private static readonly string[] DangerFragments =
    [
        "send", "post", "publish", "submit", "buy", "purchase", "checkout", "order", "upload", "download", "install", "update", "upgrade",
        "delete", "remove", "uninstall", "erase", "clear", "reset", "save", "overwrite", "replace", "confirm", "accept", "agree", "sign",
        "login", "log in", "logout", "log out", "share", "invite", "reply", "forward", "apply", "finish", "execute", "trade", "sell",
        "transfer", "withdraw", "deposit", "rename", "copy", "extract", "compress", "empty", "recycle", "burn", "sync", "subscribe", "block", "report", "format", "shutdown", "shut down", "restart", "disable", "allow",
        "grant", "permission", "password", "account", "security", "privacy", "unlock", "payment", "billing", "credit", "wallet",
        "إرسال", "ارسال", "نشر", "شراء", "دفع", "حذف", "إزالة", "ازالة", "تثبيت", "تحديث", "حفظ", "موافق", "قبول", "تسجيل", "مشاركة", "رفع", "تنزيل",
    ];

    // Short words must match a whole word so "book" or "token" are not mistaken for them.
    private static readonly HashSet<string> DangerWords = new(StringComparer.Ordinal)
    {
        "ok", "yes", "pay", "pin", "run", "call", "start", "done", "go", "join", "add", "new", "create", "edit", "move", "paste", "cut", "end",
    };

    private static readonly HashSet<string> NavigationAndMediaWords = new(StringComparer.Ordinal)
    {
        "play", "pause", "resume", "next", "previous", "prev", "skip", "shuffle", "repeat", "mute", "unmute", "volume", "home", "search",
        "library", "settings", "explore", "browse", "queue", "back", "menu", "view", "tab", "tabs", "playlists", "artists", "albums",
        "تشغيل", "ايقاف", "إيقاف", "مؤقت", "التالي", "السابق", "الرئيسية", "بحث", "ابحث", "المكتبة", "الاعدادات", "الإعدادات",
        "للخلف", "للأمام", "للامام", "تصفح", "كتم", "عشوائي", "اعادة", "إعادة",
    };

    private static readonly HashSet<string> ActionableControlTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "Button", "SplitButton", "MenuItem", "TabItem", "ListItem", "TreeItem", "Hyperlink", "CheckBox", "RadioButton", "DataItem",
    };

    private static readonly string[] CredentialFragments =
    [
        "password", "passcode", "passphrase", "credential", "secret", "api key", "apikey", "token", "otp", "one time", "verification code",
        "cvv", "card number", "ssn", "social security", "recovery key", "private key", "كلمة المرور", "كلمة السر", "رمز",
    ];

    private static readonly string[] TerminalPhrases = ["command line", "command prompt", "command input"];

    private static readonly HashSet<string> TerminalWords = new(StringComparer.Ordinal)
    {
        "terminal", "console", "powershell", "pwsh", "cmd", "bash", "zsh", "shell", "repl",
    };

    private static readonly string[] AddressFragments = ["address", "url", "omnibox", "location bar", "العنوان"];

    private static readonly string[] SearchFragments = ["search", "filter", "find", "query", "بحث", "ابحث"];

    private static readonly string[] ComposeFragments =
    [
        "message", "compose", "reply", "chat", "comment", "post", "email", "e mail", "mail", "body", "subject", "caption", "status", "tweet",
        "رسالة", "تعليق",
    ];

    public static UiDecision ClassifyInvoke(UiElementInfo element, UiOperation operation)
    {
        if (!element.Enabled)
        {
            return new UiDecision(ActionClass.Deny, "That control isn't available right now.");
        }

        var text = Normalize(element.Name + " " + element.AutomationId);
        if (element.IsPassword || ContainsAny(text, CredentialFragments))
        {
            return new UiDecision(ActionClass.Deny, "That is a password or security control; JARVIS doesn't automate those.");
        }

        // Anything inside a terminal panel (for example the one built into an editor) is a command surface, whatever the control is called.
        if (IsTerminal(text) || IsTerminal(Normalize(element.Context)))
        {
            return new UiDecision(ActionClass.Deny, "That belongs to a terminal or command surface; JARVIS doesn't automate those.");
        }

        if (IsDanger(text))
        {
            return new UiDecision(ActionClass.ApprovalRequired, "This action could have a real effect, so it needs your approval.");
        }

        if (operation == UiOperation.ExpandCollapse)
        {
            return new UiDecision(ActionClass.LowRisk, "Expanding or collapsing is navigation.");
        }

        if (element.ControlType.Equals("TabItem", StringComparison.OrdinalIgnoreCase) && (operation == UiOperation.Select || operation == UiOperation.Invoke))
        {
            return new UiDecision(ActionClass.LowRisk, "Switching a tab is navigation.");
        }

        if (ActionableControlTypes.Contains(element.ControlType) && Tokens(Normalize(element.Name)).Any(NavigationAndMediaWords.Contains))
        {
            return new UiDecision(ActionClass.LowRisk, "Navigation or media control.");
        }

        return new UiDecision(ActionClass.ApprovalRequired, "I can't be sure this is harmless, so it needs your approval.");
    }

    // Presentation-only ranges. Anything else with a range is either consequential or unknown.
    private static readonly string[] HarmlessRangeFragments = ["volume", "zoom", "seek", "الصوت", "صوت", "تكبير"];

    // Ranges that move money, quantities, limits, security or system settings are never set by JARVIS.
    private static readonly string[] ConsequentialRangeFragments =
    [
        "payment", "price", "amount", "quantity", "qty", "order", "trade", "trading", "leverage", "stop loss", "limit", "threshold", "quota", "wallet",
        "billing", "credit", "security", "privacy", "permission", "firewall", "power", "voltage", "fan", "overclock", "dose", "speed limit",
    ];

    /// <summary>Scrolling only changes what is shown. It is low-risk unless the view belongs to a terminal.</summary>
    public static UiDecision ClassifyScroll(UiElementInfo element)
    {
        if (!element.Enabled)
        {
            return new UiDecision(ActionClass.Deny, "That view isn't available right now.");
        }

        if (IsTerminal(Normalize(element.Name + " " + element.AutomationId + " " + element.Context)))
        {
            return new UiDecision(ActionClass.Deny, "That belongs to a terminal or command surface; JARVIS doesn't automate those.");
        }

        return new UiDecision(ActionClass.LowRisk, "Scrolling only changes what is shown.");
    }

    public static UiDecision ClassifyRange(UiElementInfo element)
    {
        if (!element.Enabled || element.Range is not { ReadOnly: false })
        {
            return new UiDecision(ActionClass.Deny, "I can't change that control.");
        }

        var own = Normalize(element.Name + " " + element.AutomationId);
        var text = Normalize(element.Name + " " + element.AutomationId + " " + element.Context);
        if (element.IsPassword || ContainsAny(text, CredentialFragments) || IsTerminal(text))
        {
            return new UiDecision(ActionClass.Deny, "That is a security or command control; JARVIS doesn't change those.");
        }

        if (ContainsAny(text, ConsequentialRangeFragments))
        {
            return new UiDecision(ActionClass.Deny, "That slider could have a real effect (money, limits, security or system settings); JARVIS doesn't change those.");
        }

        if (ContainsAny(own, HarmlessRangeFragments) && !IsDanger(own))
        {
            return new UiDecision(ActionClass.LowRisk, "A volume or zoom control.");
        }

        return new UiDecision(ActionClass.ApprovalRequired, "I can't be sure this slider is harmless, so it needs your approval.");
    }

    public static UiDecision ClassifyText(UiElementInfo element)
    {
        var text = Normalize(element.Name + " " + element.AutomationId + " " + element.Context);
        if (element.IsPassword || ContainsAny(text, CredentialFragments))
        {
            return new UiDecision(ActionClass.Deny, "That is a password or security field; JARVIS never types into those.");
        }

        if (IsTerminal(text))
        {
            return new UiDecision(ActionClass.Deny, "That is a terminal or command field; JARVIS never types into those.");
        }

        if (!element.Enabled || element.IsReadOnly || !element.Patterns.HasFlag(UiPatterns.Value))
        {
            return new UiDecision(ActionClass.Deny, "I can't type into that field.");
        }

        var own = Normalize(element.Name + " " + element.AutomationId);

        // A browser address bar can navigate anywhere: it is treated like any other field with a real effect.
        if (ContainsAny(own, AddressFragments))
        {
            return new UiDecision(ActionClass.ApprovalRequired, "An address bar can open any page, so it needs your approval.");
        }

        if (ContainsAny(own, SearchFragments) && !ContainsAny(text, ComposeFragments))
        {
            return new UiDecision(ActionClass.LowRisk, "A search or filter field.");
        }

        return new UiDecision(ActionClass.ApprovalRequired, "Typing here could change real content, so it needs your approval.");
    }

    private static bool IsDanger(string normalized)
    {
        var tokens = Tokens(normalized);
        return DangerFragments.Any(f => f.Length > 3 && normalized.Contains(f, StringComparison.Ordinal))
               || tokens.Any(DangerWords.Contains)
               || DangerFragments.Any(f => f.Length <= 3 && tokens.Contains(f));
    }

    private static bool IsTerminal(string normalized) => ContainsAny(normalized, TerminalPhrases) || Tokens(normalized).Any(TerminalWords.Contains);

    private static bool ContainsAny(string normalized, string[] fragments) => fragments.Any(f => normalized.Contains(f, StringComparison.Ordinal));

    private static string[] Tokens(string normalized) => normalized.Split(' ', StringSplitOptions.RemoveEmptyEntries);

    /// <summary>Lower-case letters and digits (any script) separated by single spaces; everything else becomes a separator.</summary>
    public static string Normalize(string text)
    {
        var builder = new StringBuilder(text.Length);
        var lastSpace = true;
        foreach (var ch in text.ToLowerInvariant())
        {
            // Diacritics (for example Arabic shadda or fatha) are part of the letter, not a word break.
            if (System.Globalization.CharUnicodeInfo.GetUnicodeCategory(ch) == System.Globalization.UnicodeCategory.NonSpacingMark)
            {
                continue;
            }

            if (char.IsLetterOrDigit(ch))
            {
                builder.Append(ch);
                lastSpace = false;
            }
            else if (!lastSpace)
            {
                builder.Append(' ');
                lastSpace = true;
            }
        }

        return builder.ToString().Trim();
    }
}
