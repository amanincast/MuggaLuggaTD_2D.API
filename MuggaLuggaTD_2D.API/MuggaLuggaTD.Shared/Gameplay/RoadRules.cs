using System;
using System.Collections.Generic;
using System.Linq;
using MuggaLuggaTD.Shared.World;

namespace MuggaLuggaTD.Shared.Gameplay
{
    /// <summary>
    /// The long road (docs/design/long-road.md, Unity repo): the season's goals after the Guided Path's four chapters, each
    /// ending at a boss. Beside <see cref="GuidedPathRules"/> and never inside its <see cref="GuidedPathRules.Steps"/>: "the path
    /// is done" means no step of that list is left, and everyone who finished it would be unfinished again.
    ///
    /// <para>A step is done when it is recorded, or when the realm shows it (<see cref="Derived"/>). None is the client's word.
    /// The road begins once the path's chest is open, and what was done early counts when its turn comes.</para>
    /// </summary>
    public static class RoadRules
    {
        // Chapter 5: Hold your ground.
        public const string Land = "r-land", Fortify = "r-fortify", Patrol = "r-patrol";
        /// <summary>In a bases realm, in place of <see cref="Fortify"/>: a farm and a timber stand founded (a mine still counts), and a wall and a tower built in one region (<see cref="BuildingSteps"/>).</summary>
        public const string Found = "r-found", Walls = "r-walls";
        /// <summary>The Warlord of the Marches: recorded with the win, never read from the realm.</summary>
        public const string Marches = "r-marches";

        // Chapter 6: Into the deep.
        /// <summary>The Deep Envoy found: read from the Earth Kingdom being open, not from her quest, which not everyone was given.</summary>
        public const string Envoy = "r-envoy";
        public const string Through = "r-through", DepthFive = "r-depth5";
        /// <summary>A geode cracked: recorded with the crack, which leaves nothing else behind.</summary>
        public const string Geode = "r-geode";
        public const string Foreman = "r-foreman";

        // Chapter 7: The sky tears. Wins at a Great Rift of land hard enough to count (RiftRules.GreatLeastTier).
        public const string Breach = "r-breach", Hollow = "r-hollow", Heart = "r-heart";

        // Chapter 8: Down to the roots.
        public const string Matriarch = "r-matriarch", Gem = "r-gem", Champion = "r-champion";

        // Chapter 9: The world beyond. Both regions of each of the road's tiers, freed once this season.
        public const string Beyond = "r-beyond", TierFive = "r-tier5", TierSix = "r-tier6", TierSeven = "r-tier7";

        // Chapter 10: The Sovereign Beyond. Its fall counts for who did it any damage.
        public const string Stand = "r-stand", Share = "r-share", Fall = "r-fall";

        public const int FirstChapter = 5;

        /// <summary>The road's chapters' names, from <see cref="FirstChapter"/>.</summary>
        public static readonly IReadOnlyList<string> Chapters = new[]
        {
            "Hold your ground", "Into the deep", "The sky tears", "Down to the roots", "The world beyond",
            "The Sovereign Beyond"
        };

        public static int LastChapter => FirstChapter + Chapters.Count - 1;

        /// <summary>
        /// Every step there is, in order, with its chapter. A chapter's last is its boss. No realm asks for all of them:
        /// <see cref="StepsIn"/> is the road one realm walks.
        /// </summary>
        public static readonly IReadOnlyList<(string Key, int Chapter)> Steps = new[]
        {
            (Land, 5), (Fortify, 5), (Found, 5), (Walls, 5), (Patrol, 5), (Marches, 5),
            (Envoy, 6), (Through, 6), (DepthFive, 6), (Geode, 6), (Foreman, 6),
            (Breach, 7), (Hollow, 7), (Heart, 7),
            (Matriarch, 8), (Gem, 8), (Champion, 8),
            (Beyond, 9), (TierFive, 9), (TierSix, 9), (TierSeven, 9),
            (Stand, 10), (Share, 10), (Fall, 10),
        };

        /// <summary>The regions <see cref="Land"/> asks for, the seat among them.</summary>
        public const int LandNeeded = 3;

