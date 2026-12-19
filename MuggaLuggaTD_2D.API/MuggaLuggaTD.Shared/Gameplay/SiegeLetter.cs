using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace MuggaLuggaTD.Shared.Gameplay
{
    /// <summary>
    /// What the letters of a siege between players say by themselves (bases B10b): <see cref="LetterKind.SiegeResultOnYou"/> and
    /// <see cref="LetterKind.YourSiegeResult"/>, whose subject is the siege. One copy of how the detail is written and read. The full report is read from
    /// the siege, which goes at the season's end while the letter stays, so the letter must make sense alone. It starts with the outcome, as those of the
    /// older sieges do: "{outcome}|{good}:{count},...|{company},...".
    /// </summary>
    public sealed class SiegeLetter
    {
        public const string Won = "won", Lost = "lost", Held = "held", Failed = "failed";

        /// <summary>The third part of a <see cref="LetterKind.GuardDriven"/> letter, for a company that only hunted in the land that fell.</summary>
        public const string Unhurt = "unhurt";

        /// <summary>A letter's detail holds no more.</summary>
        public const int MostLength = 200;

        public string Outcome = string.Empty;

        /// <summary>The goods given back for what stood there.</summary>
        public List<(string Good, int Quantity)> Returned = new List<(string, int)>();

        /// <summary>The loser's companies that walked off unhurt; as many as fit.</summary>
        public List<string> Walked = new List<string>();

        public static string Write(string outcome, IReadOnlyDictionary<string, int> returned, IEnumerable<string> walked)
        {
            var names = (walked ?? Enumerable.Empty<string>()).Select(Plain).Where(n => n.Length > 0).ToList();
            string goods = string.Join(",", (returned ?? new Dictionary<string, int>())
                .OrderByDescending(g => g.Value).ThenBy(g => g.Key, StringComparer.Ordinal)
                .Select(g => g.Key + ":" + g.Value.ToString(CultureInfo.InvariantCulture)));
            while (true)
            {
                string text = goods.Length == 0 && names.Count == 0 ? outcome : $"{outcome}|{goods}|{string.Join(",", names)}";
                if (text.Length <= MostLength || names.Count == 0) return text;
                names.RemoveAt(names.Count - 1);
            }
        }

        public static SiegeLetter Read(string detail)
        {
            var parts = (detail ?? string.Empty).Split('|');
            var letter = new SiegeLetter { Outcome = parts[0] };
            if (parts.Length > 1)
                foreach (var pair in parts[1].Split(','))
                {
                    int colon = pair.IndexOf(':');
                    if (colon > 0 && int.TryParse(pair.Substring(colon + 1), NumberStyles.Integer, CultureInfo.InvariantCulture, out int count))
                        letter.Returned.Add((pair.Substring(0, colon), count));
                }
            if (parts.Length > 2) letter.Walked = parts[2].Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries).ToList();
            return letter;
        }

        private static string Plain(string name) => (name ?? string.Empty).Replace('|', ' ').Replace(',', ' ').Trim();
    }
}
