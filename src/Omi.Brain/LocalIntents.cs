using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Omi.Brain;

/// <summary>
/// An obvious owner command mapped to exactly one existing typed tool call, with the plain sentence to answer with. It carries no
/// authority: the Brain runs it through the same registry, scheduler, classification, approval, audit and runtime as any model call.
/// </summary>
/// <param name="Name">A short label for diagnostics ("volume.read"); never shown to the owner.</param>
/// <param name="Tool">The registry tool to call.</param>
/// <param name="ArgumentsJson">The validated-by-the-registry arguments.</param>
/// <param name="Respond">Turns the tool result into the owner-facing sentence.</param>
/// <param name="FallbackOnRefusal">
/// If the tool's pre-check refuses (an ambiguous or unknown name, nothing executed), the request goes to the model instead of failing,
/// so it can ask the owner which one they mean.
/// </param>
public sealed record LocalIntent(string Name, string Tool, string ArgumentsJson, Func<ToolResult, string> Respond, bool FallbackOnRefusal = false)
{
    /// <summary>
    /// For an intent that falls back to the model: the plain answer to give if the model cannot be reached either, so a request
    /// the deterministic path already understood never ends in "AI provider unavailable".
    /// </summary>
    public Func<string>? WhenModelUnavailable { get; init; }

    /// <summary>True when "nothing found" is a complete, successful answer (a lookup that came back empty), not a failure.</summary>
    public bool EmptyIsAnAnswer { get; init; }

    /// <summary>
    /// A complete local answer that needs no tool at all (a refused or malformed value). Nothing is executed, so nothing can change;
    /// the model is not asked, because the command was understood and only its value is unusable.
    /// </summary>
    public string? DirectAnswer { get; init; }

    /// <summary>True when the direct answer is a successful result (an identity answer); a refused value is not.</summary>
    public bool DirectSucceeds { get; init; }
}

public interface ILocalIntentRouter
{
    /// <summary>The intent for an utterance that is unmistakable, or null. It prefers a missed command to a wrong one.</summary>
    LocalIntent? TryRoute(string? utterance);
}

/// <summary>
/// The instant path: a small, conservative, table-driven recognizer for the commands that need no understanding (read the volume,
/// set it, open an application, open a known folder). Every rule is a fully anchored pattern over a normalized utterance: anything
/// with extra words, a pronoun instead of a name, several requests, or any destructive verb simply does not match and goes to the
/// model. It maps to existing typed tools only; it does not touch the system, decide risk or approve anything.
/// </summary>
public sealed class LocalIntentRouter : ILocalIntentRouter
{
    public const int MaxUtteranceLength = 100;

    private const string Volume = "(?:ال)?(?:صوت|فوليوم|volume|sound)";
    // "ضي" and "ضيا" are the Libyan/Levantine words for light; "ضي الشاشة" / "ضوء الشاشة" / "سطوع الشاشة" all mean the same control.
    private const string Brightness = "(?:(?:ال)?(?:سطوع|اضاءه|ضوء|ضي|ضيا)(?: (?:ال)?(?:شاشه|جهاز))?|(?:(?:the )?(?:screen|display) )?brightness(?: of (?:the )?(?:screen|display))?)";
    private const string Battery = "(?:ال)?(?:بطاريه|battery)";
    private const string Wifi = "(?:ال)?(?:واي ?فاي|وايفاي|wi-?fi|wi fi)";
    private const string Bluetooth = "(?:ال)?(?:بلوتوث|بلوتوس|bluetooth)";
    private const string Now = "(?: (?:الان|حاليا|الحين|توا|now|right now|currently))?";
    private const string Number = @"(\d{1,3})(?: ?%| ?بالمايه| ?percent)?";
    private const string Name = @"(?<name>[\p{L}\p{N}][\p{L}\p{N} .+#&'\-]{0,38})";

    private static readonly string[] Folders =
    [
        "desktop", "سطح المكتب", "الديسكتوب", "ديسكتوب", "downloads", "download", "التنزيلات", "التحميلات", "الداونلودز", "داونلودز",
        "documents", "المستندات", "الوثائق", "pictures", "photos", "الصور", "videos", "الفيديوهات", "music", "الموسيقي",
    ];

    // Words that stand for "something already being talked about" or for a kind of thing instead of a name: never an exact target.
    private static readonly HashSet<string> NotNames = new(StringComparer.Ordinal)
    {
        "هذا", "هذه", "هاذا", "هاذي", "ذاك", "ذلك", "هذي", "ده", "دي", "it", "this", "that", "them", "these", "those", "one", "the one",
        "البرنامج", "التطبيق", "الملف", "المجلد", "النافذه", "الشباك", "الصفحه", "app", "application", "program", "file", "folder", "window",
        "the app", "the file", "the window", "the program", "the application", "الاخر", "الاول", "الثاني", "previous", "last", "next",
        "صوت", "الصوت", "سطوع", "السطوع", "بطاريه", "البطاريه", "الواي فاي", "واي فاي", "بلوتوث", "البلوتوث", "wifi", "bluetooth",
        "volume", "brightness", "battery", "sound", "everything", "all", "الكل", "كل شي", "كل شيء",
    };

    private static readonly string[] Connectors = [" و ", " ثم ", " بعدين ", " then ", " and ", " after ", " also ", " مع "];

    private readonly List<(Regex Pattern, Func<Match, bool, LocalIntent?> Build)> _rules;

