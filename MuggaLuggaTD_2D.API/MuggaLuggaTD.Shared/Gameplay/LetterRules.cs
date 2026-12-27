using System;
using System.Collections.Generic;
using System.Linq;

namespace MuggaLuggaTD.Shared.Gameplay
{
    /// <summary>What a letter is about (the Inbox spec, §3). Stored by name.</summary>
    public enum LetterKind
    {
        RaidOnYou,
        RaidRepelled,
        SiegeDeclaredOnYou,
        SiegeResultOnYou,
        YourSiegeResult,
        HeroesCaptured,
        HeroesReturned,
        PrisonersRansomed,
        CompanyArrived,
        CompanyAmbushed,
        AutoReport,
        QuestReady,
        SeasonEnded,
        RealmGoalReached,

        /// <summary>A Lesser Rift is about to open in your region (Invasions R4). Subject: the rift.</summary>
        RiftOmen,

        /// <summary>A Great Rift is about to open next to your land. Subject: the rift.</summary>
        RiftNear,

        /// <summary>A rift you fought was sealed; your chest waits. Detail: "{kind}:{rarity}:{share%}".</summary>
        RiftSealed,

        /// <summary>Your Lesser Rift was not sealed in time: your region is invaded until it is. Subject: the rift.</summary>
        RegionInvaded,

        /// <summary>To everyone else in the realm: a lord posted a Rift contract. Detail "{kind}:{price}".</summary>
        RiftContractPosted,

        /// <summary>To the lord: someone took their contract. Detail "{kind}:{price}".</summary>
        RiftContractTaken,

        /// <summary>To whoever a fulfilled contract paid. Detail "{kind}:{price}".</summary>
        RiftContractPaid,

        /// <summary>To whoever got held gold back, or lost a hold that ran out. Detail "{kind}:{gold back}:{why}".</summary>
        RiftContractEnded,

        /// <summary>
        /// A Great Rift on or beside your land erupted (Invasions phase 6). Subject: the rift. Detail: what it did, a
        /// <see cref="RiftEruption"/> name ("Seized", "Besieged", "Surged").
        /// </summary>
        RiftErupted,

        /// <summary>
        /// To each other player who went after a wanted champion (Active Content A): someone brought it down. Subject: its
        /// slot. Actor: who claimed it. Detail: "{name}|{title}".
        /// </summary>
        BountyClaimed,

        /// <summary>
        /// The Weekly Trial (Active Content E): a week you scored in is over, and its chest is paid into this realm.
        /// Subject: the week. Detail: "{rarity}:{rank}:{total}:{score}".
        /// </summary>
        TrialChest,

        /// <summary>
        /// Raiders fell on a caravan in your care (Active Content F): fight or flee. Subject: the company. Detail: its
        /// name. Flagged while the company is halted, like <see cref="CompanyAmbushed"/>.
        /// </summary>
        CaravanAmbushed,

        /// <summary>
        /// A caravan reached its village; the Escort quest is ready to hand in. Subject: the quest. Region: where it
        /// arrived. Detail: "{company}|{wagons through}|{perfect 1/0}". Flagged until handed in.
        /// </summary>
        CaravanDelivered,

        /// <summary>
        /// Every wagon broke: the cargo and the errand are gone. Subject: the company. Region: where it was struck.
        /// Detail: "{company}".
        /// </summary>
        CaravanLost,

        /// <summary>
        /// A wild region you helped cleanse is free (Reclaiming row P2-4): your chest is already in your pack. Region: the
        /// land cleansed. Actor: who killed its warlord. Detail: "{rarity}".
        /// </summary>
        RegionCleansed,

        /// <summary>
        /// A horde gathers on your land (Reclaiming row P3-3). Region: where. Subject: when it began (ticks). Detail: its
        /// cause, a <see cref="World.HordeCause"/> name. Flagged while it gathers.
        /// </summary>
        HordeGathers,

        /// <summary>The horde on your land scattered. Region: where. Subject: the gathering. Detail: "fixed" or "held".</summary>
        HordeScattered,

        /// <summary>
        /// Your garrison failed and the horde took your land back (row P3-6). Region: where. Subject: when it fell (ticks).
        /// Detail: "{heroes home}:{pieces broken}" (<see cref="UprisingRules.ReadFell"/>; before B8b the first alone). Flagged while it stays overrun.
        /// </summary>
        RegionFell,

        /// <summary>Fallen land you didn't reclaim went back to the wild (row P3-6). Region: where.</summary>
        RegionLapsed,

        /// <summary>
        /// Wild land you helped cleanse, which nobody claimed, is overrun again (row P3-8). Region: where. Subject: when it
        /// was cleansed (ticks).
        /// </summary>
        WildRegrown,

        /// <summary>
        /// The talent trees were redesigned (design 19, 2026-11-29): every hero's old talents were unlearnt and
        /// their points given back. Detail: "heroes:points". Sent once a realm.
        /// </summary>
        TalentsReset,

