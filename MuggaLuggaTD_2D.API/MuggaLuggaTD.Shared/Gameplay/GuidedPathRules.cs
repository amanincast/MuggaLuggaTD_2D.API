using System;
using System.Collections.Generic;
using System.Linq;
using MuggaLuggaTD.Shared.World;

namespace MuggaLuggaTD.Shared.Gameplay
{
    /// <summary>
    /// The Guided Path (spec "Guided Path - One clear next step", Mike 2026-11-29): one fixed run of steps from the first
    /// login to a working realm, in four chapters, with one NEXT objective on every screen. It replaces First Steps'
    /// seven loose rows; its last step is First Steps' Rare chest.
    ///
    /// <para><b>A step is done when it is recorded, or when the realm's state already shows it</b> (row 8,
    /// grandfathering): a reclaimed seat has done chapter 1, a second region held has done chapter 3's march to the
    /// claim. Readers pass what they know as <see cref="Facts"/>; the server passes all of it and writes down what it
    /// finds, so a step once done stays done when the state later moves on (a garrison recalled, auto mode switched
    /// off).</para>
    ///
    /// <para><b>One current step</b> (§4): the first not done, in order. A later step done early counts as soon as its
    /// turn comes, so nothing is asked twice. There is no skip (row 7, Mike: every player walks it on each new realm), except the steps in <see cref="Skippable"/>.</para>
    /// </summary>
    public static class GuidedPathRules
    {
        // Chapter 1: Take back your land.
        public const string WalkSeat = "p-walk";
        public const string SeatBands = "p-bands";
        public const string SeatSites = "p-sites";
        public const string Reclaim = FirstStepsRules.Reclaim;

        // Chapter 2: Make it yours.
        public const string Equip = FirstStepsRules.Equip;
        public const string Hiring = "p-hiring";
        public const string Hire = FirstStepsRules.Hire;
        public const string Talent = "p-talent";

        // Chapter 3: Beyond the border.
        public const string MarchOut = "p-march";
        public const string WalkOut = "p-walk2";
        public const string TargetBands = "p-bands2";
        public const string Cleanse = "p-cleanse";
        public const string Claim = "p-claim";
        public const string Garrison = FirstStepsRules.Garrison;

        // Chapter 4: The realm's business.
        public const string Quest = "p-quest";
        public const string Trade = "p-trade";
        public const string Auto = "p-auto";
        /// <summary>
        /// Ascend a piece at the Forge (ClickUp 21 and 22): Old Hobb leaves a matching pair and just what one ascent costs
        /// (<see cref="Gift"/>), so the Forge tour's anvil has something to mark. Any ascent counts.
        /// </summary>
        public const string AscendGift = "p-ascend";
        /// <summary>The path complete: First Steps' Rare chest, opened.</summary>
        public const string Chest = "p-chest";

        /// <summary>The chapters' names, 1 to 4.</summary>
        public static readonly IReadOnlyList<string> Chapters = new[]
        {
            "Take back your land", "Make it yours", "Beyond the border", "The realm's business"
        };

        /// <summary>Every step, in order, with its chapter (1-4).</summary>
        public static readonly IReadOnlyList<(string Key, int Chapter)> Steps = new[]
        {
            (WalkSeat, 1), (SeatBands, 1), (SeatSites, 1), (Reclaim, 1),
            (Equip, 2), (Hiring, 2), (Hire, 2), (Talent, 2),
            (MarchOut, 3), (WalkOut, 3), (TargetBands, 3), (Cleanse, 3), (Claim, 3), (Garrison, 3),
            (Quest, 4), (Trade, 4), (Auto, 4), (AscendGift, 4), (Chest, 4),
        };

        /// <summary>
        /// What a client may tick itself: things that grant nothing and that no server call sees (opening a room, the
        /// walk starting). First Steps' two (the company, equipping) stay. A chapter's reward (phase 2) still waits on
        /// its last step, which the server records.
        /// </summary>
        public static readonly IReadOnlyList<string> ClientReported = new[]
        {
            FirstStepsRules.Company, Equip, WalkSeat, Hiring, WalkOut,
            // Skippable steps are reported by their SKIP.
            Trade,
        };

