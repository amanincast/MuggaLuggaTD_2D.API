using System;
using System.Collections.Generic;
using System.Linq;
using Abilities.Models;
using Enums;

namespace MuggaLuggaTD.Shared.Gameplay
{
    /// <summary>A character-wide stat a talent raises, read when the stat is used (never written onto stored values).</summary>
    public enum TalentStat
    {
        None,
        MaxHealth,
        Damage,
        MoveSpeed,
        DamageTaken,
        StatusDuration,
        /// <summary>The strength of the statuses this character applies (a burn's damage): their price from the hit.</summary>
        StatusPotency,
        /// <summary>A flat chance to dodge a hit, on top of what evasion gives (0.04 = 4%).</summary>
        Dodge,
        GarrisonPower,
    }

    /// <summary>How the Trainer draws a node (design 19a): its colour edge.</summary>
    public enum TalentKind
    {
        /// <summary>In every class's tree, same numbers (Iron Hide, Keen Edge, Hold the Line).</summary>
        Shared,
        /// <summary>A plain stat.</summary>
        Stat,
        /// <summary>Changes the class basic (gold edge).</summary>
        Shape,
        /// <summary>Touches the signature (violet edge).</summary>
        Signature,
        /// <summary>One of the two sides of an oath: pick one, one point.</summary>
        Oath,
    }

    /// <summary>Which of a hero's abilities a talent changes.</summary>
    public enum TalentTarget
    {
        Basic,
        Signature,
        Both,
    }

    /// <summary>
    /// What a fourth oath adds to a fight (level-40-talents §6): something new to do, not a number raised. The client's
    /// OathDeeds runs them; their numbers are <see cref="OathDeedNumbers"/>, which the oaths' words are made from too.
    /// </summary>
    public enum OathDeed
    {
        None,
        /// <summary>Warrior: heroes standing close take less damage.</summary>
        Rampart,
        /// <summary>Warrior: every few swings, one goes the whole way round, harder.</summary>
        Reckoning,
        /// <summary>Archer: each hit on the same foe makes the next stronger.</summary>
        Heartseeker,
        /// <summary>Archer: every few shots, arrows also fall around the target.</summary>
        RainOfArrows,
        /// <summary>Mage: a reaction passes the struck foe's statuses on.</summary>
        Conflux,
        /// <summary>Mage: the basic comes faster after the signature.</summary>
        Overload,
        /// <summary>Cleric: calls a fallen hero back, once a fight.</summary>
        RaiseTheFallen,
        /// <summary>Cleric: every few Smites, one bursts: it burns foes and heals heroes.</summary>
        Daybreak,
    }

    /// <summary>The fourth oaths' numbers, all to be tuned by the bench. The words at the Trainer and the fight read the same ones.</summary>
    public static class OathDeedNumbers
    {
        public const double RampartLess = 0.15;
        /// <summary>How near the Warrior a hero must stand, in the world's units.</summary>
        public const float RampartRadius = 3f;

        public const int ReckoningEvery = 4;
        public const double ReckoningDamage = 3.0;

        public const double HeartseekerPerHit = 0.05, HeartseekerMost = 0.30;
        public const float HeartseekerSeconds = 4f;

        public const int RainEvery = 6;
        /// <summary>Of the whole shot, every arrow it looses: one arrow's worth went unnoticed on the bench.</summary>
        public const double RainShare = 1.0;
        public const float RainRadius = 2.5f;

        public const float ConfluxSeconds = 2f, ConfluxRadius = 4f;
        public const int ConfluxFoes = 2;

        public const float OverloadSeconds = 4f;
        /// <summary>How many times as fast the basic comes.</summary>
        public const float OverloadHaste = 2f;

        public const double RaiseHealth = 0.60;
        public const float RaiseSafeSeconds = 3f;

        public const int DaybreakEvery = 4;
        /// <summary>The burst's share of the whole Smite, every bolt of it, and the healing's.</summary>
        public const double DaybreakShare = 1.0, DaybreakHeal = 0.20;
        public const float DaybreakRadius = 3f;
    }

    /// <summary>One thing a talent rank does.</summary>
    public sealed class TalentEffect
    {
        public TalentStat Stat { get; private set; }
        public TalentTarget Target { get; private set; }

        /// <summary>An ability change: the modifier, its property (null for chain) and its value a rank.</summary>
        public AbilityUpgradeModifierTypes? Modifier { get; private set; }
        public string Property { get; private set; }

        /// <summary>A rank's value: a fraction for percentages (0.04 = 4%), a count for counts.</summary>
        public double Value { get; private set; }

        /// <summary>
        /// A share of the ability's hit that becomes an element (0.5 = half). With <see cref="ToSecondElement"/>
        /// false it is the hero's own affinity; with it true, the second element (Fire, or Water for a Fire hero).
        /// </summary>
        public double ElementShare { get; private set; }
        public bool ToSecondElement { get; private set; }

        /// <summary>Raises the damage of the hero's own affinity, by <see cref="Value"/> a rank, on the target.</summary>
        public bool OwnAffinityDamage { get; private set; }

        /// <summary>What a fourth oath adds to a fight, or None.</summary>
        public OathDeed Deed { get; private set; }

        public static TalentEffect Does(OathDeed deed) => new TalentEffect { Deed = deed };

        public static TalentEffect Raise(TalentStat stat, double perRank) => new TalentEffect { Stat = stat, Value = perRank };

        public static TalentEffect Change(TalentTarget target, string property, AbilityUpgradeModifierTypes modifier, double perRank)
            => new TalentEffect { Target = target, Property = property, Modifier = modifier, Value = perRank };

        /// <summary>A percentage up (0.08 = +8%) or, negative, down (-0.04 = −4%), on an ability's property.</summary>
        public static TalentEffect Percent(TalentTarget target, string property, double perRank)
            => perRank >= 0
                ? Change(target, property, AbilityUpgradeModifierTypes.BaseMultiplierIncrease, perRank)
                : Change(target, property, AbilityUpgradeModifierTypes.BaseMultiplierDecrease, -perRank);

