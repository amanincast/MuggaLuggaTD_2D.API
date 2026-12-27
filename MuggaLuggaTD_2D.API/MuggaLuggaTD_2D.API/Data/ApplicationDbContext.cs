using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Metadata;
using MuggaLuggaTD_2D.API.Models;

namespace MuggaLuggaTD_2D.API.Data;

public class ApplicationDbContext : IdentityDbContext<ApplicationUser>
{
    public ApplicationDbContext(DbContextOptions<ApplicationDbContext> options)
        : base(options)
    {
    }

    public DbSet<GameSave> GameSaves => Set<GameSave>();
    public DbSet<GameInstance> GameInstances => Set<GameInstance>();
    public DbSet<WorldViewGameData> WorldViewGameData => Set<WorldViewGameData>();
    public DbSet<PlayerGameData> PlayerGameData => Set<PlayerGameData>();
    public DbSet<Alliance> Alliances => Set<Alliance>();
    public DbSet<MarketplaceListing> MarketplaceListings => Set<MarketplaceListing>();
    public DbSet<MarketOrder> MarketOrders => Set<MarketOrder>();
    public DbSet<MarketSale> MarketSales => Set<MarketSale>();
    public DbSet<Friendship> Friendships => Set<Friendship>();
    public DbSet<UserBlock> UserBlocks => Set<UserBlock>();
    public DbSet<SocialParty> SocialParties => Set<SocialParty>();
    public DbSet<SocialPartyMember> SocialPartyMembers => Set<SocialPartyMember>();
    public DbSet<SocialPartyInvite> SocialPartyInvites => Set<SocialPartyInvite>();
    public DbSet<FriendCode> FriendCodes => Set<FriendCode>();
    public DbSet<PveRun> PveRuns => Set<PveRun>();
    public DbSet<BossFightRecord> BossFightRecords => Set<BossFightRecord>();
    public DbSet<FightRecord> FightRecords => Set<FightRecord>();
    public DbSet<RegionRaid> RegionRaids => Set<RegionRaid>();
    public DbSet<SeasonScore> SeasonScores => Set<SeasonScore>();
    public DbSet<SeasonResult> SeasonResults => Set<SeasonResult>();
    public DbSet<SlayerTally> SlayerTallies => Set<SlayerTally>();
    public DbSet<LeaderboardSnapshot> LeaderboardSnapshots => Set<LeaderboardSnapshot>();
    public DbSet<Siege> Sieges => Set<Siege>();
    public DbSet<WarLogEntry> WarLog => Set<WarLogEntry>();
    public DbSet<Letter> Letters => Set<Letter>();
    public DbSet<PlayerMaterial> PlayerMaterials => Set<PlayerMaterial>();
    public DbSet<ItemGrant> ItemGrants => Set<ItemGrant>();
    public DbSet<ItemLedgerState> ItemLedgerStates => Set<ItemLedgerState>();
    public DbSet<ItemHistory> ItemHistories => Set<ItemHistory>();
    public DbSet<PlayerGold> PlayerGold => Set<PlayerGold>();
    public DbSet<TavernRecruit> TavernRecruits => Set<TavernRecruit>();
    public DbSet<TavernLure> TavernLures => Set<TavernLure>();
    public DbSet<TavernState> TavernStates => Set<TavernState>();
    public DbSet<FirstStepsProgress> FirstStepsProgress => Set<FirstStepsProgress>();
    public DbSet<QuestBoardState> QuestBoardStates => Set<QuestBoardState>();
    public DbSet<PlayerQuest> PlayerQuests => Set<PlayerQuest>();
    public DbSet<HiringCandidate> HiringCandidates => Set<HiringCandidate>();
    public DbSet<HiredWorker> HiredWorkers => Set<HiredWorker>();
    public DbSet<HiringState> HiringStates => Set<HiringState>();
    public DbSet<RegionFortification> RegionFortifications => Set<RegionFortification>();
    public DbSet<RegionBuild> RegionBuilds => Set<RegionBuild>();
    public DbSet<RegionHunt> RegionHunts => Set<RegionHunt>();
    public DbSet<BaseSiege> BaseSieges => Set<BaseSiege>();
    public DbSet<BaseSiegeHero> BaseSiegeHeroes => Set<BaseSiegeHero>();
    public DbSet<RegionTending> RegionTendings => Set<RegionTending>();
    public DbSet<KingdomTending> KingdomTendings => Set<KingdomTending>();
    public DbSet<HiredCharacter> HiredCharacters => Set<HiredCharacter>();
    public DbSet<PlayerParty> PlayerParties => Set<PlayerParty>();
    public DbSet<PlayerOtherWorld> PlayerOtherWorlds => Set<PlayerOtherWorld>();
    public DbSet<PlayerDelve> PlayerDelves => Set<PlayerDelve>();
    public DbSet<RiftbornTraveller> RiftbornTravellers => Set<RiftbornTraveller>();
    public DbSet<RiftbornRegion> RiftbornRegions => Set<RiftbornRegion>();
    public DbSet<UnderworldRegion> UnderworldRegions => Set<UnderworldRegion>();
    public DbSet<LordFall> LordFalls => Set<LordFall>();
    public DbSet<FurnaceRun> FurnaceRuns => Set<FurnaceRun>();
    public DbSet<FurnaceBest> FurnaceBests => Set<FurnaceBest>();
    public DbSet<WorkshopRank> WorkshopRanks => Set<WorkshopRank>();
    public DbSet<RiftbornWaking> RiftbornWakings => Set<RiftbornWaking>();
    public DbSet<RiftbornShare> RiftbornShares => Set<RiftbornShare>();
    public DbSet<RiftbornAttempt> RiftbornAttempts => Set<RiftbornAttempt>();
    public DbSet<InviteCode> InviteCodes => Set<InviteCode>();
    public DbSet<PlayerSiteClear> PlayerSiteClears => Set<PlayerSiteClear>();
    public DbSet<BloodiedCharacter> BloodiedCharacters => Set<BloodiedCharacter>();
    public DbSet<AutoFightReport> AutoFightReports => Set<AutoFightReport>();
    public DbSet<FactionState> FactionStates => Set<FactionState>();
    public DbSet<FactionRaid> FactionRaids => Set<FactionRaid>();
    public DbSet<FactionSiege> FactionSieges => Set<FactionSiege>();
    public DbSet<FactionSeasonScore> FactionSeasonScores => Set<FactionSeasonScore>();
    public DbSet<RealmGoal> RealmGoals => Set<RealmGoal>();
    public DbSet<RealmGoalShare> RealmGoalShares => Set<RealmGoalShare>();
    public DbSet<Rift> Rifts => Set<Rift>();
    public DbSet<Bounty> Bounties => Set<Bounty>();
    public DbSet<TreasureMap> TreasureMaps => Set<TreasureMap>();
    public DbSet<TrialEntry> TrialEntries => Set<TrialEntry>();
    public DbSet<TrialAttempt> TrialAttempts => Set<TrialAttempt>();
    public DbSet<RateLimitRefusal> RateLimitRefusals => Set<RateLimitRefusal>();
    public DbSet<RiftContribution> RiftContributions => Set<RiftContribution>();
    public DbSet<RiftContract> RiftContracts => Set<RiftContract>();