        /// <summary>
        /// Steps a player may skip from the Path. Trading grants nothing, and a quiet Bazaar can leave nothing to buy or
        /// nothing worth selling, so testers were stuck on it (Mike 2026-12-05).
        /// </summary>
        public static readonly IReadOnlyList<string> Skippable = new[] { Trade };

        public static bool MaySkip(string key) => key != null && Skippable.Contains(key);

        /// <summary>
        /// The steps that are not lessons: all that is left of a chapter its player has finished before, in another season or
        /// realm (docs/design/long-road.md §7.1, Unity repo). Every reward is still paid.
        /// </summary>
        public static readonly IReadOnlyList<string> Deeds = new[] { Reclaim, Claim, Chest };

        /// <summary>The warbands a player breaks in the named region for chapter 3 (their stake, as the chest rule).</summary>
        public const int TargetBandsNeeded = HordeRules.StakeToShare;

        /// <summary>
        /// The longest chapter 3's march to its named region takes, and it is never ambushed (testers 2026-12-06: the
        /// path stood still for about three minutes while the company walked two regions' roads).
        /// </summary>
        public static readonly TimeSpan MarchSeconds = TimeSpan.FromSeconds(20);

        /// <summary>Whether a march to <paramref name="regionId"/> is the path's march out: the step is current and the region is its own.</summary>
        public static bool IsMarchOut(string current, string targetRegionId, string regionId) =>
            current == MarchOut && !string.IsNullOrEmpty(targetRegionId) && targetRegionId == regionId;

        public static bool IsStep(string key) => key != null && Steps.Any(s => s.Key == key);

        public static bool MayClientReport(string key) => key != null && ClientReported.Contains(key);

        public static int ChapterOf(string key) => Steps.FirstOrDefault(s => s.Key == key).Chapter;

        public static IEnumerable<string> StepsOf(int chapter) => Steps.Where(s => s.Chapter == chapter).Select(s => s.Key);

        /// <summary>What a reader knows of the realm. Anything it does not know stays false.</summary>
        public sealed class Facts
        {
            public string UserId;
            /// <summary>The player's seat, and its layout (<see cref="RegionGenerator.Generate(WorldRegionData)"/>).</summary>
            public WorldRegionData Seat;
            public RegionLayout SeatLayout;
            /// <summary>Chapter 3's named region (<see cref="PickTarget"/>), or null when there is none.</summary>
            public WorldRegionData Target;
            public int RegionsHeld;
            public bool ChestOpened;
            /// <summary>The chapters this player had finished when they began in this realm: only their <see cref="Deeds"/> are asked for.</summary>
            public int ChaptersBefore;

            public bool Hired;
            public bool TalentLearned;
            public bool CompanyInTarget;
            public bool QuestTaken;
            public bool Traded;
            public bool AutoUsed;
        }

        /// <summary>The steps the state shows done, before order is applied.</summary>
        public static HashSet<string> Derived(Facts f)
        {
            var done = new HashSet<string>(StringComparer.Ordinal);
            if (f == null) return done;

            foreach (var (key, chapter) in Steps)
                if (chapter <= f.ChaptersBefore && !Deeds.Contains(key)) done.Add(key);

            // Chapter 1: a seat that is not overrun (made before Reclaiming, or taken back) has done all of it.
            if (f.Seat != null && !HordeRules.IsOverrun(f.Seat))
            {
                foreach (var key in StepsOf(1)) done.Add(key);
            }
            else if (f.Seat != null && f.SeatLayout != null)
            {
                var (bands, bandsOf) = SeatBandsCount(f);
                var (sites, sitesOf) = SeatSitesCount(f);
                if (bands > 0 || sites > 0) done.Add(WalkSeat);
                if (bandsOf > 0 && bands >= bandsOf) done.Add(SeatBands);
                if (sites >= sitesOf) done.Add(SeatSites);
            }

            if (f.Hired) done.Add(Hire);
            if (f.TalentLearned) done.Add(Talent);

            // Chapter 3: any second region held has done the march to the claim (§12: "any region claimed counts").
            if (f.RegionsHeld >= 2)
            {
                done.Add(MarchOut); done.Add(WalkOut); done.Add(TargetBands); done.Add(Cleanse); done.Add(Claim);
            }
            else if (f.Target != null)
            {
                int broken = HordeRules.StakeOf(f.Target, f.UserId)?.Broken ?? 0;
                if (f.CompanyInTarget || broken > 0) done.Add(MarchOut);
                if (broken > 0) done.Add(WalkOut);
                // Cleansed is cleansed (§12): another player's warlord kill counts, and its warbands are gone with it.
                bool cleansed = HordeRules.IsCleansed(f.Target);
                if (broken >= TargetBandsNeeded || cleansed) done.Add(TargetBands);
                if (cleansed) done.Add(Cleanse);
            }

            if (f.QuestTaken) done.Add(Quest);
            if (f.Traded) done.Add(Trade);
            if (f.AutoUsed) done.Add(Auto);
            // A path finished before the Forge step existed is not sent back to it.
            if (f.ChestOpened) { done.Add(AscendGift); done.Add(Chest); }
            return done;
        }