        /// <summary>A count more (projectiles, pierce, heal targets): flat, as the in-run picks add them.</summary>
        public static TalentEffect More(TalentTarget target, string property, int count)
            => Change(target, property, AbilityUpgradeModifierTypes.FlatIncrease, count);

        public static TalentEffect Chains(TalentTarget target, int count)
            => Change(target, null, AbilityUpgradeModifierTypes.ChainIncrease, count);

        public static TalentEffect Carry(TalentTarget target, double share, bool secondElement = false)
            => new TalentEffect { Target = target, ElementShare = share, ToSecondElement = secondElement };

        public static TalentEffect Mastery(double perRank)
            => new TalentEffect { Target = TalentTarget.Both, OwnAffinityDamage = true, Value = perRank };

        public bool IsStat => Stat != TalentStat.None;
        public bool IsAbilityChange => Modifier.HasValue || OwnAffinityDamage;
        public bool IsElement => ElementShare > 0;
        public bool IsDeed => Deed != OathDeed.None;
    }

    /// <summary>One node of a class's tree.</summary>
    public sealed class TalentNode
    {
        public string Id { get; }
        public string Name { get; }
        public TalentKind Kind { get; }
        public int MaxRank { get; }

        /// <summary>The row, 0 at the top: Tier I, Oath I, Tier II, Oath II, Tier III, Oath III, Tier IV, Oath IV.</summary>
        public int Row { get; }

        /// <summary>What a rank does, in the Trainer's words (design nodes.md).</summary>
        public string Effect { get; }

        /// <summary>For an oath: how it plays, one line (the oath card, design 19b). Null otherwise.</summary>
        public string Flavour { get; }

        public IReadOnlyList<TalentEffect> Effects { get; }

        public bool IsOath => Kind == TalentKind.Oath;

        public TalentNode(string id, string name, TalentKind kind, int row, int maxRank, string effect,
            params TalentEffect[] effects)
            : this(id, name, kind, row, maxRank, effect, null, effects) { }

        public TalentNode(string id, string name, TalentKind kind, int row, int maxRank, string effect, string flavour,
            params TalentEffect[] effects)
        {
            Id = id; Name = name; Kind = kind; Row = row; MaxRank = maxRank; Effect = effect; Flavour = flavour;
            Effects = effects ?? Array.Empty<TalentEffect>();
        }
    }

    /// <summary>One class's tree: its basic, and its nodes.</summary>
    public sealed class TalentTree
    {
        public string Class { get; }
        public string Name { get; }
        public string Basic { get; }
        public IReadOnlyList<TalentNode> Nodes { get; }

        public TalentTree(string className, string name, string basic, params TalentNode[] nodes)
        {
            Class = className; Name = name; Basic = basic; Nodes = nodes;
        }

        public TalentNode Node(string id) => Nodes.FirstOrDefault(n => n.Id == id);
        public IEnumerable<TalentNode> Row(int row) => Nodes.Where(n => n.Row == row);
    }

    /// <summary>
    /// The Trainer (design 19a–19c, Mike 2026-11-29: "far better than what we had"): permanent talents, one
    /// point per level and one more at 10, 20, 30 and 40, spent in the hero's own class tree.
    ///
    /// <para><b>Talents shape the class basic; awakening grows the signature.</b> Each class has one tree in
    /// eight rows: Tier I (open), Oath I (10 spent), Tier II (10), Oath II (20), Tier III (20), Oath III (30), and from
    /// level 40 Tier IV (30) and Oath IV (40). An oath is pick one of two, one point. The first three change numbers:
    /// more arrows, chains, the hero's element on every hit. The fourth gives the hero something new to do in a fight
    /// (<see cref="OathDeed"/>). A tree holds 54 points against the 49 a level 45 hero has.</para>
    ///
    /// <para><b>Shared because power is priced from it.</b> Each point spent is worth
    /// <see cref="PowerPerPoint"/>, oaths included, and Hold the Line raises a garrison's worth, so the server
    /// must read the same trees the Trainer shows. What a character has learnt is <b>written only by the
    /// server</b> (learn and respec), and every save is put back to that record.</para>
    ///
    /// <para>Node ids are unique across the four trees (the shared nodes are one id in all four), so a
    /// rank's effect can be read without the class. The class decides only what may be learnt.</para>
    /// </summary>
    public static class TalentRules
    {
        public const float PowerPerPoint = 25f;

        /// <summary>Gold to unlearn everything, per character level.</summary>
        public const long RespecGoldPerLevel = 50;

        /// <summary>Levels that grant a bonus point on top of the level's own.</summary>
        public static readonly int[] BonusLevels = { 10, 20, 30, 40 };

        /// <summary>The rows, top to bottom.</summary>
        public const int TierI = 0, OathI = 1, TierII = 2, OathII = 3, TierIII = 4, OathIII = 5, TierIV = 6, OathIV = 7;
        public const int RowCount = 8;

        /// <summary>The rows that hold an oath, top to bottom: the one list of them.</summary>
        public static readonly IReadOnlyList<int> OathRows = new[] { OathI, OathII, OathIII, OathIV };

        /// <summary>The level the fourth tier and the fourth oath open at, whatever is spent; the free respec too.</summary>
        public const long FourthRowLevel = 40;

        /// <summary>The share of a basic's hit an oath turns into an element (Claude Code, 2026-11-29).</summary>
        public const double ElementShare = 0.5;

        private const TalentTarget B = TalentTarget.Basic, S = TalentTarget.Signature;

        // ---- The shared nodes ------------------------------------------------------------------

        private static TalentNode IronHide() => new TalentNode("iron-hide", "Iron Hide", TalentKind.Shared, TierI, 3,
            "+4% health", TalentEffect.Raise(TalentStat.MaxHealth, 0.04));
        private static TalentNode KeenEdge() => new TalentNode("keen-edge", "Keen Edge", TalentKind.Shared, TierI, 3,
            "+3% damage (all abilities)", TalentEffect.Raise(TalentStat.Damage, 0.03));
        private static TalentNode HoldTheLine() => new TalentNode("hold-the-line", "Hold the Line", TalentKind.Shared, TierII, 3,
            "+5% power when defending land", TalentEffect.Raise(TalentStat.GarrisonPower, 0.05));

