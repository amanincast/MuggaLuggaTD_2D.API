using System;
using System.Collections.Generic;
using System.Linq;
using Enums;
using Items.Models;
using StateManagement.Models;

namespace MuggaLuggaTD.Shared.Gameplay
{
    /// <summary>One boss influence: what it is called, which slot carries it, and what it does in a fight.</summary>
    public sealed class BossInfluence
    {
        /// <summary>Stored on the piece (<see cref="IItemData.BossInfluence"/>); never renamed.</summary>
        public string Id { get; }

        /// <summary>The stratum look whose boss drops it: 0 Foreman, 1 Crystal Matriarch, 2 Champion, 3 Heart Wyrm.</summary>
        public int Look { get; }

        /// <summary>
        /// The only slot this influence comes on (Mike, 2026-12-08: one slot per influence, so it cannot stack). The Furnace's three are
        /// another choice for slots that have one already: a piece holds one.
        /// </summary>
        public ItemTypes Slot { get; }

        /// <summary>"Influence of the Foreman".</summary>
        public string Name { get; }

        /// <summary>The effect in a line, for the item card.</summary>
        public string Effect { get; }

        /// <summary>The land whose boss leaves it: the Earth Kingdom's delve, or the Riftborn's world (riftborn-world §8).</summary>
        public OtherWorld World { get; }

        /// <summary>For the Riftborn's lords: the tier whose lords leave it (5 to 7, 8 for the Sovereign); 0 for the delve's bosses.</summary>
        public int RiftbornTier { get; }

        /// <summary>A delve stratum boss's influence.</summary>
        public BossInfluence(string id, int look, ItemTypes slot, string name, string effect)
        {
            Id = id; Look = look; Slot = slot; Name = name; Effect = effect; World = OtherWorld.Earth;
        }

        /// <summary>A Riftborn lord's influence: no delve look (-1), so it never joins a stratum boss's pool.</summary>
        public BossInfluence(string id, ItemTypes slot, int riftbornTier, string name, string effect)
        {
            Id = id; Look = -1; Slot = slot; Name = name; Effect = effect; World = OtherWorld.Riftborn; RiftbornTier = riftbornTier;
        }

        /// <summary>An influence of a world whose lords are neither the delve's nor the Riftborn's.</summary>
        public BossInfluence(string id, ItemTypes slot, OtherWorld world, string name, string effect)
        {
            Id = id; Look = -1; Slot = slot; Name = name; Effect = effect; World = world;
        }
    }

    /// <summary>
    /// Boss influences and delve trophies (design earth-kingdom §7 items 3-4, queue earth-kingdom #13; Mike's answers
    /// 2026-12-08 in the queue's ANSWERS.md).
    /// <list type="bullet">
    /// <item>A <b>stratum boss</b> (every 10th checkpoint) drops a piece carrying one of its <b>influences</b>:
    /// always on its first defeat this season, then <see cref="DropChance"/> a kill (Mike, 2026-12-10; the boss leg can
    /// be replayed from the checkpoint before it, so it is farmed).
    /// Each boss has a <b>pool</b> (<see cref="PoolOf"/>; one each for now, more later as content); each influence has
    /// its own slot. The piece is at least <see cref="MinimumRarity"/>: Magic on the first pass (depths 1-40), a tier higher each pass
    /// of 40 below that.</item>
    /// <item>The influence is a field of the piece, not a line: no Forge action adds, changes or removes it; Salvage
    /// destroys it with the piece. Its numbers are fixed here, so the piece's rolled stats are what a farmer chases.</item>
    /// <item><b>First defeat</b> of each stratum boss, per pass, per player, per season, pays season points
    /// (<see cref="FirstDefeatPoints"/>: 40/60/80/100, +80 a pass deeper).</item>
    /// <item><b>Trophies</b>: one per stratum boss beaten this season (<see cref="TrophiesFor"/>), derived from the
    /// season's deepest checkpoint, so the season's end clears them with it; the deepest goes to the Chronicles.</item>
    /// </list>
    /// </summary>
    public static class BossInfluenceRules
    {
        // -----------------------------------------------------------------
        // The influences
        // -----------------------------------------------------------------