        /// <summary>
        /// Every step done: those recorded, those the state shows (<see cref="Derived"/>), and those a later step
        /// implies (the warlord fallen means the land was walked; a claim means the march there).
        /// </summary>
        public static HashSet<string> Done(IEnumerable<string> recorded, Facts facts)
        {
            var done = Derived(facts);
            foreach (var key in recorded ?? Enumerable.Empty<string>())
                if (IsStep(key)) done.Add(key);
            if (done.Contains(Reclaim)) foreach (var key in StepsOf(1)) done.Add(key);
            if (done.Contains(Claim)) { done.Add(MarchOut); done.Add(WalkOut); done.Add(TargetBands); done.Add(Cleanse); }
            else if (done.Contains(Cleanse)) done.Add(TargetBands);
            return done;
        }

        /// <summary>The current step: the first not done, in order; null when the path is complete.</summary>
        public static string Current(ICollection<string> done) =>
            Steps.Select(s => s.Key).FirstOrDefault(k => done == null || !done.Contains(k));

        /// <summary>Every step before the chest is done, so the chest may be opened.</summary>
        public static bool ReadyForChest(ICollection<string> done) =>
            done != null && Steps.Where(s => s.Key != Chest).All(s => done.Contains(s.Key));

        /// <summary>A step's count, for the bar ("Break the warbands · 3 / 6"), or (0, 0) when it has none.</summary>
        public static (int Count, int Of) Progress(string key, Facts f)
        {
            if (f == null) return (0, 0);
            switch (key)
            {
                case SeatBands: return HordeRules.IsOverrun(f.Seat) && f.SeatLayout != null ? SeatBandsCount(f) : (0, 0);
                case SeatSites: return HordeRules.IsOverrun(f.Seat) && f.SeatLayout != null ? SeatSitesCount(f) : (0, 0);
                case TargetBands:
                    if (f.Target == null) return (0, TargetBandsNeeded);
                    return (Math.Min(TargetBandsNeeded, HordeRules.StakeOf(f.Target, f.UserId)?.Broken ?? 0), TargetBandsNeeded);
                default: return (0, 0);
            }
        }

        private static (int, int) SeatBandsCount(Facts f)
        {
            var packs = HordeRules.PacksOf(f.Seat, f.SeatLayout);
            var broken = f.Seat.Horde?.Broken;
            return (broken == null ? 0 : packs.Count(p => broken.Contains(p.Id)), packs.Count);
        }

        private static (int, int) SeatSitesCount(Facts f)
        {
            var sites = HordeRules.HeldSites(f.SeatLayout).Where(s => !HordeRules.IsLair(f.SeatLayout, s.SiteId)).ToList();
            var freed = f.Seat.Horde?.Freed;
            return (freed == null ? 0 : sites.Count(s => freed.Contains(s.SiteId)), sites.Count);
        }

        // -----------------------------------------------------------------
        // Locks (phase 2, rows 1-2): what a step opens
        // -----------------------------------------------------------------

        public const string Armory = "armory", Vault = "vault", HiringHall = "hiring", Tavern = "tavern", Trainer = "trainer",
            Notices = "notices", Bazaar = "bazaar", Forge = "forge", AutoMode = "auto", Raids = "raids", Sieges = "sieges";

