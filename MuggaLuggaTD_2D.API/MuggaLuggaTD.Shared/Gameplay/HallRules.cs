using System;
using System.Collections.Generic;
using System.Linq;
using Enums;
using MuggaLuggaTD.Shared.World;

namespace MuggaLuggaTD.Shared.Gameplay
{
    /// <summary>What a study teaches (bases §5.2). The numbers are stored on the piece: append, never renumber.</summary>
    public enum StudySubject
    {
        None = 0,
        Experience = 1,
        Luck = 2,
        ClassDamage = 3,
        AffinityDamage = 4,
        WorkersOutput = 5,
        BuildingCost = 6,
        Strength = 7
    }

    /// <summary>
    /// A hall as the map carries it (bases B9a), written by the server from the region's buildings beside <see cref="WorldRegionData.Works"/>:
    /// what the kingdom-wide rules need, and no more. A rival sees the same.
    /// </summary>
    [Serializable]
    public class HallStamp
    {
        public BuildKind Kind;

        /// <summary>A study's subject, and its class or affinity where the subject has one; 0 otherwise.</summary>
        public StudySubject Subject;
        public int Focus;

        /// <summary>As on <see cref="BuiltPiece"/>: the level from <see cref="LevelFromUtcTicks"/> on (a new hall stands at none before).</summary>
        public int Level = 1;
        public long LevelFromUtcTicks;

        /// <summary>When it was broken; 0 while whole.</summary>
        public long BrokenAtUtcTicks;
    }

    /// <summary>
    /// Halls (bases B9a, docs/design/bases.md §5.2-§5.3, Unity repo): the barracks, the storehouse and the study. What a study teaches
    /// reaches the whole kingdom while its holder keeps the land; only the best study of a subject counts. Numbers are first ones, to tune.
    /// </summary>
    public static class HallRules
    {
        /// <summary>Halls rise to this, the Keep's own top, but never above the Keep (<see cref="BuildingRules.RaiseRefuses"/>).</summary>
        public const int MostLevel = 5;

        /// <summary>Putting a hall up takes this; it does nothing until it stands.</summary>
        public static readonly TimeSpan PutUp = TimeSpan.FromMinutes(10);

        /// <summary>How long raising a hall to <paramref name="toLevel"/> takes: minutes early, hours at the top (§5).</summary>
        public static TimeSpan TimeToRaise(int toLevel) =>
            toLevel <= 2 ? TimeSpan.FromMinutes(30) : toLevel == 3 ? TimeSpan.FromHours(1) : toLevel == 4 ? TimeSpan.FromHours(3) : TimeSpan.FromHours(8);

        /// <summary>A study's subject changes for this share of what its level is worth ("changing it costs half").</summary>
        public const double TeachShare = 0.5;

        /// <summary>A storehouse makes mending in its region this much cheaper a level (-50% at V).</summary>
        public const double StorehouseMendPerLevel = 0.10;

        /// <summary>The barracks that count towards the hero limit, best first (§5.3: "your best five").</summary>
        public const int BarracksCounted = 5;

        /// <summary>Levels I to IV each make room for a hero; V brings no more room, only its soldiers (<see cref="SoldierRules"/>).</summary>
        public const int BarracksRoomLevels = 4;

        // ------------------------------------------------ the subjects

        /// <summary>The subjects, as the build tray lists them.</summary>
        public static readonly IReadOnlyList<StudySubject> Taught = new[]
        {
            StudySubject.WorkersOutput, StudySubject.BuildingCost, StudySubject.Experience, StudySubject.Luck,
            StudySubject.ClassDamage, StudySubject.AffinityDamage, StudySubject.Strength
        };

        public static bool IsTaught(StudySubject subject) => Taught.Contains(subject);

        /// <summary>Whether a subject is taught of one thing (a class, an affinity); the rest keep their focus at 0.</summary>
        public static bool HasFocus(StudySubject subject) => subject == StudySubject.ClassDamage || subject == StudySubject.AffinityDamage;

        /// <summary>
        /// The classes a study of class damage may be taught of. Their place here, from 1, is the number stored on the piece:
        /// append, never reorder.
        /// </summary>
        public static readonly IReadOnlyList<string> Classes = new[] { "Warrior", "Archer", "Mage", "Cleric" };

        private static readonly int[] ClassFocuses = Enumerable.Range(1, Classes.Count).ToArray();
        private static readonly int[] AffinityFocuses = Enum.GetValues(typeof(AffinityTypes)).Cast<AffinityTypes>().Select(a => (int)a).ToArray();
        private static readonly int[] NoFocus = { 0 };

