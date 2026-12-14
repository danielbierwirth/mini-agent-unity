using System.Collections.Generic;
using System.Globalization;
using System.Text.RegularExpressions;

namespace VoiceAgent
{
    /// <summary>
    /// Spells numbers out as Turkish words for speech, like <see cref="ArabicNumbers"/> does for Arabic, so Supertonic's
    /// Turkish voice never has to guess how to read digits: "22.5°C" → "yirmi iki virgül beş derece", "%30" → "yüzde otuz",
    /// "15:05" → "on beş sıfır beş". Turkish numbers are regular (tens then units, "bin" without "bir").
    /// </summary>
    public static class TurkishNumbers
    {
        static readonly string[] Ones = { "sıfır", "bir", "iki", "üç", "dört", "beş", "altı", "yedi", "sekiz", "dokuz" };
        static readonly string[] Tens = { "", "on", "yirmi", "otuz", "kırk", "elli", "altmış", "yetmiş", "seksen", "doksan" };

        static readonly (long Scale, string Name)[] Scales =
        {
            (1_000_000_000_000, "trilyon"), (1_000_000_000, "milyar"), (1_000_000, "milyon"), (1_000, "bin"),
        };

        /// <summary>A whole number in words, e.g. 2026 → "iki bin yirmi altı".</summary>
        public static string ToWords(long n)
        {
            if (n < 0) return "eksi " + ToWords(-n);
            if (n == 0) return Ones[0];
            var parts = new List<string>();
            foreach (var (scale, name) in Scales)
            {
                var count = n / scale;
                if (count == 0) continue;
                n %= scale;
                // "bin" alone is a thousand ("bir bin" is wrong); "bir milyon" keeps its "bir".
                parts.Add(count == 1 && scale == 1_000 ? name : Below1000(count) + " " + name);
            }
            if (n > 0) parts.Add(Below1000(n));
            return string.Join(" ", parts);
        }

        static string Below1000(long n)
        {
            var parts = new List<string>();
            if (n >= 100)
            {
                parts.Add(n / 100 == 1 ? "yüz" : Ones[n / 100] + " yüz");
                n %= 100;
            }
            if (n >= 10) parts.Add(Tens[n / 10]);
            if (n % 10 > 0) parts.Add(Ones[n % 10]);
            return string.Join(" ", parts);
        }

        static readonly Regex Time = new(@"(?<![\d:])(\d{1,2}):(\d{2})(?![\d:])", RegexOptions.Compiled);
        // Turkish groups thousands with a dot (1.234.567); English replies may use a comma.
        static readonly Regex Grouped = new(@"(?<!\d)\d{1,3}(?:[.,]\d{3}){1,}(?![\d.,]\d)", RegexOptions.Compiled);
        static readonly Regex Percent = new(@"[%٪]\s*(\d+(?:[.,]\d+)?)", RegexOptions.Compiled);
        static readonly Regex Number = new(
            @"(?<sign>(?<![\w.])[-−])?(?<int>\d+)(?:[.,](?<frac>\d+))?\s*(?<unit>°\s*C|°|%|km/sa|km/s)?",
            RegexOptions.Compiled);

        /// <summary>The text with every number (and its unit) replaced by Turkish words, ready for Turkish speech.</summary>
        public static string Speakable(string text)
        {
            if (string.IsNullOrEmpty(text)) return text ?? string.Empty;
            // "%30" (Turkish puts the sign first) → "30%", read below as "yüzde otuz".
            var s = Percent.Replace(text, m => m.Groups[1].Value + "%");
            s = Time.Replace(s, m => " " + TimeWords(int.Parse(m.Groups[1].Value), int.Parse(m.Groups[2].Value)) + " ");
            s = Grouped.Replace(s, m => m.Value.Contains('.') && m.Value.Contains(',') ? m.Value : Regex.Replace(m.Value, @"[.,](?=\d{3}\b)", ""));
            s = Number.Replace(s, m => " " + NumberWords(m) + " ");
            s = Regex.Replace(s, @" {2,}", " ");
            return Regex.Replace(Regex.Replace(s, @" (?=[.,?!:;)\]])", ""), @"(?<=[(\[]) ", "").Trim();
        }

        static string NumberWords(Match m)
        {
            var digits = m.Groups["int"].Value;
            var words = digits.Length > 15 ? string.Join(" ", Digits(digits)) : ToWords(long.Parse(digits, CultureInfo.InvariantCulture));
            if (m.Groups["frac"].Success && m.Groups["frac"].Value.Trim('0').Length > 0) words += " virgül " + Fraction(m.Groups["frac"].Value);
            if (m.Groups["sign"].Success) words = "eksi " + words;
            return m.Groups["unit"].Value.Replace(" ", "") switch
            {
                "°C" or "°" => words + " derece",
                "%" => "yüzde " + words,
                "km/s" or "km/sa" => words + " kilometre bölü saat",
                _ => words,
            };
        }

        static string Fraction(string frac)
        {
            var leadingZeros = frac.Length - frac.TrimStart('0').Length;
            var rest = frac.Substring(leadingZeros);
            var parts = new List<string>();
            for (var i = 0; i < leadingZeros; i++) parts.Add(Ones[0]);
            if (rest.Length > 0) parts.Add(rest.Length > 15 ? string.Join(" ", Digits(rest)) : ToWords(long.Parse(rest, CultureInfo.InvariantCulture)));
            return string.Join(" ", parts);
        }

        static IEnumerable<string> Digits(string digits)
        {
            foreach (var c in digits) yield return Ones[c - '0'];
        }

        // Turkish reads a clock time as two numbers: 15:05 → "on beş sıfır beş", 9:30 → "dokuz otuz", 14:00 → "on dört".
        static string TimeWords(int hour, int minute) =>
            minute == 0 ? ToWords(hour) : ToWords(hour) + " " + (minute < 10 ? Ones[0] + " " + Ones[minute] : ToWords(minute));
    }
}
