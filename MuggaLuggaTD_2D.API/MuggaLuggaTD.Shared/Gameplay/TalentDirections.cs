using System;
using System.Collections.Generic;
using System.Linq;

namespace MuggaLuggaTD.Shared.Gameplay
{
    /// <summary>
    /// A build a hero can follow at the Trainer (ClickUp 12: "a Tank direction will have the character spending toward
    /// tank-like skills with their points as they level without being micro-managed"). Two a class, each with its four
    /// oaths and the order its points go in. Mike, 2026-12-01: directions per class, oaths sworn by the direction, and
    /// the player turns it on and the points are spent for them.
    /// </summary>
    public sealed class TalentDirection
    {
        public string Id { get; }
        public string Class { get; }
        public string Name { get; }

        /// <summary>One line for the Trainer: what the direction spends on.</summary>
        public string Summary { get; }

        /// <summary>The oath it swears in each oath row: Oath I to Oath IV.</summary>
        public IReadOnlyList<string> Oaths { get; }

        /// <summary>Where its points go, in order: a node and the rank to take it to. Tier I first, then II, III and IV,
        /// and last what was left out of the lower tiers. A hero who grew up following it has those full by level 40, so only a respec
        /// gives them the whole of Tier IV at once.</summary>
        public IReadOnlyList<(string Node, int Rank)> Priority { get; }

        public TalentDirection(string id, string className, string name, string summary, string[] oaths,
            params (string, int)[] priority)
        {
            Id = id; Class = className; Name = name; Summary = summary; Oaths = oaths; Priority = priority;
        }
    }

    /// <summary>
    /// The Trainer's build directions (<see cref="TalentDirection"/>) and how a hero following one spends: the server
    /// runs <see cref="NextRanks"/> whenever the hero has free points (a direction turned on, a save that raised the
    /// level, a respec), and the client runs it only to say what will happen.
    /// </summary>
    public static class TalentDirectionRules
    {
        public static readonly IReadOnlyList<TalentDirection> All = new[]
        {
            new TalentDirection("warrior-tank", "Warrior", "Tank",
                "Health, less damage taken and a wider swing to hold the crowd.",
                new[] { "cleaving-arc", "juggernaut", "unbreakable", "rampart" },
                ("shield-wall", 3), ("iron-hide", 3), ("long-reach", 3), ("quick-feet", 1),
                ("thick-skin", 3), ("heavy-hand", 3), ("relentless", 2), ("hold-the-line", 2),
                ("iron-will", 2), ("footwork", 2), ("executioner", 2), ("deep-wounds", 2),
                ("colossus", 3), ("unyielding", 3), ("master-at-arms", 3), ("aftershock", 3),
                ("quick-feet", 3), ("keen-edge", 3), ("relentless", 3), ("hold-the-line", 3), ("rending", 3)),
            new TalentDirection("warrior-slayer", "Warrior", "Slayer",
                "Damage, your element on every swing and a crushing signature.",
                new[] { "elemental-edge", "flurry", "earthsplitter", "reckoning" },
                ("keen-edge", 3), ("long-reach", 3), ("iron-hide", 2), ("quick-feet", 2),
                ("heavy-hand", 3), ("relentless", 3), ("rending", 3), ("thick-skin", 1),
                ("executioner", 2), ("deep-wounds", 2), ("iron-will", 2), ("footwork", 2),
                ("master-at-arms", 3), ("aftershock", 3), ("colossus", 3), ("unyielding", 3),
                ("iron-hide", 3), ("thick-skin", 3), ("shield-wall", 3), ("quick-feet", 3), ("hold-the-line", 3)),

            new TalentDirection("archer-sharpshooter", "Archer", "Sharpshooter",
                "Range and arrows that pierce a line of foes.",
                new[] { "piercing-shot", "elemental-quiver", "deadeye", "heartseeker" },
                ("keen-edge", 3), ("long-draw", 3), ("steady-hands", 3), ("iron-hide", 1),
                ("heavy-draw", 3), ("hunters-focus", 3), ("barbed-tips", 2), ("fleet", 2),
                ("lethal", 2), ("venomcraft", 2), ("eagle-eye", 2), ("evasive", 2),
                ("broadheads", 3), ("killing-ground", 3), ("trophy-hunter", 3), ("weathered", 3),
                ("iron-hide", 3), ("quick-feet", 3), ("barbed-tips", 3), ("fleet", 3), ("hold-the-line", 3)),
            new TalentDirection("archer-volley", "Archer", "Volley",
                "Fans of arrows that bounce through the crowd.",
                new[] { "split-arrow", "ricochet", "arrowstorm", "rain-of-arrows" },
                ("steady-hands", 3), ("keen-edge", 3), ("quick-feet", 2), ("iron-hide", 2),
                ("heavy-draw", 3), ("hunters-focus", 3), ("fleet", 3), ("barbed-tips", 1),
                ("lethal", 2), ("evasive", 2), ("eagle-eye", 2), ("venomcraft", 2),
                ("broadheads", 3), ("killing-ground", 3), ("weathered", 3), ("trophy-hunter", 3),
                ("long-draw", 3), ("iron-hide", 3), ("quick-feet", 3), ("barbed-tips", 3), ("hold-the-line", 3)),

            new TalentDirection("mage-elementalist", "Mage", "Elementalist",
                "Statuses: your element, then a second, spread by jumping sparks.",
                new[] { "seeking-spark", "second-nature", "dual-casting", "conflux" },
                ("attunement", 3), ("focus", 3), ("keen-edge", 2), ("iron-hide", 2),
                ("lingering", 3), ("overcharge", 3), ("mana-flow", 2), ("spellguard", 2),
                ("mastery", 2), ("spellweave", 2), ("deep-focus", 2), ("blink", 2),
                ("long-study", 3), ("runecraft", 3), ("warded-robes", 3), ("deep-well", 3),
                ("far-sight", 3), ("keen-edge", 3), ("iron-hide", 3), ("mana-flow", 3), ("spellguard", 3)),
            new TalentDirection("mage-storm", "Mage", "Storm",
                "More missiles and a heavier signature.",
                new[] { "twin-missiles", "cataclysm", "missile-storm", "overload" },
                ("keen-edge", 3), ("focus", 3), ("far-sight", 2), ("iron-hide", 2),
                ("overcharge", 3), ("mana-flow", 3), ("spellguard", 2), ("lingering", 2),
                ("spellweave", 2), ("deep-focus", 2), ("mastery", 2), ("blink", 2),
                ("runecraft", 3), ("deep-well", 3), ("long-study", 3), ("warded-robes", 3),
                ("far-sight", 3), ("iron-hide", 3), ("attunement", 3), ("spellguard", 3), ("hold-the-line", 3)),

            new TalentDirection("cleric-healer", "Cleric", "Healer",
                "Healing, more of the party healed and a wider ward.",
                new[] { "shepherd", "halo", "saints-grace", "raise-the-fallen" },
                ("mercy", 3), ("devotion", 3), ("iron-hide", 3), ("steady-light", 1),
                ("sanctified", 3), ("faithful-ward", 3), ("litany", 3), ("hold-the-line", 1),
                ("grace", 2), ("faith", 2), ("swift-step", 2), ("radiant", 2),
                ("blessed-hands", 3), ("pilgrims-heart", 3), ("shelter", 3), ("bright-edge", 3),
                ("steady-light", 3), ("keen-edge", 3), ("fervor", 3), ("hold-the-line", 3)),
            new TalentDirection("cleric-crusader", "Cleric", "Crusader",
                "Smite as a weapon: your element, chains and a volley of bolts.",
                new[] { "zealot", "judgment", "wrath", "daybreak" },
                ("keen-edge", 3), ("steady-light", 3), ("devotion", 2), ("iron-hide", 2),
                ("fervor", 3), ("litany", 3), ("faithful-ward", 2), ("sanctified", 2),
                ("radiant", 2), ("faith", 2), ("grace", 2), ("swift-step", 2),
                ("bright-edge", 3), ("pilgrims-heart", 3), ("shelter", 3), ("blessed-hands", 3),
                ("mercy", 3), ("iron-hide", 3), ("devotion", 3), ("faithful-ward", 3), ("hold-the-line", 3)),
        };