        /// <summary>
        /// The Deep Envoy writes (design earth-kingdom §4): a stone-folk envoy waits in a far region and her quest is in the
        /// log. Region: where she waits. Subject: the quest. Detail: the world's key ("earth"). ⚑ until handed in.
        /// </summary>
        EnvoyCalls,

        /// <summary>
        /// Worn gear the heroes' classes can't use was taken off and put in the stash (Mike 2026-12-12). Detail:
        /// "{pieces}:{heroes}". ⚑ until read. Sent once a realm.
        /// </summary>
        GearTakenOff,

        /// <summary>
        /// The season ends within <see cref="SeasonResetRules.Notice"/> and everyone starts again (season-reset.md D15). Subject: the
        /// season. Detail: when it ends (UTC, round-trip). ⚑ until read, while it is still the season being played.
        /// </summary>
        SeasonEnding,

        /// <summary>
        /// The realm sealed its first Great Rift this season, and the way to the Riftborn's world is open (riftborn-world
        /// §4.2). Actor: who sealed it. Region: where.
        /// </summary>
        RiftbornGate,

        /// <summary>
        /// Trouble came to your land while you were away and still stands (bases B3c). Region and subject: the first one's region and
        /// place. Detail: "{came}:{standing}:{region},{kind},{siteId}|..." (up to five). No longer written: <see cref="TroubleReport"/> took
        /// its place, and it is only read in older inboxes.
        /// </summary>
        TroubleCame,

        /// <summary>
        /// Trouble too strong for the company that guards the land (bases B3d): it is left to the player. Region and subject: where, and
        /// its place. Actor: none. Detail: "{kind}:{level}:{company's level}:{company}".
        /// </summary>
        TroubleAbove,

        /// <summary>
        /// The land a company guarded is lost (bases B3d): it walks to the nearest land you hold, Bloodied. Subject: the company. Region: the
        /// land lost. Detail: "{company}|{region it walks to, or empty}".
        /// </summary>
        GuardDriven,

        /// <summary>
        /// The Echo of the Sovereign woke (riftborn-world §9.1, worlds-story §4.4). Actor: who felled the Sovereign itself, for the first
        /// waking. Subject: the waking. Detail: its number. Letters from before 2.75.0 tell of the Sovereign, whose fight that was then.
        /// </summary>
        SovereignWoke,

        /// <summary>
        /// The Echo of the Sovereign fell, to everyone who hurt it (§9.3). Subject: the waking. Detail: "{number}:{amount}:{chest rarity}:{points}".
        /// ⚑ until the chest is opened. Items: what was in it.
        /// </summary>
        SovereignFell,

        /// <summary>
        /// To everyone in the realm: someone felled the Sovereign Beyond itself, the realm's first this season (worlds-story §4.4). Actor: who.
        /// Detail: when its Echo wakes, as a round-trip UTC time, or empty when the season is too near its end.
        /// </summary>
        SovereignFelled,

        /// <summary>
        /// What became of the trouble that came while you were away (bases B8a), in one letter in place of <see cref="TroubleCame"/>; or, while
        /// you were there, the one thing that broke. Region and subject: the first still standing (else the first break's region). Detail:
        /// <see cref="TroubleReport"/>.
        /// </summary>
        TroubleReport,

        /// <summary>
        /// A horde won at your seat (bases B8b): it broke what it broke, and went. Region: where. Subject: the gathering. Detail: how many pieces broke.
        /// </summary>
        SeatStruck,

        /// <summary>Another player besieges your land (bases B10a). Region: where. Subject: the siege. Detail: who.</summary>
        BaseBesieged,

        /// <summary>
        /// Another player asks to be your friend (co-op). Sent in every realm the two share, at most once a day per pair.
        /// Subject: the asker's user id. Actor: their name. Flagged while their request to you is still pending.
        /// </summary>
        FriendAsked,

        /// <summary>The player you asked is now your friend. Sent in every realm the two share. Subject: their user id. Actor: their name.</summary>
        FriendAccepted,

        /// <summary>
        /// The Underworld is open in the realm (design underworld §6), to each member once a season, the first time their letters are read after it.
        /// Actor: who felled the Sovereign. Detail: the realm's level cap.
        /// </summary>
        UnderworldOpen,

        /// <summary>To everyone in the realm: someone felled the Lord of Death, the realm's first this season. Actor: who. Detail: the realm's level cap.</summary>
        LordOfDeathFelled,

        /// <summary>
        /// Cael of the Last Ward, the Furnace's herald: your delve is deep enough, and the way in is open to you (design furnace §8). Written with
        /// the unlock. Once a season. Actor: the herald's name. Detail: the checkpoint that called them.
        /// </summary>
        FurnaceCalls,
    }

    /// <summary>The Letters book's filter chips.</summary>
    public enum LetterCategory { War, Companies, Quests, Realm }

