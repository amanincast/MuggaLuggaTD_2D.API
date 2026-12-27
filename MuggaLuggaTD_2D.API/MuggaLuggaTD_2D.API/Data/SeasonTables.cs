using MuggaLuggaTD_2D.API.Models;

namespace MuggaLuggaTD_2D.API.Data;

public enum SeasonFate
{
    /// <summary>It belongs to no realm, or to no realm's season.</summary>
    NotARealms,

    /// <summary>Its rows go at every season's end, full reset or not.</summary>
    EveryClose,

    /// <summary>Its rows go in a full reset (SeasonResetService).</summary>
    Cleared,

    /// <summary>Its rows stay and something in them changes.</summary>
    Edited,

    Kept
}

/// <summary>
/// What a full season reset does with every table (season-reset.md §7, Unity repo). Nothing reads this to do it: it is here
/// so that a new table cannot be forgotten, as a test fails for one that is not listed. Decide what a new season should
/// find in it, write that in SeasonResetService or the close, and then add the line. Leaving a realm
/// (RealmDepartureService) wants the same thought.
/// </summary>
public static class SeasonTables
{
    public static readonly IReadOnlyDictionary<Type, (SeasonFate Fate, string Why)> All = new Dictionary<Type, (SeasonFate, string)>
    {
        [typeof(GameInstance)] = (SeasonFate.Edited, "the next season, and the mark of a full reset"),
        [typeof(WorldViewGameData)] = (SeasonFate.Edited, "a new map"),
        [typeof(PlayerGameData)] = (SeasonFate.Edited, "heroes at level 1, no gear; names, looks, the Field Guide stay"),
        [typeof(PlayerGold)] = (SeasonFate.Edited, "emptied, its rate and the experience counted with it"),
        [typeof(PlayerParty)] = (SeasonFate.Edited, "sent home; name, banner and members stay"),
        [typeof(HiredWorker)] = (SeasonFate.Edited, "two veterans at level 1; the rest go"),
        [typeof(TavernState)] = (SeasonFate.Edited, "the refresh price; roster slots bought stay (D9)"),
        [typeof(Letter)] = (SeasonFate.Edited, "the words stay, the pieces they name are gone"),
        [typeof(MarketplaceListing)] = (SeasonFate.Edited, "expired and paid out; the history stays"),
        [typeof(MarketOrder)] = (SeasonFate.Edited, "expired and paid back"),
        [typeof(ItemLedgerState)] = (SeasonFate.Edited, "kept, and made for whoever has none: without it their next save would be taken in as earned"),

        [typeof(ItemGrant)] = (SeasonFate.Cleared, "the gear"),
        [typeof(ItemHistory)] = (SeasonFate.Cleared, "its stories"),
        [typeof(PlayerMaterial)] = (SeasonFate.Cleared, "its Cinders at every close, with the ranks they buy"),
        [typeof(PlayerOtherWorld)] = (SeasonFate.Cleared, "earned again each season (D5)"),
        [typeof(AutoFightReport)] = (SeasonFate.Cleared, "last season's experience"),
        [typeof(TavernRecruit)] = (SeasonFate.Cleared, "a new board"),
        [typeof(TavernLure)] = (SeasonFate.Cleared, "bought with last season's crystals"),
        [typeof(RealmGoal)] = (SeasonFate.Cleared, ""),
        [typeof(RealmGoalShare)] = (SeasonFate.Cleared, ""),

        [typeof(PveRun)] = (SeasonFate.EveryClose, ""),
        [typeof(RegionRaid)] = (SeasonFate.EveryClose, ""),
        [typeof(PlayerSiteClear)] = (SeasonFate.EveryClose, ""),
        [typeof(BloodiedCharacter)] = (SeasonFate.EveryClose, ""),
        [typeof(Siege)] = (SeasonFate.EveryClose, ""),
        [typeof(FirstStepsProgress)] = (SeasonFate.EveryClose, ""),
        [typeof(QuestBoardState)] = (SeasonFate.EveryClose, ""),
        [typeof(PlayerQuest)] = (SeasonFate.EveryClose, ""),
        [typeof(HiringCandidate)] = (SeasonFate.EveryClose, ""),
        [typeof(HiringState)] = (SeasonFate.EveryClose, ""),
        [typeof(RegionFortification)] = (SeasonFate.EveryClose, ""),
        [typeof(RegionBuild)] = (SeasonFate.EveryClose, "stands on the map that is replaced"),
        [typeof(RegionHunt)] = (SeasonFate.EveryClose, "opens places of the map that is replaced"),
        [typeof(RegionTending)] = (SeasonFate.EveryClose, "trouble in land of the map that is replaced"),
        [typeof(KingdomTending)] = (SeasonFate.EveryClose, "the pace and the hour's arrivals of land that is replaced"),
        [typeof(FactionState)] = (SeasonFate.EveryClose, ""),
        [typeof(FactionRaid)] = (SeasonFate.EveryClose, ""),
        [typeof(FactionSiege)] = (SeasonFate.EveryClose, ""),
        [typeof(BaseSiege)] = (SeasonFate.EveryClose, "for land of the map that is replaced; its price was last season's"),
        [typeof(BaseSiegeHero)] = (SeasonFate.EveryClose, ""),
        [typeof(Rift)] = (SeasonFate.EveryClose, ""),
        [typeof(RiftContribution)] = (SeasonFate.EveryClose, ""),
        [typeof(RiftContract)] = (SeasonFate.EveryClose, ""),
        [typeof(PlayerDelve)] = (SeasonFate.EveryClose, ""),
        [typeof(FurnaceRun)] = (SeasonFate.EveryClose, ""),
        [typeof(WorkshopRank)] = (SeasonFate.EveryClose, "bought with last season's Cinders"),
        [typeof(RiftbornTraveller)] = (SeasonFate.EveryClose, "the trial is the season's"),
        [typeof(RiftbornRegion)] = (SeasonFate.EveryClose, "the road is the season's"),
        [typeof(UnderworldRegion)] = (SeasonFate.EveryClose, "the way down is the season's"),
        [typeof(LordFall)] = (SeasonFate.EveryClose, "each season its worlds open again by a win"),
        [typeof(RiftbornWaking)] = (SeasonFate.EveryClose, "the Echo sleeps until the Sovereign is felled again"),
        [typeof(RiftbornShare)] = (SeasonFate.EveryClose, "a standing one's points are paid first; a chest still shut goes"),
        [typeof(RiftbornAttempt)] = (SeasonFate.EveryClose, ""),

        [typeof(HiredCharacter)] = (SeasonFate.Kept, "who the heroes are: without it they lose signature and rarity"),
        [typeof(SeasonResult)] = (SeasonFate.Kept, "the standings and the chest, which opens at tier 1"),
        [typeof(SeasonScore)] = (SeasonFate.Kept, "read by season number"),
        [typeof(FactionSeasonScore)] = (SeasonFate.Kept, "read by season number"),
        [typeof(FurnaceBest)] = (SeasonFate.Kept, "read by season number; the all-time board"),
        [typeof(TreasureMap)] = (SeasonFate.Kept, "read by season number"),
        [typeof(Bounty)] = (SeasonFate.Kept, "read by season number"),
        [typeof(WarLogEntry)] = (SeasonFate.Kept, ""),
        [typeof(Alliance)] = (SeasonFate.Kept, ""),
        [typeof(MarketSale)] = (SeasonFate.Kept, "price history"),
        [typeof(SocialParty)] = (SeasonFate.Kept, "friends stay together until someone leaves"),
        [typeof(SocialPartyMember)] = (SeasonFate.Kept, "friends stay together until someone leaves"),
        [typeof(SocialPartyInvite)] = (SeasonFate.Kept, "over in minutes by itself"),
        [typeof(BossFightRecord)] = (SeasonFate.Kept, "measurements for balance"),
        [typeof(FightRecord)] = (SeasonFate.Kept, "measurements for balance"),

        [typeof(ApplicationUser)] = (SeasonFate.NotARealms, ""),
        [typeof(GameSave)] = (SeasonFate.NotARealms, ""),
        [typeof(Friendship)] = (SeasonFate.NotARealms, ""),
        [typeof(UserBlock)] = (SeasonFate.NotARealms, ""),
        [typeof(FriendCode)] = (SeasonFate.NotARealms, ""),
        [typeof(SlayerTally)] = (SeasonFate.NotARealms, ""),
        [typeof(LeaderboardSnapshot)] = (SeasonFate.NotARealms, ""),
        [typeof(InviteCode)] = (SeasonFate.NotARealms, ""),
        [typeof(TrialEntry)] = (SeasonFate.NotARealms, ""),
        [typeof(TrialAttempt)] = (SeasonFate.NotARealms, "names the realm it was fought from; the Trial belongs to none"),
        [typeof(RateLimitRefusal)] = (SeasonFate.NotARealms, ""),
    };
}
