using System;
using System.Collections.Generic;
using UnityEngine;

namespace VoiceAgent
{
    public enum Lang { Ko, En, Ar, Tr }

    /// <summary>The language a text is written in: Hangul → Korean, Arabic letters → Arabic, the letters only Turkish writes (ğ ı İ ş,
    /// <see cref="TurkishText.HasTurkishLetters"/>) → Turkish, anything else → English.</summary>
    public static class LangDetect
    {
        public static Lang Of(string text)
        {
            foreach (var c in text ?? string.Empty)
            {
                if (c >= '가' && c <= '힣') return Lang.Ko;
                if (ArabicText.IsArabicLetter(c)) return Lang.Ar;
            }
            return TurkishText.HasTurkishLetters(text) ? Lang.Tr : Lang.En;
        }
    }

    [Serializable]
    public sealed class Command
    {
        public string id, icon, color, label, reply, label_ko, reply_ko, label_ar, reply_ar, label_tr, reply_tr;
        public string[] options;

        public string Label(Lang lang) => lang switch
        {
            Lang.Ko when !string.IsNullOrEmpty(label_ko) => label_ko,
            Lang.Ar when !string.IsNullOrEmpty(label_ar) => label_ar,
            Lang.Tr when !string.IsNullOrEmpty(label_tr) => label_tr,
            _ => label,
        };

        /// <summary>The reply template in <paramref name="lang"/>, falling back to English; empty when another component answers.</summary>
        public string Reply(Lang lang) => lang switch
        {
            Lang.Ko when !string.IsNullOrEmpty(reply_ko) => reply_ko,
            Lang.Ar when !string.IsNullOrEmpty(reply_ar) => reply_ar,
            Lang.Tr when !string.IsNullOrEmpty(reply_tr) => reply_tr,
            _ => reply,
        };
        public Color Tint => ColorUtility.TryParseHtmlString(color, out var c) ? c : Color.gray;
    }

    /// <summary>The command set (Resources/Commands.json), shared with the trainer; order = Decision AI option order.</summary>
    public sealed class CommandCatalog
    {
        [Serializable]
        sealed class File
        {
            public Command[] commands;
        }

        public const string Chat = "chat";
        public const string WebSearch = "web_search";
        public const string IntroduceSelf = "introduce_self";

        readonly Dictionary<string, int> m_Index = new();

        public IReadOnlyList<Command> Commands { get; }

        public CommandCatalog(string json)
        {
            Commands = JsonUtility.FromJson<File>(json).commands;
            for (var i = 0; i < Commands.Count; i++) m_Index[Commands[i].id] = i;
        }

        public static CommandCatalog Load() => new(Resources.Load<TextAsset>("Commands").text);

        public int IndexOf(string id) => m_Index.TryGetValue(id, out var i) ? i : -1;
        public Command this[string id] => Commands[m_Index[id]];
        public int Count => Commands.Count;
    }

    /// <summary>One ranked command for the suggestion chips.</summary>
    public readonly struct RankedCommand
    {
        public readonly Command Command;
        public readonly float Probability;

        public RankedCommand(Command command, float probability)
        {
            Command = command;
            Probability = probability;
        }
    }

    public static class Ranking
    {
        public static List<RankedCommand> Top(CommandCatalog catalog, float[] probs, int count)
        {
            var order = new List<int>(probs.Length);
            for (var i = 0; i < probs.Length; i++) order.Add(i);
            order.Sort((a, b) => probs[b].CompareTo(probs[a]));
            var top = new List<RankedCommand>(count);
            for (var i = 0; i < Math.Min(count, order.Count); i++) top.Add(new RankedCommand(catalog.Commands[order[i]], probs[order[i]]));
            return top;
        }
    }
}