    /// <summary>
    /// The inbox (the Inbox spec, Mike 2026-10-08): personal letters about what happened to a player in
    /// one realm, each with an action. Not the war log, which is the realm's news. Here so the server, the
    /// client and a future web companion keep one set of numbers.
    /// </summary>
    public static class LetterRules
    {
        /// <summary>Raids on one region within this window fold into one letter ("raided twice").</summary>
        public static readonly TimeSpan GroupWindow = TimeSpan.FromHours(1);

        /// <summary>A letter older than this is dropped.</summary>
        public static readonly TimeSpan KeepFor = TimeSpan.FromDays(30);

        /// <summary>Read letters older than this go first when the cap is reached.</summary>
        public static readonly TimeSpan ReadGoesFirstAfter = TimeSpan.FromDays(7);

        /// <summary>The most letters one player keeps in one realm.</summary>
        public const int Cap = 200;

        /// <summary>
        /// Kinds that can need the player (a ⚑): the flag is live only while its condition holds (the
        /// siege is still live, the heroes are still held), which the server works out on read.
        /// </summary>
        public static bool CanFlag(LetterKind kind) =>
            kind == LetterKind.SiegeDeclaredOnYou || kind == LetterKind.HeroesCaptured ||
            kind == LetterKind.CompanyAmbushed || kind == LetterKind.QuestReady || kind == LetterKind.SeasonEnded ||
            kind == LetterKind.RiftOmen || kind == LetterKind.RegionInvaded || kind == LetterKind.RiftSealed ||
            kind == LetterKind.CaravanAmbushed || kind == LetterKind.CaravanDelivered ||
            kind == LetterKind.HordeGathers || kind == LetterKind.RegionFell || kind == LetterKind.EnvoyCalls ||
            kind == LetterKind.GearTakenOff || kind == LetterKind.SeasonEnding || kind == LetterKind.SovereignFell ||
            kind == LetterKind.FriendAsked;

        /// <summary>Kinds that need the player only until they are read: there is nothing else to do about them.</summary>
        public static bool FlagEndsWhenRead(LetterKind kind) => kind == LetterKind.GearTakenOff || kind == LetterKind.SeasonEnding;

        public static LetterCategory CategoryOf(LetterKind kind)
        {
            switch (kind)
            {
                case LetterKind.CompanyArrived:
                case LetterKind.CompanyAmbushed:
                case LetterKind.AutoReport:
                case LetterKind.GuardDriven:
                case LetterKind.CaravanAmbushed:
                case LetterKind.CaravanLost:
                    return LetterCategory.Companies;
                case LetterKind.QuestReady:
                case LetterKind.CaravanDelivered:
                case LetterKind.BountyClaimed:
                case LetterKind.EnvoyCalls:
                    return LetterCategory.Quests;
                case LetterKind.SeasonEnded:
                case LetterKind.RealmGoalReached:
                case LetterKind.RiftNear:
                case LetterKind.RiftSealed:
                case LetterKind.RiftContractPosted:
                case LetterKind.RiftContractTaken:
                case LetterKind.RiftContractPaid:
                case LetterKind.RiftContractEnded:
                case LetterKind.TrialChest:
                case LetterKind.RegionCleansed:
                case LetterKind.WildRegrown:
                case LetterKind.TalentsReset:
                case LetterKind.GearTakenOff:
                case LetterKind.SeasonEnding:
                case LetterKind.RiftbornGate:
                case LetterKind.SovereignWoke:
                case LetterKind.SovereignFell:
                case LetterKind.SovereignFelled:
                case LetterKind.FriendAsked:
                case LetterKind.FriendAccepted:
                case LetterKind.UnderworldOpen:
                case LetterKind.LordOfDeathFelled:
                case LetterKind.FurnaceCalls:
                    return LetterCategory.Realm;
                default:
                    return LetterCategory.War;
            }
        }

        /// <summary>Whether a raid at <paramref name="at"/> folds into a letter first written at <paramref name="first"/>.</summary>
        public static bool FoldsInto(DateTime first, DateTime at) => at >= first && at - first < GroupWindow;

        /// <summary>
        /// Which letters to delete so a player keeps at most <see cref="Cap"/> and none past
        /// <see cref="KeepFor"/>: first anything too old, then read letters past
        /// <see cref="ReadGoesFirstAfter"/>, then the oldest read, then the oldest unread.
        /// </summary>
        public static List<T> ToDrop<T>(IEnumerable<T> letters, Func<T, DateTime> occurredAt, Func<T, bool> read, DateTime now, int cap = Cap)
        {
            var all = letters.ToList();
            var drop = all.Where(l => now - occurredAt(l) > KeepFor).ToList();
            var kept = all.Except(drop).ToList();
            int over = kept.Count - cap;
            if (over <= 0) return drop;

            var order = kept
                .OrderBy(l => read(l) && now - occurredAt(l) > ReadGoesFirstAfter ? 0 : read(l) ? 1 : 2)
                .ThenBy(occurredAt)
                .Take(over);
            drop.AddRange(order);
            return drop;
        }
    }
}