        private static TalentNode StatNode(string id, string name, int row, int ranks, string effect, TalentStat stat, double perRank)
            => new TalentNode(id, name, TalentKind.Stat, row, ranks, effect, TalentEffect.Raise(stat, perRank));

        private static TalentNode BasicDamage(string id, string name, string basic) => new TalentNode(id, name, TalentKind.Shape, TierIV, 3,
            $"{basic}: +8% damage", TalentEffect.Percent(B, "Damage", 0.08));
        private static TalentNode SignatureDamage(string id, string name) => new TalentNode(id, name, TalentKind.Signature, TierIV, 3,
            "Signature: +8% damage", TalentEffect.Percent(S, "Damage", 0.08));
        private static TalentNode FourthOath(string id, string name, OathDeed deed, string effect, string flavour)
            => new TalentNode(id, name, TalentKind.Oath, OathIV, 1, effect, flavour, TalentEffect.Does(deed));

        private static string Pct(double share) => Math.Round(share * 100).ToString(System.Globalization.CultureInfo.InvariantCulture) + "%";
        private static string Sec(float seconds) => seconds.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture);
        private static string Nth(int n) => n == 4 ? "fourth" : n == 5 ? "fifth" : n == 6 ? "sixth" : n + "th";

        // ---- The four trees (design nodes.md) ------------------------------------------------------------

        public static readonly TalentTree Warrior = new TalentTree("Warrior", "The Shieldbearer's Road", "Sweeping Slash",
            IronHide(), KeenEdge(),
            new TalentNode("long-reach", "Long Reach", TalentKind.Shape, TierI, 3, "Sweeping Slash: +8% reach",
                TalentEffect.Percent(B, "Range", 0.08)),
            StatNode("shield-wall", "Shield Wall", TierI, 3, "−3% damage taken", TalentStat.DamageTaken, -0.03),
            StatNode("quick-feet", "Quick Feet", TierI, 3, "+2% move speed", TalentStat.MoveSpeed, 0.02),

            new TalentNode("cleaving-arc", "Cleaving Arc", TalentKind.Oath, OathI, 1,
                "Sweeping Slash: +25% arc width and 10% more reach.", "More of the crowd in every swing.",
                TalentEffect.Percent(B, "CollisionScale", 0.25), TalentEffect.Percent(B, "Range", 0.10)),
            new TalentNode("elemental-edge", "Elemental Edge", TalentKind.Oath, OathI, 1,
                "Sweeping Slash carries your affinity: half of each hit becomes your element, so every swing applies your status.", "Every blow burns, chills or shocks.",
                TalentEffect.Carry(B, ElementShare)),

            HoldTheLine(),
            new TalentNode("relentless", "Relentless", TalentKind.Signature, TierII, 3, "Signature: −5% cooldown",
                TalentEffect.Percent(S, "ActivationCooldown", -0.05)),
            StatNode("rending", "Rending", TierII, 3, "+8% status duration", TalentStat.StatusDuration, 0.08),
            StatNode("thick-skin", "Thick Skin", TierII, 3, "+5% health", TalentStat.MaxHealth, 0.05),
            new TalentNode("heavy-hand", "Heavy Hand", TalentKind.Shape, TierII, 3, "Sweeping Slash: +6% damage",
                TalentEffect.Percent(B, "Damage", 0.06)),

            new TalentNode("juggernaut", "Juggernaut", TalentKind.Oath, OathII, 1,
                "−10% damage taken and +5% dodge.", "You hold the line while the party works.",
                TalentEffect.Raise(TalentStat.DamageTaken, -0.10), TalentEffect.Raise(TalentStat.Dodge, 0.05)),
            new TalentNode("flurry", "Flurry", TalentKind.Oath, OathII, 1,
                "Sweeping Slash swings 25% faster (−25% cooldown).", "A storm of small cuts.",
                TalentEffect.Percent(B, "ActivationCooldown", -0.25)),

            StatNode("executioner", "Executioner", TierIII, 2, "+5% damage", TalentStat.Damage, 0.05),
            StatNode("footwork", "Footwork", TierIII, 2, "+4% dodge", TalentStat.Dodge, 0.04),
            StatNode("deep-wounds", "Deep Wounds", TierIII, 2, "+10% status potency", TalentStat.StatusPotency, 0.10),
            StatNode("iron-will", "Iron Will", TierIII, 2, "+6% health", TalentStat.MaxHealth, 0.06),

            new TalentNode("unbreakable", "Unbreakable", TalentKind.Oath, OathIII, 1,
                "+10% health and −8% damage taken.", "The last one standing.",
                TalentEffect.Raise(TalentStat.MaxHealth, 0.10), TalentEffect.Raise(TalentStat.DamageTaken, -0.08)),
            new TalentNode("earthsplitter", "Earthsplitter", TalentKind.Oath, OathIII, 1,
                "Signature: +25% area and +15% damage.", "The signature lands like a falling wall.",
                TalentEffect.Percent(S, "CollisionScale", 0.25), TalentEffect.Percent(S, "Damage", 0.15)),

            BasicDamage("master-at-arms", "Master at Arms", "Sweeping Slash"),
            SignatureDamage("aftershock", "Aftershock"),
            StatNode("colossus", "Colossus", TierIV, 3, "+5% health", TalentStat.MaxHealth, 0.05),
            StatNode("unyielding", "Unyielding", TierIV, 3, "−2% damage taken", TalentStat.DamageTaken, -0.02),

            FourthOath("rampart", "Rampart", OathDeed.Rampart,
                $"Heroes standing close to this one, this one included, take {Pct(OathDeedNumbers.RampartLess)} less damage.", "Stay near, and stay standing."),
            FourthOath("reckoning", "Reckoning", OathDeed.Reckoning,
                $"Every {Nth(OathDeedNumbers.ReckoningEvery)} Sweeping Slash swings the whole way round for {OathDeedNumbers.ReckoningDamage:0.#} times the damage.", "Get surrounded on purpose."));