        /// <summary>
        /// Each feature and the step that opens it (§3's stars). It opens when that step is <b>reached</b> (current or
        /// done), since doing the step needs it: "Meet your worker" is done in the Hiring Hall. Anything not listed is
        /// never locked.
        ///
        /// <para>The Armory and the Vault are not here: they are open from the first login (testers 2026-12-06). Chapter 1
        /// is all fighting, and its drops could not be equipped until the warlord's step: the start was hard with no gear
        /// on. The Equip step (chapter 2) still takes the player there.</para>
        /// </summary>
        public static readonly IReadOnlyDictionary<string, string> OpenedBy = new Dictionary<string, string>
        {
            [HiringHall] = Hiring,
            [Tavern] = Hire,
            [Trainer] = Talent,
            [Notices] = Claim,
            [Bazaar] = Trade,
            [AutoMode] = Auto, [Forge] = Auto,
            [Raids] = Chest, [Sieges] = Chest,
        };

        /// <summary>
        /// Whether a feature is locked. Open once its step is reached, once the step it serves is done (a player who
        /// already learned a talent keeps the Trainer: row 8, nothing already used is taken away), or for a
        /// <paramref name="veteran"/> (one who has raided or besieged) the raids and sieges. Unknown features are open, and so is
        /// whatever a chapter finished before (<see cref="Facts.ChaptersBefore"/>) opens.
        /// </summary>
        public static bool IsLocked(string feature, ICollection<string> done, bool veteran = false, int chaptersBefore = 0)
        {
            if (feature == null || !OpenedBy.TryGetValue(feature, out var step)) return false;
            if (ChapterOf(step) <= chaptersBefore) return false;
            if (veteran && (feature == Raids || feature == Sieges)) return false;
            if (done != null && done.Contains(step)) return false;
            return !Reached(step, done);
        }

        /// <summary>Whether the path has come to <paramref name="step"/>: it is the current step, or done, or behind it.</summary>
        public static bool Reached(string step, ICollection<string> done)
        {
            string current = Current(done);
            if (current == null) return true;
            int at = IndexOf(current), of = IndexOf(step);
            return of >= 0 && at >= of;
        }

        public static int IndexOf(string key)
        {
            for (int i = 0; i < Steps.Count; i++) if (Steps[i].Key == key) return i;
            return -1;
        }

        /// <summary>The features a chapter's steps open, for its card's "opens next" line.</summary>
        public static IEnumerable<string> OpensIn(int chapter) =>
            OpenedBy.Where(f => ChapterOf(f.Value) == chapter).Select(f => f.Key);

        // -----------------------------------------------------------------
        // Chapters done, and their rewards (phase 2, row 6)
        // -----------------------------------------------------------------

        public static bool ChapterDone(int chapter, ICollection<string> done) =>
            done != null && StepsOf(chapter).All(done.Contains);

        /// <summary>
        /// Chapter II's reward: enough Grain to try a company on its own later. Chapter I's is the reclaim chest and
        /// gold (granted with the warlord), chapter IV's the path's Rare chest.
        /// </summary>
        public const int ChapterTwoGrain = 30;

        /// <summary>Chapter III's reward: one Tavern lure, a Minor crystal.</summary>
        public const TavernRules.LureStrength ChapterThreeLure = TavernRules.LureStrength.Minor;

        /// <summary>The key written to the record once a chapter's reward is granted (never a step).</summary>
        public static string RewardKey(int chapter) => "p-reward" + chapter;

        /// <summary>The chapters whose rewards the server grants itself.</summary>
        public static readonly IReadOnlyList<int> RewardedChapters = new[] { 2, 3 };

        /// <summary>The lure's affinity: seeded by player and realm, so a reader asking twice gets the same one.</summary>
        public static Enums.AffinityTypes LureAffinity(string userId, string realmId)
        {
            var affinities = Enum.GetValues(typeof(Enums.AffinityTypes)).Cast<Enums.AffinityTypes>()
                .ToList();
            ulong seed = Naming.Hash((userId ?? "") + "|" + (realmId ?? "") + "|lure");
            return affinities[(int)(seed % (ulong)affinities.Count)];
        }

        // -----------------------------------------------------------------
        // Old Hobb's gift for the Forge step (ClickUp 21)
        // -----------------------------------------------------------------

        /// <summary>The key written to the record once the gift is given (never a step), so it is given once.</summary>
        public const string GiftKey = "p-gift";

        /// <summary>Whether the gift may be given: the Forge step is the current one (not reached early, not walked past).</summary>
        public static bool GiftDue(ICollection<string> done) => done != null && Current(done) == AscendGift;

