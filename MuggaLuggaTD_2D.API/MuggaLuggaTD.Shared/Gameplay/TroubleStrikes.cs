using System;
using System.Collections.Generic;
using System.Linq;
using MuggaLuggaTD.Shared.World;

namespace MuggaLuggaTD.Shared.Gameplay
{
    /// <summary>What a trouble marches on (bases B8a, §4.1).</summary>
    public enum TroubleTarget
    {
        /// <summary>Not chosen: it came before trouble had targets.</summary>
        None = 0,
        Keep = 1,
        /// <summary>A work or a hall: <see cref="TroubleStanding.TargetId"/>.</summary>
        Piece = 2
    }

    /// <summary>How a trouble fared against what is built, at the moment it got there.</summary>
    public sealed class TroubleStrike
    {
        /// <summary>The walls, towers, traps and soldiers killed it.</summary>
        public bool Stopped;

        /// <summary>The chance they had to, 0 to 1.</summary>
        public double Chance;

        /// <summary>What it broke, or null: nothing to break, stopped, or enough broken in this absence already.</summary>
        public BuiltPiece Broke;
    }

    /// <summary>
    /// One moment of a <see cref="TroubleTimeline"/>: a trouble came in by the road (<see cref="Strike"/> is null), or got to what is built.
    /// </summary>
    public sealed class TroubleEvent
    {
        public TendedRegion Region;
        public TroubleStanding Trouble;
        public DateTime At;
        public TroubleStrike Strike;
    }

    /// <summary>
    /// Trouble against what stands in the land (bases B8a, docs/design/bases.md §4.1, Unity repo). It marches on something built, and when it
    /// gets there unmet it is weighed against the walls, towers, traps and soldiers: they kill it, or it breaks what it came for and settles.
    /// Pure and seeded, so a replay never judges differently.
    /// </summary>
    public static class TroubleStrikes
    {
        /// <summary>A defence this many times a trouble's strength or less never stops it; at <see cref="Surest"/> it is as sure as it gets. Evenly between.</summary>
        public const double Hopeless = 0.5, Surest = 1.5;

        /// <summary>The best chance any defence has.</summary>
        public const double MostChance = 0.95;

        /// <summary>The most that breaks in one absence, over the whole kingdom (§4.1).</summary>
        public const int MostBroken = 3;

        /// <summary>Raiders' strength for each tier of the land *(tune)*.</summary>
        public const double StrengthPerTier = 400;

        /// <summary>A trouble's strength, in the measure of the defence rating (<see cref="DefenceRules"/>): by the land's tier and what it is.</summary>
        public static int StrengthOf(TroubleKind kind, int tier)
        {
            double share = kind == TroubleKind.Beast ? 1.25 : kind == TroubleKind.Bandits ? 0.85 : kind == TroubleKind.Folk ? 0.7 : 1.0;
            return (int)Math.Round(StrengthPerTier * (RegionHoldCalculator.HoldFloor(tier) / RegionHoldCalculator.HoldFloorPerTier) * share, MidpointRounding.AwayFromZero);
        }

        /// <summary>The same for one that stands or marches: a warband that rode on is weaker.</summary>
        public static int StrengthOf(TroubleStanding trouble) =>
            (int)Math.Round(StrengthOf(trouble.Kind, trouble.Tier) * trouble.Share, MidpointRounding.AwayFromZero);

        /// <summary>The chance a defence of <paramref name="rating"/> kills a trouble of <paramref name="strength"/>. Bare land never does.</summary>
        public static double ChanceToStop(int rating, int strength)
        {
            if (rating <= 0 || strength <= 0) return 0;
            double share = (rating / (double)strength - Hopeless) / (Surest - Hopeless);
            return MostChance * Math.Max(0, Math.Min(1, share));
        }

        /// <summary>What stands in a region is worth this in defence at <paramref name="at"/>, its holder's strength study with it.</summary>
        public static int RatingAt(WorldRegionData region, IEnumerable<BuiltPiece> pieces, IEnumerable<WorldRegionData> kingdom, DateTime at) =>
            DefenceRules.Lifted(DefenceRules.Built(pieces, region.Tier, at), DefenceRules.Toughened(pieces, region.Tier, at),
                HallRules.StrengthPercent(region.OwnerUserId, kingdom, at));

        /// <summary>What a trouble may march on besides the Keep: each whole work, and each whole hall that is up.</summary>
        private static List<BuiltPiece> Prizes(IEnumerable<BuiltPiece> pieces, DateTime at) =>
            (pieces ?? Enumerable.Empty<BuiltPiece>())
            .Where(p => !p.IsBroken && BuildingRules.Of(p.Kind) is { } info && (info.IsWork || (info.IsHall && BuildingRules.LevelAt(p, at) > 0)))
            .OrderBy(p => p.Id).ToList();

