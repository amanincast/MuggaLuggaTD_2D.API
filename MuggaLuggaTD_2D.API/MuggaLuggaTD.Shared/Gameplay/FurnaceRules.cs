using System;
using System.Collections.Generic;
using MuggaLuggaTD.Shared.World;

namespace MuggaLuggaTD.Shared.Gameplay
{
    /// <summary>
    /// What stands in a run of the Furnace (docs/systems/furnace.md, Unity repo), in the order the tray shows them. The Workshop's ranks are
    /// stored by number: append, never renumber.
    /// </summary>
    public enum FurnacePiece
    {
        WardStone = 0,
        Archer = 1,
        Mage = 2,
        Ballista = 3,
        Frost = 4,
        Wall = 5,
        Spikes = 6,

        /// <summary>A switch in Combat Debug, to be tried (D10).</summary>
        TarPit = 7,

        /// <summary>There from the start and never built; the Workshop raises it.</summary>
        GreatWard = 8
    }

    /// <summary>What comes in by one side of the field in a wave.</summary>
    public readonly struct FurnaceLane
    {
        public readonly CaravanSide Side;

        /// <summary>Husks that walk in as ash, and those that come already burning.</summary>
        public readonly int Husks, Aflame;

        public FurnaceLane(CaravanSide side, int husks, int aflame) { Side = side; Husks = husks; Aflame = aflame; }

        public int All => Husks + Aflame;
    }

    /// <summary>One wave: the same for everyone, whoever holds the line.</summary>
    public sealed class FurnaceWave
    {
        public int Number;
        public int Level;

        /// <summary>How many times its level's health and damage it has: 1 until the levels stop.</summary>
        public double Strength;

        public IReadOnlyList<FurnaceLane> Lanes;

        /// <summary>How many of its husks are elites. They hunt the heroes.</summary>
        public int Elites;
        public bool HasBoss;

        public int Husks { get { int all = 0; foreach (var lane in Lanes) all += lane.All; return all; } }
    }

    /// <summary>
    /// The Furnace's numbers: the field's seed, the waves, the clock, the points and the prices (docs/design/furnace.md §4, Unity repo).
    /// All of them are to be tuned. What a run is believed and paid is in the other half (FurnaceRules.Runs.cs).
    /// </summary>
    public static partial class FurnaceRules
    {
        // The field ------------------------------------------------------

        public const int FieldWidth = 72, FieldHeight = 44;

        /// <summary>The first cells of a lane, where nothing may be built.</summary>
        public const int MouthDepth = 4;

        /// <summary>The field of a realm's season: everyone in the realm holds the same one.</summary>
        public static int FieldSeed(string realm, int season) =>
            DeterministicRandom.ForSubject(Naming.Hash("furnace:" + realm), (ulong)Math.Max(0, season)).Next(int.MaxValue);

        // The waves ------------------------------------------------------

        public const int FirstLevel = 18, LastLevel = 40, WavesPerLevel = 2;

        /// <summary>From here a wave grows no bigger and no higher in level, only stronger.</summary>
        public const int LastGrowingWave = 45;

        /// <summary>What each wave past <see cref="LastGrowingWave"/> adds to health and damage, on top of the last.</summary>
        public const double GrowthPast = 0.06;

        public const int FirstHusks = 8, HusksPerWave = 2;

        /// <summary>The first wave in which some come already burning, and the most of a wave that does, in hundredths.</summary>
        public const int FirstAflameWave = 8, MostAflamePercent = 30;
        public const int FirstEliteWave = 5, WavesPerElite = 5;

        /// <summary>A boss, and a checkpoint, every this many waves.</summary>
        public const int BossEvery = 10;

        /// <summary>The most standing at once; what is left of a wave waits in its lane.</summary>
        public const int MostStanding = 150;

        /// <summary>One in this many ordinary husks hunts the heroes.</summary>
        public const int HunterEvery = CaravanRules.HunterEvery;

        public static int LevelOf(int wave) => Math.Min(LastLevel, FirstLevel + ((Math.Max(1, wave) - 1) / WavesPerLevel));

        public static double StrengthOf(int wave) => Math.Pow(1 + GrowthPast, Math.Max(0, wave - LastGrowingWave));

        public static int HusksIn(int wave) => FirstHusks + (HusksPerWave * (Math.Min(LastGrowingWave, Math.Max(1, wave)) - 1));

