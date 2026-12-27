using System;
using System.Collections.Generic;
using System.Linq;
using MuggaLuggaTD.Shared.World;

namespace MuggaLuggaTD.Shared.Gameplay
{
    /// <summary>What can be built in a region. The numbers are stored: append, never renumber.</summary>
    public enum BuildKind
    {
        None = 0,
        Palisade = 1,
        StoneWall = 2,
        Gate = 3,
        StoneGate = 4,
        ArcherTower = 5,
        MageTower = 6,
        Ballista = 7,
        Spikes = 8,
        FireTrap = 9,

        // Works (B6, WorksRules): founded with gold, raised with goods, worked by hired locals.
        Farm = 10,
        Mine = 11,
        Quarry = 12,
        TimberStand = 13,
        TrappingGround = 14,

        // Halls (B9a, HallRules): one of each to a region, put up and raised over time, to V but never above the Keep.
        Barracks = 15,
        Storehouse = 16,
        Study = 17,

        // Dressing (B12): one square each, only to be looked at.
        Banner = 18,
        Path = 19,
        Garden = 20,
        Planter = 21,
        Bench = 22,
        Lamp = 23,
        FireBowl = 24,
        Statue = 25
    }

    public enum BuildGroup { Wall, Tower, Trap, Work, Hall, Dressing }

    /// <summary>One kind of piece: what it asks for and what it is worth.</summary>
    public sealed class BuildInfo
    {
        public BuildKind Kind;
        public string Name;
        public BuildGroup Group;

        /// <summary>Squares along the wall it stands in; everything is one square deep.</summary>
        public int Length = 1;

        /// <summary>A wall its own side walks through.</summary>
        public bool IsGate;

        /// <summary>The Keep's level it is unlocked at (<see cref="BuildingRules.KeepLevelOf"/>).</summary>
        public int KeepLevel = 1;

        /// <summary>The goods it costs; for a work, what each level after the first costs (it is founded with <see cref="Gold"/>).</summary>
        public IReadOnlyList<(string Good, int Quantity)> Price;

        /// <summary>The gold founding a work costs; 0 for everything else.</summary>
        public int Gold;

        /// <summary>The trade that works it, for a work.</summary>
        public ResourceTrade? Trade;

        /// <summary>What it adds to the defence rating at level 1 in a tier 1 region (<see cref="DefenceRules"/>).</summary>
        public int Defence;

        public bool IsWall => Group == BuildGroup.Wall;
        public bool IsTrap => Group == BuildGroup.Trap;
        public bool IsWork => Group == BuildGroup.Work;
        public bool IsHall => Group == BuildGroup.Hall;

        /// <summary>
        /// Only to be looked at (bases B12). It never breaks, never fights, changes no price but its own, and gives way to anything
        /// else that is built where it stands.
        /// </summary>
        public bool IsDressing => Group == BuildGroup.Dressing;

        /// <summary>A piece of dressing nobody walks through; the others lie flat or hang out of the way.</summary>
        public bool Solid;

        /// <summary>What stands in a fight and counts in the defence rating: walls, towers and traps. Works, halls and dressing do not.</summary>
        public bool Fights => Group == BuildGroup.Wall || Group == BuildGroup.Tower || Group == BuildGroup.Trap;

        /// <summary>Towers, traps and works rise to <see cref="BuildingRules.MostLevel"/>, halls to <see cref="HallRules.MostLevel"/>; a wall does not (stone is the palisade's upgrade), nor does dressing.</summary>
        public bool CanRise => !IsWall && !IsDressing;

        /// <summary>The highest level it rises to.</summary>
        public int MostLevel => IsHall ? HallRules.MostLevel : BuildingRules.MostLevel;
    }

    /// <summary>A piece standing in a region, by its bottom-left square (<see cref="BuildGrid"/>).</summary>
    [Serializable]
    public class BuiltPiece
    {
        /// <summary>Its number in its region, never given twice.</summary>
        public int Id;

        public BuildKind Kind;
        public int X, Y;

        /// <summary>A gate in a wall that runs up and down.</summary>
        public bool Turned;

