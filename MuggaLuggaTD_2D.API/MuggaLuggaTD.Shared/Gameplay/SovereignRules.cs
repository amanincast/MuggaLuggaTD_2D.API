using System;
using System.Collections.Generic;
using System.Linq;
using Enums;
using MuggaLuggaTD.Shared.World;

namespace MuggaLuggaTD.Shared.Gameplay
{
    /// <summary>
    /// The Sovereign Beyond, at the centre of the Riftborn's world, in its two shapes (design worlds-story §4.4, Unity repo).
    /// <para><b>The first pass</b> (<see cref="FirstSiteId"/>): the Sovereign itself, one winnable fight for each player who has finished
    /// their road, won once a season. The realm's first win opens the world after it.</para>
    /// <para><b>Its Echo</b> (<see cref="SiteId"/>; riftborn-world §9, next-direction #22): the realm's own foe, with one pool. Here is
    /// when it wakes, how much the realm must take off it, how often a player may try, and how far the server believes what a client
    /// says it did. In code "waking", "pool" and "attempt" are always the Echo's. Its fight's own numbers (half damage, the pulses) are in
    /// <see cref="RiftbornWorldRules"/>.</para>
    ///
    /// <para><b>Damage is counted in good attempts</b> (<see cref="GoodAttempt"/>), Mike's figure (2026-12-18), beside the bench's (§7.2):
    /// a level 30 party in Riftforged gear of tier 8 to 10, who hit for about 1,000, does 75,000. A player's <b>fair share</b> is three of them.</para>
    /// Pure functions: both sides ask here.
    /// </summary>
    public static class SovereignRules
    {
        public const string Name = "The Sovereign Beyond";

        /// <summary>What wakes after the Sovereign has fallen: its hunger, not its reign (worlds-story §2).</summary>
        public const string EchoName = "The Echo of the Sovereign";

        /// <summary>Where the Echo is fought. Not a place on a road, nor one of the gate's.</summary>
        public static readonly string SiteId = OtherWorldRules.Id(OtherWorld.Riftborn) + ":sovereign";

        /// <summary>Whether this is the Echo's site. The first pass has its own (<see cref="IsFirstSite"/>).</summary>
        public static bool IsSite(string siteId) => string.Equals(siteId, SiteId, StringComparison.Ordinal);

        // -----------------------------------------------------------------
        // The first pass (worlds-story §4.4)
        // -----------------------------------------------------------------

        /// <summary>Where the Sovereign itself is fought: an ordinary run, begun and claimed.</summary>
        public static readonly string FirstSiteId = SiteId + ":first";

        public static bool IsFirstSite(string siteId) => string.Equals(siteId, FirstSiteId, StringComparison.Ordinal);

        /// <summary>What the first pass's fight is drawn from: the same for everyone in the realm, all season.</summary>
        public static string FirstKey(string realmId, int season) =>
            $"riftborn-sovereign:{(realmId ?? "").ToLowerInvariant()}:{season}:first";

        /// <summary>How strong it stands in the first pass: tier VIII's.</summary>
        public static RiftbornWorldRules.Strength FirstStrength => RiftbornWorldRules.StrengthOf(RiftbornWorldRules.SovereignTier);

        /// <summary>Its health there, beside a Rift Lord's of its strength. <i>(measured 2026-12-22, Unity repo
        /// docs/design/riftborn-world.md §7.3: a party that wins half its tier VII fights wins 2 of 6)</i></summary>
        public const float FirstHealth = 1.2f;

        /// <summary>Seconds into the first pass before its pulses begin: its enrage, for a company too slow to bring it down. <i>(tune)</i></summary>
        public const float FirstPulsesFrom = 300f;

        /// <summary>The fewest seconds a won first pass can have taken; a claim sooner is refused. <i>(tune)</i></summary>
        public const double FirstLeastSeconds = 120;

        /// <summary>When the Echo first wakes, from the realm's first fall: as long as it lies after each fall of its own.</summary>
        public static DateTime EchoWakes(DateTime firstFell) => WakesAgain(firstFell);

        /// <summary>What one waking of the Echo is drawn from: the same for everyone in the realm.</summary>
        public static string Key(string realmId, int season, int number) =>
            $"riftborn-sovereign:{(realmId ?? "").ToLowerInvariant()}:{season}:{number}";

        // -----------------------------------------------------------------
        // The pool (§9.1)
        // -----------------------------------------------------------------

        /// <summary>The damage of one good attempt, as it lands: after the half it lets through (§7.2).</summary>
        public const long GoodAttempt = 45_000;

        /// <summary>The good attempts the pool holds for each player in the realm: it should fall within three tries of everyone.</summary>
        public const int GoodAttemptsEach = 3;

        /// <summary>One player's fair share of a waking.</summary>
        public const long FairShare = GoodAttempt * GoodAttemptsEach;