        public static int ElitesIn(int wave)
        {
            int grown = Math.Min(LastGrowingWave, wave);
            return grown < FirstEliteWave ? 0 : 1 + ((grown - FirstEliteWave) / WavesPerElite);
        }

        public static bool IsBossWave(int wave) => wave > 0 && wave % BossEvery == 0;

        /// <summary>The next wave with a boss, <paramref name="wave"/> itself included.</summary>
        public static int NextBoss(int wave) => ((Math.Max(1, wave) + BossEvery - 1) / BossEvery) * BossEvery;

        /// <summary>Wave <paramref name="number"/> (from 1) on the field of <paramref name="seed"/>.</summary>
        public static FurnaceWave Wave(int seed, int number)
        {
            number = Math.Max(1, number);
            var random = DeterministicRandom.ForSubject(Naming.Hash("furnace-wave:" + seed), (ulong)number);
            int grown = Math.Min(number, LastGrowingWave);

            int fewest = grown < 10 ? 1 : 2, most = grown < 4 ? 1 : grown < 10 ? 2 : grown < 20 ? 3 : 4;
            var sides = new List<CaravanSide> { CaravanSide.North, CaravanSide.East, CaravanSide.South, CaravanSide.West };
            random.Shuffle(sides);
            int count = random.Next(fewest, most + 1);
            sides = sides.GetRange(0, count);
            sides.Sort();

            int husks = HusksIn(number);
            int percent = grown < FirstAflameWave ? 0 : MostAflamePercent * (grown - FirstAflameWave + 1) / (LastGrowingWave - FirstAflameWave + 1);
            int aflame = husks * percent / 100;
            var lanes = new List<FurnaceLane>(count);
            for (int i = 0; i < count; i++)
            {
                int all = (husks / count) + (i < husks % count ? 1 : 0), burning = (aflame / count) + (i < aflame % count ? 1 : 0);
                lanes.Add(new FurnaceLane(sides[i], all - burning, burning));
            }

            return new FurnaceWave
            {
                Number = number,
                Level = LevelOf(number),
                Strength = StrengthOf(number),
                Lanes = lanes,
                Elites = ElitesIn(number),
                HasBoss = IsBossWave(number),
            };
        }

        /// <summary>Every foe of a wave, its boss counted.</summary>
        public static int FoesIn(int wave) => HusksIn(wave) + (IsBossWave(wave) ? 1 : 0);

        // The clock ------------------------------------------------------

        /// <summary>How long after each husk a lane sends its next.</summary>
        public const double LaneSendsEvery = 0.3;

        public const double SetupSeconds = 45, CheckpointSetupSeconds = 90;

        /// <summary>How long a run whose first wave is this one has to set up.</summary>
        public static double SetupFor(int firstWave) => firstWave > 1 ? CheckpointSetupSeconds : SetupSeconds;

        /// <summary>The next wave comes this long after the field is clear, or this long after the last one began.</summary>
        public const double LullSeconds = 6, MostWaveSeconds = 35;

        /// <summary>Seconds until the next wave.</summary>
        /// <param name="begun">Waves begun in this run.</param>
        /// <param name="since">Seconds since the last began, or since the run did.</param>
        /// <param name="clearFor">Seconds the field has been clear; negative while anything stands or waits.</param>
        public static double NextWaveIn(int begun, double since, double clearFor, double setup)
        {
            if (begun <= 0) return Math.Max(0, setup - since);
            double late = MostWaveSeconds - since;
            return Math.Max(0, clearFor >= 0 ? Math.Min(late, LullSeconds - clearFor) : late);
        }

        // The points -----------------------------------------------------

        public const int StartingPoints = 30, PointsPerWave = 4, PointsForCalling = 1;
        public const double SecondsPerPoint = 8;

        /// <summary>What a run would have earned by the start of <paramref name="wave"/>, for one that begins there.</summary>
        public static int PointsBy(int wave)
        {
            int behind = Math.Max(1, wave) - 1;
            return StartingPoints + (behind * PointsPerWave) + (int)(behind * MostWaveSeconds / SecondsPerPoint);
        }

        /// <summary>The wave a run from a checkpoint begins with: the one after the last wave held.</summary>
        public static int FirstWaveFrom(int checkpoint) => CheckpointIn(checkpoint) + 1;

        // The pieces -----------------------------------------------------