        /// <summary>
        /// Its level from <see cref="LevelFromUtcTicks"/> on; before that it stands one lower. So a raise finishes by itself, and
        /// what stood at an earlier moment can still be told. Ask <see cref="BuildingRules.LevelAt"/>.
        /// </summary>
        public int Level = 1;

        /// <summary>When <see cref="Level"/> is reached, or was; 0 on one never raised.</summary>
        public long LevelFromUtcTicks;

        public long PlacedAtUtcTicks;

        /// <summary>When it was broken; 0 while it is whole. It does nothing until mended.</summary>
        public long BrokenAtUtcTicks;

        public bool IsBroken => BrokenAtUtcTicks > 0;

        /// <summary>The goods its holder really paid for it. Half of it comes back when it is taken down.</summary>
        public Dictionary<string, int> Paid = new Dictionary<string, int>();

        /// <summary>The gold its holder really paid to found it (a work): 0 when it came free.</summary>
        public int PaidGold;

        /// <summary>
        /// A study's subject (B9a), and its class or affinity where the subject has one. A mage tower's <see cref="Focus"/> is its element
        /// (<see cref="TowerElementRules.ElementOf"/>, which also reads the 0 of an older one). 0 on everything else.
        /// </summary>
        public StudySubject Subject;
        public int Focus;
    }

    /// <summary>
    /// Building in a region (bases B4, docs/design/bases.md §5, Unity repo): what each piece costs, where it may stand, what
    /// raising, mending and taking down come to. Shared so the client quotes and greys out what the server will charge and
    /// refuse. Prices and times are first numbers, to be tuned; everything is paid in goods (D4).
    /// </summary>
    public static class BuildingRules
    {
        public const int MostLevel = 3;

        /// <summary>The share of its price a broken piece costs to mend, and of what was paid that taking one down gives back.</summary>
        public const double MendShare = 0.25, TakeDownShare = 0.5;

        /// <summary>
        /// The most pieces one region's record may hold. It keeps the document a sane size and is no rule of the game (D29: what
        /// a player can pay for is the limit); fights were measured with 300.
        /// </summary>
        public const int MostPieces = 1000;

        /// <summary>The most pieces in one order: a dragged wall, or everything in a rectangle.</summary>
        public const int MostInOneOrder = 200;

        private const string Timber = ResourceNodeRules.Timber, Stone = ResourceNodeRules.Stone, Ore = ResourceNodeRules.Ore, Hides = ResourceNodeRules.Hides;