        public const string StoneWard = "stone-ward";
        public const string CrystalSplit = "crystal-split";
        public const string RoyalStandard = "royal-standard";
        public const string TremorStep = "tremor-step";

        /// <summary>Stone Ward: when the wearer falls to this share of their health...</summary>
        public const float WardBelow = 0.25f;
        /// <summary>...a ward absorbs this share of their health. Once a fight.</summary>
        public const float WardShare = 0.30f;

        /// <summary>Crystal Split: one landed hit in this many...</summary>
        public const int SplitEvery = 5;
        /// <summary>...throws this many Earth bolts at other foes nearby...</summary>
        public const int SplitBolts = 2;
        /// <summary>...each this share of the hit's damage.</summary>
        public const float SplitShare = 0.40f;

        /// <summary>Royal Standard: while the wearer stands, the party deals this much more. Two wearers do not stack.</summary>
        public const float StandardDamage = 0.10f;

        // The Riftborn's lords (riftborn-world §8), one slot each, in slots the delve's four leave free.
        public const string RiftTear = "rift-tear";
        public const string StepAside = "step-aside";
        public const string DodgeEcho = "dodge-echo";

        /// <summary>Rift Tear: one landed hit in this many opens a tear at the struck foe...</summary>
        public const int TearEvery = 5;
        /// <summary>...pulling the other foes within this many world units toward it.</summary>
        public const float TearRadius = 2.5f;

        /// <summary>Step Aside: a hero who would fall steps out of the world for this long (seconds) instead, at 1 health. Once a fight.</summary>
        public const float StepAsideSeconds = 2f;

        /// <summary>Dodge Echo: this long (seconds) after a dodge, an echo strikes where the wearer stood...</summary>
        public const float EchoDelay = 0.5f;
        /// <summary>...foes within this many world units...</summary>
        public const float EchoRadius = 2f;
        /// <summary>...for this share of the wearer's last landed hit.</summary>
        public const float EchoShare = 0.60f;

        // The Sovereign's own (riftborn-world §8), on the one slot left but the rings.
        public const string LongVigil = "long-vigil";

        /// <summary>Long Vigil: for every this many seconds a boss has stood in the fight... <i>(tune)</i></summary>
        public const float VigilEvery = 4f;
        /// <summary>...the wearer deals it this much more...</summary>
        public const float VigilStep = 0.01f;
        /// <summary>...up to this much.</summary>
        public const float VigilMost = 0.30f;

        /// <summary>How much more its wearer deals a boss that has stood for <paramref name="seconds"/>: 0 to <see cref="VigilMost"/>.</summary>
        public static float VigilBonus(float seconds) =>
            Math.Min(VigilMost, VigilStep * (float)Math.Floor(Math.Max(0f, seconds) / VigilEvery));

        // The Underworld's (underworld §7), in the last two slots. Their effects come with its Wardens and its lord.
        public const string RisenServant = "risen-servant";
        public const string SoulRing = "soul-ring";

        /// <summary>Risen Servant: a foe the wearer fells has this chance to rise... <i>(tune)</i></summary>
        public const float RiseChance = 0.05f;
        /// <summary>...and fight for them for this long (seconds).</summary>
        public const float RisenSeconds = 6f;

        /// <summary>Soul Ring: each foe that falls near the wearer leaves a soul, and at this many they burst. <i>(tune)</i></summary>
        public const int SoulsToBurst = 30;

        // The Furnace's uniques (furnace §7.3): what a boss wave leaves, whichever boss it was. All six numbers (tune).
        public const string Searing = "searing";
        public const string Kindling = "kindling";
        public const string AshenHide = "ashen-hide";

        /// <summary>Searing: a landed hit leaves the ground alight for this long (seconds)...</summary>
        public const float SearSeconds = 2f;
        /// <summary>...this wide (world units)...</summary>
        public const float SearRadius = 1.2f;
        /// <summary>...and a foe that stands in it to the end takes this share of the hit.</summary>
        public const float SearShare = 0.30f;

        /// <summary>Kindling: each foe the wearer fells quickens their attacks by this much...</summary>
        public const float KindleStep = 0.03f;
        /// <summary>...up to this many times...</summary>
        public const int KindleMost = 10;
        /// <summary>...all of it kept for this long (seconds) after the last, then lost one at a time, each after this long.</summary>
        public const float KindleKeeps = 5f, KindleFades = 1f;

