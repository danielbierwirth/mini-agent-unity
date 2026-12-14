using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;

namespace VoiceAgent
{
    /// <summary>
    /// Turkish home commands → the canonical English command the on-device models were trained on
    /// ("mutfağın ışığını kapat" → "turn off the kitchen light"), the Turkish counterpart of <see cref="ArabicCommands"/>.
    /// Neither FunctionGemma (MiniAgentScene) nor the Decision AI head (VoiceAgentDemo) saw Turkish in training, so a
    /// Turkish command is rewritten before it reaches them; tool names, arguments and device IDs stay English. Only home
    /// control and the info intents are rewritten: anything else returns null and goes to the chat model as typed, which
    /// replies in Turkish.
    ///
    /// Pure C#, keyword rules on <see cref="TurkishText.Normalize"/>d text. Turkish is agglutinative ("ışık" → "ışığı",
    /// "ışığını", "mutfaktaki"), so a word matches a cue when it starts with it; consonant softening (k → ğ) is covered by
    /// listing both stems ("isik", "isig"). The part after an apostrophe ("İstanbul'da") is a suffix and is ignored.
    /// Compound commands split on "ve" / "sonra" / "ardından" and after a verb in -ip ("ışığı kapatıp televizyonu aç").
    /// </summary>
    public static class TurkishCommands
    {
        /// <summary>How a web search rewrite starts (same as the Arabic one).</summary>
        public const string SearchPrefix = ArabicCommands.SearchPrefix;

        // "aç" (open / switch on) also turns the volume up ("sesi aç"); see Clause.
        static readonly string[] OnVerbs = { "ac", "yak", "calistir", "baslat", "cal", "oynat", "devreye" };
        static readonly string[] OffVerbs = { "kapat", "kapa", "sondur", "durdur", "kes", "sustur" };
        static readonly string[] UpVerbs = { "artir", "arttir", "yukselt", "yukari", "fazla", "yukseltir" };
        // "kiz": Whisper hears "sesi kıs" as "sesi kız"; down verbs only count next to a volume word.
        static readonly string[] DownVerbs = { "kis", "kiz", "azalt", "dusur", "alcalt", "asagi" };
        static readonly string[] SetVerbs = { "yap", "ayarla", "degistir", "cevir", "getir", "olsun" };

        static readonly string[] LightWords = { "isik", "isig", "lamba", "aydinlat", "avize" };
        static readonly string[] TvWords = { "televizyon", "tv", "teve", "tivi" };
        static readonly string[] ComputerWords = { "bilgisayar", "pc", "laptop", "dizustu" };
        static readonly string[] VacuumWords = { "supurge", "robot", "temizl" };
        static readonly string[] MusicWords = { "muzik", "muzig", "sarki", "parca" };
        static readonly string[] VolumeWords = { "ses" };

        static readonly (string Cue, string Room)[] Rooms =
        {
            ("mutfak", "kitchen"), ("mutfag", "kitchen"),
            ("oturma", "living room"), ("salon", "living room"),
            ("yatak", "bedroom"),
        };

        static readonly (string Cue, string Color)[] Colors =
        {
            ("kirmizi", "red"), ("turuncu", "orange"), ("sari", "yellow"), ("yesil", "green"), ("mavi", "blue"),
            ("lacivert", "indigo"), ("mor", "purple"), ("eflatun", "purple"), ("pembe", "pink"), ("beyaz", "white"),
            ("sicak", "warm"), ("soguk", "cool"),
        };

        static readonly (string Cue, string Genre)[] Genres = { ("caz", "jazz"), ("jazz", "jazz"), ("rock", "rock"), ("rok", "rock"), ("lofi", "lofi"), ("sakin", "lofi") };