        /// <summary>The depths chapters 6 and 8 ask for. Each but the first is the boss that ends a stratum (<see cref="DelveRules.IsStratumBoss"/>).</summary>
        public const int DepthFiveAt = 5, ForemanAt = 10, MatriarchAt = 20, ChampionAt = 30;

        /// <summary>What <see cref="Share"/> asks for in one waking: half a good attempt.</summary>
        public const long ShareNeeded = SovereignRules.GoodAttempt / 2;

        /// <summary>
        /// The one chapter that may be passed over, as it locks nothing (§4.2): from the first deed of the next one the bar goes on there,
        /// and comes back to it when nothing else is left. It pays whenever it is done.
        /// </summary>
        public const int PassedOver = 8;

        /// <summary>The road as a realm walks it: one of bases founds and builds where today's fortifies.</summary>
        public static IEnumerable<(string Key, int Chapter)> StepsIn(bool bases) =>
            Steps.Where(s => bases ? s.Key != Fortify : s.Key != Found && s.Key != Walls);

        public static bool IsStep(string key) => key != null && Steps.Any(s => s.Key == key);

        public static int ChapterOf(string key) => Steps.FirstOrDefault(s => s.Key == key).Chapter;

        public static IEnumerable<string> StepsOf(int chapter, bool bases) => StepsIn(bases).Where(s => s.Chapter == chapter).Select(s => s.Key);

        /// <summary>
        /// The steps what is built in one region shows done: <see cref="Found"/> and <see cref="Walls"/>. Broken pieces count, as they
        /// were built. The server keeps them with the order (<c>RegionBuildService</c>): walls are on no map. A farm in one region and a
        /// timber stand in another count too, read from the map (<see cref="HasFounded"/>).
        /// <para>The step asked for a mine until 2.63.0 (goods flow: a mine makes no timber, which nearly everything is built of). A mine
        /// still counts beside the farm, so nobody who founded one goes back a step.</para>
        /// </summary>
        public static List<string> BuildingSteps(IEnumerable<BuiltPiece> pieces)
        {
            bool farm = false, second = false, wall = false, tower = false;
            foreach (var piece in pieces ?? Enumerable.Empty<BuiltPiece>())
            {
                farm |= piece.Kind == BuildKind.Farm;
                second |= IsSecondWork(piece.Kind);
                var group = BuildingRules.Of(piece.Kind)?.Group;
                wall |= group == BuildGroup.Wall;
                tower |= group == BuildGroup.Tower;
            }
            var steps = new List<string>();
            if (farm && second) steps.Add(Found);
            if (wall && tower) steps.Add(Walls);
            return steps;
        }

        /// <summary>The work the step asks for beside the farm.</summary>
        public const BuildKind SecondWork = BuildKind.TimberStand;

        /// <summary>Whether a kind counts as the step's second work: <see cref="SecondWork"/>, or a mine founded while the step asked for one.</summary>
        public static bool IsSecondWork(BuildKind kind) => kind == SecondWork || kind == BuildKind.Mine;

        /// <summary>Whether the player has both a farm and a timber stand (or a mine), on any land they hold, as the map shows it.</summary>
        public static bool HasFounded(string userId, IReadOnlyCollection<WorldRegionData> regions) =>
            HasFounded(userId, regions, BuildKind.Farm)
            && (HasFounded(userId, regions, SecondWork) || HasFounded(userId, regions, BuildKind.Mine));

        /// <summary>Whether the player has a work of this kind on land they hold.</summary>
        public static bool HasFounded(string userId, IEnumerable<WorldRegionData> regions, BuildKind kind) =>
            !string.IsNullOrEmpty(userId) && regions != null
            && regions.Any(r => r != null && r.IsOwnedByPlayer(userId) && r.Works?.Any(w => w.Kind == kind) == true);