    public LocalIntentRouter()
    {
        var rules = new List<(Regex, Func<Match, bool, LocalIntent?>)>();
        void Add(string pattern, Func<Match, bool, LocalIntent?> build) =>
            rules.Add((new Regex("^(?:" + pattern + ")$", RegexOptions.CultureInvariant), build));

        string folderGroup = "(?<folder>" + string.Join("|", Folders.OrderByDescending(f => f.Length).Select(Regex.Escape)) + ")";

        // ---- reads
        Add($@"(?:(?:شن|شنو|ايش|ما|ما هو|ما هي|كم|قديش|كام)(?: هو| هي)?(?: مستوي| نسبه)? {Volume}{Now}|{Volume} (?:كم|قديش|كام){Now}|مستوي {Volume}{Now}|(?:what is|what s|whats|show|check|get|tell me)(?: me)?(?: the)?(?: current)?(?: master)? {Volume}(?: level)?{Now}|how loud(?: is it)?|current volume|volume level|volume)",
            (_, ar) => Read("volume.read", ar, Say.Volume));
        Add($@"(?:(?:هل )?{Volume} (?:مكتوم|مكتم|مكتومه){Now}|is (?:the )?(?:sound|volume) muted|is it muted|am i muted)",
            (_, ar) => Read("volume.muted", ar, Say.Muted));
        Add($@"(?:(?:شن|شنو|ايش|ما|ما هو|ما هي|كم|قديش|كام)(?: هو| هي)?(?: مستوي)? {Brightness}{Now}|{Brightness} (?:كم|قديش|كام){Now}|مستوي {Brightness}{Now}|(?:what is|what s|whats|show|check|get|tell me)(?: me)?(?: the)?(?: current)?(?: screen)? {Brightness}(?: level)?{Now}|current brightness|brightness level|brightness)",
            (_, ar) => Read("brightness.read", ar, Say.Brightness));
        Add($@"(?:(?:شن|شنو|ايش|ما|ما هو|ما هي|كم|قديش|كام)(?: هي| هو)?(?: نسبه| مستوي| حاله)? {Battery}{Now}|{Battery} (?:كم|قديش|كام){Now}|نسبه {Battery}{Now}|(?:what is|what s|whats|show|check|get|tell me)(?: me)?(?: the)?(?: current)? {Battery}(?: level| percentage| percent| status)?{Now}|how much battery(?: is)?(?: left| remaining)?|battery(?: level| percentage| percent| status)?|battery left)",
            (_, ar) => Read("battery.read", ar, Say.Battery));
        Add(@"(?:(?:هل )?(?:الجهاز|اللابتوب|الكمبيوتر|الحاسوب) ?(?:يشحن|بيشحن|موصول بالشاحن|موصول|علي الشاحن)|(?:هل )?(?:يشحن|بيشحن|الشاحن موصول|موصول بالشاحن)|is (?:it|the (?:laptop|pc|computer)) (?:charging|plugged in)|charging(?: status)?)",
            (_, ar) => Read("battery.charging", ar, Say.Charging));
        Add($@"(?:(?:هل )?{Wifi}(?: شغال| شغاله| مفعل| يعمل| متصل| شغال ولا لا)?{Now}|(?:شن|ايش|ما) حاله {Wifi}|(?:شن|ايش|وش) {Wifi}{Now}|(?:is )?(?:the )?wi-?fi(?: on| connected| working| enabled| status)?|wi-?fi status)",
            (_, ar) => Read("wifi.read", ar, Say.Wifi));
        Add($@"(?:(?:هل )?{Bluetooth}(?: شغال| شغاله| مفعل| يعمل| متصل)?{Now}|(?:شن|ايش|ما) حاله {Bluetooth}|(?:is )?(?:the )?bluetooth(?: on| connected| working| enabled| status)?|bluetooth status)",
            (_, ar) => Read("bluetooth.read", ar, Say.Bluetooth));
        Add(@"(?:(?:شن|كم|قديش|كام)(?: هي| هو)?(?: ال)?مساحه(?: ال)?(?:متبقيه|فاضيه|حره|متوفره|فارغه)?(?: في| علي)?(?: ال)?(?:قرص|هارد|جهاز)?|كم (?:باقي|فاضل|فاضي) (?:في|علي) (?:ال)?(?:قرص|هارد|جهاز)|how much (?:free )?(?:disk )?(?:space|storage)(?: is)?(?: left| free| available| remaining)?|free (?:disk )?space|disk space|storage space)",
            (_, ar) => new LocalIntent("storage.read", "storage_report", "{\"view\":\"drives\"}", r => Say.Storage(r, ar)));
        Add(@"(?:(?:حاله|وضع|معلومات) (?:ال)?(?:جهاز|نظام|كمبيوتر|لابتوب|حاسوب)|(?:system|pc|computer|machine) status|system info|status)",
            (_, ar) => new LocalIntent("system.status", "get_system_status", "{}", r => Say.SystemStatus(r, ar)));

        // ---- low-risk system changes
        Add($@"(?:(?:خلي|خلى|خليه|اجعل|ضبط|ظبط|حط)(?: لي)? {Volume}(?: على| الي| ل| علي)? {Number}|{Volume} {Number}|(?:set|make|put|change)(?: the)?(?: master)? {Volume}(?: level)?(?: to| at)? {Number}|{Volume} (?:to|at) {Number})",
            (m, ar) => Percent(m) is { } p ? Change("volume.set", "set_volume", $"{{\"percent\":{p}}}", ar, Say.VolumeSet) : null);
        Add($@"(?:(?:زيد|زود|ارفع|علي|علّي)(?: لي)? {Volume}(?: ب| بمقدار)? ?(?:{Number})?|(?:increase|raise|turn up|up)(?: the)? {Volume}(?: by)? ?(?:{Number})?|{Volume} up(?: by {Number})?|louder|volume up)",
            (m, ar) => Change("volume.up", "set_volume", $"{{\"change\":{Amount(m, 10)}}}", ar, Say.VolumeSet));
        Add($@"(?:(?:نقص|وطي|وطى|اخفض|خفض|قلل|نزل)(?: لي)? {Volume}(?: ب| بمقدار)? ?(?:{Number})?|(?:decrease|lower|reduce|turn down|down)(?: the)? {Volume}(?: by)? ?(?:{Number})?|{Volume} down(?: by {Number})?|quieter|volume down)",
            (m, ar) => Change("volume.down", "set_volume", $"{{\"change\":{-Amount(m, 10)}}}", ar, Say.VolumeSet));
        Add($@"(?:(?:اكتم|كتم) {Volume}|اكتم|mute(?: the)?(?: {Volume})?|silence(?: the)? {Volume})",
            (_, ar) => Change("volume.mute", "set_volume", "{\"mute\":\"mute\"}", ar, Say.VolumeSet));
        Add($@"(?:(?:فك|الغ[اي]|الغاء) (?:ال)?كتم(?: {Volume})?|unmute(?: the)?(?: {Volume})?)",
            (_, ar) => Change("volume.unmute", "set_volume", "{\"mute\":\"unmute\"}", ar, Say.VolumeSet));
        Add($@"(?:(?:خلي|خلى|خليه|اجعل|ضبط|ظبط|حط)(?: لي)? {Brightness}(?: على| الي| ل| علي)? {Number}|{Brightness} {Number}|(?:set|make|put|change)(?: the)?(?: screen)? {Brightness}(?: level)?(?: to| at)? {Number}|{Brightness} (?:to|at) {Number})",
            (m, ar) => Percent(m) is { } p ? Change("brightness.set", "set_brightness", $"{{\"percent\":{p}}}", ar, Say.BrightnessSet) : BadPercent(m, ar));
        Add($@"(?:(?:زيد|زود|ارفع|علي|علّي)(?: لي)? {Brightness}(?: ب| بمقدار)? ?(?:{Number})?|(?:increase|raise|turn up|up)(?: the)? {Brightness}(?: by)? ?(?:{Number})?|brighter)",
            (m, ar) => BadPercent(m, ar, allowZero: false) ?? Change("brightness.up", "set_brightness", $"{{\"change\":{Amount(m, 10)}}}", ar, Say.BrightnessSet));
        Add($@"(?:(?:نقص|وطي|وطى|اخفض|خفض|قلل|نزل)(?: لي)? {Brightness}(?: ب| بمقدار)? ?(?:{Number})?|(?:decrease|lower|reduce|turn down|down|dim)(?: the)? {Brightness}(?: by)? ?(?:{Number})?|dimmer)",
            (m, ar) => BadPercent(m, ar, allowZero: false) ?? Change("brightness.down", "set_brightness", $"{{\"change\":{-Amount(m, 10)}}}", ar, Say.BrightnessSet));

        // ---- known folders (before applications, so "open Downloads" is never a program name)
        Add($@"(?:(?:افتح|فتح|open|show me|go to)(?: لي)?(?: ال)?(?: مجلد| folder)? {folderGroup}(?: folder)?)",
            (m, ar) => FolderOpen(m.Groups["folder"].Value, ar));
        Add($@"(?:(?:شن|ايش|اعرض|اعرضلي|وريني|list|show)(?: لي)?(?: في| محتويات| محتوي| ما في| what s in| whats in| the contents of| contents of)?(?: ال)?(?: مجلد| folder)? {folderGroup}(?: folder)?|what s in {folderGroup}|whats in {folderGroup})",
            (m, ar) => FolderList(m.Groups["folder"].Value, ar));

        // ---- applications
        Add($@"(?:(?:افتح|فتح|افتحلي)(?: لي)?(?: تطبيق| برنامج)? {Name}|(?:open|launch)(?: the)?(?: app| application| program)? {Name})",
            (m, ar) => Open(m, ar));
        Add($@"(?:(?:هل )?(?:تطبيق |برنامج )?{Name} (?:شغال|شغاله|يعمل|مفتوح|مفتوحه|شغال ولا لا)|is (?:the )?{Name} (?:running|open|opened|working))",
            (m, ar) => Running(m, ar));
        Add($@"(?:(?:كبر|كبّر|كبرلي)(?: لي)? {Name}|maximize(?: the)? {Name})",
            (m, ar) => Window(m, "maximize_window", "window.maximize", ar));
        Add($@"(?:(?:صغر|صغّر|صغرلي)(?: لي)? {Name}|minimize(?: the)? {Name})",
            (m, ar) => Window(m, "minimize_window", "window.minimize", ar));
        Add($@"(?:(?:ركز علي|ركز على|وريني|اظهر|اعرض)(?: لي)? {Name}|(?:focus on|switch to|bring up|bring to front)(?: the)? {Name})",
            (m, ar) => Window(m, "focus_window", "window.focus", ar));

        // ---- screenshot (the existing take_screenshot capability; delivered to Telegram by its own safe flow when asked from there)
        const string Shot = "(?:سكرين ?شوت|سكرينشوت|سكرين شات|screen ?shot|screen capture|لقطه (?:ال)?شاشه)";
        const string ScreenPhoto = "(?:صوره (?:لل|ل|ال)?شاشه)";
        Add($@"(?:(?:خذ|خد|اعمل|سوي|التقط|عطيني)(?: لي| لى)? (?:ال)?(?:{Shot}|{ScreenPhoto})|(?:صور|صورلي|صوري)(?: لي)? (?:ال)?شاشه|(?:ابعت|ابعتلي|ابعتي|ارسل|ارسلي|هات|هاتلي)(?: لي)? (?:ال)?(?:{Shot}|{ScreenPhoto})(?: (?:لل|ل|ال)?شاشه)?|(?:take|capture|grab|get)(?: me)?(?: a| the)? (?:{Shot}|screen|display)|(?:send|give)(?: me)?(?: a| the)? {Shot}(?: of (?:my|the) (?:screen|display))?|{Shot} (?:of )?(?:my|the) (?:screen|display))",
            (_, ar) => new LocalIntent("screenshot", "take_screenshot", "{}", r => Say.Screenshot(r, ar)));

        // ---- power (the existing power_action capability; it still goes through policy, audit and the owner's approval)
        const string Machine = "(?:(?:ال)?(?:كمبيوتر|كومبيوتر|حاسوب|حاسب|جهاز|لابتوب|لاب توب|pc|computer|laptop)|(?:this|my|the) (?:pc|computer|laptop|machine))";
        Add($@"(?:(?:طفي|اطفي|اطفاء|شات ?داون|ايقاف تشغيل|اوقف تشغيل) {Machine}|(?:shut ?down|shut off|turn off|power off) {Machine})",
            (_, ar) => Power("shutdown", ar));
        Add($@"(?:(?:اعد تشغيل|اعاده تشغيل|ريستارت|ري ستارت|ريبوت|اعمل ريستارت (?:ل)?|اعمل ريبوت (?:ل)?|سوي ريستارت (?:ل)?) ?{Machine}|(?:restart|reboot) {Machine})",
            (_, ar) => Power("restart", ar));
        Add($@"(?:(?:حط|حطه|ضع|خلي|نيم) {Machine} (?:سليب|علي (?:ال)?سليب|في (?:ال)?(?:سليب|نوم)|ينام|نايم)|(?:سليب|نيم) {Machine}|put {Machine} (?:to sleep|in(?:to)? sleep(?: mode)?)|(?:sleep|suspend) {Machine}|make {Machine} sleep)",
            (_, ar) => Power("sleep", ar));
        Add($@"(?:(?:اقفل|قفل|لوك) {Machine}|lock {Machine})",
            (_, ar) => Power("lock", ar));

        // ---- who is the assistant (the product identity, never left to a model)
        Add(@"(?:(?:من|مين|منو|شنو|شن|ايش|وش) (?:انت|انتي|حضرتك)|انت (?:مين|من|منو|شنو|شن)|(?:ما|شن|شنو|ايش|وش) (?:هو |هي )?(?:اسمك|اسم حضرتك)|اسمك (?:ايه|شنو|شن|ايش|وش|مين)|(?:من|مين|منو) (?:انا )?(?:اكلم|اتكلم معه|اكلمه|اتحدث معه|هذا)|مع (?:من|مين|منو) (?:انا )?(?:اتكلم|اكلم|اتحدث)|عرف(?:ني)? (?:علي |على |ب)?نفسك|who are you|who is this|what are you|what is your name|whats your name|what s your name|who am i (?:talking|speaking) (?:to|with)|who is (?:this|speaking)|introduce yourself|tell me who you are)",
            (_, ar) => new LocalIntent("identity", "get_system_controls", "{}", _ => string.Empty)
            {
                DirectAnswer = ar ? AssistantIdentity.IntroArabic : AssistantIdentity.IntroEnglish,
                DirectSucceeds = true,
            });

        // ---- clearly unsupported local operations: a plain local answer instead of sending nonsense to a model (nothing is executed).
        // Email is not here: it goes to the model, which sends it through Gmail with the owner's approval.
        Add(@"(?:(?:ابعت|ابعتلي|ارسل|ارسلي)(?: لي)? .*(?:واتساب|واتس اب|whatsapp|sms|رساله نصيه)(?: .*)?|send (?:an? )?(?:whatsapp|sms|text message)(?: .*)?)",
            (_, ar) => new LocalIntent("unsupported.messaging", "get_system_controls", "{}", _ => string.Empty)
            {
                DirectAnswer = ar ? "الأمر هذا مش مدعوم محلياً حالياً." : "That isn't supported locally yet.",
            });

        _rules = rules;
    }