        private static readonly IReadOnlyDictionary<BuildKind, BuildInfo> Infos = new[]
        {
            new BuildInfo { Kind = BuildKind.Palisade, Name = "Palisade", Price = new[] { (Timber, 4) }, Defence = 5 },
            new BuildInfo { Kind = BuildKind.StoneWall, Name = "Stone wall", Price = new[] { (Stone, 14) }, Defence = 18, KeepLevel = 2 },
            new BuildInfo { Kind = BuildKind.Gate, Name = "Gate", Length = 2, IsGate = true, Price = new[] { (Timber, 16) }, Defence = 10 },
            new BuildInfo { Kind = BuildKind.StoneGate, Name = "Stone gate", Length = 2, IsGate = true, Price = new[] { (Stone, 40), (Timber, 8) }, Defence = 36, KeepLevel = 2 },
            new BuildInfo { Kind = BuildKind.ArcherTower, Name = "Archer tower", Group = BuildGroup.Tower, Price = new[] { (Timber, 40), (Stone, 20) }, Defence = 75 },
            new BuildInfo { Kind = BuildKind.MageTower, Name = "Mage tower", Group = BuildGroup.Tower, Price = new[] { (Stone, 60), (Ore, 30) }, Defence = 110, KeepLevel = 2 },
            new BuildInfo { Kind = BuildKind.Ballista, Name = "Ballista", Group = BuildGroup.Tower, Price = new[] { (Timber, 60), (Ore, 40), (Hides, 20) }, Defence = 150, KeepLevel = 3 },
            new BuildInfo { Kind = BuildKind.Spikes, Name = "Spikes", Group = BuildGroup.Trap, Price = new[] { (Timber, 10), (Ore, 6) }, Defence = 20 },
            new BuildInfo { Kind = BuildKind.FireTrap, Name = "Fire trap", Group = BuildGroup.Trap, Price = new[] { (Hides, 14), (Ore, 10) }, Defence = 30, KeepLevel = 2 },
            new BuildInfo { Kind = BuildKind.Farm, Name = "Farm", Group = BuildGroup.Work, Trade = ResourceTrade.Farmer, Gold = 120, Price = new[] { (Timber, 30), (Stone, 10) } },
            new BuildInfo { Kind = BuildKind.Mine, Name = "Mine", Group = BuildGroup.Work, Trade = ResourceTrade.Miner, Gold = 180, Price = new[] { (Timber, 30), (Stone, 20) } },
            new BuildInfo { Kind = BuildKind.Quarry, Name = "Quarry", Group = BuildGroup.Work, Trade = ResourceTrade.Quarrier, Gold = 180, Price = new[] { (Timber, 30), (Ore, 10) } },
            new BuildInfo { Kind = BuildKind.TimberStand, Name = "Timber stand", Group = BuildGroup.Work, Trade = ResourceTrade.Forester, Gold = 120, Price = new[] { (Stone, 20), (Ore, 10) } },
            new BuildInfo { Kind = BuildKind.TrappingGround, Name = "Trapping ground", Group = BuildGroup.Work, Trade = ResourceTrade.Trapper, Gold = 120, Price = new[] { (Timber, 30), (Ore, 10) } },
            new BuildInfo { Kind = BuildKind.Storehouse, Name = "Storehouse", Group = BuildGroup.Hall, Price = new[] { (Timber, 50), (Stone, 30) } },
            new BuildInfo { Kind = BuildKind.Barracks, Name = "Barracks", Group = BuildGroup.Hall, Price = new[] { (Timber, 60), (Stone, 40) }, KeepLevel = 2 },
            new BuildInfo { Kind = BuildKind.Study, Name = "Study", Group = BuildGroup.Hall, Price = new[] { (Stone, 60), (Ore, 30), (Hides, 20) }, KeepLevel = 3 },
            new BuildInfo { Kind = BuildKind.Banner, Name = "Banner", Group = BuildGroup.Dressing, Price = new[] { (Timber, 6), (Hides, 4) } },
            new BuildInfo { Kind = BuildKind.Path, Name = "Path", Group = BuildGroup.Dressing, Price = new[] { (Stone, 2) } },
            new BuildInfo { Kind = BuildKind.Garden, Name = "Flower bed", Group = BuildGroup.Dressing, Price = new[] { (Timber, 8) } },
            new BuildInfo { Kind = BuildKind.Planter, Name = "Planter", Group = BuildGroup.Dressing, Price = new[] { (Stone, 8) }, Solid = true },
            new BuildInfo { Kind = BuildKind.Bench, Name = "Bench", Group = BuildGroup.Dressing, Price = new[] { (Timber, 8) }, Solid = true },
            new BuildInfo { Kind = BuildKind.Lamp, Name = "Lamp", Group = BuildGroup.Dressing, Price = new[] { (Timber, 4), (Ore, 4) }, Solid = true },
            new BuildInfo { Kind = BuildKind.FireBowl, Name = "Fire bowl", Group = BuildGroup.Dressing, Price = new[] { (Stone, 16), (Ore, 4) }, Solid = true },
            new BuildInfo { Kind = BuildKind.Statue, Name = "Statue", Group = BuildGroup.Dressing, Price = new[] { (Stone, 60) }, Solid = true, KeepLevel = 2 },
        }.ToDictionary(i => i.Kind);

        public static IEnumerable<BuildInfo> All => Infos.Values;

        /// <summary>What a kind is, or null for one this build does not know.</summary>
        public static BuildInfo Of(BuildKind kind) => Infos.TryGetValue(kind, out var info) ? info : null;

