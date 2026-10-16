namespace Jarvis.Brain;

/// <summary>
/// Who the assistant is. This is the single source of truth for the product identity: the model prompt and the deterministic local
/// answer both use it, so no surface (Desktop, Telegram, voice) and no model can give the assistant another name.
/// </summary>
public static class AssistantIdentity
{
    public const string Name = "JARVIS";

    public const string IntroArabic = "أنا " + Name + "، مساعدك الشخصي.";

    public const string IntroEnglish = "I'm " + Name + ", your personal assistant.";

    /// <summary>The model-facing rule that keeps the name fixed and keeps "who am I" about the owner, never about the assistant.</summary>
    public const string PromptRule =
        "Your name is " + Name + ", never another. Who am I is about the owner, not you. ";
}