        /// <summary>City names as Turkish writes them (normalized) → the English name the geocoders know.</summary>
        static readonly (string Cue, string City)[] Cities =
        {
            ("istanbul", "Istanbul"), ("ankara", "Ankara"), ("izmir", "Izmir"), ("antalya", "Antalya"), ("bursa", "Bursa"),
            ("adana", "Adana"), ("konya", "Konya"), ("trabzon", "Trabzon"), ("eskisehir", "Eskisehir"), ("bodrum", "Bodrum"),
            ("londra", "London"), ("paris", "Paris"), ("berlin", "Berlin"), ("roma", "Rome"), ("madrid", "Madrid"),
            ("amsterdam", "Amsterdam"), ("viyana", "Vienna"), ("munih", "Munich"), ("moskova", "Moscow"), ("atina", "Athens"),
            ("kahire", "Cairo"), ("dubai", "Dubai"), ("tokyo", "Tokyo"), ("seul", "Seoul"), ("pekin", "Beijing"),
            ("baku", "Baku"), ("tahran", "Tehran"), ("bagdat", "Baghdad"), ("riyad", "Riyadh"), ("kudus", "Jerusalem"),
            ("lefkosa", "Nicosia"), ("newyork", "New York"), ("new york", "New York"),
        };

        static readonly Regex Number = new(@"\d+", RegexOptions.Compiled);
        static readonly Regex WordSplit = new(@"[\s\?\!\.,;:\(\)""]+", RegexOptions.Compiled);

        /// <summary>The English command for a Turkish utterance, or null when it isn't a home or info command (chat).</summary>
        public static string ToEnglish(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return null;
            var original = Tokens(text);
            var words = original.Select(Stem).ToList();
            var info = Info(words, original);
            if (info != null) return info;
            var phrases = Clauses(words).Select(Clause).Where(p => p != null).ToList();
            return phrases.Count == 0 ? null : string.Join(" and ", phrases);
        }

        /// <summary>The English text the models should see: the rewrite for a Turkish command, otherwise the text itself.</summary>
        public static string ForModel(string text) => ToEnglish(text) ?? text;

        static List<string> Tokens(string text) => WordSplit.Split(text).Where(t => t.Trim('\'', '’').Length > 0).ToList();

        /// <summary>A token as the rules read it: normalized, with the suffix after an apostrophe dropped ("İstanbul'da" → "istanbul").</summary>
        static string Stem(string token)
        {
            var n = TurkishText.Normalize(token).Trim('\'');
            var apostrophe = n.IndexOf('\'');
            return apostrophe > 0 ? n[..apostrophe] : n;
        }

        static bool Matches(string word, string[] cues) => cues.Any(c => word.StartsWith(c, StringComparison.Ordinal));
        static bool Any(List<string> words, string[] cues) => words.Any(w => Matches(w, cues));
        static string Find(List<string> words, (string Cue, string Value)[] table) =>
            words.Select(w => table.FirstOrDefault(t => w.StartsWith(t.Cue, StringComparison.Ordinal)).Value).FirstOrDefault(v => v != null);

        static readonly string[][] Verbs = { OnVerbs, OffVerbs, UpVerbs, DownVerbs, SetVerbs };
        static bool IsVerb(string word) => Verbs.Any(list => Matches(word, list));

        /// <summary>Splits "ışığı kapat ve televizyonu aç" / "ışığı kapatıp televizyonu aç" into one clause per verb.</summary>
        static List<List<string>> Clauses(List<string> words)
        {
            var clauses = new List<List<string>> { new() };
            foreach (var word in words)
            {
                if (word is "ve" or "sonra" or "ardindan")
                {
                    if (clauses[^1].Count > 0) clauses.Add(new List<string>());
                    continue;
                }
                clauses[^1].Add(word);
                // A converb in -ip/-ıp/-up/-üp ("kapatıp", "açıp") ends its clause.
                if (word.Length > 4 && (word.EndsWith("ip", StringComparison.Ordinal) || word.EndsWith("up", StringComparison.Ordinal)) && IsVerb(word))
                    clauses.Add(new List<string>());
            }
            return clauses.Where(c => c.Count > 0).ToList();
        }