        /// <summary>The directions a hero of <paramref name="className"/> may follow (none for a class with no tree).</summary>
        public static IEnumerable<TalentDirection> For(string className)
            => All.Where(d => string.Equals(d.Class, className, StringComparison.OrdinalIgnoreCase));

        public static TalentDirection Find(string id)
            => string.IsNullOrEmpty(id) ? null : All.FirstOrDefault(d => d.Id == id);

        /// <summary>The direction <paramref name="id"/> if a hero of <paramref name="className"/> may follow it, else null.</summary>
        public static TalentDirection FindFor(string id, string className)
        {
            var direction = Find(id);
            return direction != null && string.Equals(direction.Class, className, StringComparison.OrdinalIgnoreCase)
                ? direction : null;
        }

        /// <summary>Why a hero of <paramref name="className"/> cannot follow <paramref name="id"/>, or null (null id: none, always fine).</summary>
        public static string WhyNotFollow(string id, string className)
        {
            if (string.IsNullOrEmpty(id)) return null;
            var direction = Find(id);
            if (direction == null) return "There is no such direction.";
            if (TalentRules.TreeFor(className) == null) return "This hero has no class to train.";
            if (FindFor(id, className) == null) return $"{direction.Name} is a {direction.Class}'s direction.";
            return null;
        }

        /// <summary>
        /// The ranks a hero following <paramref name="directionId"/> learns now, one entry a rank, in order, until no
        /// point is free. An open oath comes first, the direction's side of it; then the first step of
        /// <see cref="TalentDirection.Priority"/> not yet at its rank that <see cref="TalentRules.WhyNot"/> allows; then,
        /// with the steps all done or shut (the hero swore the other oath by hand), any open node in tree order, so a
        /// point never sits unspent. Empty when the direction is not this class's.
        /// </summary>
        public static List<string> NextRanks(IReadOnlyDictionary<string, int> ranks, long level, string className, string directionId)
        {
            var learnt = new List<string>();
            var direction = FindFor(directionId, className);
            var tree = TalentRules.TreeFor(className);
            if (direction == null || tree == null) return learnt;

            var working = ranks != null ? new Dictionary<string, int>(ranks.Where(e => e.Value > 0).ToDictionary(e => e.Key, e => e.Value))
                : new Dictionary<string, int>();
            while (TalentRules.Unspent(working, level) > 0)
            {
                string pick = direction.Oaths.FirstOrDefault(o => TalentRules.WhyNot(working, level, o, className) == null);
                if (pick == null)
                    pick = direction.Priority
                        .Where(s => TalentRules.RankOf(working, s.Node) < s.Rank && TalentRules.WhyNot(working, level, s.Node, className) == null)
                        .Select(s => s.Node).FirstOrDefault();
                if (pick == null)
                    pick = tree.Nodes.Where(n => !n.IsOath).OrderBy(n => n.Row)
                        .Select(n => n.Id).FirstOrDefault(id => TalentRules.WhyNot(working, level, id, className) == null);
                if (pick == null) break;

                learnt.Add(pick);
                working[pick] = TalentRules.RankOf(working, pick) + 1;
            }
            return learnt;
        }
    }
}