        /// <summary>Only a finisher seen this recently is counted when a week has passed (<see cref="AfterAWeek"/>).</summary>
        public static readonly TimeSpan SeenWithin = TimeSpan.FromDays(3);

        /// <summary>The whole realm's pool: a fair share for each player in it, whether or not they may fight it yet (Mike, 2026-12-18).</summary>
        public static long Pool(int counted) => FairShare * Math.Max(1, counted);

        /// <summary>The share of the pool still standing, 0 to 1.</summary>
        public static double Standing(long pool, long left) => pool <= 0 ? 0 : Math.Max(0, Math.Min(1, left / (double)pool));

        /// <summary>What it does now, for the whole realm (§9.2): 1 above two thirds of the pool, 2 below, 3 in the last third.</summary>
        public static int Phase(long pool, long left) => BossRules.PhaseFor((float)Standing(pool, left));

        // -----------------------------------------------------------------
        // Its weeks (§9.1, §9.3)
        // -----------------------------------------------------------------

        /// <summary>How long it lies before it wakes again, from the moment it fell (Mike, 2026-12-18: 18 hours, for now).</summary>
        public static readonly TimeSpan LiesFor = TimeSpan.FromHours(18);

        /// <summary>When it wakes again after falling at <paramref name="fellAt"/>.</summary>
        public static DateTime WakesAgain(DateTime fellAt) => fellAt + LiesFor;

        /// <summary>A week of standing: then what is left of it is cut (<see cref="AfterAWeek"/>) and every player's cap starts again.</summary>
        public static readonly TimeSpan Week = TimeSpan.FromDays(7);

        /// <summary>It does not wake in the last of a season.</summary>
        public static readonly TimeSpan NoWakingBefore = TimeSpan.FromDays(2);

        /// <summary>Whether it may wake at <paramref name="at"/> in a season that ends at <paramref name="seasonEnds"/>.</summary>
        public static bool MayWake(DateTime at, DateTime seasonEnds) => at <= seasonEnds - NoWakingBefore;

        /// <summary>When one still standing goes on: a week after it woke, or after it last went on. <paramref name="weeks"/>: how often it has.</summary>
        public static DateTime NextDay(DateTime wokeAt, int weeks) => wokeAt + TimeSpan.FromTicks(Week.Ticks * (Math.Max(0, weeks) + 1));

        /// <summary>
        /// The pool when it still stands after a week: what is left is cut to what those who have finished their road could do, if
        /// that is less, so a few finishers in a big realm can bring it down. The pool is cut by as much, so what was taken off it
        /// stays what was taken. Never to nothing: it falls to a blow.
        /// </summary>
        public static (long Pool, long Left) AfterAWeek(long pool, long left, int finished)
        {
            long kept = Math.Min(left, Pool(finished));
            return (pool - (left - kept), kept);
        }

        /// <summary>
        /// The pool and what is left of it once fewer players would be counted (one left the realm). It never grows, and what was
        /// taken off it stays taken.
        /// </summary>
        public static (long Pool, long Left) Shrunk(long pool, long left, int counted)
        {
            long smaller = Pool(counted);
            if (smaller >= pool) return (pool, left);
            if (left <= 0) return (smaller, 0);
            return (smaller, Math.Max(1, Math.Min(left, smaller - (pool - left))));
        }

        /// <summary>How strong it stands in its fight: tier VIII's, and a level more (+20% health, +12% damage) each time it has woken.</summary>
        public static RiftbornWorldRules.Strength StrengthOf(int number)
        {
            var first = RiftbornWorldRules.StrengthOf(RiftbornWorldRules.SovereignTier);
            return new RiftbornWorldRules.Strength(first.Level, first.Empower + Math.Max(0, number - 1), first.Modifiers, first.Signatures);
        }

        /// <summary>
        /// How much of a blow on waking <paramref name="number"/> counts, beside one on the first. Its health is the realm's pool,
        /// set afresh each time, so the health it gains shows here: the same blows take less of it.
        /// </summary>
        public static double BlowCounts(int number) => StrengthOf(1).HealthFactor / (double)StrengthOf(number).HealthFactor;

        // -----------------------------------------------------------------
        // Attempts (§9.2)
        // -----------------------------------------------------------------

        public const int AttemptsPerWindow = 3;

        /// <summary>The window's clock starts with its first attempt. What was not used in it does not add up.</summary>
        public static readonly TimeSpan Window = TimeSpan.FromHours(8);

        /// <summary>
        /// How many attempts a player has now, and when they have all of them again (null when none is spent), from when their
        /// attempts of this waking began.
        /// </summary>
        public static (int Left, DateTime? AllAgainAt) Attempts(IEnumerable<DateTime> began, DateTime now)
        {
            DateTime? start = null;
            int used = 0;
            foreach (var at in (began ?? Enumerable.Empty<DateTime>()).OrderBy(a => a))
            {
                if (start == null || at >= start.Value + Window) (start, used) = (at, 0);
                used++;
            }
            if (start == null || now >= start.Value + Window) return (AttemptsPerWindow, null);
            return (Math.Max(0, AttemptsPerWindow - used), start.Value + Window);
        }