    public LocalIntent? TryRoute(string? utterance)
    {
        if (string.IsNullOrWhiteSpace(utterance) || utterance.Length > LocalMemoryIntents.MaxUtteranceLength || utterance.Contains('\n'))
        {
            return null;
        }

        // Harmless list formatting ("- ", "• ", "1) ", trailing "؟") never changes what the owner asked.
        utterance = LocalInputText.Strip(utterance);
        var arabicInput = utterance.Any(c => c is >= '\u0600' and <= '\u06FF');

        // Agent tasks first: only the explicit forms ("work on this task: ...", the bare "pause the task", "agent task 3") match, and the
        // scheduler's numbered "task 2" / "reminder 3" never do, so nothing that means a schedule is taken.
        if (LocalTaskIntents.TryMatch(utterance, arabicInput) is { } task)
        {
            return task;
        }

        // The owner's proactivity controls come before scheduling, so "ذكرني قبل المواعيد بـ 30 دقيقة" is a setting, not a reminder.
        if (LocalProactiveIntents.TryMatch(utterance, arabicInput) is { } proactive)
        {
            return proactive;
        }

        // Live information (weather, prices, news, web search): only the clear, fully anchored forms; everything else reaches the model.
        if (LocalWebIntents.TryMatch(utterance, arabicInput) is { } web)
        {
            return web;
        }

        // Scheduling ("remind me ...", "every day at ...", "cancel reminder 2") comes before memory so "ذكرني" is a reminder.
        if (LocalScheduleIntents.TryMatch(utterance, arabicInput) is { } scheduling)
        {
            return scheduling;
        }

        // Personal agent context: focus, projects, goals, follow-ups, milestones and the brief (explicit commands only).
        if (LocalAgentIntents.TryMatch(utterance, arabicInput) is { } agent)
        {
            return agent;
        }

        // Explicit memory commands (save, forget, list) come first and keep the owner's original spelling and case.
        if (LocalMemoryIntents.TryMatch(utterance, arabicInput, questions: false) is { } memory)
        {
            return memory;
        }

        if (utterance.Length > MaxUtteranceLength)
        {
            return null;
        }

        // Opening a web address is decided on the original text (an address must not be folded), before the application-name rules.
        if (LocalControlIntents.TryBrowser(utterance) is { } browser)
        {
            return browser;
        }

        // "اكتب 7*6 في Calculator واضغط Enter": one approved input action for one window, parsed from the unfolded text.
        if (LocalControlIntents.TryInput(utterance) is { } input)
        {
            return input;
        }

        // Read-only software questions (winget search, installed, upgradable, info), likewise on the unfolded text.
        if (LocalControlIntents.TrySoftware(utterance) is { } software)
        {
            return software;
        }

        var text = Normalize(utterance);
        if (text.Length == 0)
        {
            return null;
        }

        var arabic = utterance.Any(c => c is >= '؀' and <= 'ۿ');
        // The Control Expansion reads and media keys come first: their own anchored patterns are exact, and they must not be taken for
        // "show me <application>" (focus a window) by the broader application rules below.
        if (LocalControlIntents.TryMatch(text, arabic) is { } control)
        {
            return control;
        }

        foreach (var (pattern, build) in _rules)
        {
            var match = pattern.Match(text);
            if (match.Success && build(match, arabic) is { } intent)
            {
                return WithOriginalSpelling(intent, utterance);
            }
        }

        // Questions about a stored fact come after the device rules, so "what is my battery" is never read as a memory lookup.
        return LocalMemoryIntents.TryMatch(utterance, arabicInput, questions: true);
    }