        /// <summary>What a study of <paramref name="subject"/> may be taught of: classes from 1, <see cref="AffinityTypes"/> from 0 (Physical); 0 alone for the rest.</summary>
        public static IReadOnlyList<int> FocusesOf(StudySubject subject) =>
            subject == StudySubject.ClassDamage ? ClassFocuses : subject == StudySubject.AffinityDamage ? AffinityFocuses : NoFocus;

        /// <summary>Whether a study can be taught this: the subject is taught, and its focus is a class or affinity there is.</summary>
        public static bool IsTaught(StudySubject subject, int focus) => IsTaught(subject) && FocusesOf(subject).Contains(FocusOf(subject, focus));

        /// <summary>"Warrior", "Fire"; null for a subject without a focus, or one there is not.</summary>
        public static string FocusName(StudySubject subject, int focus) =>
            !HasFocus(subject) || !FocusesOf(subject).Contains(focus) ? null
            : subject == StudySubject.ClassDamage ? Classes[focus - 1] : ((AffinityTypes)focus).ToString();

        /// <summary>What a subject of one thing strengthens, "Warriors' damage" / "Fire damage"; any other subject's name.</summary>
        public static string NameOf(StudySubject subject, int focus) =>
            !(FocusName(subject, focus) is string of) ? NameOf(subject) : subject == StudySubject.ClassDamage ? of + "s' damage" : of + " damage";

        /// <summary>The focus a study of <paramref name="subject"/> keeps: <paramref name="focus"/>, or 0 for a subject without one.</summary>
        public static int FocusOf(StudySubject subject, int focus) => HasFocus(subject) ? focus : 0;

        public static string NameOf(StudySubject subject)
        {
            switch (subject)
            {
                case StudySubject.Experience: return "Experience for heroes";
                case StudySubject.Luck: return "Luck in level-up picks";
                case StudySubject.ClassDamage: return "Damage of one class";
                case StudySubject.AffinityDamage: return "Damage of one affinity";
                case StudySubject.WorkersOutput: return "Workers' output";
                case StudySubject.BuildingCost: return "Building and mending cost";
                case StudySubject.Strength: return "Strength of towers and walls";
                default: return "Nothing yet";
            }
        }

        /// <summary>What a study of this subject gives at <paramref name="level"/>, in percent (§5.2); a cost subject is a saving.</summary>
        public static int Percent(StudySubject subject, int level)
        {
            if (level <= 0) return 0;
            level = Math.Min(MostLevel, level);
            switch (subject)
            {
                case StudySubject.Experience:
                case StudySubject.Luck: return 4 * level;
                case StudySubject.ClassDamage:
                case StudySubject.AffinityDamage:
                case StudySubject.BuildingCost:
                case StudySubject.Strength: return 2 * level;
                case StudySubject.WorkersOutput: return 3 * level;
                default: return 0;
            }
        }

        /// <summary>"Workers' output +9%" / "Building and mending cost -6%" / "Warriors' damage +6%" / "Fire damage +6%".</summary>
        public static string Describe(StudySubject subject, int level, int focus = -1) =>
            subject == StudySubject.None ? NameOf(subject)
            : $"{NameOf(subject, focus)} {(subject == StudySubject.BuildingCost ? "-" : "+")}{Percent(subject, level)}%";

        // ------------------------------------------------ over time

        /// <summary>
        /// The level a hall stands at: none until it is up, then as any piece (<see cref="BuildingRules.LevelAt(int,long,DateTime)"/>).
        /// </summary>
        public static int LevelAt(int level, long levelFromUtcTicks, DateTime now) =>
            level <= 1 && levelFromUtcTicks > now.Ticks ? 0 : BuildingRules.LevelAt(level, levelFromUtcTicks, now);

        public static int LevelAt(HallStamp hall, DateTime now) => hall == null ? 0 : LevelAt(hall.Level, hall.LevelFromUtcTicks, now);

        /// <summary>Whether a hall's work is in hand: it was whole then, and up.</summary>
        private static int Working(HallStamp hall, DateTime at) =>
            hall.BrokenAtUtcTicks > 0 && hall.BrokenAtUtcTicks <= at.Ticks ? 0 : LevelAt(hall, at);

        /// <summary>The level a region's hall of <paramref name="kind"/> is at work at then: 0 with none, while broken, or still going up.</summary>
        public static int WorkingLevel(IEnumerable<HallStamp> halls, BuildKind kind, DateTime at) =>
            (halls ?? Enumerable.Empty<HallStamp>()).Where(h => h.Kind == kind).Select(h => Working(h, at)).DefaultIfEmpty(0).Max();