        /// <summary>What a reader knows of the season. Anything it does not know stays empty.</summary>
        public sealed class Facts
        {
            /// <summary>
            /// The regions that count: the seat, every one held this season, and every one shared in cleansing. Land lost since
            /// still counts, so nobody in a crowded realm is stuck for want of any left to claim.
            /// </summary>
            public HashSet<string> Land = new HashSet<string>(StringComparer.Ordinal);
            public bool Fortified;
            /// <summary>A farm and a timber stand (or a mine) on land held (<see cref="HasFounded"/>).</summary>
            public bool Founded;
            public bool Patrolled;
            public bool EarthOpen;
            public bool CompanyInEarth;
            /// <summary>The delve's deepest checkpoint this season.</summary>
            public int Deepest;
            /// <summary>The places won at a Great Rift this season, 0 to <see cref="RiftRules.HeartIndex"/>.</summary>
            public HashSet<int> GreatWins = new HashSet<int>();
            public bool GemSet;
            /// <summary>A company in the Riftborn's world, or any region of the player's road begun.</summary>
            public bool WentBeyond;
            /// <summary>The road's regions freed once this season: bit n-1 is region n (<see cref="RiftbornWorldRules.IsRegionOpen"/>'s mask).</summary>
            public int RoadFreed;
            /// <summary>An attempt made at the Sovereign this season.</summary>
            public bool StoodAgainst;
            /// <summary>The most done to it in one waking.</summary>
            public long SovereignBest;
            /// <summary>A waking the player hurt has fallen.</summary>
            public bool SovereignFell;
        }

        /// <summary>The steps the realm shows done.</summary>
        public static HashSet<string> Derived(Facts f)
        {
            var done = new HashSet<string>(StringComparer.Ordinal);
            if (f == null) return done;

            if (f.Land != null && f.Land.Count >= LandNeeded) done.Add(Land);
            if (f.Fortified) done.Add(Fortify);
            if (f.Founded) done.Add(Found);
            if (f.Patrolled) done.Add(Patrol);

            if (f.EarthOpen) done.Add(Envoy);
            if (f.CompanyInEarth || f.Deepest > 0) done.Add(Through);
            if (f.Deepest >= DepthFiveAt) done.Add(DepthFive);
            if (f.Deepest >= ForemanAt) done.Add(Foreman);
            if (f.Deepest >= MatriarchAt) done.Add(Matriarch);
            if (f.Deepest >= ChampionAt) done.Add(Champion);

            if (f.GreatWins != null)
            {
                if (f.GreatWins.Contains(0)) done.Add(Breach);
                if (f.GreatWins.Contains(1)) done.Add(Hollow);
                if (f.GreatWins.Contains(RiftRules.HeartIndex)) done.Add(Heart);
            }
            if (f.GemSet) done.Add(Gem);

            if (f.WentBeyond || f.RoadFreed != 0) done.Add(Beyond);
            if (TierFreed(f.RoadFreed, 5)) done.Add(TierFive);
            if (TierFreed(f.RoadFreed, 6)) done.Add(TierSix);
            if (TierFreed(f.RoadFreed, 7)) done.Add(TierSeven);
            if (f.StoodAgainst) done.Add(Stand);
            if (f.SovereignBest >= ShareNeeded) done.Add(Share);
            if (f.SovereignFell) done.Add(Fall);
            return done;
        }

        /// <summary>Whether every region of a tier of the player's road has been freed once.</summary>
        public static bool TierFreed(int freedRegions, int tier) =>
            Enumerable.Range(1, RiftbornWorldRules.RegionsPerRoad).Where(n => RiftbornWorldRules.TierOf(n) == tier)
                .All(n => (freedRegions & (1 << (n - 1))) != 0);

        /// <summary>Every step done: those recorded and those the realm shows.</summary>
        public static HashSet<string> Done(IEnumerable<string> recorded, Facts facts)
        {
            var done = Derived(facts);
            foreach (var key in recorded ?? Enumerable.Empty<string>())
                if (IsStep(key)) done.Add(key);
            return done;
        }

        /// <summary>
        /// The current step: the first not done, in order, but for a chapter passed over (<see cref="PassedOver"/>), which comes last; null
        /// when there is no more road.
        /// </summary>
        /// <param name="bases">Whether the realm is one of bases (<see cref="StepsIn"/>).</param>
        public static string Current(ICollection<string> done, bool bases) =>
            StepsIn(bases).Where(s => done == null || !done.Contains(s.Key))
                .OrderBy(s => s.Chapter == PassedOver && IsPassedOver(done) ? 1 : 0).Select(s => s.Key).FirstOrDefault();