    // Matching works on a folded text, but a name goes to the tool as the owner wrote it (ة, أ, ى are letters an application may use).
    private static LocalIntent WithOriginalSpelling(LocalIntent intent, string utterance)
    {
        if (intent.Tool is not ("open_application" or "is_application_running" or "maximize_window" or "minimize_window" or "focus_window"))
        {
            return intent;
        }

        try
        {
            using var document = JsonDocument.Parse(intent.ArgumentsJson);
            var key = document.RootElement.TryGetProperty("name", out _) ? "name" : "target";
            var folded = document.RootElement.GetProperty(key).GetString() ?? string.Empty;
            var words = utterance.Split([' ', '\t', '?', '؟', '!', '.', ',', '،', ':', ';', '"'], StringSplitOptions.RemoveEmptyEntries);
            var original = string.Join(' ', folded.Split(' ').Select(part => words.FirstOrDefault(w => Normalize(w) == part) ?? part));
            return intent with { ArgumentsJson = JsonSerializer.Serialize(new Dictionary<string, string> { [key] = original }) };
        }
        catch (Exception failure) when (failure is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            return intent;
        }
    }

    /// <summary>Lower-cases, folds Arabic letter variants, removes diacritics, punctuation and polite filler, and turns Arabic digits into digits.</summary>
    public static string Normalize(string text) => RemoveFiller(Fold(text));