        private static DeterministicRandom Dice(string what, string realmId, TendedRegion land, int troubleId) =>
            DeterministicRandom.ForSubject(Naming.Hash(what + ":" + realmId),
                Naming.Hash(land.Region.RegionId + ":" + land.Region.Seed + ":" + troubleId));

        /// <summary>Chooses what a trouble marches on: the Keep and everything in <see cref="Prizes"/>, each as likely. Dice of its own, so nothing else rolls differently.</summary>
        public static void Aim(string realmId, TendedRegion land, TroubleStanding trouble, DateTime at)
        {
            var prizes = Prizes(land.Pieces, at);
            int pick = Dice("trouble-target", realmId, land, trouble.Id).Next(prizes.Count + 1);
            if (pick == prizes.Count)
            {
                trouble.Target = TroubleTarget.Keep;
                trouble.TargetId = 0;
                trouble.TargetKind = BuildKind.None;
                trouble.TargetX = trouble.TargetY = 0;
                return;
            }
            var prize = prizes[pick];
            trouble.Target = TroubleTarget.Piece;
            trouble.TargetId = prize.Id;
            trouble.TargetKind = prize.Kind;
            trouble.TargetX = prize.X;
            trouble.TargetY = prize.Y;
        }

        /// <summary>
        /// The trouble has got there at <paramref name="at"/> with nobody to meet it: killed and gone from the state, or judged and settled, with
        /// what it came for broken on the pieces and on the region. A target gone or broken since is chosen again. One that came for the Keep,
        /// which can't break, breaks a tower, a trap or a gate.
        /// </summary>
        /// <param name="mayBreak">False once enough has broken in this absence.</param>
        public static TroubleStrike Strike(string realmId, TendedRegion land, TroubleStanding trouble, IEnumerable<WorldRegionData> kingdom, DateTime at, bool mayBreak)
        {
            var strike = new TroubleStrike
            {
                Chance = ChanceToStop(RatingAt(land.Region, land.Pieces, kingdom, at), StrengthOf(trouble))
            };
            var dice = Dice("trouble-strike", realmId, land, trouble.Id);
            strike.Stopped = dice.Chance((int)Math.Round(strike.Chance * 10000));
            if (strike.Stopped)
            {
                TroubleRules.Clear(land.State, trouble.Id, at);
                return strike;
            }

            trouble.Judged = true;
            if (!mayBreak) return strike;
            if (trouble.Target == TroubleTarget.None || (trouble.Target == TroubleTarget.Piece && Prizes(land.Pieces, at).All(p => p.Id != trouble.TargetId)))
                Aim(realmId, land, trouble, at);
            strike.Broke = trouble.Target == TroubleTarget.Piece
                ? land.Pieces.First(p => p.Id == trouble.TargetId)
                : OfTheDefences(land.Pieces, ref dice);
            if (strike.Broke == null) return strike;
            strike.Broke.BrokenAtUtcTicks = at.Ticks;
            Restamp(land.Region, land.Pieces, at);
            return strike;
        }

        private static BuiltPiece OfTheDefences(IEnumerable<BuiltPiece> pieces, ref DeterministicRandom dice)
        {
            var standing = (pieces ?? Enumerable.Empty<BuiltPiece>())
                .Where(p => !p.IsBroken && BuildingRules.Of(p.Kind) is { } info && (info.Group == BuildGroup.Tower || info.IsTrap || info.IsGate))
                .OrderBy(p => p.Id).ToList();
            return standing.Count == 0 ? null : standing[dice.Next(standing.Count)];
        }

        /// <summary>What a region carries of its buildings, worked out again from them.</summary>
        public static void Restamp(WorldRegionData region, IReadOnlyCollection<BuiltPiece> pieces, DateTime at)
        {
            var works = WorksRules.WorksOf(region.RegionId, pieces);
            var halls = HallRules.StampsOf(pieces);
            region.Works = works.Count == 0 ? null : works;
            region.Halls = halls.Count == 0 ? null : halls;
            region.Built = DefenceRules.Built(pieces, region.Tier, at);
            region.Toughened = DefenceRules.Toughened(pieces, region.Tier, at);
        }

        /// <summary>
        /// The moment a region's works may be paid to for certain: the first trouble there still to be judged, or <paramref name="now"/> if that is
        /// later than now or there is none. Past it the land has to be settled first: something may have broken.
        /// </summary>
        public static DateTime CertainUntil(WorldRegionData region, DateTime now)
        {
            long first = (region?.Troubles ?? new List<TroubleStanding>()).Where(t => !t.Judged).Select(t => t.SettlesAtUtcTicks).DefaultIfEmpty(long.MaxValue).Min();
            return first < now.Ticks ? new DateTime(first, DateTimeKind.Utc) : now;
        }
    }
}