        /// <summary>How many of <paramref name="kindled"/> are left this long (seconds) after the last foe fell.</summary>
        public static int KindledAfter(int kindled, float idle) =>
            Math.Max(0, kindled - (int)Math.Min(Math.Max(0f, idle - KindleKeeps) / KindleFades, KindleMost));

        /// <summary>Ashen Hide: whoever strikes the wearer burns for this share of the wearer's last landed hit, over this long (seconds).</summary>
        public const float HideShare = 0.50f, HideSeconds = 3f;

        /// <summary>Tremor Step: a dodge leaves a ring this wide (world units)...</summary>
        public const float TremorRadius = 2.5f;
        /// <summary>...slowing foes in it by this share...</summary>
        public const float TremorSlow = 0.40f;
        /// <summary>...for this long (seconds).</summary>
        public const float TremorSeconds = 2f;

        public static readonly IReadOnlyList<BossInfluence> All = new[]
        {
            new BossInfluence(StoneWard, 0, ItemTypes.BodyArmor, "Influence of the Foreman",
                $"At a quarter health, a stone ward absorbs {Percent(WardShare)} of your health. Once a fight."),
            new BossInfluence(CrystalSplit, 1, ItemTypes.Weapon, "Influence of the Crystal Matriarch",
                $"One hit in {SplitEvery} splits into {SplitBolts} Earth bolts that seek other foes."),
            new BossInfluence(RoyalStandard, 2, ItemTypes.Helmet, "Influence of the Deposed King's Champion",
                $"While you stand, your party deals {Percent(StandardDamage)} more damage."),
            new BossInfluence(TremorStep, 3, ItemTypes.Boots, "Influence of the Heart Wyrm",
                $"A dodge leaves a tremor ring that slows foes by {Percent(TremorSlow)}."),
            new BossInfluence(RiftTear, ItemTypes.Gloves, 5, "Influence of the Outer Lords",
                $"One hit in {TearEvery} opens a small tear that pulls nearby foes together."),
            new BossInfluence(StepAside, ItemTypes.Amulet, 6, "Influence of the Middle Lords",
                $"A blow that would fell you steps you out of the world for {StepAsideSeconds:0} s instead. Once a fight."),
            new BossInfluence(DodgeEcho, ItemTypes.Cape, 7, "Influence of the Inner Lords",
                $"Your dodge leaves an echo that strikes where you stood for {Percent(EchoShare)} of your last hit."),
            new BossInfluence(LongVigil, ItemTypes.LegArmor, 8, "Influence of the Sovereign Beyond",
                $"You deal a boss {Percent(VigilStep)} more for every {VigilEvery:0} s it has stood, up to {Percent(VigilMost)}."),
            new BossInfluence(RisenServant, ItemTypes.Bracelet, OtherWorld.Underworld, "Influence of the Wardens",
                $"Foes you fell have a {Percent(RiseChance)} chance to rise and fight for you for {RisenSeconds:0} s."),
            new BossInfluence(SoulRing, ItemTypes.Offhand, OtherWorld.Underworld, "Influence of the Lord of Death",
                $"Foes that fall near you leave a soul. At {SoulsToBurst} they burst from you in a ring of green fire."),
            new BossInfluence(Searing, ItemTypes.Weapon, OtherWorld.Furnace, "Searing",
                $"Your hits leave the ground burning for {SearSeconds:0} s. It burns foes only."),
            new BossInfluence(Kindling, ItemTypes.Gloves, OtherWorld.Furnace, "Kindling",
                $"Each foe you fell quickens your attacks by {Percent(KindleStep)}, up to {KindleMost} times. It fades when you stop."),
            new BossInfluence(AshenHide, ItemTypes.BodyArmor, OtherWorld.Furnace, "Ashen Hide", "Whoever strikes you burns."),
        };

        /// <summary>The influences a world's own bosses leave, whichever of them fell.</summary>
        public static IReadOnlyList<BossInfluence> Of(OtherWorld world) => All.Where(i => i.World == world).ToList();