    /// <summary>Lower-cases, folds Arabic letter variants, removes diacritics and punctuation (keeping dots and colons inside words and paths), and turns Arabic digits into digits.</summary>
    public static string Fold(string text)
    {
        var builder = new StringBuilder(text.Length);
        var lowered = text.Trim().ToLowerInvariant();
        for (var index = 0; index < lowered.Length; index++)
        {
            var c = lowered[index];
            // A dot, comma or colon inside a word or path ("a.txt", "3.5", "C:\x") is content; only a free-standing one is punctuation.
            if (c is '.' or ',' or ':' && index > 0 && index + 1 < lowered.Length
                && (char.IsLetterOrDigit(lowered[index - 1]) || lowered[index - 1] == '\\') && (char.IsLetterOrDigit(lowered[index + 1]) || lowered[index + 1] == '\\'))
            {
                builder.Append(c);
                continue;
            }

            if (c is >= '٠' and <= '٩')
            {
                c = (char)('0' + (c - '٠'));
            }
            else if (c is >= '۰' and <= '۹')
            {
                c = (char)('0' + (c - '۰'));
            }

            // Phone keyboards add invisible direction marks (RLM/LRM/embedding controls, ZWNJ, BOM) and use Persian letter shapes;
            // none of that changes what was asked. Emoji, symbols and an ellipsis are not part of a command either.
            var category = char.GetUnicodeCategory(c);
            if (category is System.Globalization.UnicodeCategory.Format or System.Globalization.UnicodeCategory.Control && !char.IsWhiteSpace(c))
            {
                continue;
            }

            if (category is System.Globalization.UnicodeCategory.OtherSymbol or System.Globalization.UnicodeCategory.ModifierSymbol
                or System.Globalization.UnicodeCategory.Surrogate or System.Globalization.UnicodeCategory.PrivateUse || c == '…')
            {
                builder.Append(' ');
                continue;
            }

            switch (c)
            {
                case >= 'ً' and <= 'ٟ':
                case 'ٰ':
                case 'ـ':
                    continue;
                case 'ی':
                    builder.Append('ي');
                    break;
                case 'ک':
                    builder.Append('ك');
                    break;
                case 'ہ' or 'ھ':
                    builder.Append('ه');
                    break;
                case 'أ' or 'إ' or 'آ' or 'ٱ':
                    builder.Append('ا');
                    break;
                case 'ى':
                    builder.Append('ي');
                    break;
                case 'ة':
                    builder.Append('ه');
                    break;
                case '٪':
                    builder.Append('%');
                    break;
                case '؟' or '?' or '!' or '.' or ',' or '،' or ':' or ';' or '"' or '“' or '”' or '«' or '»' or '(' or ')':
                    builder.Append(' ');
                    break;
                default:
                    builder.Append(c);
                    break;
            }
        }

        return Regex.Replace(builder.ToString(), @"\s+", " ").Trim();
    }