        /// <summary>Whether a deed of the chapter after <see cref="PassedOver"/> is done, so that one no longer holds the bar.</summary>
        public static bool IsPassedOver(ICollection<string> done) =>
            done != null && Steps.Any(s => s.Chapter == PassedOver + 1 && done.Contains(s.Key));

        /// <summary>
        /// Whether a chapter is done, by either kind of realm's steps. It need not be told which: chapter 5's last step, the Warlord, can
        /// be fought only once <see cref="Current"/> says every step before him in that realm is done.
        /// </summary>
        public static bool ChapterDone(int chapter, ICollection<string> done) =>
            done != null && (AllDone(chapter, done, bases: false) || AllDone(chapter, done, bases: true));

        private static bool AllDone(int chapter, ICollection<string> done, bool bases) =>
            StepsOf(chapter, bases).Any() && StepsOf(chapter, bases).All(done.Contains);

        /// <summary>
        /// The furthest chapter finished with none unfinished before it, the path's four included: 0 to <see cref="LastChapter"/>. The one
        /// that may be passed over holds nobody back once the chapter after it is done: ask <see cref="Closed"/> for a chapter's own state.
        /// </summary>
        public static int Finished(ICollection<string> pathDone, ICollection<string> roadDone)
        {
            int finished = 0;
            while (finished < GuidedPathRules.Chapters.Count && GuidedPathRules.ChapterDone(finished + 1, pathDone)) finished++;
            if (finished < GuidedPathRules.Chapters.Count) return finished;
            while (finished < LastChapter && (ChapterDone(finished + 1, roadDone)
                                              || finished + 1 == PassedOver && ChapterDone(PassedOver + 1, roadDone))) finished++;
            return finished;
        }

        /// <summary>Whether a chapter is itself done, with none before it holding it back: when it pays, and is stamped.</summary>
        public static bool Closed(int chapter, ICollection<string> pathDone, ICollection<string> roadDone) =>
            chapter >= 1 && chapter <= Finished(pathDone, roadDone) && (chapter != PassedOver || ChapterDone(chapter, roadDone));

        /// <summary>
        /// The furthest chapter whose lessons were learned: <see cref="Finished"/>, but short of one passed over until it is done, so next
        /// season still explains it. Those after it teach nothing.
        /// </summary>
        public static int Learned(ICollection<string> pathDone, ICollection<string> roadDone)
        {
            int finished = Finished(pathDone, roadDone);
            return finished >= PassedOver && !ChapterDone(PassedOver, roadDone) ? PassedOver - 1 : finished;
        }

        /// <summary>A step's count for the bar ("Win three regions · 2 / 3"), or (0, 0) when it has none.</summary>
        public static (int Count, int Of) Progress(string key, int land) =>
            key == Land ? (Math.Min(LandNeeded, Math.Max(0, land)), LandNeeded) : (0, 0);

        // -----------------------------------------------------------------
        // The record: the steps, and what else is kept with them
        // -----------------------------------------------------------------

        private const string LandPrefix = "land:";

        /// <summary>The key that keeps a region counted once it is lost or grown wild again (never a step).</summary>
        public static string LandKey(string regionId) => LandPrefix + regionId;

        /// <summary>The regions a record keeps (<see cref="LandKey"/>).</summary>
        public static IEnumerable<string> LandIn(IEnumerable<string> recorded) =>
            (recorded ?? Enumerable.Empty<string>()).Where(k => k.StartsWith(LandPrefix, StringComparison.Ordinal))
            .Select(k => k.Substring(LandPrefix.Length));

        /// <summary>The key written once a chapter's reward is granted (never a step).</summary>
        public static string RewardKey(int chapter) => RewardPrefix + chapter;

        private const string RewardPrefix = "r-reward";

        public static bool IsRewardKey(string key) => key != null && key.StartsWith(RewardPrefix, StringComparison.Ordinal);

        // -----------------------------------------------------------------
        // What each chapter pays, once, chosen to help with the next
        // -----------------------------------------------------------------

