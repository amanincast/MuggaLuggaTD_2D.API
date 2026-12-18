using System;
using System.Collections.Generic;
using System.Linq;
using Enums;
using MuggaLuggaTD.Shared.World;

namespace MuggaLuggaTD.Shared.Gameplay
{
    /// <summary>One class or affinity a run's studies strengthen, and by how much (percent).</summary>
    public class RunStudyFocus
    {
        /// <summary>The focus as a study stores it (<see cref="HallRules.FocusesOf"/>).</summary>
        public int Focus { get; set; }

        public int Percent { get; set; }
    }

    /// <summary>
    /// What the player's studies lend a run (bases B9b, docs/design/bases.md §5.2 and §8, Unity repo): the server's numbers, worked out
    /// when the run begins, stored on it and used when it is claimed, so a study gained or lost mid-fight changes nothing. The fight is
    /// sent the same. All in whole percent. Never for the delve, the Weekly Trial or co-op, whose boards rank every realm together (Mike, 2026-12-18).
    /// </summary>
    public class RunStudies
    {
        /// <summary>More experience for the heroes, after the gold is worked out.</summary>
        public int Experience { get; set; }

        /// <summary>How much likelier each better tier of a level-up card is.</summary>
        public int Luck { get; set; }

        public List<RunStudyFocus> Classes { get; set; } = new List<RunStudyFocus>();
        public List<RunStudyFocus> Affinities { get; set; } = new List<RunStudyFocus>();

        /// <summary>What the player's studies give at <paramref name="at"/>, the best of each subject and focus; null with none at work.</summary>
        public static RunStudies Of(string userId, IReadOnlyCollection<WorldRegionData> regions, DateTime at)
        {
            int Percent(StudySubject subject, int focus = 0) =>
                HallRules.Percent(subject, HallRules.StudyLevel(userId, regions, subject, at, focus));
            List<RunStudyFocus> Focused(StudySubject subject) =>
                HallRules.FocusesOf(subject).Select(f => new RunStudyFocus { Focus = f, Percent = Percent(subject, f) }).Where(f => f.Percent > 0).ToList();

            var studies = new RunStudies
            {
                Experience = Percent(StudySubject.Experience),
                Luck = Percent(StudySubject.Luck),
                Classes = Focused(StudySubject.ClassDamage),
                Affinities = Focused(StudySubject.AffinityDamage),
            };
            return studies.Any() ? studies : null;
        }

        /// <summary>Whether there is anything in it.</summary>
        public bool Any() => Experience > 0 || Luck > 0 || Classes?.Count > 0 || Affinities?.Count > 0;

        /// <summary>Experience raised by <paramref name="percent"/>: called once the gold and points it would have made are settled.</summary>
        public static long Lift(long experience, int percent) =>
            percent <= 0 || experience <= 0 ? experience : (long)Math.Round(experience * (1 + percent / 100.0));

        /// <summary>What a hero of this class's blows are multiplied by.</summary>
        public float ClassFactor(string className)
        {
            if (string.IsNullOrEmpty(className)) return 1f;
            foreach (var one in Classes ?? new List<RunStudyFocus>())
                if (string.Equals(HallRules.FocusName(StudySubject.ClassDamage, one.Focus), className, StringComparison.OrdinalIgnoreCase))
                    return 1f + one.Percent / 100f;
            return 1f;
        }

        /// <summary>What damage of this affinity is multiplied by.</summary>
        public float AffinityFactor(AffinityTypes affinity)
        {
            foreach (var one in Affinities ?? new List<RunStudyFocus>())
                if (one.Focus == (int)affinity) return 1f + one.Percent / 100f;
            return 1f;
        }

        /// <summary>Each study at work in words, "Experience for heroes +12%".</summary>
        public IEnumerable<string> Lines()
        {
            if (Experience > 0) yield return $"{HallRules.NameOf(StudySubject.Experience)} +{Experience}%";
            if (Luck > 0) yield return $"{HallRules.NameOf(StudySubject.Luck)} +{Luck}%";
            foreach (var one in Classes ?? new List<RunStudyFocus>())
                yield return $"{HallRules.FocusName(StudySubject.ClassDamage, one.Focus)}s' damage +{one.Percent}%";
            foreach (var one in Affinities ?? new List<RunStudyFocus>())
                yield return $"{HallRules.FocusName(StudySubject.AffinityDamage, one.Focus)} damage +{one.Percent}%";
        }
    }
}