        /// <summary>The influence the Riftborn's lords of this road tier leave (5 to 7), or the Sovereign (8); or null.</summary>
        public static BossInfluence OfRiftbornTier(int tier) => All.FirstOrDefault(i => i.World == OtherWorld.Riftborn && i.RiftbornTier == tier);

        /// <summary>
        /// The looks whose boss stands in the deep and drops its influences: the Foreman, the Crystal Matriarch since her
        /// stratum was built (queue #9), the Deposed King's Champion since his (#10) and the Heart Wyrm since the Molten Root (#11):
        /// all four.
        /// </summary>
        public static readonly IReadOnlyCollection<int> LiveLooks = new[] { 0, 1, 2, 3 };

        public static BossInfluence Find(string id) =>
            string.IsNullOrEmpty(id) ? null : All.FirstOrDefault(i => i.Id == id);

        /// <summary>A boss's pool: the influences its kill may carry.</summary>
        public static IReadOnlyList<BossInfluence> PoolOf(int look) => All.Where(i => i.Look == look).ToList();

        // -----------------------------------------------------------------
        // The drop
        // -----------------------------------------------------------------

        /// <summary>
        /// The chance a replayed stratum boss's kill drops an influenced piece (Mike: 25%, the boss leg is replayable).
        /// Its first defeat always drops one (Mike, 2026-12-10), whatever Glimmer it gave back.
        /// </summary>
        public const double DropChance = 0.25;

        /// <summary>Of drops, the share one tier above the floor, and of those the share two above (a first pass).</summary>
        public const double StepUpChance = 0.25;
        public const double SecondStepChance = 0.20;

        /// <summary>Whether a won leg at this depth may drop an influence: a stratum boss whose look is live.</summary>
        public static bool Drops(int depth) =>
            DelveRules.IsStratumBoss(depth) && LiveLooks.Contains(DelveRules.Look(DelveRules.Stratum(depth)));

        /// <summary>The floor: Magic on the first pass (depth 1-40), a tier higher each pass below that, at most Legendary (GodLike in a season from before).</summary>
        public static ItemRarityTypes MinimumRarity(int depth, RarityOdds odds = RarityOdds.Worlds) =>
            ItemRarityRules.Step(ItemRarityTypes.Magic, DelveRules.Pass(DelveRules.Stratum(depth)), ItemRarityRules.Best(odds), odds);

        /// <summary>The piece's rarity: the floor, sometimes a tier or two above it.</summary>
        public static ItemRarityTypes RollRarity(int depth, Random random, RarityOdds odds = RarityOdds.Worlds) =>
            RollFrom(MinimumRarity(depth, odds), random, ItemRarityRules.BestAtHome, odds);

        /// <summary>
        /// An influenced piece's rarity from its floor: sometimes a tier or two above it, at most <paramref name="best"/>, the top of the
        /// land it falls in (worlds-story §6.1: no climb undoes how rare a world's own rarity is). GodLike in a season from before.
        /// </summary>
        public static ItemRarityTypes RollFrom(ItemRarityTypes floor, Random random, ItemRarityTypes best = ItemRarityRules.BestAtHome,
            RarityOdds odds = RarityOdds.Worlds)
        {
            int steps = 0;
            if (random.NextDouble() < StepUpChance)
            {
                steps++;
                if (random.NextDouble() < SecondStepChance) steps++;
            }
            return ItemRarityRules.Step(floor, steps, ItemRarityRules.Best(odds, best), odds);
        }

        /// <summary>
        /// A won leg's influenced piece, or null: none at this depth, the dice said no, or no template fits the
        /// influence's slot. <paramref name="firstDefeat"/> (the leg is a new deepest this season) skips the dice: a
        /// first defeat always drops one. Rolled at the leg's level like any drop, then the influence is written on it.
        /// </summary>
        public static ItemSaveData Roll(int depth, int level, IList<ItemTemplate> templates, bool firstDefeat, Random random,
            int lowestTier = 1, RarityOdds odds = RarityOdds.Worlds)
        {
            if (!Drops(depth) || templates == null) return null;
            if (!firstDefeat && random.NextDouble() >= DropChance) return null;
            return Make(depth, level, templates, random, lowestTier, odds);
        }