        public static readonly TalentTree Archer = new TalentTree("Archer", "Skirmisher's Road", "Bow Attack",
            IronHide(), KeenEdge(),
            new TalentNode("long-draw", "Long Draw", TalentKind.Shape, TierI, 3, "Bow Attack: +8% range",
                TalentEffect.Percent(B, "Range", 0.08)),
            new TalentNode("steady-hands", "Steady Hands", TalentKind.Shape, TierI, 3, "Bow Attack: −4% cooldown",
                TalentEffect.Percent(B, "ActivationCooldown", -0.04)),
            StatNode("quick-feet", "Quick Feet", TierI, 3, "+2% move speed", TalentStat.MoveSpeed, 0.02),

            new TalentNode("piercing-shot", "Piercing Shot", TalentKind.Oath, OathI, 1,
                "Bow Attack passes through 2 foes (+2 pierce).", "One arrow, a line of foes.",
                TalentEffect.More(B, "PierceCount", 2)),
            new TalentNode("split-arrow", "Split Arrow", TalentKind.Oath, OathI, 1,
                "Bow Attack looses 3 arrows in a spread (+2 projectiles), each 15% weaker.", "A fan of arrows into the crowd.",
                TalentEffect.More(B, "ProjectileCount", 2), TalentEffect.Percent(B, "Damage", -0.15)),

            HoldTheLine(),
            new TalentNode("hunters-focus", "Hunter's Focus", TalentKind.Signature, TierII, 3, "Signature: −5% cooldown",
                TalentEffect.Percent(S, "ActivationCooldown", -0.05)),
            StatNode("barbed-tips", "Barbed Tips", TierII, 3, "+8% status duration", TalentStat.StatusDuration, 0.08),
            StatNode("fleet", "Fleet", TierII, 3, "+3% dodge", TalentStat.Dodge, 0.03),
            new TalentNode("heavy-draw", "Heavy Draw", TalentKind.Shape, TierII, 3, "Bow Attack: +6% damage",
                TalentEffect.Percent(B, "Damage", 0.06)),

            new TalentNode("elemental-quiver", "Elemental Quiver", TalentKind.Oath, OathII, 1,
                "Bow Attack carries your affinity: half of each hit becomes your element, so every arrow applies your status.", "Every arrow is your element.",
                TalentEffect.Carry(B, ElementShare)),
            new TalentNode("ricochet", "Ricochet", TalentKind.Oath, OathII, 1,
                "Bow Attack bounces to 1 more foe (+1 chain).", "Arrows that find a second mark.",
                TalentEffect.Chains(B, 1)),

            new TalentNode("eagle-eye", "Eagle Eye", TalentKind.Signature, TierIII, 2, "Signature: +10% range",
                TalentEffect.Percent(S, "Range", 0.10)),
            StatNode("lethal", "Lethal", TierIII, 2, "+5% damage", TalentStat.Damage, 0.05),
            StatNode("evasive", "Evasive", TierIII, 2, "+4% dodge", TalentStat.Dodge, 0.04),
            StatNode("venomcraft", "Venomcraft", TierIII, 2, "+10% status potency", TalentStat.StatusPotency, 0.10),

            new TalentNode("deadeye", "Deadeye", TalentKind.Oath, OathIII, 1,
                "Bow Attack: +30% range and +2 pierce more.", "Shoot them before they see you.",
                TalentEffect.Percent(B, "Range", 0.30), TalentEffect.More(B, "PierceCount", 2)),
            new TalentNode("arrowstorm", "Arrowstorm", TalentKind.Oath, OathIII, 1,
                "Bow Attack: +2 arrows more and −15% cooldown.", "The sky goes dark.",
                TalentEffect.More(B, "ProjectileCount", 2), TalentEffect.Percent(B, "ActivationCooldown", -0.15)),

            BasicDamage("broadheads", "Broadheads", "Bow Attack"),
            SignatureDamage("trophy-hunter", "Trophy Hunter"),
            StatNode("weathered", "Weathered", TierIV, 3, "+5% health", TalentStat.MaxHealth, 0.05),
            StatNode("killing-ground", "Killing Ground", TierIV, 3, "+4% damage", TalentStat.Damage, 0.04),

            FourthOath("heartseeker", "Heartseeker", OathDeed.Heartseeker,
                $"Each arrow that hits a foe makes the next on it {Pct(OathDeedNumbers.HeartseekerPerHit)} stronger, up to {Pct(OathDeedNumbers.HeartseekerMost)}. {Sec(OathDeedNumbers.HeartseekerSeconds)} seconds without a hit on it and it is gone.", "Pick one, and don't look away."),
            FourthOath("rain-of-arrows", "Rain of Arrows", OathDeed.RainOfArrows,
                $"Every {Nth(OathDeedNumbers.RainEvery)} shot, arrows also fall around the target, for {Pct(OathDeedNumbers.RainShare)} of what the whole shot does.", "The crowd has nowhere to stand."));

