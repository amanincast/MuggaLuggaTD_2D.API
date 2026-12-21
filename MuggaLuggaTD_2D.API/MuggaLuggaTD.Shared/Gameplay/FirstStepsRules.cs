using System;
using System.Collections.Generic;
using System.Linq;
using Enums;
using Items.Models;
using StateManagement.Models;
using MuggaLuggaTD.Shared.World;

namespace MuggaLuggaTD.Shared.Gameplay
{
    /// <summary>
    /// First Steps (design 12c): six things a player does on a world, and the Rare chest for doing
    /// all of them. Held per player per world, so a veteran starting a new world earns the same chest
    /// a newcomer does (Mike, 2026-10-01).
    ///
    /// The chest grants an item, so the steps that matter are recorded by the server where they
    /// happen, never taken from the client's word. Only the two that cannot be abused are reported:
    /// opening the Hall and putting on a piece of gear.
    /// </summary>
    public static class FirstStepsRules
    {
        public const string Company = "company";
        public const string Equip = "equip";
        public const string Hire = "hire";
        public const string March = "march";
        public const string Clear = "clear";
        public const string Garrison = "garrison";

        /// <summary>
        /// Reclaim your land (Reclaiming phase 1c): recorded when the warlord falls. A seat that is not overrun (made
        /// before Reclaiming, or already reclaimed) counts it as done, so no older seat loses its chest.
        /// </summary>
        public const string Reclaim = "reclaim";

        /// <summary>In the ledger's order. Reclaiming comes first: until it is done, the roads out are held.</summary>
        public static readonly IReadOnlyList<string> Steps = new[] { Company, Equip, Reclaim, Hire, March, Clear, Garrison };

        /// <summary>What a client may tick itself. Everything else the server records.</summary>
        public static readonly IReadOnlyList<string> ClientReported = new[] { Company, Equip };

        /// <summary>The chest's piece is Rare, rolled as if dropped at this level: a world's start.</summary>
        public const ItemRarityTypes ChestRarity = ItemRarityTypes.Rare;
        public const int ChestLevel = 5;

        /// <summary>
        /// Once-only gifts of a bases realm (B6), kept in the same record as the steps so they outlive the land they were given
        /// on. Before 2.68.0: the first work in the capital founded free, and the worker who comes with the first farm. Now by trade
        /// (<see cref="FreeWorkKey"/>, <see cref="FreeWorkerKey"/>); a player who had either of these keeps them (<see cref="IsLegacy"/>).
        /// </summary>
        public const string FreeWork = "free-work", FreeWorker = "free-worker";

        /// <summary>The two gifts as they were before 2.68.0. A player who has either keeps those rules (<see cref="IsLegacy"/>).</summary>
        public static readonly IReadOnlyList<string> Marks = new[] { FreeWork, FreeWorker };

        /// <summary>
        /// The gifts from 2.68.0 (chapter V, Mike 2026-12-21), one of each per trade: the first work of a trade founded costs no gold,
        /// and brings a Skilled worker of its trade. Keyed by the trade's number, which never changes (as in <c>WorksRules.SiteIdOf</c>).
        /// </summary>
        public static string FreeWorkKey(ResourceTrade trade) => FreeWork + ":" + (int)trade;
        public static string FreeWorkerKey(ResourceTrade trade) => FreeWorker + ":" + (int)trade;

        /// <summary>Every trade a work is founded for.</summary>
        public static IEnumerable<ResourceTrade> Trades => (ResourceTrade[])Enum.GetValues(typeof(ResourceTrade));

        /// <summary>Every gift mark there is: for a reader that knows none, so nothing is given (tests, a missing service).</summary>
        public static IEnumerable<string> AllGiftMarks => Marks.Concat(Trades.Select(FreeWorkKey)).Concat(Trades.Select(FreeWorkerKey));

        public static bool IsMark(string key) => key != null
            && (Marks.Contains(key) || key.StartsWith(FreeWork + ":", StringComparison.Ordinal) || key.StartsWith(FreeWorker + ":", StringComparison.Ordinal));

        /// <summary>
        /// A player who had a gift before 2.68.0: they keep the two old ones (the capital's first work, the first farm's farmer) and are
        /// given none of the per-trade ones (Mike: those are for new players, to smooth the chapter).
        /// </summary>
        public static bool IsLegacy(IEnumerable<string> marks) => marks != null && marks.Any(m => Marks.Contains(m));

        /// <summary>Whether the first work of this trade founded brings a free worker.</summary>
        public static bool FreeWorkerDue(ResourceTrade trade, ICollection<string> marks)
        {
            marks = marks ?? Array.Empty<string>();
            return IsLegacy(marks) ? trade == ResourceTrade.Farmer && !marks.Contains(FreeWorker) : !marks.Contains(FreeWorkerKey(trade));
        }

        /// <summary>The mark a free worker of this trade writes, by the rules the player is under.</summary>
        public static string FreeWorkerMark(ResourceTrade trade, ICollection<string> marks) => IsLegacy(marks) ? FreeWorker : FreeWorkerKey(trade);

        public static bool IsStep(string key) => key != null && (Steps.Contains(key) || IsMark(key));

        public static bool MayClientReport(string key) => key != null && ClientReported.Contains(key);

        public static bool AllDone(IEnumerable<string> done)
        {
            var set = new HashSet<string>(done ?? Enumerable.Empty<string>());
            return Steps.All(set.Contains);
        }

        /// <summary>The chest's item: one piece of equipment, rolled like a drop but always Rare.</summary>
        public static ItemSaveData RollChest(IReadOnlyList<ItemTemplate> templates, Random random) =>
            RollPiece(templates, random, ChestLevel, ChestRarity);

        /// <summary>
        /// One piece of equipment of a set rarity, rolled as if dropped at <paramref name="level"/>. Every
        /// chest uses it: First Steps' and the season's end.
        /// </summary>
        public static ItemSaveData RollPiece(IReadOnlyList<ItemTemplate> templates, Random random, int level, ItemRarityTypes rarity,
            int lowestTier = 1)
        {
            if (templates == null || templates.Count == 0) return null;
            var template = GearClassRules.Pick(templates, random);
            var item = new ItemSaveData
            {
                Id = Guid.NewGuid().ToString(),
                ItemName = template.ItemName,
                ItemType = template.ItemType,
                ItemCount = 1
            };
            Items.Utilities.ItemDropCalculator.ApplyDropProperties(
                item, level, template.ImplicitPool, template.ExplicitPool, rarity, random, lowestTier);
            return item;
        }
    }
}
