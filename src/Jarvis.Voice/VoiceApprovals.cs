using System.Text.RegularExpressions;

namespace Jarvis.Voice;

public enum VoiceAnswer
{
    None,
    Yes,
    No,
}

public enum VoiceApprovalClass
{
    /// <summary>The owner may say yes or no aloud.</summary>
    Voice,

    /// <summary>The action is consequential: it must be approved on Telegram or the Desktop.</summary>
    OtherChannel,
}

/// <summary>
/// Spoken approvals are deliberately narrow. Only an exact yes or no counts, and only while exactly one voice approval is open. A
/// vague "ok", "تمام" or a longer sentence never approves anything, a denial is always accepted, and anything consequential is sent
/// to Telegram or the Desktop instead of being decided by voice.
/// </summary>
public static class VoiceApprovalRules
{
    private static readonly HashSet<string> Yes = new(StringComparer.Ordinal)
    {
        "yes", "yes please", "approve", "i approve", "نعم", "ايوه", "ايوا", "اه نعم", "موافق", "وافق", "اوافق", "نعم موافق",
    };

    private static readonly HashSet<string> No = new(StringComparer.Ordinal)
    {
        "no", "no thanks", "deny", "cancel", "reject", "refuse", "لا", "لا شكرا", "ارفض", "ارفضه", "رفض", "غير موافق", "الغي", "الغاء", "لا لا",
    };

    // Words that make an action too consequential to settle by voice: removing, installing, sending, paying, publishing, power,
    // and anything typed or filled in (its content must not be read aloud, and another voice must not be able to approve it).
    private static readonly Regex Consequential = new(
        @"delet|remov|uninstall|install|update|format|erase|empty|recycle|shutdown|shut down|restart|reboot|power|sleep|hibernate|send|post|publish|purchas|buy|pay|order|upload|submit|move|rename|overwrite|replace|type|fill|input|clipboard|password|disable|display|resolution|primary|حذف|احذف|ازال|مسح|امسح|تثبيت|تحديث|فورمات|تفريغ|اطفاء|إطفاء|اغلاق الجهاز|اعاده تشغيل|إعادة تشغيل|ارسال|إرسال|انشر|نشر|شراء|ادفع|دفع|رفع|نقل|اعاده تسميه|اكتب|كلمه سر|كلمة سر|تعطيل|الشاشه|الشاشة|دقه|دقة",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    private static readonly Regex Private = new(@"password|passcode|token|secret|key|كلمه سر|كلمة سر|رمز|باسورد|clipboard", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    public static VoiceAnswer Interpret(string transcript)
    {
        var text = VoiceGrammar.StripWakeName(VoiceGrammar.Normalize(transcript));
        return Yes.Contains(text) ? VoiceAnswer.Yes : No.Contains(text) ? VoiceAnswer.No : VoiceAnswer.None;
    }

    public static VoiceApprovalClass Classify(string summary) =>
        Consequential.IsMatch(summary) ? VoiceApprovalClass.OtherChannel : VoiceApprovalClass.Voice;

    /// <summary>The sentence JARVIS says to ask. It never reads what was typed, a path to a private file, or a secret.</summary>
    public static string Prompt(string summary, VoiceApprovalClass kind)
    {
        var arabic = VoiceGrammar.IsArabic(summary);
        if (kind == VoiceApprovalClass.OtherChannel)
        {
            return arabic
                ? "هذا الإجراء يحتاج موافقة. افتح Telegram أو Desktop."
                : "This action needs approval. Open Telegram or the Desktop.";
        }

        var plain = Private.IsMatch(summary) ? null : Shorten(summary);
        if (plain is null)
        {
            return arabic ? "عندي إجراء يحتاج موافقتك. قول نعم أو لا." : "I have an action that needs your approval. Say yes or no.";
        }

        return arabic ? $"تبيني: {plain}؟ قول نعم أو لا." : $"Do you want me to: {plain}? Say yes or no.";
    }

    private static string Shorten(string summary)
    {
        var text = Regex.Replace(summary.Trim().TrimEnd('?', '؟', '.'), @"\s+", " ");
        return text.Length <= 80 ? text : text[..80].TrimEnd() + "…";
    }
}