    private static string RemoveFiller(string folded)
    {
        var normalized = folded;
        foreach (var filler in new[] { "من فضلك", "لو سمحت", "ممكن", "يا اومي", "اومي", "omi", "please", "can you", "could you", "كمان" })
        {
            normalized = Regex.Replace(normalized, "(?:^| )" + Regex.Escape(filler) + "(?: |$)", " ", RegexOptions.CultureInvariant);
        }

        return Regex.Replace(normalized, @"\s+", " ").Trim();
    }

    private static string? ExactName(Match match)
    {
        var name = match.Groups["name"].Value.Trim();
        if (name.Length < 2 || NotNames.Contains(name) || name.Split(' ').Length > 4)
        {
            return null;
        }

        var padded = " " + name + " ";
        if (Connectors.Any(c => padded.Contains(c, StringComparison.Ordinal)) || name.StartsWith("ال", StringComparison.Ordinal) && NotNames.Contains(name[2..]))
        {
            return null;
        }

        // A bare number, a verb stem or a pronoun suffix is not an application.
        return name.All(c => char.IsDigit(c) || c == ' ') || name.EndsWith('ه') && name.Length <= 5 ? null : name;
    }

    private static List<int> Numbers(Match match) =>
        [.. match.Groups.Cast<Group>().Skip(1).Where(g => g.Success && int.TryParse(g.Value, NumberStyles.None, CultureInfo.InvariantCulture, out _))
            .Select(g => int.Parse(g.Value, CultureInfo.InvariantCulture))];

    private static int? Percent(Match match) => Numbers(match) is { Count: > 0 } n && n[0] is >= 0 and <= 100 ? n[0] : null;

    private static int Amount(Match match, int fallback) => Numbers(match) is { Count: > 0 } n && n[0] is >= 1 and <= 100 ? n[0] : fallback;

    // A number that is not a percentage (0, 150) is refused here with a plain local sentence: nothing is changed and nothing is guessed.
    private static LocalIntent? BadPercent(Match match, bool ar, bool allowZero = true)
    {
        if (Numbers(match) is not { Count: > 0 } n || n[0] <= 100 && (allowZero || n[0] >= 1))
        {
            return null;
        }

        return new LocalIntent("brightness.invalid", "get_system_controls", "{}", _ => string.Empty)
        {
            DirectAnswer = ar
                ? "النسبة لازم تكون بين 0 و100. مثلاً: نقص السطوع 15%."
                : "The percentage must be between 0 and 100, for example: decrease brightness by 15%.",
        };
    }

    private static LocalIntent Power(string action, bool ar) =>
        new("power." + action, "power_action", $"{{\"action\":\"{action}\"}}", result => Say.Done(result, ar, action));

    private static LocalIntent Read(string name, bool ar, Func<ToolResult, bool, string> respond) =>
        new(name, "get_system_controls", "{}", result => respond(result, ar));

    private static LocalIntent Change(string name, string tool, string arguments, bool ar, Func<ToolResult, bool, string> respond) =>
        new(name, tool, arguments, result => respond(result, ar));

    private static LocalIntent? Open(Match match, bool ar)
    {
        if (ExactName(match) is not { } name)
        {
            return null;
        }

        return new LocalIntent("app.open", "open_application", JsonSerializer.Serialize(new { name }), result => Say.Opened(result, ar, name), FallbackOnRefusal: true);
    }

    private static LocalIntent? Running(Match match, bool ar)
    {
        if (ExactName(match) is not { } name)
        {
            return null;
        }

        return new LocalIntent("app.running", "is_application_running", JsonSerializer.Serialize(new { name }), result => Say.Running(result, ar, name), FallbackOnRefusal: true);
    }

    private static LocalIntent? Window(Match match, string tool, string label, bool ar)
    {
        if (ExactName(match) is not { } name)
        {
            return null;
        }

        return new LocalIntent(label, tool, JsonSerializer.Serialize(new { target = name }), result => Say.Done(result, ar, name), FallbackOnRefusal: true);
    }

    private static LocalIntent FolderOpen(string alias, bool ar) =>
        new("folder.open", "fs_open", JsonSerializer.Serialize(new { path = alias, how = "open" }), result => Say.FolderOpened(result, ar, alias), FallbackOnRefusal: true);

    private static LocalIntent FolderList(string alias, bool ar) =>
        new("folder.list", "fs_list", JsonSerializer.Serialize(new { path = alias, limit = 15 }), result => Say.FolderListed(result, ar, alias), FallbackOnRefusal: true);

    /// <summary>The owner-facing sentences. Short, natural, in the language of the request, and never an id, a path of internals or JSON.</summary>
    private static class Say
    {
        public static string Error(ToolResult result, bool ar)
        {
            try
            {
                using var document = JsonDocument.Parse(result.Content);
                if (document.RootElement.TryGetProperty("error", out var error) && error.GetString() is { Length: > 0 } text)
                {
                    return text;
                }
            }
            catch (JsonException)
            {
                // Fall through to the generic sentence.
            }

            return ar ? "ما قدرتش أنفذ هذا الطلب." : "I couldn't do that.";
        }