    /// <summary>The realm this context holds (<see cref="RealmLock"/>), or null.</summary>
    internal RealmLock? HeldRealm { get; set; }

    /// <summary>
    /// The land with halls as it was before this context changed who holds it (<c>RealmMap.SaveMapAsync</c>), until the workers are
    /// next settled: the hours up to then were worked under the studies of that map, not of the new one (bases §8).
    /// </summary>
    internal (Guid Realm, IReadOnlyList<MuggaLuggaTD.Shared.World.WorldRegionData> Regions)? StudiesBefore { get; set; }

    /// <summary>
    /// The season a request that changes a realm came in with (SeasonBellFilter), or null. One that closes before the
    /// request gets its turn, whoever closed it, takes the map the request is about with it.
    /// </summary>
    public (Guid Realm, int Season)? AskedIn { get; set; }

    // Hardening 4: every update to a revisioned row raises its revision, which is the row's
    // concurrency token, so the second of two racing writes is refused instead of overwriting.
    public override int SaveChanges(bool acceptAllChangesOnSuccess)
    {
        RaiseRevisions();
        RefuseAnotherSeasonsMap();
        try
        {
            return base.SaveChanges(acceptAllChangesOnSuccess);
        }
        catch (DbUpdateConcurrencyException lost) when (Seasoned(lost) is { } row)
        {
            if (row.GetDatabaseValues() is { } stored && HasTurned(row, stored)) throw Turned(row, lost);
            throw;
        }
    }