        /// <summary>The stamps for a region's pieces (only its halls).</summary>
        public static List<HallStamp> StampsOf(IEnumerable<BuiltPiece> pieces) =>
            (pieces ?? Enumerable.Empty<BuiltPiece>())
            .Where(p => BuildingRules.Of(p.Kind)?.IsHall == true)
            .OrderBy(p => p.Id)
            .Select(p => new HallStamp
            {
                Kind = p.Kind, Subject = p.Subject, Focus = p.Focus, Level = p.Level, LevelFromUtcTicks = p.LevelFromUtcTicks,
                BrokenAtUtcTicks = p.BrokenAtUtcTicks,
            })
            .ToList();

        /// <summary>The regions whose halls count for this player: land they hold that no horde holds.</summary>
        private static IEnumerable<WorldRegionData> Kingdom(string userId, IEnumerable<WorldRegionData> regions) =>
            string.IsNullOrEmpty(userId) || regions == null ? Enumerable.Empty<WorldRegionData>()
            : regions.Where(r => r != null && r.IsOwnedByPlayer(userId) && !HordeRules.IsOverrun(r) && r.Halls != null);

        /// <summary>
        /// The best level of a study of <paramref name="subject"/> (and <paramref name="focus"/>, for a subject that has one) the player
        /// has working at <paramref name="at"/>: up, whole, on land they hold. 0 with none (§5.2: "only the best study counts").
        /// </summary>
        public static int StudyLevel(string userId, IEnumerable<WorldRegionData> regions, StudySubject subject, DateTime at, int focus = 0) =>
            Kingdom(userId, regions).SelectMany(r => r.Halls)
                .Where(h => h.Kind == BuildKind.Study && h.Subject == subject && h.Focus == focus)
                .Select(h => Working(h, at)).DefaultIfEmpty(0).Max();

        /// <summary>The share building and mending costs less, 0 to 0.10 (the cost study).</summary>
        public static double CostDiscount(string userId, IEnumerable<WorldRegionData> regions, DateTime at) =>
            Percent(StudySubject.BuildingCost, StudyLevel(userId, regions, StudySubject.BuildingCost, at)) / 100.0;

        /// <summary>What the player's workers' output is multiplied by at <paramref name="at"/> (the workers' study; glimmer never).</summary>
        public static double OutputFactor(string userId, IEnumerable<WorldRegionData> regions, DateTime at) =>
            1.0 + Percent(StudySubject.WorkersOutput, StudyLevel(userId, regions, StudySubject.WorkersOutput, at)) / 100.0;

        /// <summary>How much stronger the player's towers and walls are at <paramref name="at"/>, in percent, wherever they stand (the strength study).</summary>
        public static int StrengthPercent(string userId, IEnumerable<WorldRegionData> regions, DateTime at) =>
            Percent(StudySubject.Strength, StudyLevel(userId, regions, StudySubject.Strength, at));

        /// <summary>The most any bill comes down by, whatever adds up.</summary>
        public const double MostDiscount = 0.9;

        /// <summary>The share mending in <paramref name="region"/> costs its holder less: their cost study and its storehouse together.</summary>
        public static double MendDiscount(string userId, IEnumerable<WorldRegionData> regions, WorldRegionData region, DateTime at) =>
            Math.Min(MostDiscount, CostDiscount(userId, regions, at) + StorehouseSaving(region, at));

        /// <summary>What a storehouse takes off mending at <paramref name="level"/>.</summary>
        public static double StorehouseSavingAt(int level) => StorehouseMendPerLevel * Math.Max(0, level);

        /// <summary>The share mending in this region costs less from its storehouse, 0 to 0.5.</summary>
        public static double StorehouseSaving(WorldRegionData region, DateTime at) =>
            StorehouseSavingAt(WorkingLevel(region?.Halls, BuildKind.Storehouse, at));

        /// <summary>
        /// The heroes the player's barracks make room for (§5.3): I to IV a hero each, the best five barracks, on land they hold
        /// that is not overrun. A barracks counts while broken ("level counts while it is broken"), not before it is up.
        /// </summary>
        public static int BarracksRoom(string userId, IEnumerable<WorldRegionData> regions, DateTime at) =>
            Kingdom(userId, regions).SelectMany(r => r.Halls).Where(h => h.Kind == BuildKind.Barracks)
                .Select(h => Math.Min(BarracksRoomLevels, LevelAt(h, at)))
                .OrderByDescending(l => l).Take(BarracksCounted).Sum();

        /// <summary>The room one barracks gives at <paramref name="level"/>.</summary>
        public static int RoomAt(int level) => Math.Max(0, Math.Min(BarracksRoomLevels, level));
    }
}