        /// <summary>The piece itself, with no chance roll (the roll above, and the debug route).</summary>
        public static ItemSaveData Make(int depth, int level, IList<ItemTemplate> templates, Random random, int lowestTier = 1,
            RarityOdds odds = RarityOdds.Worlds)
        {
            var pool = PoolOf(DelveRules.Look(DelveRules.Stratum(depth)));
            if (pool.Count == 0 || templates == null) return null;
            var influence = pool[random.Next(pool.Count)];
            return MakeWith(influence, level, templates, RollRarity(depth, random, odds), random, lowestTier);
        }

        /// <summary>
        /// A piece of <paramref name="influence"/>'s slot at <paramref name="rarity"/>, rolled as a drop at <paramref name="level"/>
        /// with its lowest gear tier, the influence written on it; null when no template fits the slot. The delve's stratum bosses
        /// and the Riftborn's lords both make theirs here.
        /// </summary>
        public static ItemSaveData MakeWith(BossInfluence influence, int level, IList<ItemTemplate> templates, ItemRarityTypes rarity,
            Random random, int lowestTier = 1)
        {
            if (influence == null || templates == null) return null;
            var fitting = templates.Where(t => t.ItemType == influence.Slot).ToList();
            var item = FirstStepsRules.RollPiece(fitting, random, level, rarity, lowestTier);
            if (item == null) return null;
            item.BossInfluence = influence.Id;
            return item;
        }

        /// <summary>The power an influence adds to its piece: about a Flawless gem's.</summary>
        public const float Power = 40f;

        // -----------------------------------------------------------------
        // First defeats and trophies
        // -----------------------------------------------------------------

        private static readonly double[] FirstPassPoints = { 40, 60, 80, 100 };

        /// <summary>Points added for each pass deeper (Mike: the Foreman at 50 is 120, at 90 is 200).</summary>
        public const double PointsPerPass = 80;

        /// <summary>
        /// Season points for beating the stratum boss at this depth for the first time this season (0 at any other
        /// depth). A player reaches each checkpoint for the first time once a season (legs go in order and the season's
        /// end clears the deepest), so "a new deepest at a stratum boss" is the first defeat.
        /// </summary>
        public static double FirstDefeatPoints(int depth)
        {
            if (!DelveRules.IsStratumBoss(depth)) return 0;
            int stratum = DelveRules.Stratum(depth);
            return FirstPassPoints[DelveRules.Look(stratum)] + PointsPerPass * DelveRules.Pass(stratum);
        }

        /// <summary>How many trophies a season's deepest holds: one per stratum boss beaten.</summary>
        public static int TrophyCount(int deepest) => Math.Max(0, deepest) / DelveRules.LegsPerStratum;

        /// <summary>The trophies of a season's deepest, shallowest first: the stratum each boss ended.</summary>
        public static IEnumerable<int> TrophiesFor(int deepest) => Enumerable.Range(1, TrophyCount(deepest));

        private static readonly string[] TrophyNames = { "the Foreman's Pick", "the Matriarch's Crystal", "the Champion's Crown", "the Wyrm's Heart" };
        private static readonly string[] Titles = { "Foreman-Breaker", "Crystal-Shatterer", "Kingsbane", "Wyrmslayer" };

        /// <summary>"The Foreman's Pick"; a pass deeper "the Foreman's Pick, Deeper", then ", Deepest".</summary>
        public static string TrophyName(int stratum)
        {
            string name = TrophyNames[DelveRules.Look(stratum)];
            int pass = DelveRules.Pass(stratum);
            name = char.ToUpperInvariant(name[0]) + name.Substring(1);
            return pass == 0 ? name : name + (pass == 1 ? ", Deeper" : ", Deepest");
        }

        /// <summary>
        /// The board title a season's deepest earns: the deepest boss beaten's ("Wyrmslayer"), with the pass after it
        /// past the first four ("Foreman-Breaker II"). Null before the first stratum boss.
        /// </summary>
        public static string TitleFor(int deepest)
        {
            int count = TrophyCount(deepest);
            if (count == 0) return null;
            int pass = DelveRules.Pass(count);
            string title = Titles[DelveRules.Look(count)];
            return pass == 0 ? title : title + " " + DelveRules.Numeral(pass + 1);
        }

        private static string Percent(float share) => $"{Math.Round(share * 100)}%";
    }
}
