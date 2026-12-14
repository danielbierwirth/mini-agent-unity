namespace VoiceAgent
{
    /// <summary>
    /// One entry point for the languages the on-device models were never trained on (Arabic, Turkish): picks
    /// <see cref="ArabicCommands"/> or <see cref="TurkishCommands"/> by the text, so the scenes treat both the same way.
    /// English and Korean text passes through untouched.
    /// </summary>
    public static class NativeCommands
    {
        /// <summary>How a web search rewrite starts ("search the web for …").</summary>
        public const string SearchPrefix = ArabicCommands.SearchPrefix;

        /// <summary>Whether the text is in a language the models need a rewrite for (Arabic, or Turkish: <see cref="TurkishText.IsTurkish"/>).</summary>
        public static bool IsNative(string text) => ArabicText.ContainsArabic(text) || TurkishText.IsTurkish(text);

        /// <summary>The English command for an Arabic or Turkish utterance, or null (chat, or not such a language).</summary>
        public static string ToEnglish(string text) =>
            ArabicText.ContainsArabic(text) ? ArabicCommands.ToEnglish(text)
            : TurkishText.IsTurkish(text) ? TurkishCommands.ToEnglish(text)
            : null;

        /// <summary>The English text the models should see: the rewrite for an Arabic or Turkish command, otherwise the text itself.</summary>
        public static string ForModel(string text) => ToEnglish(text) ?? text;

        /// <summary>The search topic of an Arabic or Turkish question, in its original spelling minus question words.</summary>
        public static string SearchTopic(string text) =>
            ArabicText.ContainsArabic(text) ? ArabicCommands.SearchTopic(text) : TurkishCommands.SearchTopic(text);

        /// <summary>The language name for logs: AR or TR.</summary>
        public static string Tag(string text) => ArabicText.ContainsArabic(text) ? "AR" : "TR";
    }
}