        /// <summary>Whether a kind is only looked at (<see cref="BuildInfo.IsDressing"/>); not one this build does not know.</summary>
        public static bool IsDressing(BuildKind kind) => Of(kind)?.IsDressing == true;

        /// <summary>The Keep's level, 1 to 5: the region's entrenchment, raised by fortifying (<see cref="FortifyRules"/>).</summary>
        public static int KeepLevelOf(WorldRegionData region) =>
            Math.Max(1, Math.Min(FortifyRules.MaxLevel, region?.Entrenchment ?? 1));

        /// <summary>Why a kind is not unlocked in a region yet, in words for the player; null when it is.</summary>
        public static string Locked(BuildKind kind, WorldRegionData region)
        {
            var info = Of(kind);
            if (info == null) return "That can't be built.";
            return KeepLevelOf(region) >= info.KeepLevel ? null
                : $"{info.Name}: raise the Keep to level {RegionHoldCalculator.EntrenchmentLabel(info.KeepLevel)} first.";
        }

        /// <summary>
        /// Why a piece cannot be raised now, in words for the player; null when it can. A hall never rises above the Keep, which
        /// <paramref name="region"/> tells (null skips that check).
        /// </summary>
        public static string RaiseRefuses(BuiltPiece piece, DateTime now, WorldRegionData region = null)
        {
            var info = Of(piece.Kind);
            if (info?.IsDressing == true) return "There is nothing to raise.";
            if (info?.CanRise != true) return "Walls are not raised: build stone.";
            if (piece.IsBroken) return "Mend it first.";
            if (info.IsHall && LevelAt(piece, now) == 0) return "It is still going up.";
            if (IsRaising(piece, now)) return "It is being raised already.";
            int level = LevelAt(piece, now);
            if (level >= info.MostLevel) return "It is as good as it gets.";
            if (info.IsHall && region != null && level >= KeepLevelOf(region))
                return $"Raise the Keep to level {RegionHoldCalculator.EntrenchmentLabel(level + 1)} first: no hall stands higher than the Keep.";
            return null;
        }

        // ------------------------------------------------ what it costs

        /// <summary>
        /// The goods raising a piece to <paramref name="toLevel"/> costs: its price times one less than the level. <paramref name="discount"/>
        /// is the share the holder's building-cost study takes off (<see cref="HallRules.CostDiscount"/>), each good rounded up.
        /// </summary>
        public static Dictionary<string, int> CostToRaise(BuildKind kind, int toLevel, double discount = 0) => Less(Times(Of(kind), toLevel - 1), discount);

        /// <summary>
        /// How long raising <paramref name="kind"/> to <paramref name="toLevel"/> takes: 10 minutes, then 1 hour; a hall longer
        /// (<see cref="HallRules.TimeToRaise"/>). Moving, mending and taking down are at once.
        /// </summary>
        public static TimeSpan TimeToRaise(BuildKind kind, int toLevel) =>
            Of(kind)?.IsHall == true ? HallRules.TimeToRaise(toLevel) : toLevel >= 3 ? TimeSpan.FromHours(1) : TimeSpan.FromMinutes(10);

        /// <summary>How long putting one up takes: at once, but a hall stands only after <see cref="HallRules.PutUp"/>.</summary>
        public static TimeSpan TimeToPutUp(BuildKind kind) => Of(kind)?.IsHall == true ? HallRules.PutUp : TimeSpan.Zero;

        /// <summary>The goods putting a piece up costs. A work is founded with gold alone (<see cref="BuildInfo.Gold"/>).</summary>
        public static Dictionary<string, int> PriceOf(BuildKind kind, double discount = 0) =>
            Of(kind)?.IsWork == true ? new Dictionary<string, int>() : Less(Times(Of(kind), 1), discount);

        /// <summary>
        /// What mending a broken piece costs: a quarter of everything its level is worth, each good rounded up. By its worth and
        /// not by what was paid, or a work that came free would be mended for nothing. <paramref name="discount"/>: the cost study and
        /// the region's storehouse together (<see cref="HallRules.StorehouseSaving"/>).
        /// </summary>
        public static Dictionary<string, int> CostToMend(BuiltPiece piece, DateTime now, double discount = 0)
        {
            return ShareOfWorth(piece, now, MendShare, discount);
        }