        /// <summary>The chapters paid on being finished. Chapter 5's is granted with the Marches' win.</summary>
        public static readonly IReadOnlyList<int> RewardedChapters = new[] { 6, 7, 8 };

        public const int ChapterSixGlimmer = 10;
        /// <summary>Chapter 7's Dark power: one Heart empowered to this level (<see cref="RiftEmpowerRules.Cost"/>).</summary>
        public const int ChapterSevenEmpower = 3;
        public const int ChapterEightShards = 3;

        /// <summary>What a chapter of <see cref="RewardedChapters"/> pays; empty for any other.</summary>
        public static List<MaterialGrant> Reward(int chapter)
        {
            switch (chapter)
            {
                case 6: return new List<MaterialGrant> { Grant(GlimmerRules.Name, ChapterSixGlimmer) };
                case 7:
                    int power = RiftEmpowerRules.Cost(ChapterSevenEmpower);
                    return new List<MaterialGrant>
                    {
                        Grant(RiftEmpowerRules.MajorCrystal, power / RiftEmpowerRules.MajorPower),
                        Grant(RiftEmpowerRules.MinorCrystal, power % RiftEmpowerRules.MajorPower),
                    };
                case 8: return new List<MaterialGrant> { Grant(GemRules.DeepGeode, 1), Grant(RiftLoot.ShardName, ChapterEightShards) };
                default: return new List<MaterialGrant>();
            }
        }

        private static MaterialGrant Grant(string name, int quantity) => new MaterialGrant { MaterialName = name, Quantity = quantity };

        // -----------------------------------------------------------------
        // The title (§5.3, chapter X): beside the name in that realm's standings for the rest of the season and all of the next.
        // -----------------------------------------------------------------

        /// <summary>The chapter whose end earns the title: X, the Sovereign Beyond.</summary>
        public const int HeraldChapter = 10;

        public const string HeraldTitle = "Herald of the Long Road";

        /// <summary>
        /// The title beside a player's name in a realm's standings, or null: chapter X finished this season there, or in the
        /// season before it.
        /// </summary>
        public static string TitleFor(int finishedThisSeason, int? finishedLastSeason) =>
            finishedThisSeason >= HeraldChapter || (finishedLastSeason ?? 0) >= HeraldChapter ? HeraldTitle : null;


        // -----------------------------------------------------------------
        // What is hidden until its chapter (§6). The client's alone: the server refuses nothing for it.
        // -----------------------------------------------------------------

        public const string Fairs = "fairs", RealmGoal = "realm-goal", Champions = "champions", Escorts = "escorts", Boards = "boards",
            Fortifying = "fortify", LesserRifts = "lesser-rifts", Earth = "earth", GreatRifts = "great-rifts", WeeklyTrial = "trial",
            RiftbornGate = "riftborn-gate", Empowering = "empower", RiftTouched = "rift-touched";

        /// <summary>Each thing and the chapter that shows it, on being reached. Anything not listed is never hidden by the road.</summary>
        public static readonly IReadOnlyDictionary<string, int> ShownFrom = new Dictionary<string, int>
        {
            [Fairs] = 4, [RealmGoal] = 4,
            [Champions] = 5, [Escorts] = 5, [Boards] = 5, [Fortifying] = 5,
            [LesserRifts] = 6, [Earth] = 6,
            [GreatRifts] = 7, [WeeklyTrial] = 7, [RiftbornGate] = 7,
            [Empowering] = 8, [RiftTouched] = 8,
        };

        /// <summary>
        /// Whether a thing is still off the screen: its chapter not reached, in this season or by the chapters
        /// <paramref name="finishedBefore"/> it. <paramref name="keepsAll"/>: a player from before the road, from whom nothing
        /// they use is taken away. What a player owns, or is in danger from, is shown whatever this says.
        /// </summary>
        public static bool IsHidden(string thing, int finished, int finishedBefore, bool keepsAll) =>
            !keepsAll && thing != null && ShownFrom.TryGetValue(thing, out int chapter)
            && Math.Max(finished, finishedBefore) + 1 < chapter;
    }
}