        private static JsonElement? Root(ToolResult result)
        {
            try
            {
                using var document = JsonDocument.Parse(result.Content);
                return document.RootElement.Clone();
            }
            catch (JsonException)
            {
                return null;
            }
        }

        public static string Volume(ToolResult result, bool ar)
        {
            if (!result.Success || Root(result) is not { } root)
            {
                return Error(result, ar);
            }

            if (!root.TryGetProperty("volume", out var volume) || volume.ValueKind != JsonValueKind.Object)
            {
                return ar ? "ما قدرتش أوصل لصوت الجهاز." : "I couldn't reach this device's audio.";
            }

            var percent = volume.GetProperty("percent").GetInt32();
            var muted = volume.GetProperty("muted").GetBoolean();
            return ar
                ? muted ? $"الصوت مكتوم (المستوى {percent}%)." : $"مستوى الصوت حالياً {percent}%."
                : muted ? $"The volume is muted (level {percent}%)." : $"The volume is {percent}%.";
        }

        public static string Muted(ToolResult result, bool ar)
        {
            if (!result.Success || Root(result) is not { } root)
            {
                return Error(result, ar);
            }

            if (!root.TryGetProperty("volume", out var volume) || volume.ValueKind != JsonValueKind.Object)
            {
                return ar ? "ما قدرتش أوصل لصوت الجهاز." : "I couldn't reach this device's audio.";
            }

            var muted = volume.GetProperty("muted").GetBoolean();
            return ar ? (muted ? "نعم، الصوت مكتوم." : "لا، الصوت غير مكتوم.") : (muted ? "Yes, the sound is muted." : "No, the sound is not muted.");
        }

        public static string Brightness(ToolResult result, bool ar)
        {
            if (!result.Success || Root(result) is not { } root)
            {
                return Error(result, ar);
            }

            if (root.TryGetProperty("brightness", out var light) && light.ValueKind == JsonValueKind.Object)
            {
                var percent = light.GetProperty("percent").GetInt32();
                return ar ? $"السطوع حالياً {percent}%." : $"The brightness is {percent}%.";
            }

            return ar ? "هذا الجهاز لا يدعم التحكم في السطوع من OMI." : "This device doesn't support brightness control from OMI.";
        }

        public static string Battery(ToolResult result, bool ar)
        {
            if (!result.Success || Root(result) is not { } root)
            {
                return Error(result, ar);
            }

            if (!root.TryGetProperty("battery", out var battery) || battery.ValueKind != JsonValueKind.Object)
            {
                return ar ? "هذا الجهاز ما عنده بطارية." : "This device has no battery.";
            }

            var percent = battery.GetProperty("percent").GetInt32();
            var plugged = battery.TryGetProperty("onAcPower", out var ac) && ac.ValueKind == JsonValueKind.True;
            var charging = battery.TryGetProperty("charging", out var ch) && ch.ValueKind == JsonValueKind.True;
            return ar
                ? $"البطارية {percent}%" + (charging ? " وتشحن." : plugged ? " والشاحن موصول." : " وغير موصولة بالشاحن.")
                : $"The battery is at {percent}%" + (charging ? " and charging." : plugged ? " and plugged in." : " and not plugged in.");
        }

        public static string Charging(ToolResult result, bool ar)
        {
            if (!result.Success || Root(result) is not { } root)
            {
                return Error(result, ar);
            }

            if (!root.TryGetProperty("battery", out var battery) || battery.ValueKind != JsonValueKind.Object)
            {
                return ar ? "هذا الجهاز ما عنده بطارية." : "This device has no battery.";
            }

            var plugged = (battery.TryGetProperty("onAcPower", out var ac) && ac.ValueKind == JsonValueKind.True)
                          || (battery.TryGetProperty("charging", out var ch) && ch.ValueKind == JsonValueKind.True);
            return ar ? (plugged ? "نعم، الشاحن موصول." : "لا، الجهاز يعمل على البطارية.") : (plugged ? "Yes, it's plugged in." : "No, it's running on battery.");
        }

