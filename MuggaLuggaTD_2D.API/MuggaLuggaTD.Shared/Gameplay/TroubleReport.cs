using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using MuggaLuggaTD.Shared.World;

namespace MuggaLuggaTD.Shared.Gameplay
{
    /// <summary>
    /// What <see cref="LetterKind.TroubleReport"/> tells (bases B8a, docs/design/bases.md §4.1, Unity repo: "one report, not a letter each").
    /// One copy of how its detail is written and read. A letter's detail holds <see cref="MostLength"/> characters, so the lists are cut
    /// from their ends, the standing first; the counts are always whole.
    /// </summary>
    public sealed class TroubleReport
    {
        public const int MostLength = 200;
        private const int MostName = 24;

        /// <summary>The owner was there: it tells of one thing that broke, not of an absence.</summary>
        public bool Watched;

        public int Came, AtTheWalls, Standing;
        public long Gold, Goods;

        /// <summary>How many each company beat.</summary>
        public List<(string Company, int Count)> Beaten = new List<(string, int)>();

        public List<(string RegionId, BuildKind Kind)> Broken = new List<(string, BuildKind)>();

        /// <summary>What still stands: up to what fits; <see cref="Standing"/> counts them all.</summary>
        public List<(TroubleKind Kind, string SiteId)> Places = new List<(TroubleKind, string)>();

        /// <summary>The factions whose raids were among what came (bases B11b), each once.</summary>
        public List<FactionId> Raiders = new List<FactionId>();

        public string Write()
        {
            var places = Places.ToList();
            var beaten = Beaten.ToList();
            while (true)
            {
                string text = string.Format(CultureInfo.InvariantCulture, "{0};{1};{2};{3};{4};{5};{6};{7};{8};{9}",
                    Watched ? 1 : 0, Came, AtTheWalls, Standing, Gold, Goods,
                    string.Join("|", beaten.Select(b => b.Count.ToString(CultureInfo.InvariantCulture) + "," + Name(b.Company))),
                    string.Join("|", Broken.Select(b => ((int)b.Kind).ToString(CultureInfo.InvariantCulture) + "," + b.RegionId)),
                    string.Join("|", places.Select(p => ((int)p.Kind).ToString(CultureInfo.InvariantCulture) + "," + p.SiteId)),
                    string.Join("|", Raiders.Select(f => ((int)f).ToString(CultureInfo.InvariantCulture))));
                if (text.Length <= MostLength) return text;
                if (places.Count > 0) places.RemoveAt(places.Count - 1);
                else if (beaten.Count > 0) beaten.RemoveAt(beaten.Count - 1);
                else return text.Substring(0, MostLength);
            }
        }

        /// <summary>The report a letter's detail tells, or null when it can't be read.</summary>
        public static TroubleReport Read(string detail)
        {
            var parts = (detail ?? string.Empty).Split(';');
            if (parts.Length < 9) return null;
            var report = new TroubleReport
            {
                Watched = parts[0] == "1", Came = (int)Number(parts[1]), AtTheWalls = (int)Number(parts[2]), Standing = (int)Number(parts[3]),
                Gold = Number(parts[4]), Goods = Number(parts[5])
            };
            foreach (var (number, text) in Pairs(parts[6])) report.Beaten.Add((text, number));
            foreach (var (number, text) in Pairs(parts[7])) report.Broken.Add((text, (BuildKind)number));
            foreach (var (number, text) in Pairs(parts[8])) report.Places.Add(((TroubleKind)number, text));
            // A letter from before factions raided as trouble has no tenth part.
            if (parts.Length > 9) report.Raiders = parts[9].Split(new[] { '|' }, StringSplitOptions.RemoveEmptyEntries).Select(f => (FactionId)Number(f)).ToList();
            return report;
        }

        private static long Number(string text) =>
            long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out long value) ? value : 0;

        private static IEnumerable<(int Number, string Text)> Pairs(string list)
        {
            foreach (var pair in list.Split(new[] { '|' }, StringSplitOptions.RemoveEmptyEntries))
            {
                int comma = pair.IndexOf(',');
                if (comma > 0) yield return ((int)Number(pair.Substring(0, comma)), pair.Substring(comma + 1));
            }
        }

        /// <summary>A company's name without what the detail is cut by.</summary>
        private static string Name(string company)
        {
            var clean = new string((company ?? string.Empty).Select(c => c == ';' || c == '|' ? ' ' : c).ToArray()).Trim();
            return clean.Length <= MostName ? clean : clean.Substring(0, MostName).TrimEnd();
        }
    }
}