        static string Clause(List<string> words)
        {
            bool on = Any(words, OnVerbs), off = Any(words, OffVerbs), up = Any(words, UpVerbs), down = Any(words, DownVerbs), set = Any(words, SetVerbs);
            // "açıkla" (explain) and "açık" (open, on) start like "aç"; only the latter is a command word.
            if (on && words.All(w => !Matches(w, OnVerbs) || w.StartsWith("acikla", StringComparison.Ordinal))) on = false;
            var room = Find(words, Rooms);
            var color = Find(words, Colors);
            var number = Number.Match(string.Join(" ", words));
            var value = number.Success ? number.Value : null;
            var roomPart = room != null ? room + " " : string.Empty;

            if (Any(words, VolumeWords) && !Any(words, MusicWords))
            {
                // "sesi aç" turns it up, "sesi kıs" down; "sesi 30 yap" sets it.
                if (on && !down) up = true;
                if (value != null && !up && !down) return $"set the volume to {value}";
                if (value != null && set) return $"set the volume to {value}";
                if (up && !down) return "turn the volume up";
                if (down && !up) return "turn the volume down";
                if (words.Any(w => w is "kac" or "kactir" or "ne" or "nedir")) return "what is the volume";
                return value != null ? $"set the volume to {value}" : null;
            }
            if (Any(words, TvWords)) return off ? $"turn off the {roomPart}tv" : on ? $"turn on the {roomPart}tv" : null;
            if (Any(words, ComputerWords)) return off ? $"turn off the {roomPart}computer" : on ? $"turn on the {roomPart}computer" : null;
            if (Any(words, MusicWords) || (on && Find(words, Genres) != null))
            {
                if (off) return "stop the music";
                var genre = Find(words, Genres);
                return on || set || genre != null ? (genre != null ? $"play {genre} music" : "play music") : null;
            }
            if (Any(words, VacuumWords)) return off ? "stop the robot vacuum" : "start the robot vacuum";
            // A colour alone is no light command ("gökyüzü neden mavi?"): it needs a light word, a room, or a verb.
            if (Any(words, LightWords) || room != null || (color != null && (set || on)))
            {
                if (color != null && !off) return $"change the {roomPart}light to {color}";
                if (off) return $"turn off the {roomPart}light";
                if (on || set) return value != null ? $"turn on the {roomPart}light at {value}% brightness" : $"turn on the {roomPart}light";
            }
            return null;
        }

        static string Info(List<string> words, List<string> original)
        {
            var joined = " " + string.Join(" ", words) + " ";
            bool Has(string phrase) => joined.Contains(" " + phrase, StringComparison.Ordinal);

            if (words.Any(w => w.StartsWith("kimsin", StringComparison.Ordinal)) || Has("kendini tanit") || Has("adin ne") || Has("ismin ne") || Has("sen kim"))
                return "who are you";
            if (words.Any(w => w.StartsWith("neredeyim", StringComparison.Ordinal)) || Has("konumum") || Has("ben nerede"))
                return "where am i";
            if (words.Any(w => w.StartsWith("hava", StringComparison.Ordinal) && !w.StartsWith("havaalan", StringComparison.Ordinal)) ||
                Any(words, new[] { "yagmur", "sicaklik", "derece" }))
            {
                var day = Has("yarindan sonra") || Has("obur gun") || Has("ertesi gun") ? " the day after tomorrow" : Has("yarin") ? " tomorrow" : string.Empty;
                var city = Place(words, original);
                return $"what's the weather{(city != null ? " in " + city : string.Empty)}{day}";
            }
            if (words.Any(w => w.StartsWith("saat", StringComparison.Ordinal)) && words.Any(w => w is "kac" or "kactir" or "ne" or "nedir"))
            {
                var city = Place(words, original);
                return city != null ? $"what time is it in {city}" : "what time is it";
            }
            // Questions about the assistant ("nasılsın", "ne yapıyorsun", "beni seviyor musun") are conversation, never a search.
            if (words.Any(IsPersonal)) return null;
            if (words.Any(w => w.StartsWith("haber", StringComparison.Ordinal)))
                return $"latest news about {Topic(words, original)}".TrimEnd();
            // "ses seviyesi ne" is a volume question, not a search: device words leave it to the command rules.
            var device = Any(words, LightWords) || Any(words, TvWords) || Any(words, ComputerWords) || Any(words, VacuumWords) || Any(words, MusicWords) || Any(words, VolumeWords);
            if (device) return null;
            if (words.Any(w => QuestionWords.Contains(w) || SearchWords.Contains(w) || w.StartsWith("acikla", StringComparison.Ordinal) || w.StartsWith("arastir", StringComparison.Ordinal)))
                return $"{SearchPrefix} {Topic(words, original)}".TrimEnd();
            return null;
        }

        static readonly string[] PersonalWords = { "sen", "senin", "sana", "seni", "nasilsin", "naber", "iyimisin", "yasindasin" };