        /// <summary>A share of everything a piece's level is worth (at least level I's), less a discount, each good rounded up.</summary>
        private static Dictionary<string, int> ShareOfWorth(BuiltPiece piece, DateTime now, double share, double discount)
        {
            int level = Math.Max(1, LevelAt(piece, now));
            return Times(Of(piece.Kind), 1 + (level * (level - 1) / 2))
                .ToDictionary(p => p.Key, p => (int)Math.Ceiling(p.Value * share * (1 - Clamp(discount))));
        }

        /// <summary>What changing a study's subject costs: half of what its level is worth (bases §5.2), less the cost study.</summary>
        public static Dictionary<string, int> CostToTeach(BuiltPiece piece, DateTime now, double discount = 0) =>
            ShareOfWorth(piece, now, HallRules.TeachShare, discount);

        /// <summary>Why a study can't take up a subject now, in words; null when it may.</summary>
        public static string TeachRefuses(BuiltPiece piece, StudySubject subject, DateTime now, int focus = 0)
        {
            if (piece?.Kind != BuildKind.Study) return "Only a study teaches.";
            if (!HallRules.IsTaught(subject)) return "Nothing can be taught of that yet.";
            if (!HallRules.IsTaught(subject, focus)) return "Choose what it teaches that of.";
            if (piece.IsBroken) return "Mend it first.";
            if (LevelAt(piece, now) == 0) return "It is still going up.";
            return piece.Subject == subject && piece.Focus == HallRules.FocusOf(subject, focus) ? "It teaches that already." : null;
        }

        /// <summary>The focus a new piece keeps of what its order asked: a study's class or affinity, a mage tower's element, 0 for anything else.</summary>
        public static int FocusKept(BuildKind kind, StudySubject subject, int focus) =>
            kind == BuildKind.Study ? HallRules.FocusOf(subject, focus)
            : TowerElementRules.Takes(kind) ? (int)TowerElementRules.ElementOf(focus) : 0;

        /// <summary>What giving a mage tower another element costs: the same share of its level's worth as teaching a study another subject.</summary>
        public static Dictionary<string, int> CostToAttune(BuiltPiece piece, DateTime now, double discount = 0) =>
            ShareOfWorth(piece, now, HallRules.TeachShare, discount);

        /// <summary>Why a tower can't take an element now, in words; null when it may.</summary>
        public static string AttuneRefuses(BuiltPiece piece, int element)
        {
            if (piece == null || !TowerElementRules.Takes(piece.Kind)) return "Only a mage tower takes an element.";
            if (element == 0 || !TowerElementRules.IsElement(element)) return "A mage tower can't take that element.";
            if (piece.IsBroken) return "Mend it first.";
            return (int)TowerElementRules.ElementOf(piece.Focus) == element ? "It has that element already." : null;
        }

        private static double Clamp(double discount) => Math.Max(0, Math.Min(HallRules.MostDiscount, discount));

        /// <summary>A quantity less a discount, rounded up.</summary>
        public static int Less(int quantity, double discount) => discount <= 0 ? quantity : (int)Math.Ceiling(quantity * (1 - Clamp(discount)));

        private static Dictionary<string, int> Less(Dictionary<string, int> bill, double discount) =>
            discount <= 0 ? bill : bill.ToDictionary(p => p.Key, p => Less(p.Value, discount));

        /// <summary>What taking a piece down gives back: half of what was really paid, rounded down.</summary>
        public static Dictionary<string, int> Returned(BuiltPiece piece) =>
            (piece.Paid ?? new Dictionary<string, int>()).Select(p => (p.Key, Value: (int)(p.Value * TakeDownShare)))
            .Where(p => p.Value > 0).ToDictionary(p => p.Key, p => p.Value);