        /// <summary>How often the client says how far it has come.</summary>
        public const int ReportEverySeconds = 30;

        /// <summary>The server ends an attempt itself after this, with what it has.</summary>
        public static readonly TimeSpan AttemptEndsAfter = TimeSpan.FromMinutes(8);

        // -----------------------------------------------------------------
        // What the server believes (§9.4)
        // -----------------------------------------------------------------

        /// <summary>One attempt counts for at most this many good attempts...</summary>
        public const double MostGoodAttempts = 5;

        /// <summary>...and for less when it was shorter than this: about as long as a party stands.</summary>
        public const double FullAfterSeconds = 90;

        /// <summary>
        /// One player counts for at most this many players' shares in a week of a waking: sixty good attempts, about all that fit in
        /// one. Few may have finished their road, and they must be able to bring down what was counted for everyone.
        /// </summary>
        public const double MostShares = 20;

        /// <summary>The most one attempt can have done <paramref name="seconds"/> after it began.</summary>
        public static long MostBy(double seconds, double mostGoodAttempts = MostGoodAttempts) =>
            (long)(GoodAttempt * Math.Max(0, mostGoodAttempts) * Math.Max(0, Math.Min(1, seconds / FullAfterSeconds)));

        /// <summary>The most one player can take off it in a week of a waking.</summary>
        public static long MostByPlayer(double mostShares = MostShares) => (long)(FairShare * Math.Max(0, mostShares));

        // -----------------------------------------------------------------
        // What it pays (§9.2, §9.3) <i>(tune)</i>
        // -----------------------------------------------------------------

        public const int ShardsPerGoodAttempt = 3, MostShards = 9;

        /// <summary>The Rift Shards an attempt pays when it ends: three a good attempt, one at least for a tenth of one.</summary>
        public static int Shards(long damage)
        {
            if (damage < GoodAttempt / 10) return 0;
            return Math.Max(1, Math.Min(MostShards, (int)Math.Round(ShardsPerGoodAttempt * damage / (double)GoodAttempt)));
        }

        /// <summary>The best piece of the chest its fall gives whoever hurt it, by their part; null for who did nothing.</summary>
        public static ItemRarityTypes? ChestRarity(long amount)
        {
            if (amount <= 0) return null;
            if (amount >= FairShare) return ItemRarityTypes.Riftforged;
            if (amount >= FairShare / 2) return ItemRarityTypes.Legendary;
            return amount >= GoodAttempt ? ItemRarityTypes.Rare : ItemRarityTypes.Magic;
        }

        /// <summary>The lowest gear tier of every piece in that chest (§8): above its difficulty on purpose.</summary>
        public const int LowestGearTier = 9;

        public const double MostPoints = 300;

        /// <summary>Season points for a player's part in a waking: all of them for a fair share.</summary>
        public static double Points(long amount) => Math.Round(MostPoints * Math.Max(0, Math.Min(1, amount / (double)FairShare)), 1);

        /// <summary>The leg armour asks for at least this much of a waking: half a good attempt.</summary>
        public const long LeastForInfluence = GoodAttempt / 2;

        public const double InfluenceChance = 0.25;

        /// <summary>
        /// Whether a chest holds its leg armour: always in the first that earns it each season, then when <paramref name="roll"/>
        /// (0 to 1) falls under the chance. Never for less than half a good attempt.
        /// </summary>
        public static bool HoldsInfluence(long amount, bool hadOneThisSeason, double roll) =>
            amount >= LeastForInfluence && (!hadOneThisSeason || roll < InfluenceChance);

        /// <summary>The leg armour itself: at level 30, Riftforged (or better, in a season from before the worlds' rarities), of the chest's lowest gear tier. Null when no template fits.</summary>
        public static StateManagement.Models.ItemSaveData Piece(IList<ItemTemplate> templates, Random random,
            RarityOdds odds = RarityOdds.Worlds) =>
            BossInfluenceRules.MakeWith(BossInfluenceRules.OfRiftbornTier(RiftbornWorldRules.SovereignTier), RiftbornWorldRules.PrizeLevel,
                templates, BossInfluenceRules.RollFrom(ItemRarityTypes.Riftforged, random, ItemRarityTypes.Riftforged, odds), random, LowestGearTier);

        // -----------------------------------------------------------------
        // Its ground
        // -----------------------------------------------------------------

        public static BiomeType Land(string key) => RiftbornWorldRules.GateLand(key);
        public static BiomeType Donor(string key) => RiftbornWorldRules.GateDonor(key);
        public static List<RiftMutator> Modifiers(string key) => RiftbornWorldRules.Modifiers(key, RiftbornWorldRules.SovereignTier);
    }
}
