using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace VoiceAgent
{
    /// <summary>
    /// Turkish text helpers: detection and a matching form for keyword rules. Turkish is written in Latin script, so unlike
    /// Korean and Arabic it can't be told from English by its script alone: <see cref="HasTurkishLetters"/> finds the
    /// letters only Turkish writes, and <see cref="IsTurkish"/> also accepts plain-ASCII Turkish while Turkish is selected.
    /// </summary>
    public static class TurkishText
    {
        /// <summary>ğ ı İ ş (and capitals): letters no other language this app speaks uses. ç ö ü are left out (French, German).</summary>
        public static bool IsTurkishLetter(char c) => c is 'ğ' or 'Ğ' or 'ı' or 'İ' or 'ş' or 'Ş';

        public static bool HasTurkishLetters(string text)
        {
            if (string.IsNullOrEmpty(text)) return false;
            foreach (var c in text)
                if (IsTurkishLetter(c)) return true;
            return false;
        }

        /// <summary>
        /// Lower-case with Turkish casing (I → ı, İ → i), then the Turkish letters folded to ASCII (ı→i ğ→g ş→s ç→c ö→o ü→u,
        /// circumflexes dropped) and typographic apostrophes made plain: "Işığı Aç" → "isigi ac", "İstanbul’da" →
        /// "istanbul'da". Keyword rules match on this form, so typed ASCII Turkish ("isigi ac") matches too.
        /// </summary>
        public static string Normalize(string text)
        {
            if (string.IsNullOrEmpty(text)) return string.Empty;
            var sb = new StringBuilder(text.Length);
            foreach (var c in text)
                sb.Append(c switch
                {
                    'I' or 'ı' or 'İ' or 'î' or 'Î' => 'i',
                    'ğ' or 'Ğ' => 'g',
                    'ş' or 'Ş' => 's',
                    'ç' or 'Ç' => 'c',
                    'ö' or 'Ö' => 'o',
                    'ü' or 'Ü' or 'û' or 'Û' => 'u',
                    'â' or 'Â' => 'a',
                    '’' or '‘' or '`' or '´' => '\'',
                    _ => char.ToLowerInvariant(c),
                });
            return sb.ToString();
        }

        /// <summary>Everyday Turkish words (normalized) that English doesn't use, to recognise ASCII-only Turkish.</summary>
        static readonly string[] s_CommonWords =
        {
            "ve", "bir", "bu", "su", "ne", "nedir", "neler", "kim", "kimdir", "nerede", "neresi", "nasil", "neden", "niye", "mi", "mu",
            "lutfen", "merhaba", "selam", "hava", "saat", "kac", "haber", "haberler", "bana", "beni", "benim", "sen", "senin", "sana",
            "misin", "musun", "de", "da", "icin", "ile", "hakkinda", "evet", "hayir", "tamam", "tesekkur", "tesekkurler", "sagol",
            "gunaydin", "iyi", "cok", "nasilsin", "naber", "bugun", "yarin", "simdi", "acar", "kapat", "ac",
        };

        static readonly Regex s_Words = new(@"[\p{L}\p{N}']+", RegexOptions.Compiled);

        /// <summary>
        /// Whether a text should be read as Turkish: it has Turkish letters, or Turkish is the selected language and the
        /// text is a Turkish command or holds an everyday Turkish word. English typed while Turkish is selected stays English.
        /// </summary>
        public static bool IsTurkish(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return false;
            if (HasTurkishLetters(text)) return true;
            if (AppLanguage.Current != Lang.Tr || ArabicText.ContainsArabic(text)) return false;
            if (text.Any(c => c >= '가' && c <= '힣')) return false;
            var words = s_Words.Matches(Normalize(text)).Select(m => m.Value.Split('\'')[0]);
            return words.Any(w => s_CommonWords.Contains(w)) || TurkishCommands.ToEnglish(text) != null;
        }
    }
}