        public static readonly TalentTree Mage = new TalentTree("Mage", "The Spellwright's Road", "Magic Missile",
            IronHide(), KeenEdge(),
            new TalentNode("far-sight", "Far Sight", TalentKind.Shape, TierI, 3, "Magic Missile: +8% range",
                TalentEffect.Percent(B, "Range", 0.08)),
            new TalentNode("focus", "Focus", TalentKind.Signature, TierI, 3, "Signature: −4% cooldown",
                TalentEffect.Percent(S, "ActivationCooldown", -0.04)),
            StatNode("attunement", "Attunement", TierI, 3, "+6% status potency", TalentStat.StatusPotency, 0.06),

            new TalentNode("twin-missiles", "Twin Missiles", TalentKind.Oath, OathI, 1,
                "Magic Missile fires 2 missiles (+1 projectile).", "Two at once.",
                TalentEffect.More(B, "ProjectileCount", 1)),
            new TalentNode("seeking-spark", "Seeking Spark", TalentKind.Oath, OathI, 1,
                "Magic Missile jumps to 2 more foes (+2 chain); Magic Missile −10% damage.", "It does not stop at one.",
                TalentEffect.Chains(B, 2), TalentEffect.Percent(B, "Damage", -0.10)),

            HoldTheLine(),
            new TalentNode("overcharge", "Overcharge", TalentKind.Shape, TierII, 3, "Magic Missile: +6% damage",
                TalentEffect.Percent(B, "Damage", 0.06)),
            StatNode("lingering", "Lingering", TierII, 3, "+8% status duration", TalentStat.StatusDuration, 0.08),
            StatNode("spellguard", "Spellguard", TierII, 3, "−3% damage taken", TalentStat.DamageTaken, -0.03),
            new TalentNode("mana-flow", "Mana Flow", TalentKind.Shape, TierII, 3, "Magic Missile: −4% cooldown",
                TalentEffect.Percent(B, "ActivationCooldown", -0.04)),

            new TalentNode("second-nature", "Second Nature", TalentKind.Oath, OathII, 1,
                "Magic Missile carries your affinity: half of each hit becomes your element, so every missile applies your status.", "Your element in every missile.",
                TalentEffect.Carry(B, ElementShare)),
            new TalentNode("cataclysm", "Cataclysm", TalentKind.Oath, OathII, 1,
                "Signature: +30% damage, but +20% cooldown.", "Fewer, bigger casts.",
                TalentEffect.Percent(S, "Damage", 0.30), TalentEffect.Percent(S, "ActivationCooldown", 0.20)),

            StatNode("spellweave", "Spellweave", TierIII, 2, "+5% damage", TalentStat.Damage, 0.05),
            StatNode("blink", "Blink", TierIII, 2, "+4% dodge", TalentStat.Dodge, 0.04),
            new TalentNode("deep-focus", "Deep Focus", TalentKind.Signature, TierIII, 2, "Signature: −5% cooldown",
                TalentEffect.Percent(S, "ActivationCooldown", -0.05)),
            new TalentNode("mastery", "Elemental Mastery", TalentKind.Stat, TierIII, 2, "+8% damage of your affinity",
                TalentEffect.Mastery(0.08)),

            new TalentNode("dual-casting", "Dual Casting", TalentKind.Oath, OathIII, 1,
                "Magic Missile carries Fire too (Water if you are Fire): half of each hit, so one hero applies two statuses and can set off reactions alone.", "Two statuses from one hero.",
                TalentEffect.Carry(B, ElementShare, secondElement: true)),
            new TalentNode("missile-storm", "Missile Storm", TalentKind.Oath, OathIII, 1,
                "Magic Missile: +2 missiles more and +1 chain.", "A swarm.",
                TalentEffect.More(B, "ProjectileCount", 2), TalentEffect.Chains(B, 1)),

            BasicDamage("runecraft", "Runecraft", "Magic Missile"),
            SignatureDamage("deep-well", "Deep Well"),
            StatNode("warded-robes", "Warded Robes", TierIV, 3, "+5% health", TalentStat.MaxHealth, 0.05),
            StatNode("long-study", "Long Study", TierIV, 3, "+8% status potency", TalentStat.StatusPotency, 0.08),

            FourthOath("conflux", "Conflux", OathDeed.Conflux,
                $"Once every {Sec(OathDeedNumbers.ConfluxSeconds)} seconds, a reaction this hero sets off passes the struck foe's statuses to {OathDeedNumbers.ConfluxFoes} foes near it.", "One spark, three fires."),
            FourthOath("overload", "Overload", OathDeed.Overload,
                $"For {Sec(OathDeedNumbers.OverloadSeconds)} seconds after the signature, Magic Missile comes round {(OathDeedNumbers.OverloadHaste == 2f ? "twice" : Sec(OathDeedNumbers.OverloadHaste) + " times")} as fast.", "Cast big, then empty your hands."));

        public static readonly TalentTree Cleric = new TalentTree("Cleric", "The Pilgrim's Road", "Smite",
            IronHide(), KeenEdge(),
            new TalentNode("mercy", "Mercy", TalentKind.Shape, TierI, 3, "Smite: +8% healing",
                TalentEffect.Percent(B, "Healing", 0.08)),
            new TalentNode("devotion", "Devotion", TalentKind.Signature, TierI, 3, "Signature: −4% cooldown",
                TalentEffect.Percent(S, "ActivationCooldown", -0.04)),
            new TalentNode("steady-light", "Steady Light", TalentKind.Shape, TierI, 3, "Smite: +8% range",
                TalentEffect.Percent(B, "Range", 0.08)),

            new TalentNode("shepherd", "Shepherd", TalentKind.Oath, OathI, 1,
                "Smite heals the 2 most wounded (+1 heal target).", "No one is left behind.",
                TalentEffect.More(B, "HealTargetCount", 1)),
            new TalentNode("zealot", "Zealot", TalentKind.Oath, OathI, 1,
                "Smite carries your affinity (half of each hit) and passes through 1 foe (+1 pierce).", "The light cuts deeper.",
                TalentEffect.Carry(B, ElementShare), TalentEffect.More(B, "PierceCount", 1)),

            HoldTheLine(),
            new TalentNode("sanctified", "Sanctified", TalentKind.Signature, TierII, 3, "Signature: +8% heal and ward radius",
                TalentEffect.Percent(S, "Healing", 0.08), TalentEffect.Percent(S, "SupportRadius", 0.08)),
            StatNode("faithful-ward", "Faithful Ward", TierII, 3, "−3% damage taken", TalentStat.DamageTaken, -0.03),
            new TalentNode("fervor", "Fervor", TalentKind.Shape, TierII, 3, "Smite: +6% damage",
                TalentEffect.Percent(B, "Damage", 0.06)),
            new TalentNode("litany", "Litany", TalentKind.Shape, TierII, 3, "Smite: −4% cooldown",
                TalentEffect.Percent(B, "ActivationCooldown", -0.04)),

            // Circle of Mercy ("Halo" until 2026-12-24, when a reaction took the name; the id stays, saves hold it): +1 heal target for Mend; Sanctuary is a ward over an area with no targets, so its radius
            // grows by 35% instead (Claude Code's default, 2026-11-29; Cowork may change it).
            new TalentNode("halo", "Circle of Mercy", TalentKind.Oath, OathII, 1,
                "Mend: +1 heal target and +20% radius. Sanctuary: +35% radius.", "No one stands outside it.",
                TalentEffect.More(S, "HealTargetCount", 1), TalentEffect.Percent(S, "SupportRadius", 0.20)),
            new TalentNode("judgment", "Judgment", TalentKind.Oath, OathII, 1,
                "Smite jumps to 2 more foes (+2 chain).", "Judgment passes from one to the next.",
                TalentEffect.Chains(B, 2)),

            StatNode("faith", "Faith", TierIII, 2, "+6% health", TalentStat.MaxHealth, 0.06),
            StatNode("radiant", "Radiant", TierIII, 2, "+10% status potency", TalentStat.StatusPotency, 0.10),
            StatNode("swift-step", "Swift Step", TierIII, 2, "+5% move speed", TalentStat.MoveSpeed, 0.05),
            new TalentNode("grace", "Grace", TalentKind.Signature, TierIII, 2, "Signature: +8% healing",
                TalentEffect.Percent(S, "Healing", 0.08)),

            new TalentNode("saints-grace", "Saint's Grace", TalentKind.Oath, OathIII, 1,
                "Smite heals the 3 most wounded, and the signature's cooldown −15%.", "Grace for everyone.",
                TalentEffect.More(B, "HealTargetCount", 2), TalentEffect.Percent(S, "ActivationCooldown", -0.15)),
            new TalentNode("wrath", "Wrath", TalentKind.Oath, OathIII, 1,
                "Smite looses 3 bolts (+2 projectiles) and deals +20% damage.", "Mercy can wait.",
                TalentEffect.More(B, "ProjectileCount", 2), TalentEffect.Percent(B, "Damage", 0.20)),

            BasicDamage("bright-edge", "Bright Edge", "Smite"),
            new TalentNode("blessed-hands", "Blessed Hands", TalentKind.Signature, TierIV, 3, "Signature: +8% healing",
                TalentEffect.Percent(S, "Healing", 0.08)),
            StatNode("pilgrims-heart", "Pilgrim's Heart", TierIV, 3, "+5% health", TalentStat.MaxHealth, 0.05),
            StatNode("shelter", "Shelter", TierIV, 3, "−2% damage taken", TalentStat.DamageTaken, -0.02),

            FourthOath("raise-the-fallen", "Raise the Fallen", OathDeed.RaiseTheFallen,
                $"Once a fight, when another hero falls and this one stands, they are called back at {Pct(OathDeedNumbers.RaiseHealth)} health, and nothing hurts them for {Sec(OathDeedNumbers.RaiseSafeSeconds)} seconds.", "The only magic that raises the dead."),
            FourthOath("daybreak", "Daybreak", OathDeed.Daybreak,
                $"Every {Nth(OathDeedNumbers.DaybreakEvery)} Smite that lands bursts: foes around take {Pct(OathDeedNumbers.DaybreakShare)} of what the whole Smite does, and heroes near are healed for {Pct(OathDeedNumbers.DaybreakHeal)} of it.", "Fight in the thick of your own."));