        /// <summary>A second-person word: "sen", or a verb in -sin/-sun ("nasılsın", "yapıyorsun", "musun").</summary>
        static bool IsPersonal(string word) =>
            PersonalWords.Contains(word) || (word.Length > 3 && (word.EndsWith("sin", StringComparison.Ordinal) || word.EndsWith("sun", StringComparison.Ordinal) ||
                                                                 word.EndsWith("siniz", StringComparison.Ordinal) || word.EndsWith("sunuz", StringComparison.Ordinal)));

        /// <summary>Question words about the world (normalized): kim, ne, nerede, neden, nasıl, kaç, hangi, ne zaman, mi/mı/mu/mü.</summary>
        static readonly string[] QuestionWords =
        {
            "kim", "kimdir", "kimler", "ne", "nedir", "neler", "nelerdir", "nerede", "nerededir", "neresi", "neresidir", "nereye", "nereden",
            "neden", "nicin", "niye", "nasil", "kac", "kactir", "hangi", "hangisi", "zaman", "mi", "mu", "midir", "mudur",
        };

        /// <summary>Requests for information: "ara", "araştır", "bul", "anlat", "açıkla", "bilgi ver", "söyle", "Google".</summary>
        static readonly string[] SearchWords = { "ara", "arat", "bul", "anlat", "bilgi", "google", "hakkinda", "tanimla", "soyle" };

        static readonly string[] TopicStops =
        {
            "hakkinda", "ile", "ilgili", "son", "en", "haberler", "haberleri", "haber", "bana", "bir", "biraz", "lutfen", "internette",
            "webde", "bugun", "su", "bu", "o", "ver", "verir", "misin", "musun", "bilgi", "bilgiler", "ara", "arat", "bul", "anlat",
            "google", "tanimla", "soyle", "de", "da", "nedir", "kimdir", "ne", "kim",
        };

        static bool IsTopicStop(string word) =>
            TopicStops.Contains(word) || QuestionWords.Contains(word) || word.StartsWith("acikla", StringComparison.Ordinal) ||
            word.StartsWith("arastir", StringComparison.Ordinal) || word.StartsWith("anlat", StringComparison.Ordinal);

        /// <summary>A search topic in its original spelling: the words left after the question and search words
        /// ("Alan Turing kimdir?" → "Alan Turing").</summary>
        static string Topic(List<string> words, List<string> original) =>
            string.Join(" ", original.Where((w, i) => !IsTopicStop(words[i])));

        /// <summary>The search topic of a Turkish question, in its original spelling minus question words.</summary>
        public static string SearchTopic(string text)
        {
            var original = Tokens(text ?? string.Empty);
            var topic = Topic(original.Select(Stem).ToList(), original);
            return topic.Length > 0 ? topic : text?.Trim();
        }

        /// <summary>
        /// The place a weather or time question is about: a known city in any form ("İstanbul'da", "Londra'da",
        /// "Ankara hava"), else the word with a locative suffix after an apostrophe ("Gaziantep'te") or before "için".
        /// </summary>
        static string Place(List<string> words, List<string> original)
        {
            for (var i = 0; i < words.Count; i++)
            {
                var pair = i + 1 < words.Count ? words[i] + " " + words[i + 1] : null;
                foreach (var (cue, city) in Cities)
                    if ((pair != null && pair.StartsWith(cue, StringComparison.Ordinal) && cue.Contains(' ')) ||
                        words[i].StartsWith(cue, StringComparison.Ordinal) && (words[i].Length - cue.Length <= 4 || cue.Length >= 6))
                        return city;
            }
            for (var i = 0; i < original.Count; i++)
            {
                var n = TurkishText.Normalize(original[i]);
                var apostrophe = n.IndexOf('\'');
                var locative = apostrophe > 0 && Regex.IsMatch(n[(apostrophe + 1)..], "^(da|de|ta|te|daki|deki|taki|teki)$");
                var beforeFor = i + 1 < words.Count && words[i + 1] == "icin" && words[i] != "hava";
                if (locative || beforeFor)
                {
                    var name = apostrophe > 0 ? original[i][..apostrophe] : original[i];
                    return CultureInfo.InvariantCulture.TextInfo.ToTitleCase(name);
                }
            }
            return null;
        }
    }
}