        public static readonly FurnacePiece[] Tray =
        {
            FurnacePiece.WardStone, FurnacePiece.Archer, FurnacePiece.Mage, FurnacePiece.Ballista, FurnacePiece.Frost, FurnacePiece.Wall, FurnacePiece.Spikes,
        };

        /// <summary>What turning a palisade into stone costs, on top of the palisade.</summary>
        public const int StoneWallCost = 5;

        public static int Cost(FurnacePiece piece)
        {
            switch (piece)
            {
                case FurnacePiece.WardStone: return 20;
                case FurnacePiece.Archer: return 8;
                case FurnacePiece.Mage: return 12;
                case FurnacePiece.Ballista: return 14;
                case FurnacePiece.Frost: return 10;
                case FurnacePiece.Wall: return 2;
                case FurnacePiece.Spikes: return 6;
                case FurnacePiece.TarPit: return 6;
                default: throw new ArgumentOutOfRangeException(nameof(piece), piece, null);
            }
        }

        public const int HighestTier = 3;

        /// <summary>
        /// What a piece deals here against the same one on a base's walls. At 1 the heroes did nearly nine tenths of the killing, and a
        /// Workshop rank, a tenth more of what was left, could not be felt (furnace F11).
        /// </summary>
        public const double PieceDamage = 3;

        /// <summary>What raising a piece to <paramref name="tier"/> (2 or 3) costs: its own price, then half as much again.</summary>
        public static int RaiseCost(FurnacePiece piece, int tier) => tier <= 2 ? Cost(piece) : Cost(piece) * 3 / 2;

        /// <summary>What taking a piece down gives back of all that was spent on it.</summary>
        public static int Refund(int spent) => spent / 2;

        // Cooled ground --------------------------------------------------

        /// <summary>How far the Great Ward and a ward stone cool the ground, in cells from their middles.</summary>
        public const double GreatWardRing = 9, WardStoneRing = 6.5;

        /// <summary>What each tier of a ward stone, and each Workshop rank of either, adds to its ring.</summary>
        public const double RingPerTier = 1, RingPerRank = 0.25;

        public static double Ring(bool great, int tier, int rank) =>
            (great ? GreatWardRing : WardStoneRing + (RingPerTier * (Math.Max(1, tier) - 1))) + (RingPerRank * rank);

        /// <summary>How fast a piece outside every ring strikes.</summary>
        public const double FalterPace = 0.5;

        // The husks ------------------------------------------------------

        /// <summary>
        /// A husk's health against another foe's of its level: in the first wave, and from <see cref="FullHealthWave"/> on. Set on the bench
        /// (furnace F11, docs/systems/furnace.md, Unity repo) so that each company holds about as far as design §4.5 wants.
        /// </summary>
        public const double FirstHuskHealth = 1, FullHuskHealth = 2.9;

        public const int FullHealthWave = 10;

        /// <summary>A husk's health in a wave: it climbs evenly from the first to the full.</summary>
        public static double HuskHealthIn(int wave) =>
            FirstHuskHealth + ((FullHuskHealth - FirstHuskHealth) * (Math.Min(FullHealthWave, Math.Max(1, wave)) - 1) / (FullHealthWave - 1));

        /// <summary>
        /// A boss's health and blows against its wave's strength: one comes with every tenth wave, and the waves go on. Set on the bench
        /// with the real bosses (F8); its signature takes a share of a hero's health and is not touched by it.
        /// </summary>
        public const double BossHealth = 0.5, BossBlows = 0.65;

        /// <summary>How long a husk walks before it catches fire.</summary>
        public const double SecondsToCatch = 25;

        /// <summary>What burning does to its pace and its blows.</summary>
        public const double BurningPace = 1.35, BurningDamage = 1.4;

        /// <summary>The ground a burning husk dies on: how long it burns, how far, and what a second of it costs a hero, as a share of their health.</summary>
        public const double GroundBurnsFor = 3, GroundBurnsWithin = 1.2, GroundBurnShare = 0.03;

        /// <summary>The frost tower: how much slower it makes them, for how long, and how far round what it hits.</summary>
        public const double FrostPace = 0.55, FrostSeconds = 2.5, FrostWithin = 1.6;

        /// <summary>The switch "walls that hurt": what striking one costs a husk, as a share of its health.</summary>
        public const double WallThornShare = 0.04;
    }
}