        /// <summary>
        /// The goods a player is given back for what stood on land they lost to a siege: a quarter of what was really paid for each piece,
        /// broken or whole (bases §6.3). Added up before it is rounded down, or a long palisade would give nothing. Goods only, and nothing
        /// for dressing: a siege costs at least this much, so statues would price attackers out unseen (B12).
        /// </summary>
        public static Dictionary<string, int> OwedForLoss(IEnumerable<BuiltPiece> pieces) =>
            (pieces ?? Enumerable.Empty<BuiltPiece>()).Where(p => p?.Paid != null && !IsDressing(p.Kind)).SelectMany(p => p.Paid)
            .GroupBy(p => p.Key).Select(g => (g.Key, Value: (int)(g.Sum(p => (long)p.Value) * LossShare)))
            .Where(p => p.Value > 0).ToDictionary(p => p.Key, p => p.Value);

        /// <summary>The share of what was paid that comes back for land lost to a siege.</summary>
        public const double LossShare = 0.25;

        /// <summary>Adds one bill to another.</summary>
        public static void Add(Dictionary<string, int> to, IReadOnlyDictionary<string, int> bill)
        {
            foreach (var (good, quantity) in bill) to[good] = (to.TryGetValue(good, out int had) ? had : 0) + quantity;
        }

        private static Dictionary<string, int> Times(BuildInfo info, int times) =>
            info.Price.ToDictionary(p => p.Good, p => p.Quantity * times);

        // ------------------------------------------------ over time

        /// <summary>
        /// The level a piece stands at now: a raise counts from the moment it is done, whether anyone has looked or not. A hall
        /// still going up stands at 0 (<see cref="HallRules.LevelAt(int,long,DateTime)"/>) and does nothing.
        /// </summary>
        public static int LevelAt(BuiltPiece piece, DateTime now) =>
            Of(piece.Kind)?.IsHall == true ? HallRules.LevelAt(piece.Level, piece.LevelFromUtcTicks, now) : LevelAt(piece.Level, piece.LevelFromUtcTicks, now);

        /// <summary>The same for anything kept as a level and the moment it is reached (a work on the map, <see cref="FoundedWork"/>).</summary>
        public static int LevelAt(int level, long levelFromUtcTicks, DateTime now) => Math.Max(1, levelFromUtcTicks > now.Ticks ? level - 1 : level);

        public static bool IsRaising(BuiltPiece piece, DateTime now) => piece.LevelFromUtcTicks > now.Ticks;

        /// <summary>When the next raise under way is done, or null with none.</summary>
        public static DateTime? NextDone(IEnumerable<BuiltPiece> pieces, DateTime now)
        {
            long next = pieces.Where(p => IsRaising(p, now)).Select(p => p.LevelFromUtcTicks).DefaultIfEmpty(0).Min();
            return next == 0 ? (DateTime?)null : new DateTime(next, DateTimeKind.Utc);
        }

        /// <summary>A hall not up yet (bases B9a): it does nothing, and others are not shown it.</summary>
        public static bool IsGoingUp(BuiltPiece piece, DateTime now) => Of(piece.Kind)?.IsHall == true && LevelAt(piece, now) == 0;

        // ------------------------------------------------ where it may stand

        /// <summary>The squares a piece covers.</summary>
        public static IEnumerable<GridCell> SquaresOf(BuildKind kind, int x, int y, bool turned)
        {
            int length = Of(kind)?.Length ?? 1;
            for (int i = 0; i < length; i++) yield return turned ? new GridCell(x, y + i) : new GridCell(x + i, y);
        }

        public static IEnumerable<GridCell> SquaresOf(BuiltPiece piece) => SquaresOf(piece.Kind, piece.X, piece.Y, piece.Turned);

        /// <summary>Which piece stands on each square.</summary>
        public static Dictionary<GridCell, BuiltPiece> Standing(IEnumerable<BuiltPiece> pieces)
        {
            var on = new Dictionary<GridCell, BuiltPiece>();
            foreach (var piece in pieces)
                foreach (var square in SquaresOf(piece)) on[square] = piece;
            return on;
        }