        public static readonly IReadOnlyList<TalentTree> Trees = new[] { Warrior, Archer, Mage, Cleric };

        /// <summary>Circle of Mercy's extra radius for a ward signature (Sanctuary), instead of its heal target.</summary>
        public const double HaloWardRadius = 0.35;

        private static readonly Dictionary<string, TalentNode> ById = Trees
            .SelectMany(t => t.Nodes).GroupBy(n => n.Id).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);

        /// <summary>The class's tree, or null for a character with no class (an enemy).</summary>
        public static TalentTree TreeFor(string className)
            => string.IsNullOrEmpty(className) ? null
                : Trees.FirstOrDefault(t => string.Equals(t.Class, className, StringComparison.OrdinalIgnoreCase));

        /// <summary>Any tree's node by id (ids are unique across trees).</summary>
        public static TalentNode Node(string id) => id != null && ById.TryGetValue(id, out var node) ? node : null;

        /// <summary>Points spent in the rows above a row before it opens: 0, then 10, 20, 30 and, for the last oath, 40.</summary>
        public static int RowGate(int row)
        {
            switch (row)
            {
                case TierI: return 0;
                case OathI:
                case TierII: return 10;
                case OathII:
                case TierIII: return 20;
                case OathIII:
                case TierIV: return 30;
                case OathIV: return 40;
                default: throw new ArgumentOutOfRangeException(nameof(row));
            }
        }

        /// <summary>The level a hero must be for a row, however much is spent: 40 for the last two, 1 for the rest.</summary>
        public static long RowLevel(int row) => row == TierIV || row == OathIV ? FourthRowLevel : 1;

        /// <summary>Whether a row is open to a hero of <paramref name="level"/> holding <paramref name="ranks"/>.</summary>
        public static bool IsOpen(IReadOnlyDictionary<string, int> ranks, long level, int row)
            => level >= RowLevel(row) && SpentAbove(ranks, row) >= RowGate(row);

        public static bool IsOathRow(int row) => OathRows.Contains(row);

        /// <summary>What a hero's fourth oath does in a fight, or None.</summary>
        public static OathDeed DeedOf(IReadOnlyDictionary<string, int> ranks)
        {
            if (ranks == null || ranks.Count == 0) return OathDeed.None;
            // Asked at every blow of a fight, so it looks no further than the eight.
            _deeds ??= Trees.SelectMany(t => t.Row(OathIV)).Select(n => (n.Id, n.Effects.First(e => e.Deed != OathDeed.None).Deed)).ToArray();
            foreach (var (id, deed) in _deeds)
                if (ranks.TryGetValue(id, out int rank) && rank > 0) return deed;
            return OathDeed.None;
        }

        private static (string Id, OathDeed Deed)[] _deeds;

        /// <summary>Points a character of <paramref name="level"/> has earned.</summary>
        public static int PointsFor(long level)
        {
            if (level < 1) return 0;
            int points = (int)Math.Min(level, CharacterProgression.MaxLevel);
            foreach (var bonus in BonusLevels)
                if (level >= bonus) points++;
            return points;
        }

        public static int RankOf(IReadOnlyDictionary<string, int> ranks, string id)
            => ranks != null && id != null && ranks.TryGetValue(id, out var r) ? Math.Max(0, r) : 0;

        private static IEnumerable<(TalentNode node, int rank)> Held(IReadOnlyDictionary<string, int> ranks)
        {
            if (ranks == null) yield break;
            foreach (var entry in ranks)
            {
                var node = Node(entry.Key);
                if (node == null || entry.Value <= 0) continue;
                yield return (node, Math.Min(node.MaxRank, entry.Value));
            }
        }

        /// <summary>Points spent on known nodes (an old or unknown id counts nothing).</summary>
        public static int Spent(IReadOnlyDictionary<string, int> ranks) => Held(ranks).Sum(h => h.rank);

        /// <summary>Points spent in the rows above <paramref name="row"/>.</summary>
        public static int SpentAbove(IReadOnlyDictionary<string, int> ranks, int row)
            => Held(ranks).Where(h => h.node.Row < row).Sum(h => h.rank);

        public static int Unspent(IReadOnlyDictionary<string, int> ranks, long level)
            => Math.Max(0, PointsFor(level) - Spent(ranks));

        /// <summary>
        /// The free points this tree still has room for in the rows the hero's level has opened. Those are full at 41, so at level 39
        /// a hero has a point nothing can be bought with yet: it is saved, not waiting to be spent, and nothing should ask the player to.
        /// </summary>
        public static int Spendable(IReadOnlyDictionary<string, int> ranks, long level, string className)
        {
            var tree = TreeFor(className);
            if (tree == null) return 0;
            int room = tree.Nodes.Where(n => !n.IsOath && level >= RowLevel(n.Row)).Sum(n => n.MaxRank - Math.Min(n.MaxRank, RankOf(ranks, n.Id)))
                + OathRows.Count(row => level >= RowLevel(row) && SwornIn(ranks, row) == null);
            return Math.Min(room, Unspent(ranks, level));
        }

        /// <summary>The most points this class's tree can hold: every talent, and one side of each oath.</summary>
        public static int Holds(string className)
        {
            var tree = TreeFor(className);
            return tree == null ? 0 : tree.Nodes.Where(n => !n.IsOath).Sum(n => n.MaxRank) + OathRows.Count;
        }

        /// <summary>The oath sworn in an oath row, or null.</summary>
        public static TalentNode SwornIn(IReadOnlyDictionary<string, int> ranks, int row)
            => Held(ranks).Where(h => h.node.Row == row && h.node.IsOath).Select(h => h.node).FirstOrDefault();

        /// <summary>
        /// The oath row a hero has opened but not sworn, or null: the gold OATH mark and the oath card (19b).
        /// Only once the hero also has a point to swear it with.
        /// </summary>
        public static int? OathWaiting(IReadOnlyDictionary<string, int> ranks, long level, string className)
        {
            if (TreeFor(className) == null || Unspent(ranks, level) <= 0) return null;
            foreach (var row in OathRows)
                if (IsOpen(ranks, level, row) && SwornIn(ranks, row) == null)
                    return row;
            return null;
        }

        /// <summary>
        /// Why one more rank of <paramref name="id"/> cannot be learnt by a hero of <paramref name="className"/>,
        /// or null if it can. The words are the player's: the server sends them back as its refusal.
        /// </summary>
        public static string WhyNot(IReadOnlyDictionary<string, int> ranks, long level, string id, string className)
        {
            var tree = TreeFor(className);
            if (tree == null) return "This hero has no class to train.";
            var node = tree.Node(id);
            if (node == null) return Node(id) == null ? "There is no such talent." : $"{Node(id).Name} is not in a {tree.Class}'s tree.";
            if (RankOf(ranks, id) >= node.MaxRank) return node.IsOath ? $"{node.Name} is already sworn." : $"{node.Name} is already at its highest rank.";
            if (level < RowLevel(node.Row)) return $"{node.Name} opens at level {RowLevel(node.Row)}.";
            if (Unspent(ranks, level) <= 0) return "No points left to spend. Each level brings one.";
            int gate = RowGate(node.Row);
            if (SpentAbove(ranks, node.Row) < gate)
                return node.IsOath ? $"{node.Name} can be sworn once {gate} points are spent." : $"{node.Name} opens once {gate} points are spent above it.";
            var sworn = node.IsOath ? SwornIn(ranks, node.Row) : null;
            if (sworn != null && sworn.Id != node.Id) return $"{sworn.Name} is already sworn. Only a respec unswears it.";
            return null;
        }

        /// <summary>
        /// True if <paramref name="ranks"/> could have been learnt at <paramref name="level"/> by a hero of
        /// <paramref name="className"/>: only this tree's nodes, within their ranks and the points earned, every
        /// row's level and gate met, and one oath a row. Old trees' ids fail it, which is what refunds them.
        /// </summary>
        public static bool IsLegal(IReadOnlyDictionary<string, int> ranks, long level, string className)
        {
            if (ranks == null || ranks.All(e => e.Value <= 0)) return true;
            var tree = TreeFor(className);
            if (tree == null) return false;
            foreach (var entry in ranks)
            {
                if (entry.Value <= 0) continue;
                var node = tree.Node(entry.Key);
                if (node == null || entry.Value > node.MaxRank) return false;
                if (!IsOpen(ranks, level, node.Row)) return false;
            }
            foreach (var row in OathRows)
                if (Held(ranks).Count(h => h.node.Row == row) > 1) return false;
            return Spent(ranks) <= PointsFor(level);
        }

        /// <summary>Gold to unlearn every talent and oath.</summary>
        public static long RespecCost(long level) => Math.Max(1, level) * RespecGoldPerLevel;

        /// <summary>
        /// What a respec costs this hero now: nothing for the one free respec a season from level 40 (Mike, 2026-12-22),
        /// until <paramref name="freeUsed"/>, the server's mark on the hero, says it was taken.
        /// </summary>
        public static long RespecCost(long level, bool freeUsed) => level >= FourthRowLevel && !freeUsed ? 0 : RespecCost(level);

        public static float PowerFor(IReadOnlyDictionary<string, int> ranks) => Spent(ranks) * PowerPerPoint;

        // ---- What the ranks do to the character: a factor on the stat (1 = unchanged). ----

        private static double Sum(IReadOnlyDictionary<string, int> ranks, TalentStat stat)
            => Held(ranks).Sum(h => h.rank * h.node.Effects.Where(e => e.Stat == stat).Sum(e => e.Value));

        public static float HealthFactor(IReadOnlyDictionary<string, int> ranks) => (float)(1 + Sum(ranks, TalentStat.MaxHealth));
        public static float DamageFactor(IReadOnlyDictionary<string, int> ranks) => (float)(1 + Sum(ranks, TalentStat.Damage));
        public static float MoveSpeedFactor(IReadOnlyDictionary<string, int> ranks) => (float)(1 + Sum(ranks, TalentStat.MoveSpeed));
        public static float DamageTakenFactor(IReadOnlyDictionary<string, int> ranks) => (float)Math.Max(0.1, 1 + Sum(ranks, TalentStat.DamageTaken));
        public static float StatusDurationFactor(IReadOnlyDictionary<string, int> ranks) => (float)(1 + Sum(ranks, TalentStat.StatusDuration));
        public static float StatusPotencyFactor(IReadOnlyDictionary<string, int> ranks) => (float)(1 + Sum(ranks, TalentStat.StatusPotency));

        /// <summary>A flat chance to dodge, on top of evasion's (0 to 0.5).</summary>
        public static float DodgeChance(IReadOnlyDictionary<string, int> ranks) => (float)Math.Min(0.5, Math.Max(0, Sum(ranks, TalentStat.Dodge)));

        /// <summary>Scales what this character is worth standing on a garrison's walls.</summary>
        public static float GarrisonPowerFactor(IReadOnlyDictionary<string, int> ranks) => (float)(1 + Sum(ranks, TalentStat.GarrisonPower));

        // ---- What the ranks do to an ability ---------------------------------------------------------------

        /// <summary>The second element Dual Casting adds: Fire, or Water for a Fire hero. Never Arcane, which Magic Missile is already.</summary>
        public static AffinityTypes SecondElementFor(AffinityTypes heroAffinity)
            => heroAffinity == AffinityTypes.Fire ? AffinityTypes.Water : AffinityTypes.Fire;

        /// <summary>
        /// The talents' changes to one of a hero's abilities, as upgrades (the same pipeline awakening and the
        /// in-run picks use). <paramref name="isSignature"/> picks which talents apply; <paramref name="isWard"/>
        /// is a signature with no heal targets (Sanctuary), where Circle of Mercy widens the ward instead.
        /// </summary>
        public static List<AbilityUpgrade> UpgradesFor(IReadOnlyDictionary<string, int> ranks, bool isSignature,
            AffinityTypes heroAffinity, bool isWard = false)
        {
            var upgrades = new List<AbilityUpgrade>();
            foreach (var (node, rank) in Held(ranks))
            {
                var modifiers = new List<AbilityModifier>();
                foreach (var effect in node.Effects.Where(e => e.IsAbilityChange && Applies(e.Target, isSignature)))
                {
                    if (effect.OwnAffinityDamage)
                    {
                        modifiers.Add(new AbilityModifier
                        {
                            UpgradeModifierType = AbilityUpgradeModifierTypes.AffinityBaseMultiplierIncrease,
                            AffinityType = heroAffinity,
                            Value = effect.Value * rank,
                            Property = "Damage",
                        });
                        continue;
                    }

                    double value = effect.Value * rank;
                    if (isWard && node.Id == "halo")
                    {
                        if (effect.Property == "HealTargetCount") continue;
                        if (effect.Property == "SupportRadius") value = HaloWardRadius;
                    }

                    modifiers.Add(new AbilityModifier
                    {
                        UpgradeModifierType = effect.Modifier.Value,
                        Property = effect.Property,
                        Value = value,
                    });
                }

                if (modifiers.Count > 0)
                    upgrades.Add(new AbilityUpgrade { Name = $"Talent: {node.Name}", Modifiers = modifiers });
            }
            return upgrades;
        }

        private static bool Applies(TalentTarget target, bool isSignature)
            => target == TalentTarget.Both || (isSignature ? target == TalentTarget.Signature : target == TalentTarget.Basic);

        /// <summary>
        /// Moves a share of the ability's base hit into elements the oaths carry: the hero's affinity (Elemental
        /// Edge, Quiver, Second Nature, Zealot) and the second element (Dual Casting). Done on the base values,
        /// before upgrades are applied, so every later modifier sees the split. The total is unchanged. The hero's own
        /// element goes first, whichever oath was sworn first, so the same oaths always give the same split.
        /// </summary>
        public static void CarryElements(IGameAbility ability, IReadOnlyDictionary<string, int> ranks, bool isSignature,
            AffinityTypes heroAffinity)
        {
            if (ability?.AffinityStats == null || ability.AffinityStats.Count == 0) return;
            foreach (var effect in Held(ranks).SelectMany(h => h.node.Effects)
                         .Where(e => e.IsElement && Applies(e.Target, isSignature)).OrderBy(e => e.ToSecondElement))
                MoveShare(ability, effect.ToSecondElement ? SecondElementFor(heroAffinity) : heroAffinity, effect.ElementShare);
        }

        private static void MoveShare(IGameAbility ability, AffinityTypes element, double share)
        {
            var stats = ability.AffinityStats.Where(s => s != null).ToList();
            long total = stats.Sum(s => s.Damage?.BaseValue ?? 0);
            if (total <= 0) return;

            // Already all this element: nothing to carry.
            var own = stats.FirstOrDefault(s => s.AffinityType == element);
            long already = own?.Damage?.BaseValue ?? 0;
            long target = (long)Math.Round(total * share);
            if (already >= target) return;

            long toMove = target - already;
            long others = total - already;
            if (others <= 0) return;

            long moved = 0;
            foreach (var stat in stats.Where(s => s.AffinityType != element))
            {
                long from = stat.Damage?.BaseValue ?? 0;
                long take = (long)Math.Round((double)from * toMove / others);
                stat.Damage = Damage(from - take);
                moved += take;
            }

            if (own == null)
            {
                own = new AbilityAffinityStat { AffinityType = element };
                ability.AffinityStats.Add(own);
            }
            own.Damage = Damage(already + moved);
        }

        private static AbilityModifiableProperty<long?> Damage(long value)
            => new AbilityModifiableProperty<long?> { BaseValue = value, AdjustedBaseValue = value, AdjustedValue = value };
    }
}