        public static string Wifi(ToolResult result, bool ar)
        {
            if (!result.Success || Root(result) is not { } root)
            {
                return Error(result, ar);
            }

            if (!root.TryGetProperty("wifi", out var wifi) || wifi.ValueKind != JsonValueKind.Object)
            {
                return ar ? "ما عنديش معلومات عن الواي فاي على هذا الجهاز." : "I can't read Wi-Fi on this device.";
            }

            var on = wifi.GetProperty("on").GetBoolean();
            var network = wifi.TryGetProperty("network", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString() : null;
            return ar
                ? on ? (network is null ? "الواي فاي شغال." : $"الواي فاي شغال ومتصل بـ {network}.") : "الواي فاي مطفي."
                : on ? (network is null ? "Wi-Fi is on." : $"Wi-Fi is on and connected to {network}.") : "Wi-Fi is off.";
        }

        public static string Bluetooth(ToolResult result, bool ar)
        {
            if (!result.Success || Root(result) is not { } root)
            {
                return Error(result, ar);
            }

            if (!root.TryGetProperty("bluetooth", out var bluetooth) || bluetooth.ValueKind != JsonValueKind.Object)
            {
                return ar ? "ما عنديش معلومات عن البلوتوث على هذا الجهاز." : "I can't read Bluetooth on this device.";
            }

            var on = bluetooth.GetProperty("on").GetBoolean();
            return ar ? (on ? "البلوتوث شغال." : "البلوتوث مطفي.") : (on ? "Bluetooth is on." : "Bluetooth is off.");
        }

        public static string Storage(ToolResult result, bool ar)
        {
            if (!result.Success || Root(result) is not { } root)
            {
                return Error(result, ar);
            }

            if (!root.TryGetProperty("drives", out var drives) || drives.ValueKind != JsonValueKind.Array || drives.GetArrayLength() == 0)
            {
                return ar ? "ما قدرتش أقرأ المساحة." : "I couldn't read the storage.";
            }

            var parts = drives.EnumerateArray().Take(4).Select(d =>
                ar ? $"{d.GetProperty("drive").GetString()?.TrimEnd('\\')} متبقي {d.GetProperty("free").GetString()} من {d.GetProperty("total").GetString()}"
                   : $"{d.GetProperty("drive").GetString()?.TrimEnd('\\')} {d.GetProperty("free").GetString()} free of {d.GetProperty("total").GetString()}");
            return string.Join(ar ? "، " : "; ", parts) + ".";
        }

        public static string SystemStatus(ToolResult result, bool ar)
        {
            if (!result.Success || Root(result) is not { } root)
            {
                return Error(result, ar);
            }

            var memory = root.TryGetProperty("memory", out var m) && m.ValueKind == JsonValueKind.Object
                ? $"{m.GetProperty("usedPercent").GetDouble():0}% ({m.GetProperty("usedGb").GetDouble():0.0}/{m.GetProperty("totalGb").GetDouble():0.0} GB)"
                : "?";
            var hours = root.TryGetProperty("uptimeHours", out var u) ? u.GetDouble() : 0;
            return ar
                ? $"الذاكرة المستخدمة {memory}، والجهاز شغال منذ {hours:0.#} ساعة."
                : $"Memory used {memory}; the PC has been up for {hours:0.#} hours.";
        }

        public static string VolumeSet(ToolResult result, bool ar) => Changed(result, ar, "volume");

        public static string BrightnessSet(ToolResult result, bool ar) => Changed(result, ar, "brightness");

        private static string Changed(ToolResult result, bool ar, string what)
        {
            if (!result.Success)
            {
                return Error(result, ar);
            }

            string? state = null;
            if (Root(result) is { } root && root.TryGetProperty("state", out var s) && s.ValueKind == JsonValueKind.String)
            {
                state = s.GetString();
            }

            var percent = state is null ? null : Regex.Match(state, @"(\d{1,3})%") is { Success: true } digits ? digits.Groups[1].Value : null;
            var muted = state?.Contains("muted", StringComparison.OrdinalIgnoreCase) == true;
            if (percent is null)
            {
                return ar ? "تم." : "Done.";
            }

            return what == "volume"
                ? ar ? (muted ? $"تم، الصوت مكتوم (المستوى {percent}%)." : $"تم، الصوت الآن {percent}%.") : (muted ? $"Done — muted (level {percent}%)." : $"Done — the volume is now {percent}%.")
                : ar ? $"تم، السطوع الآن {percent}%." : $"Done — the brightness is now {percent}%.";
        }

        public static string Opened(ToolResult result, bool ar, string asked)
        {
            if (!result.Success)
            {
                return Error(result, ar);
            }

            var name = asked;
            if (Root(result) is { } root && root.TryGetProperty("application", out var app) && app.ValueKind == JsonValueKind.String && app.GetString() is { Length: > 0 } real)
            {
                name = real;
            }

            return ar ? $"تم فتح {name}." : $"Opened {name}.";
        }

        public static string Running(ToolResult result, bool ar, string asked)
        {
            if (!result.Success || Root(result) is not { } root)
            {
                return Error(result, ar);
            }

            var name = root.TryGetProperty("application", out var app) && app.GetString() is { Length: > 0 } real ? real : asked;
            var running = root.TryGetProperty("running", out var r) && r.ValueKind == JsonValueKind.True;
            return ar ? (running ? $"{name} شغال." : $"{name} مش شغال.") : (running ? $"{name} is running." : $"{name} is not running.");
        }

        public static string Screenshot(ToolResult result, bool ar)
        {
            if (!result.Success)
            {
                return Error(result, ar);
            }

            var delivered = Root(result) is { } root && root.TryGetProperty("delivered", out var d) && d.ValueKind == JsonValueKind.True;
            return ar
                ? delivered ? "بعتلك لقطة الشاشة." : "تم أخذ لقطة الشاشة وحفظتها."
                : delivered ? "Sent you the screenshot." : "Took the screenshot and saved it.";
        }

        public static string Done(ToolResult result, bool ar, string asked) =>
            result.Success ? (ar ? "تم." : "Done.") : Error(result, ar);

        public static string FolderOpened(ToolResult result, bool ar, string alias) =>
            result.Success ? (ar ? $"تم فتح {alias}." : $"Opened {alias}.") : Error(result, ar);

        public static string FolderListed(ToolResult result, bool ar, string alias)
        {
            if (!result.Success || Root(result) is not { } root)
            {
                return Error(result, ar);
            }

            var total = root.TryGetProperty("total", out var t) ? t.GetInt32() : 0;
            var names = root.TryGetProperty("entries", out var entries) && entries.ValueKind == JsonValueKind.Array
                ? entries.EnumerateArray().Take(8).Select(e => e.GetProperty("name").GetString()).Where(n => n is not null).ToList()
                : [];
            if (total == 0)
            {
                return ar ? $"المجلد {alias} فاضي." : $"{alias} is empty.";
            }

            var more = total > names.Count ? (ar ? $" و{total - names.Count} أخرى" : $" and {total - names.Count} more") : string.Empty;
            return ar
                ? $"في {alias}: {total} عنصر. أبرزها: {string.Join("، ", names)}{more}."
                : $"{alias} has {total} items: {string.Join(", ", names)}{more}.";
        }
    }
}