        /// <summary>
        /// Why a piece cannot go here, in words for the player; null when it can. <paramref name="givesWay"/> are the walls and the
        /// dressing whose place it takes: they are taken down for it.
        /// </summary>
        /// <param name="moving">The piece being moved, whose own squares are free to it. A moved piece takes nobody's place.</param>
        public static string Refuses(BuildGrid grid, IReadOnlyDictionary<GridCell, BuiltPiece> standing, BuildKind kind, int x, int y,
            bool turned, out List<BuiltPiece> givesWay, BuiltPiece moving = null)
        {
            givesWay = new List<BuiltPiece>();
            var info = Of(kind);
            if (info == null) return "That can't be built.";
            // One of each hall to a region (bases §5.2-§5.3).
            if (info.IsHall && moving == null && standing.Values.Any(p => p.Kind == kind))
                return $"A region has one {info.Name.ToLowerInvariant()}.";
            foreach (var square in SquaresOf(kind, x, y, turned))
            {
                var ground = grid.GroundAt(square.X, square.Y);
                if (ground == BuildGround.Blocked) return "Nothing can stand on this ground.";
                if (ground == BuildGround.Road && !info.IsGate && !info.IsTrap && !info.IsDressing)
                    return "Only a gate, a trap or dressing may stand on the road.";
                if (!standing.TryGetValue(square, out var there) || there == moving || givesWay.Contains(there)) continue;
                if (moving != null || !GivesWay(there, info, x, y, turned)) return "Something stands here already.";
                givesWay.Add(there);
            }
            return null;
        }

        /// <summary>
        /// A wall gives way to another kind of wall or to a gate, and a gate only to another gate on the same squares: half of
        /// one taken would leave a hole, and a wall drawn across one would cut it away unasked. Dressing gives way to all but dressing.
        /// </summary>
        private static bool GivesWay(BuiltPiece old, BuildInfo wall, int x, int y, bool turned)
        {
            var was = Of(old.Kind);
            if (was?.IsDressing == true) return !wall.IsDressing;
            if (was == null || !was.IsWall || !wall.IsWall || was.Kind == wall.Kind) return false;
            return !was.IsGate || (wall.IsGate && old.X == x && old.Y == y && old.Turned == turned);
        }

        /// <summary>Why nothing may be built, moved or mended in a region now, in words for the player; null when it may.</summary>
        /// <param name="besieged">Whether an army stands at its gates, which only the server's tables know.</param>
        /// <param name="now">The server's time: nobody builds in a land whose holder is fighting a horde at its walls (bases B8b).</param>
        public static string Closed(WorldRegionData region, string userId, bool besieged, DateTime? now = null)
        {
            if (region == null || !region.IsOwnedByPlayer(userId)) return "Only land you hold can be built on.";
            if (!WorldRuleSets.IsBases(region)) return "Nothing can be built in this realm.";
            if (HordeRules.IsOverrun(region)) return "Take the land back from the horde first.";
            if (besieged) return "Nobody builds with an army at the gate.";
            if (now is { } at && UprisingRules.IsHeld(region, at)) return "Nobody builds with a horde at the walls.";
            return null;
        }

        /// <summary>
        /// Whether a horde is gathering there, or a faction's army: nothing may be taken down then, and a wall another takes the place of gives
        /// nothing back, or whoever expects to lose the land would sell it first.
        /// </summary>
        public static bool HoldsWhatStands(WorldRegionData region, bool armyGathers) => region?.Gathering != null || armyGathers;

        /// <summary>Told to whoever would take something down then.</summary>
        public const string NothingComesDown = "Nothing is taken down while an enemy gathers.";
    }

    /// <summary>
    /// What is built, as part of a region's defence rating (docs/design/bases.md §8, Unity repo): <see cref="RegionHoldCalculator"/>
    /// adds it to the guards and the land's own. It is in the same measure, party power.
    /// </summary>
    public static class DefenceRules
    {
        /// <summary>
        /// The level a base's towers, traps, walls and Keep fight at: the land's own for its tier, or the best hero of the company that
        /// guards it when that is higher (Mike, 2026-12-18 and 2026-12-19). <paramref name="guardsBest"/> is 0 with no guard.
        /// </summary>
        public static int FightLevel(int tier, long guardsBest) => (int)Math.Max(HordeRules.WildBaseLevel(tier), guardsBest);