    public override async Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess, CancellationToken cancellationToken = default)
    {
        RaiseRevisions();
        RefuseAnotherSeasonsMap();
        try
        {
            return await base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
        }
        catch (DbUpdateConcurrencyException lost) when (Seasoned(lost) is { } row)
        {
            // A row that is gone (a player left the realm) is an ordinary lost race.
            if (await row.GetDatabaseValuesAsync(cancellationToken) is { } stored && HasTurned(row, stored)) throw Turned(row, lost);
            throw;
        }
    }

    // ---- A season's close between a request's read and its write (Data/Seasons.cs) ----

    private void RefuseAnotherSeasonsMap()
    {
        foreach (var entry in ChangeTracker.Entries<WorldViewGameData>())
        {
            if (Seasons.IsAnotherSeasonsMap(entry))
                throw new SeasonTurnedException(entry.Entity.GameInstanceId);
            // A map changed without the realm's lock could write over somebody else's change. The season's close holds the
            // same row and brings a new map, with its season.
            if (HeldRealm is not { MayChangeTheMap: true } && entry.State == EntityState.Modified && Database.IsRelational()
                && entry.Property(w => w.GameData).IsModified && !entry.Property(w => w.Season).IsModified)
                throw new InvalidOperationException("A realm's map is changed through RealmLock and RealmMap only.");
        }
    }

    private static EntityEntry? Seasoned(DbUpdateConcurrencyException lost) =>
        lost.Entries.FirstOrDefault(e => e.Entity is ISeasoned);

    private static bool HasTurned(EntityEntry row, PropertyValues stored) =>
        stored.GetValue<int>(nameof(ISeasoned.Season)) != row.OriginalValues.GetValue<int>(nameof(ISeasoned.Season));

    private static SeasonTurnedException Turned(EntityEntry row, Exception lost) =>
        new(((ISeasoned)row.Entity).GameInstanceId, lost);

    private void RaiseRevisions()
    {
        foreach (var entry in ChangeTracker.Entries<IRevisioned>())
            if (entry.State == EntityState.Modified)
                entry.Entity.Revision++;
    }

    protected override void OnModelCreating(ModelBuilder builder)
    {
        base.OnModelCreating(builder);

        // Identity writes back the whole account as it was read, which would put an older number back over a newer one.
        // Only RoadRecord.RaiseAsync writes it, in SQL. (The tests' in-memory store has none, and no logins.)
        if (Database.IsRelational())
            builder.Entity<ApplicationUser>().Property(u => u.RoadWalked).Metadata.SetAfterSaveBehavior(PropertySaveBehavior.Ignore);

        // Invite codes are looked up by the code a tester types.
        builder.Entity<InviteCode>(entity =>
        {
            entity.HasIndex(e => e.Code).IsUnique();
        });

        // Configure GameSave entity
        builder.Entity<GameSave>(entity =>
        {
            entity.HasIndex(e => new { e.UserId, e.SlotName }).IsUnique();

            entity.HasOne(e => e.User)
                .WithMany(u => u.GameSaves)
                .HasForeignKey(e => e.UserId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        // Configure GameInstance entity
        builder.Entity<GameInstance>(entity =>
        {
            entity.HasIndex(e => e.OwnerId);

            entity.HasOne(e => e.Owner)
                .WithMany(u => u.OwnedGameInstances)
                .HasForeignKey(e => e.OwnerId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        // Configure PveRun entity (a player's attempt at a PvE location)
        builder.Entity<PveRun>(entity =>
        {
            // Claims look up a user's open runs for an instance, so index that path.
            entity.HasIndex(e => new { e.GameInstanceId, e.UserId, e.ClaimedAt });

            // A run pays once: the claim's save updates the row only while ClaimedAt is still what it read (null), so of
            // two claims racing for one run the second is refused (WorldPveService.TakeRunAsync). No schema change.
            entity.Property(e => e.ClaimedAt).IsConcurrencyToken();

            // A co-op fight has one run for each of its players (design co-op §6).
            entity.HasIndex(e => new { e.CoopFightId, e.UserId }).IsUnique().HasFilter("\"CoopFightId\" IS NOT NULL");

            entity.HasOne(e => e.GameInstance)
                .WithMany()
                .HasForeignKey(e => e.GameInstanceId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasOne(e => e.User)
                .WithMany()
                .HasForeignKey(e => e.UserId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        // Configure BossFightRecord entity (how a boss fight ended; our tuning history)
        builder.Entity<BossFightRecord>(entity =>
        {
            // One a run. No foreign key to it: runs are deleted, and the record must stay.
            entity.HasIndex(e => e.RunId).IsUnique();
            entity.HasIndex(e => new { e.BossKey, e.Tier, e.GameVersion, e.Outcome });
            entity.HasIndex(e => new { e.UserId, e.RecordedAt });

            entity.HasOne(e => e.User)
                .WithMany()
                .HasForeignKey(e => e.UserId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasOne(e => e.GameInstance)
                .WithMany()
                .HasForeignKey(e => e.GameInstanceId)
                .OnDelete(DeleteBehavior.SetNull);
        });

        // Configure FightRecord entity (how a whole fight went; our tuning history)
        builder.Entity<FightRecord>(entity =>
        {
            // One a run. No foreign key to it: runs are deleted, and the record must stay.
            entity.HasIndex(e => e.RunId).IsUnique();
            entity.HasIndex(e => new { e.FightKind, e.Level, e.GameVersion });
            entity.HasIndex(e => new { e.UserId, e.RecordedAt });

            entity.HasOne(e => e.User)
                .WithMany()
                .HasForeignKey(e => e.UserId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasOne(e => e.GameInstance)
                .WithMany()
                .HasForeignKey(e => e.GameInstanceId)
                .OnDelete(DeleteBehavior.SetNull);
        });

        // Configure RegionRaid entity (one player's raid on one rival region)
        builder.Entity<RegionRaid>(entity =>
        {
            // Every raid looks up this attacker's last raid on this region to check the cooldown,
            // so that is the path to index — newest first, since only the last one matters.
            entity.HasIndex(e => new { e.GameInstanceId, e.UserId, e.RegionId, e.RaidedAt });

            // And a defender reads the log for their own region.
            entity.HasIndex(e => new { e.GameInstanceId, e.RegionId, e.RaidedAt });

            entity.HasOne(e => e.GameInstance)
                .WithMany()
                .HasForeignKey(e => e.GameInstanceId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasOne(e => e.User)
                .WithMany()
                .HasForeignKey(e => e.UserId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        // Configure PlayerSiteClear (one player's last clear of one site: SiteRotationRules)
        builder.Entity<PlayerSiteClear>(entity =>
        {
            // One row per player per site, read on every begin and claim.
            entity.HasIndex(e => new { e.GameInstanceId, e.UserId, e.SiteId }).IsUnique();

            entity.HasOne(e => e.GameInstance)
                .WithMany()
                .HasForeignKey(e => e.GameInstanceId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasOne(e => e.User)
                .WithMany()
                .HasForeignKey(e => e.UserId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        // A company in auto mode is settled by whichever request reads it first. Two at once (the Hall
        // reads the companies and the reports together) would each replay the same stretch and pay it
        // twice, so the settle's save is conditional on where the last one left off: the second fails
        // as a whole, and nothing it wrote survives (AutoFightService.SettleAsync).
        builder.Entity<PlayerParty>().Property(e => e.AutoSettledAt).IsConcurrencyToken();

        // Bloodied characters (BloodiedRules): one row per character, asked before every fight.
        // One row per faction per realm (docs/design/npc-factions.md).
        // One running score per faction per season of a realm; ranked at the close.
        builder.Entity<FactionSeasonScore>(entity =>
        {
            entity.HasIndex(e => new { e.GameInstanceId, e.SeasonNumber, e.Faction }).IsUnique();

            entity.HasOne(e => e.GameInstance)
                .WithMany()
                .HasForeignKey(e => e.GameInstanceId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        builder.Entity<FactionState>(entity =>
        {
            entity.HasIndex(e => new { e.GameInstanceId, e.Faction }).IsUnique();

            entity.HasOne(e => e.GameInstance)
                .WithMany()
                .HasForeignKey(e => e.GameInstanceId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        // A faction's raids, found by realm and time for the cooldown.
        builder.Entity<FactionRaid>(entity =>
        {
            entity.HasIndex(e => new { e.GameInstanceId, e.RaidedAt });

            entity.HasOne(e => e.GameInstance)
                .WithMany()
                .HasForeignKey(e => e.GameInstanceId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        // A faction's sieges, found by realm and state (live ones) and by when their muster closes.
        builder.Entity<FactionSiege>(entity =>
        {
            entity.HasIndex(e => new { e.GameInstanceId, e.State });
            entity.HasIndex(e => new { e.State, e.MusterEndsAt });

            entity.HasOne(e => e.GameInstance)
                .WithMany()
                .HasForeignKey(e => e.GameInstanceId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        builder.Entity<BloodiedCharacter>(entity =>
        {
            entity.HasIndex(e => new { e.GameInstanceId, e.UserId, e.CharacterId }).IsUnique();

            entity.HasOne(e => e.GameInstance)
                .WithMany()
                .HasForeignKey(e => e.GameInstanceId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasOne(e => e.User)
                .WithMany()
                .HasForeignKey(e => e.UserId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        // Auto-fight reports, banked until the client collects their experience and gear.
        builder.Entity<AutoFightReport>(entity =>
        {
            entity.HasIndex(e => new { e.GameInstanceId, e.UserId, e.CollectedAt });

            entity.HasOne(e => e.GameInstance)
                .WithMany()
                .HasForeignKey(e => e.GameInstanceId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasOne(e => e.User)
                .WithMany()
                .HasForeignKey(e => e.UserId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        // Configure SeasonScore entity (one player's running score in one season)
        builder.Entity<SeasonScore>(entity =>
        {
            // A player has exactly one score per season of an instance; the unique index is what
            // makes settle-up safe to call from every path that can change a holding.
            entity.HasIndex(e => new { e.GameInstanceId, e.UserId, e.SeasonNumber }).IsUnique();

            entity.HasOne(e => e.GameInstance)
                .WithMany()
                .HasForeignKey(e => e.GameInstanceId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasOne(e => e.User)
                .WithMany()
                .HasForeignKey(e => e.UserId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        // Configure SeasonResult entity (where a player finished a closed season)
        builder.Entity<SeasonResult>(entity =>
        {
            // Written once per player per season, and read back as a table.
            entity.HasIndex(e => new { e.GameInstanceId, e.SeasonNumber, e.Rank });

            // And read across instances, for what a player has won anywhere — the carry-over's path.
            entity.HasIndex(e => new { e.UserId, e.SeasonEndedAt });

            // The rate boards: a month's qualified seasons by rate, and crowns by player.
            entity.HasIndex(e => new { e.EndedMonth, e.Qualifies, e.AverageRate });
            entity.HasIndex(e => new { e.Crowned, e.UserId });

            // A result outlives its realm (Leaderboards row 8).
            entity.HasOne(e => e.GameInstance)
                .WithMany()
                .HasForeignKey(e => e.GameInstanceId)
                .OnDelete(DeleteBehavior.SetNull);

            entity.HasOne(e => e.User)
                .WithMany()
                .HasForeignKey(e => e.UserId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        // The Slayers board: one row per player per UTC day.
        builder.Entity<SlayerTally>(entity =>
        {
            entity.HasIndex(e => new { e.UserId, e.Day }).IsUnique();
            entity.HasIndex(e => e.Day);
        });

        // A living board's last build: one per board and bracket.
        builder.Entity<LeaderboardSnapshot>(entity =>
        {
            entity.HasIndex(e => new { e.Board, e.Bracket }).IsUnique();
        });

        // Configure PlayerMaterial (one row per player per material per realm; the wallet reads and
        // writes by that key, so it is unique)
        builder.Entity<PlayerMaterial>(entity =>
        {
            entity.HasIndex(e => new { e.GameInstanceId, e.UserId, e.MaterialName }).IsUnique();
        });

        // The item ledger: an item's id is unique in its realm (it is how a save names it), and it is
        // read by holder and by listing.
        builder.Entity<ItemGrant>(entity =>
        {
            entity.HasIndex(e => new { e.GameInstanceId, e.ItemId }).IsUnique();
            entity.HasIndex(e => new { e.GameInstanceId, e.UserId });
            entity.HasIndex(e => e.ListingId);
        });

        // An item's story is read by realm and item, oldest first.
        builder.Entity<ItemHistory>(entity => entity.HasIndex(e => new { e.GameInstanceId, e.ItemId, e.At }));

        // One adoption per player per realm.
        builder.Entity<ItemLedgerState>(entity =>
        {
            entity.HasIndex(e => new { e.GameInstanceId, e.UserId }).IsUnique();
        });

        // Configure PlayerGold (one purse per player per realm; every read and write is by that
        // key, and a second row would be a second balance quietly accruing alongside the first)
        // A realm has one goal a day; two requests racing to make it collide here and read the winner's.
        builder.Entity<RealmGoal>(entity =>
        {
            entity.HasIndex(e => new { e.GameInstanceId, e.Day }).IsUnique();
            entity.HasOne<GameInstance>().WithMany().HasForeignKey(e => e.GameInstanceId).OnDelete(DeleteBehavior.Cascade);
        });
        builder.Entity<RealmGoalShare>(entity =>
        {
            entity.HasIndex(e => new { e.GoalId, e.UserId }).IsUnique();
            entity.HasOne<RealmGoal>().WithMany().HasForeignKey(e => e.GoalId).OnDelete(DeleteBehavior.Cascade);
        });

        // A rift's number is the subject of its rolls: the scheduler and a read racing to announce the same one
        // collide here, and the loser reads the winner's.
        builder.Entity<Bounty>(entity =>
        {
            entity.HasIndex(e => new { e.GameInstanceId, e.SeasonNumber, e.Slot }).IsUnique();
            entity.HasOne<GameInstance>().WithMany().HasForeignKey(e => e.GameInstanceId).OnDelete(DeleteBehavior.Cascade);
        });
        builder.Entity<TreasureMap>(entity =>
        {
            entity.HasIndex(e => new { e.GameInstanceId, e.UserId, e.SeasonNumber });
            entity.HasOne<GameInstance>().WithMany().HasForeignKey(e => e.GameInstanceId).OnDelete(DeleteBehavior.Cascade);
        });
        // The Weekly Trial is cross-realm: no realm key, so a season's reset never touches it.
        builder.Entity<TrialEntry>(entity =>
        {
            entity.HasIndex(e => new { e.Week, e.UserId }).IsUnique();
            entity.HasIndex(e => new { e.Week, e.BestScore });
        });
        builder.Entity<TrialAttempt>(entity =>
        {
            entity.HasIndex(e => new { e.UserId, e.Day });
            entity.HasIndex(e => new { e.UserId, e.Week });
        });
        builder.Entity<Rift>(entity =>
        {
            entity.HasIndex(e => new { e.GameInstanceId, e.SeasonNumber, e.Kind, e.EventNumber }).IsUnique();
            entity.HasIndex(e => new { e.GameInstanceId, e.Stage });
            entity.HasOne<GameInstance>().WithMany().HasForeignKey(e => e.GameInstanceId).OnDelete(DeleteBehavior.Cascade);
        });
        builder.Entity<RateLimitRefusal>(entity =>
        {
            entity.HasIndex(e => new { e.Day, e.Policy, e.Route, e.Who }).IsUnique();
        });
        builder.Entity<RiftContribution>(entity =>
        {
            entity.HasIndex(e => new { e.RiftId, e.UserId }).IsUnique();
            entity.HasOne<Rift>().WithMany().HasForeignKey(e => e.RiftId).OnDelete(DeleteBehavior.Cascade);
        });
        // Not tied to its rift: a season's end deletes the rifts first, then hands back the gold its contracts hold.
        builder.Entity<RiftContract>(entity =>
        {
            entity.HasIndex(e => new { e.RiftId, e.Status });
            entity.HasIndex(e => new { e.GameInstanceId, e.Status });
            entity.HasOne<GameInstance>().WithMany().HasForeignKey(e => e.GameInstanceId).OnDelete(DeleteBehavior.Cascade);
        });

        builder.Entity<PlayerGold>(entity =>
        {
            entity.HasIndex(e => new { e.GameInstanceId, e.UserId }).IsUnique();
        });

        // Configure PlayerParty (a player's companies in a realm, always read as a set by that key)
        builder.Entity<PlayerParty>(entity =>
        {
            entity.HasIndex(e => new { e.GameInstanceId, e.UserId });
            // A real database default: companies there before the column are read as having no pledges.
            entity.Property(e => e.PledgedIdsJson).HasDefaultValue("[]");
        });

        // Configure PlayerOtherWorld (one row per player per world per realm: opened once, kept through seasons)
        builder.Entity<PlayerOtherWorld>(entity =>
        {
            entity.HasIndex(e => new { e.GameInstanceId, e.UserId, e.World }).IsUnique();
        });

        // Configure PlayerDelve (one row per player per realm: the season's deepest checkpoint; the board reads Deepest)
        builder.Entity<PlayerDelve>(entity =>
        {
            entity.HasIndex(e => new { e.GameInstanceId, e.UserId }).IsUnique();
            entity.HasIndex(e => new { e.GameInstanceId, e.Deepest });
        });

        // One row per player per season: two begins at once can't make two, and their wins can't be split.
        builder.Entity<RiftbornTraveller>(entity =>
        {
            entity.HasIndex(e => new { e.GameInstanceId, e.SeasonNumber, e.UserId }).IsUnique();
            entity.Property(e => e.GateWon).HasDefaultValue(0);
            entity.Property(e => e.Road).HasDefaultValue(0);
        });

        // One row per region of a traveller's road. Older code deletes travellers without loading these: the database cascades.
        builder.Entity<RiftbornRegion>(entity =>
        {
            entity.HasIndex(e => new { e.TravellerId, e.Region }).IsUnique();
            entity.HasOne(e => e.Traveller).WithMany().HasForeignKey(e => e.TravellerId).OnDelete(DeleteBehavior.Cascade);
            entity.Property(e => e.Refill).HasDefaultValue(0);
            entity.Property(e => e.Freed).HasDefaultValue(0);
            entity.Property(e => e.Step).HasDefaultValue(0);
            entity.Property(e => e.Losses).HasDefaultValue(0);
        });

        // The Underworld: each player's own hold on its six regions. The index also finds a player's rows, and the realm's banners.
        builder.Entity<UnderworldRegion>(entity =>
        {
            entity.HasIndex(e => new { e.GameInstanceId, e.SeasonNumber, e.UserId, e.Region }).IsUnique();
            entity.Property(e => e.Refill).HasDefaultValue(0);
            entity.Property(e => e.Freed).HasDefaultValue(0);
            entity.Property(e => e.Step).HasDefaultValue(0);
            entity.Property(e => e.Losses).HasDefaultValue(0);
        });

        // The Furnace: one open run a player a realm, whatever its season, as an older clone's close would leave last season's open. The other
        // index counts a day's paid runs. The realm cascades.
        builder.Entity<FurnaceRun>(entity =>
        {
            entity.HasIndex(e => new { e.GameInstanceId, e.UserId }).IsUnique().HasFilter("\"EndedAt\" IS NULL");
            entity.HasIndex(e => new { e.GameInstanceId, e.UserId, e.Day });
        });

        // One row a player a season. It outlives its realm, as a season's result does; the boards read every season by depth.
        builder.Entity<FurnaceBest>(entity =>
        {
            entity.HasIndex(e => new { e.GameInstanceId, e.UserId, e.SeasonNumber }).IsUnique();
            entity.HasOne(e => e.GameInstance).WithMany().HasForeignKey(e => e.GameInstanceId).OnDelete(DeleteBehavior.SetNull);
            entity.HasOne(e => e.User).WithMany().HasForeignKey(e => e.UserId).OnDelete(DeleteBehavior.Cascade);
        });

        builder.Entity<WorkshopRank>(entity =>
        {
            entity.HasIndex(e => new { e.GameInstanceId, e.UserId, e.Piece }).IsUnique();
        });

        // A world's last lord felled, once a player a season (worlds-story §4.4).
        builder.Entity<LordFall>(entity =>
        {
            entity.HasIndex(e => new { e.GameInstanceId, e.SeasonNumber, e.World, e.UserId }).IsUnique();
            entity.Property(e => e.GivenUp).HasDefaultValue(false);
        });

        // The Sovereign's Echo (next-direction #22). Two who look at once can't both make a waking; the index also finds the last.
        builder.Entity<RiftbornWaking>(entity =>
        {
            entity.HasIndex(e => new { e.GameInstanceId, e.SeasonNumber, e.Number }).IsUnique();
            entity.Property(e => e.Weeks).HasDefaultValue(0);
        });

        // One part per player per waking. The database cascades from the waking, and so from the realm.
        builder.Entity<RiftbornShare>(entity =>
        {
            entity.HasIndex(e => new { e.WakingId, e.UserId }).IsUnique();
            entity.HasOne(e => e.Waking).WithMany().HasForeignKey(e => e.WakingId).OnDelete(DeleteBehavior.Cascade);
            entity.Property(e => e.Amount).HasDefaultValue(0L);
            entity.Property(e => e.Week).HasDefaultValue(0);
            entity.Property(e => e.WeekAmount).HasDefaultValue(0L);
            entity.Property(e => e.Attempts).HasDefaultValue(0);
            entity.Property(e => e.HoldsInfluence).HasDefaultValue(false);
        });

        builder.Entity<RiftbornAttempt>(entity =>
        {
            entity.HasIndex(e => e.RunId).IsUnique();
            entity.HasIndex(e => new { e.GameInstanceId, e.UserId, e.BeganAt });
            entity.HasOne(e => e.Waking).WithMany().HasForeignKey(e => e.WakingId).OnDelete(DeleteBehavior.Cascade);
            entity.Property(e => e.Total).HasDefaultValue(0L);
            entity.Property(e => e.Shards).HasDefaultValue(0);
        });

        // Configure TavernState (one row per player per realm; it is read and written on every
        // refresh and every clear, and a second row would be a second refresh count)
        builder.Entity<TavernState>(entity =>
        {
            entity.HasIndex(e => new { e.GameInstanceId, e.UserId }).IsUnique();
        });

        // The Hiring Hall: a board of seats, the workers, and one state row per player per realm.
        builder.Entity<HiringCandidate>(entity =>
        {
            entity.HasIndex(e => new { e.GameInstanceId, e.UserId, e.Slot }).IsUnique();
        });
        builder.Entity<HiredWorker>(entity =>
        {
            entity.HasIndex(e => new { e.GameInstanceId, e.UserId });
            entity.HasIndex(e => new { e.GameInstanceId, e.SiteId });
        });
        builder.Entity<HiringState>(entity =>
        {
            entity.HasIndex(e => new { e.GameInstanceId, e.UserId }).IsUnique();
        });

        // What stands in a region: one row each, and the sweep looks for what is due to be shown.
        builder.Entity<RegionBuild>(entity =>
        {
            entity.HasIndex(e => new { e.GameInstanceId, e.RegionId }).IsUnique();
            entity.HasIndex(e => e.ShowAt).HasFilter("\"ShowAt\" IS NOT NULL");
        });

        // A player's hunts in a region: three slots, never two on one place.
        builder.Entity<RegionHunt>(entity =>
        {
            entity.HasIndex(e => new { e.GameInstanceId, e.UserId, e.RegionId, e.Slot }).IsUnique();
            entity.HasIndex(e => new { e.GameInstanceId, e.UserId, e.RegionId, e.SiteId }).IsUnique().HasFilter("\"SiteId\" IS NOT NULL");
            entity.HasIndex(e => new { e.GameInstanceId, e.RegionId });
        });

        // Sieges between players (bases B10a): one live per region and one per attacker, whoever asks at once. 0 is BaseSiegeState.Live.
        builder.Entity<BaseSiege>(entity =>
        {
            entity.HasIndex(e => new { e.GameInstanceId, e.SeasonNumber, e.RegionId }).IsUnique().HasFilter("\"State\" = 0").HasDatabaseName("IX_BaseSieges_LiveRegion");
            entity.HasIndex(e => new { e.GameInstanceId, e.SeasonNumber, e.AttackerUserId }).IsUnique().HasFilter("\"State\" = 0").HasDatabaseName("IX_BaseSieges_LiveAttacker");
            entity.HasIndex(e => new { e.GameInstanceId, e.AttackerUserId, e.RequestId }).IsUnique().HasFilter("\"RequestId\" IS NOT NULL");
            entity.HasIndex(e => new { e.GameInstanceId, e.DefenderUserId, e.ResolvedAt });
            entity.HasIndex(e => new { e.GameInstanceId, e.RegionId, e.ShieldUntil }).HasFilter("\"ShieldUntil\" IS NOT NULL");
            // What the sweep looks for.
            entity.HasIndex(e => e.HoldEndsAt).HasFilter("\"State\" = 0");
            entity.HasIndex(e => e.RefundDue).HasFilter("\"RefundDue\"");
        });
        builder.Entity<BaseSiegeHero>(entity =>
        {
            entity.HasIndex(e => new { e.GameInstanceId, e.UserId, e.HeroId }).IsUnique();
            entity.HasOne(e => e.Siege).WithMany().HasForeignKey(e => e.SiegeId).OnDelete(DeleteBehavior.Cascade);
        });

        // Trouble (bases B3c): one row per held region, the sweep looks for what is due; one per player's kingdom.
        builder.Entity<RegionTending>(entity =>
        {
            entity.HasIndex(e => new { e.GameInstanceId, e.RegionId }).IsUnique();
            entity.HasIndex(e => new { e.GameInstanceId, e.OwnerUserId });
            entity.HasIndex(e => e.NextAt);
        });
        builder.Entity<KingdomTending>(entity =>
        {
            entity.HasIndex(e => new { e.GameInstanceId, e.UserId }).IsUnique();
        });

        // Configure RegionFortification (the sweep looks for works under way that are due)
        builder.Entity<RegionFortification>(entity =>
        {
            entity.HasIndex(e => new { e.State, e.CompletesAt });
            entity.HasIndex(e => new { e.GameInstanceId, e.RegionId });
        });

        // Quests: one board per player per realm, and one row per offer taken (taken twice would pay twice)
        builder.Entity<QuestBoardState>(entity =>
        {
            entity.HasIndex(e => new { e.GameInstanceId, e.UserId }).IsUnique();
        });
        builder.Entity<PlayerQuest>(entity =>
        {
            entity.HasIndex(e => new { e.GameInstanceId, e.UserId, e.OfferId }).IsUnique();

            // A quest is handed in once: of two hand-ins racing, the second's save finds HandedInAt set and is refused
            // (QuestService.HandInAsync), so its chest is paid once. No schema change.
            entity.Property(e => e.HandedInAt).IsConcurrencyToken();
        });

        // Configure FirstStepsProgress (one row per player per realm: a second row would be a second chest)
        builder.Entity<FirstStepsProgress>(entity =>
        {
            entity.HasIndex(e => new { e.GameInstanceId, e.UserId }).IsUnique();
        });

        // Configure TavernLure (one row per player per affinity: the offer standing on it, and the
        // pity owed on it. A second row for the same affinity would be a second, divergent debt)
        builder.Entity<TavernLure>(entity =>
        {
            entity.HasIndex(e => new { e.GameInstanceId, e.UserId, e.Affinity }).IsUnique();
        });

        // Configure TavernRecruit (one player's board in one realm; read and replaced by that key)
        builder.Entity<TavernRecruit>(entity =>
        {
            entity.HasIndex(e => new { e.GameInstanceId, e.UserId, e.Slot }).IsUnique();
        });

        // Configure HiredCharacter (the entitlement record every save is reconciled against, looked
        // up by the character id the save carries)
        builder.Entity<HiredCharacter>(entity =>
        {
            entity.HasIndex(e => new { e.GameInstanceId, e.UserId, e.CharacterId }).IsUnique();
        });

        // Configure Letter (a player's inbox in one realm: read newest first, unread counted, one per event)
        builder.Entity<Letter>(entity =>
        {
            entity.HasIndex(e => new { e.UserId, e.GameInstanceId, e.ReadAt, e.OccurredAt });
            entity.HasIndex(e => new { e.UserId, e.GameInstanceId, e.DedupKey }).IsUnique();
        });

        // Configure WarLogEntry entity (a realm's war log, read newest first per season)
        builder.Entity<WarLogEntry>(entity =>
        {
            entity.HasIndex(e => new { e.GameInstanceId, e.SeasonNumber, e.OccurredAt });
        });

        // Configure Siege entity (one player's siege of one rival region)
        builder.Entity<Siege>(entity =>
        {
            // The scheduler looks for live sieges whose windows have closed, across every realm.
            entity.HasIndex(e => new { e.State, e.MusterEndsAt });
            entity.HasIndex(e => new { e.State, e.AssaultEndsAt });

            // Declaring checks this region for a live siege, and this attacker for one anywhere.
            entity.HasIndex(e => new { e.GameInstanceId, e.RegionId, e.State });
            entity.HasIndex(e => new { e.GameInstanceId, e.AttackerUserId, e.State });

            entity.HasOne(e => e.GameInstance)
                .WithMany()
                .HasForeignKey(e => e.GameInstanceId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasOne(e => e.Attacker)
                .WithMany()
                .HasForeignKey(e => e.AttackerUserId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        // Configure WorldViewGameData entity (1:1 with GameInstance)
        builder.Entity<WorldViewGameData>(entity =>
        {
            entity.HasIndex(e => e.GameInstanceId).IsUnique();

            entity.HasOne(e => e.GameInstance)
                .WithOne(g => g.WorldViewGameData)
                .HasForeignKey<WorldViewGameData>(e => e.GameInstanceId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        // Configure PlayerGameData entity
        builder.Entity<PlayerGameData>(entity =>
        {
            entity.HasIndex(e => new { e.GameInstanceId, e.UserId }).IsUnique();

            entity.HasOne(e => e.GameInstance)
                .WithMany(g => g.PlayerGameData)
                .HasForeignKey(e => e.GameInstanceId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasOne(e => e.User)
                .WithMany(u => u.PlayerGameData)
                .HasForeignKey(e => e.UserId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        // Configure Alliance entity
        builder.Entity<Alliance>(entity =>
        {
            entity.HasIndex(e => e.GameInstanceId);
            entity.HasIndex(e => new { e.GameInstanceId, e.Name }).IsUnique();

            entity.HasOne(e => e.GameInstance)
                .WithMany(g => g.Alliances)
                .HasForeignKey(e => e.GameInstanceId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        // Configure MarketplaceListing entity
        builder.Entity<MarketplaceListing>(entity =>
        {
            entity.HasIndex(e => e.GameInstanceId);
            entity.HasIndex(e => e.SellerId);
            entity.HasIndex(e => e.Status);
            entity.HasIndex(e => new { e.GameInstanceId, e.Status });
            // A material queue is read by kind, status and name, oldest first.
            entity.HasIndex(e => new { e.Kind, e.Status, e.GoodsKey, e.CreatedAt });
            // The expiry sweep reads what is still active and due.
            entity.HasIndex(e => new { e.Status, e.ExpiresAt });

            entity.HasOne(e => e.GameInstance)
                .WithMany(g => g.MarketplaceListings)
                .HasForeignKey(e => e.GameInstanceId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasOne(e => e.Seller)
                .WithMany(u => u.MarketplaceListingsAsSeller)
                .HasForeignKey(e => e.SellerId)
                .OnDelete(DeleteBehavior.Restrict);

            entity.HasOne(e => e.Buyer)
                .WithMany(u => u.MarketplaceListingsAsBuyer)
                .HasForeignKey(e => e.BuyerId)
                .OnDelete(DeleteBehavior.SetNull);
        });

        // Buy orders (Marketplace row 2): matched by material, oldest first; swept by status and expiry.
        builder.Entity<MarketOrder>(entity =>
        {
            entity.HasIndex(e => new { e.MaterialName, e.Status, e.CreatedAt });
            entity.HasIndex(e => new { e.GameInstanceId, e.BuyerId, e.Status });
            entity.HasIndex(e => new { e.Status, e.ExpiresAt });

            entity.HasOne(e => e.GameInstance)
                .WithMany()
                .HasForeignKey(e => e.GameInstanceId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        // The demand line (M1): what sold, by material or by gear type and rarity, over the week.
        builder.Entity<MarketSale>(entity =>
        {
            entity.HasIndex(e => new { e.Kind, e.SoldAt });
            entity.HasIndex(e => new { e.GoodsKey, e.SoldAt });
            // The sales log (Marketplace §2.4): a player's last sales and buys.
            entity.HasIndex(e => new { e.SellerId, e.SoldAt });
            entity.HasIndex(e => new { e.BuyerId, e.SoldAt });
        });

        // Configure Friendship entity
        builder.Entity<Friendship>(entity =>
        {
            entity.HasIndex(e => new { e.RequesterId, e.AddresseeId }).IsUnique();
            entity.HasIndex(e => e.RequesterId);
            entity.HasIndex(e => e.AddresseeId);
            entity.HasIndex(e => e.Status);

            entity.HasOne(e => e.Requester)
                .WithMany(u => u.SentFriendRequests)
                .HasForeignKey(e => e.RequesterId)
                .OnDelete(DeleteBehavior.Restrict);

            entity.HasOne(e => e.Addressee)
                .WithMany(u => u.ReceivedFriendRequests)
                .HasForeignKey(e => e.AddresseeId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        // Parties of players (design party §4). Every key cascades: whatever deletes a realm or a user need not know of these tables.
        builder.Entity<SocialParty>(entity =>
        {
            entity.HasIndex(e => new { e.GameInstanceId, e.LeaderId }).IsUnique();
            entity.HasAlternateKey(e => new { e.Id, e.GameInstanceId });
            entity.HasOne(e => e.GameInstance).WithMany().HasForeignKey(e => e.GameInstanceId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(e => e.Leader).WithMany().HasForeignKey(e => e.LeaderId).OnDelete(DeleteBehavior.Cascade);
            // With the realm in the key, nobody can sit in another realm's party.
            entity.HasMany(e => e.Members).WithOne().HasForeignKey(m => new { m.PartyId, m.GameInstanceId })
                .HasPrincipalKey(e => new { e.Id, e.GameInstanceId }).OnDelete(DeleteBehavior.Cascade);
        });

        builder.Entity<SocialPartyMember>(entity =>
        {
            entity.HasKey(e => new { e.GameInstanceId, e.UserId });   // one party a realm
            entity.HasOne(e => e.User).WithMany().HasForeignKey(e => e.UserId).OnDelete(DeleteBehavior.Cascade);
        });

        builder.Entity<SocialPartyInvite>(entity =>
        {
            entity.HasIndex(e => new { e.GameInstanceId, e.FromUserId, e.ToUserId }).IsUnique();
            entity.HasIndex(e => new { e.ToUserId, e.GameInstanceId });
            entity.HasOne(e => e.GameInstance).WithMany().HasForeignKey(e => e.GameInstanceId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(e => e.From).WithMany().HasForeignKey(e => e.FromUserId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(e => e.To).WithMany().HasForeignKey(e => e.ToUserId).OnDelete(DeleteBehavior.Cascade);
        });

        builder.Entity<FriendCode>(entity =>
        {
            entity.HasIndex(e => e.Code).IsUnique();
            entity.HasOne(e => e.User).WithOne().HasForeignKey<FriendCode>(e => e.UserId).OnDelete(DeleteBehavior.Cascade);
        });

        // Configure UserBlock entity
        builder.Entity<UserBlock>(entity =>
        {
            entity.HasIndex(e => new { e.BlockerId, e.BlockedUserId }).IsUnique();
            entity.HasIndex(e => e.BlockerId);
            entity.HasIndex(e => e.BlockedUserId);

            entity.HasOne(e => e.Blocker)
                .WithMany(u => u.BlockedUsers)
                .HasForeignKey(e => e.BlockerId)
                .OnDelete(DeleteBehavior.Restrict);

            entity.HasOne(e => e.BlockedUser)
                .WithMany(u => u.BlockedByUsers)
                .HasForeignKey(e => e.BlockedUserId)
                .OnDelete(DeleteBehavior.Restrict);
        });
    }
}