        /// <summary>
        /// The kind of piece Hobb gives: a weapon (any gear when content has none), picked by player and realm so every
        /// reader agrees, from <paramref name="templates"/> in their given order. Null with no gear at all.
        /// </summary>
        public static ItemTemplate GiftTemplate(IList<ItemTemplate> templates, string userId, string realmId)
        {
            var gear = templates?.Where(t => t != null && t.ItemType != Enums.ItemTypes.Material && t.ItemType != Enums.ItemTypes.Potion
                                             && t.ItemType != Enums.ItemTypes.Scroll && t.ItemType != Enums.ItemTypes.General).ToList();
            if (gear == null || gear.Count == 0) return null;
            var weapons = gear.Where(t => t.ItemType == Enums.ItemTypes.Weapon).ToList();
            var pool = weapons.Count > 0 ? weapons : gear;
            ulong seed = Naming.Hash((userId ?? "") + "|" + (realmId ?? "") + "|gift");
            return pool[(int)(seed % (ulong)pool.Count)];
        }

        /// <summary>
        /// Hobb's gift (Mike, 2026-12-01: "a pair for ascending and just enough materials to complete it"): two Common
        /// tier-1 pieces of <paramref name="template"/>, one to keep and one to feed it, and the cost of ascending the
        /// first (<see cref="ForgeRules.AscendCost"/>), so the step can be done with nothing of the player's own.
        /// </summary>
        public static (List<StateManagement.Models.ItemSaveData> Pieces, ForgeCost Cost) Gift(ItemTemplate template, Random random)
        {
            if (template == null) return (new List<StateManagement.Models.ItemSaveData>(), new ForgeCost());
            var pieces = Enumerable.Range(0, 2).Select(_ =>
            {
                var item = new StateManagement.Models.ItemSaveData
                {
                    Id = Guid.NewGuid().ToString(), ItemName = template.ItemName, ItemType = template.ItemType, ItemCount = 1
                };
                Items.Utilities.ItemDropCalculator.ApplyDropProperties(item, 1, template.ImplicitPool, template.ExplicitPool,
                    Enums.ItemRarityTypes.Common, random);
                item.PowerTier = Enums.ItemPowerTier.Tier1;
                return item;
            }).ToList();
            return (pieces, ForgeRules.AscendCost(pieces[0]));
        }

        // -----------------------------------------------------------------
        // Chapter 3's named region
        // -----------------------------------------------------------------

        /// <summary>
        /// Whether a region can stay chapter 3's target: wild land, cleansed or not, that nobody else has claimed (§12:
        /// re-pick when it is no longer wild-and-unclaimed). A region this player claimed has done the chapter anyway.
        /// </summary>
        public static bool StillGood(WorldRegionData region, string userId) =>
            region != null && HordeRules.IsWild(region)
            && (string.IsNullOrEmpty(region.OwnerUserId) || region.OwnerUserId == userId);

        /// <summary>
        /// Chapter 3's region (§3): wild land bordering the seat, the lowest tier, then the nearest, then by id so every
        /// reader agrees. With none bordering it, the nearest wild land anywhere. Keeps <paramref name="currentId"/>
        /// while it is <see cref="StillGood"/>. Null with no seat or no wild land.
        /// </summary>
        public static WorldRegionData PickTarget(IEnumerable<WorldRegionData> regions, WorldRegionData seat, string userId,
            string currentId = null)
        {
            if (regions == null || seat == null) return null;
            var all = regions.Where(r => r != null).ToList();
            if (!string.IsNullOrEmpty(currentId))
            {
                var current = all.FirstOrDefault(r => r.RegionId == currentId);
                if (StillGood(current, userId)) return current;
            }

            var wild = all.Where(r => r.RegionId != seat.RegionId && StillGood(r, userId)).ToList();
            if (wild.Count == 0) return null;
            var bordering = wild.Where(r => HexCoord.Distance(r.Hex, seat.Hex) == 1).ToList();
            var pool = bordering.Count > 0 ? bordering : wild;
            return pool
                .OrderBy(r => bordering.Count > 0 ? r.Tier : 0)
                .ThenBy(r => HexCoord.Distance(r.Hex, seat.Hex))
                .ThenBy(r => r.Tier)
                .ThenBy(r => r.RegionId, StringComparer.Ordinal)
                .First();
        }
    }
}