        /// <summary>
        /// What a level is worth against the first: the root of how much harder it hits times how much longer it stands, from
        /// the test's numbers (docs/systems/bases.md).
        /// </summary>
        public static double LevelFactor(int level) => level >= 3 ? 3.1 : level == 2 ? 1.8 : 1.0;

        /// <summary>
        /// The points everything standing in a tier <paramref name="tier"/> region adds. Broken pieces add nothing, one being
        /// raised counts at its old level, and walls count for no more than the towers and traps behind them: walls alone
        /// stop nobody, and rows of cheap palisade would otherwise price every attacker out. A barracks counts by its soldiers
        /// (B9c), who stand behind the walls as the towers do. Without the holder's strength study: ask <see cref="BuiltAt"/> for
        /// what a region's defence is worth.
        /// </summary>
        public static int Built(IEnumerable<BuiltPiece> pieces, int tier, DateTime now)
        {
            var (towers, others, walls) = Standing(pieces, now);
            return Points(towers + others + walls, tier);
        }

        /// <summary>The part of <see cref="Built"/> the holder's strength study lifts: the towers, and the walls that count. Not traps or soldiers.</summary>
        public static int Toughened(IEnumerable<BuiltPiece> pieces, int tier, DateTime now)
        {
            var (towers, _, walls) = Standing(pieces, now);
            return Points(towers + walls, tier);
        }

        /// <summary>
        /// What is built in a region adds this to its defence at <paramref name="at"/>, its holder's strength study with it (bases B9c).
        /// The study is worked out here and never written on the map: it reaches every region of the kingdom, and starts or stops
        /// when a study far away is finished, broken or lost. It may lift capped walls past what stands behind them, by its 10% at most.
        /// </summary>
        public static int BuiltAt(WorldRegionData region, IEnumerable<WorldRegionData> regions, DateTime at) =>
            region == null ? 0
            // A faction's base is worked out, not written on the map (B11).
            : FactionBaseRules.Stands(region) ? Built(FactionBaseRules.PiecesOf(region, regions), region.Tier, at)
            : region.Toughened <= 0 ? region.Built
            : Lifted(region.Built, region.Toughened, HallRules.StrengthPercent(region.OwnerUserId, regions, at));

        /// <summary>A rating with a strength study of <paramref name="percent"/> on the part it lifts.</summary>
        public static int Lifted(int built, int toughened, int percent) =>
            built + (int)Math.Round(toughened * percent / 100.0, MidpointRounding.AwayFromZero);

        /// <summary>What one whole piece that fights is worth at <paramref name="at"/>, in a tier 1 region's points; 0 for anything else.</summary>
        public static double PointsOf(BuiltPiece piece, DateTime at)
        {
            var info = BuildingRules.Of(piece.Kind);
            return info?.Fights != true ? 0 : info.IsWall ? info.Defence : info.Defence * LevelFactor(BuildingRules.LevelAt(piece, at));
        }

        private static int Points(double points, int tier) =>
            (int)Math.Round(points * (RegionHoldCalculator.HoldFloor(tier) / RegionHoldCalculator.HoldFloorPerTier), MidpointRounding.AwayFromZero);

        /// <summary>What stands, in a tier 1 region's points: the towers, the traps and soldiers, and the walls that count.</summary>
        private static (double Towers, double Others, double Walls) Standing(IEnumerable<BuiltPiece> pieces, DateTime now)
        {
            var all = (pieces ?? Enumerable.Empty<BuiltPiece>()).ToList();
            double walls = 0, towers = 0, others = SoldierRules.Defence(SoldierRules.LevelOf(HallRules.StampsOf(all), now));
            foreach (var piece in all)
            {
                var info = BuildingRules.Of(piece.Kind);
                if (info == null || piece.IsBroken || !info.Fights) continue;
                if (info.IsWall) walls += PointsOf(piece, now);
                else if (info.IsTrap) others += PointsOf(piece, now);
                else towers += PointsOf(piece, now);
            }
            return (towers, others, Math.Min(walls, towers + others));
        }
    }
}
