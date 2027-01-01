namespace MuggaLuggaTD.Shared
{
    /// <summary>
    /// Identifies the version of the shared gameplay rules.
    ///
    /// The Unity client consumes this assembly as a DLL committed under Assets/Plugins, so it can
    /// fall behind the server's copy. Since both sides resolve PvP with this code, a stale client
    /// would compute power under different rules than the server. The client sends this version with
    /// every server-resolved action and the API rejects a mismatch, so the failure is a clear error
    /// instead of a silent disagreement about who won.
    ///
    /// Bump this whenever a change alters gameplay results — new or changed weights, modifier
    /// behaviour, or resolution thresholds. Pure refactors and comments do not need a bump.
    /// </summary>
    public static class SharedContract
    {
        // 1.1.0 — conquest rules (ConquestResolver + location enums) moved into this assembly when
        //   PvE conquest became server-applied; a 1.0.0 client still writes conquests through the
        //   world blob and must not be allowed to.
        // 1.2.0 — PvE rewards and ability-upgrade legality moved server-side. Older clients grant
        //   their own rewards and persist unvalidated upgrades, so must re-sync before playing.
        // 1.3.0 — GameAbility no longer pre-fills the adjusted layers of Range, CollisionScale,
        //   PierceCount, ProjectileCount and ChainCount. Those defaults outranked the content values
        //   in GetCurrentValue(), so a 1.2.0 client resolves every ability's range as 5 and every
        //   projectile count as 1 whatever the data says. That changes damage output and therefore
        //   power, so the two sides must not be allowed to disagree about it.
        // 1.4.0 — the wrist and cape slots are saved and count toward power. A 1.3.0 client drops
        //   those items on save, so the two sides would price the same party differently.
        // 1.6.0 — RegionGenerator grows terrain by accretion instead of by random walk. Terrain is
        //   not stored, so the generator *is* the data: a 1.5.0 client would draw different ground
        //   and, worse, place sites on different cells, so the server would reject its claims as
        //   naming sites that do not exist. Worlds are regenerated — see WorldRegionBlob v3.
        // 1.7.0 — a region's hold has a floor. It was garrison x entrench x supply x resolve, which
        //   is zero with no garrison or with resolve ground to zero, so the siege gate was zero and
        //   an unattended region could be taken with nothing at all. Hold now adds a per-tier floor
        //   for the walls and locals, and resolve counts for no less than a quarter. A 1.6.0 client
        //   would show the player a gate the server does not agree with.
        // 1.8.0 — a region is 32x18 cells rather than 24x24, so the territory view fills a 16:9
        //   screen instead of floating in it. Same 576 cells, so nothing about the land or the site
        //   budget changes — but every cell index means a different place, so a 1.7.0 client would
        //   draw the wrong ground and put sites where the server does not have them.
        // 1.9.0 — raiding. Passive PvP resolved against a flat list of locations that region worlds
        //   no longer have, so every attack was refused as "location not found" and PvP had in fact
        //   been dead since format 4. It is replaced by the raid of docs/design/siege.md §3, which
        //   is measured against a region's hold rather than one site's garrison snapshot: a raid
        //   takes nothing and wears resolve down instead, because the server cannot referee a
        //   real-time fight and so no single fight may be worth a region. A region's garrison sum,
        //   supply and hold now have one implementation (RegionHoldCalculator.AssessRegion) rather
        //   than living only in the client's dossier, and clearing a fightable site inside your own
        //   region restores its resolve. A 1.8.0 client would show the player a raid bar and an
        //   expected cost the server does not agree with.
        // 1.10.0 — a cleared site recovers after a while instead of staying spent forever. Clearing
        //   a region's own hostile sites is the only way to restore its resolve, so a permanent
        //   clear made a region's defence finite while raiding it was not, and an attacker won by
        //   arithmetic however well the defence was played. Sites now carry when they were cleared
        //   and come back; both sides must agree, because the server refuses a run against a site it
        //   thinks is spent and the client would otherwise draw a marker the server will not admit.
        // 1.11.0 — seasons. A realm now runs for a length its creator sets and is won on points, which
        //   accrue per hour for ground held (weighted by tier, entrenchment and whether it is the
        //   heartland) and in lumps for clearing sites, landing raids and repelling them. The client
        //   shows a player what their holdings earn and where they stand, so both sides must price a
        //   region the same way; the server alone decides what is banked.
        // 1.12.0 - sieges, first half. A region that has just changed hands is under truce and can
        //   be neither raided nor besieged; a siege may be declared once raids have worn resolve to
        //   50, with an army reaching the gate, and never in the last day of a season. The dossier
        //   tells the player whether they may declare and why not, so it must apply the same rules
        //   the server will - and a 1.11.0 client would offer a raid the truce now refuses.
        // 1.13.0 - the siege assault. The server hands the attacker an encounter (enemy level, waves)
        //   set by how far their army clears the frozen hold; winning takes the region wrecked, losing
        //   repels it. The client builds the fight from those numbers, so both sides must compute them
        //   the same way.
        // 1.14.0 - materials became server-owned. A cleared run pays them into a wallet the server
        //   holds (MaterialRewardCalculator prices it), saves no longer carry them, and spending goes
        //   through an endpoint. They are the Tavern's currency, so a client-written balance would be
        //   a client-minted one. A 1.13.0 client keeps writing materials into its save and would
        //   believe it holds what the server has dropped.
        // 1.19.0 - player classes. A character has a Class that provides its basic ability and how
        //   fast it gains health, and player base health is 2.5x what it was (design doc 03 §2b).
        //   Health is a term in PvP power, so a 1.18.0 client and this one disagree about a party.
        // 1.18.0 - bosses. From tier 3 the last wave carries a boss (x12 health, x1.5 damage, phases
        //   at 66% and 33%) and does not end until it is dead; RunRewardCalculator prices it.
        // 1.17.0 - elites. Some of each wave from the third on is an elite (x2 health, x1.25 damage,
        //   x1.5 experience), and RunRewardCalculator prices them, so the payout matches the fight.
        //   A 1.16.0 client fights waves with no elites in them and would be paid for elites.
        // 1.16.0 - an upgrade whose Property is "Damage" now increases damage. It was mapped onto
        //   "Range" instead, so most of the upgrade content in the game silently buffed range and
        //   left damage untouched; affinity damage is also reset before upgrades are re-applied, so
        //   two damage picks no longer compound on each other.
        // 1.15.0 - the balance pass (design doc 03). Enemy health and damage scale through one shared
        //   EnemyStatScaling (the client and the reward pricing disagreed by a level), enemy damage is
        //   a 0.4 factor of the ability growing linearly rather than the ability's full value
        //   compounding at 10%, and levels cost 4000 x 1.2^(L-1) to a cap of 30 instead of
        //   100 x 1.5^(L-1) uncapped. A 1.14.0 client fights different enemies and levels at a
        //   different rate than the server prices.
        // 1.20.0 - signatures and affinities. A character is now a class, a signature and an
        //   affinity, and its kit is derived from that triple rather than listed per character: the
        //   class basic plus the signature's ability, retuned to the affinity so it deals that type
        //   and applies its status effect. Retuning preserves total damage, but the mage's Blast is a
        //   different explosion per affinity, so which ability a character casts - and therefore the
        //   damage term in its power - depends on the roll. A 1.19.0 client reads none of it and
        //   would fight with the old hand-listed abilities. Design doc 05 §3.
        // 1.21.0 - the Tavern. Characters are hired from a six-recruit board the server rolls and
        //   restocks when a dungeon is cleared, paid for out of the material wallet at a price set by
        //   rarity. The client shows the board, the odds and the cost before the player spends, so
        //   both sides must price a recruit the same way - and every hire leaves a record the save is
        //   reconciled against, so a roll a 1.20.0 client wrote for itself is now stripped.
        // 1.22.0 - awakening. A signature now grows with the character: rarity sets the ceiling
        //   (Common II, Rare III, Epic IV, Legendary Apex) and level sets the climb (II at 10, III at
        //   20, IV and Apex at 30). The stages are cumulative and are DERIVED from rarity and level
        //   rather than stored, so a save cannot claim one it has not earned - but they raise the
        //   signature's damage, which means power is no longer the same number on both sides unless
        //   both derive it. Retuning was safe to leave out of power before this because it preserves
        //   total damage; awakening is not. A 1.21.0 client would fight with an unawakened signature
        //   while the server priced an awakened one. Design doc 05 §2.
        // 1.23.0 - resonance. A party that shares a signature affinity deals more of it (+10/20/30%
        //   for 2/3/4), holds its status longer from three, and spreads it at four. ResonanceRules is
        //   shared because it is a pure function of the party's rolls and the Guild Hall shows the
        //   same answer the fight uses - but it is deliberately NOT wired into PartyPowerCalculator,
        //   because whether a garrison's composition counts for hold is left open by the design
        //   (doc 05 §3). So this version changes no server-computed result: it is bumped to keep the
        //   client and the DLL it ships with honest about each other, not because the two sides could
        //   disagree. Reactions are the other half and are client-only, keyed on a combat status the
        //   server never sees.
        // 1.24.0 - gold. A currency the player never picks up: a claimed clear pays one figure
        //   derived from the experience that clear is worth (GoldRules.GoldPerExperience, computed in
        //   the same walk so the two cannot drift), and ground held pays by the hour on the same
        //   weighting the season prices land at - with its own base rate, because points are the win
        //   condition and gold is the economy, and retuning one must not silently retune the other.
        //   This DOES change a server-computed result: RunRewards now carries Gold, so a client on an
        //   older DLL would be claiming against a payout it cannot describe.
        // 1.25.0 - Tavern lures and pity. A crystal offered before a run pulls the board that comes
        //   back from it toward one affinity (25/40/60% of slots for Minor/Major/Perfect), and every
        //   lured board that misses adds 10% to the next. Expressed as a TARGET SHARE rather than a
        //   weight multiplier, because the affinity roll is weighted over the affinities a signature
        //   is allowed - rarely all eight - so only a share means the same thing for every signature.
        //   The unlured roll path is untouched, so an existing seeded board rolls exactly as before.
        // 1.26.0 - the Tavern board became seats rather than a batch. A cleared dungeon now ADDS one
        //   recruit to a free seat instead of rolling six new faces over the old six, because farming
        //   the materials to afford a recruit used to be the very thing that took that recruit away -
        //   saving up was self-defeating. Hiring frees a seat, a full board takes nobody, and a paid
        //   refresh (RefreshCostGold) is the only thing that removes a recruit the player did not
        //   hire. RestocksTheBoard is renamed BringsARecruit to say what it now means.
        // 1.27.0 - the Tavern refresh escalates. Each paid refresh costs double the last
        //   (TavernRules.RefreshCostFor), and a claimed dungeon puts it back to the base price. A flat
        //   price was no gate for a rich player: enough gold bought enough rolls to fish for one exact
        //   class/signature/affinity, which made lures pointless - there is no reason to spend a
        //   crystal shifting odds you can simply buy more dice against. The reset is dungeon-gated
        //   rather than timed, because the escalation is meant as a pull back toward playing.
        // 1.30.0 - the Desert biome (BiomeType 6). New worlds roll it away from the start; its
        //   regions are mostly open sand, carry a portal and a ruin from tier 2, and favour Arcane in
        //   the Tavern. Stored worlds are untouched: no existing region changes biome or terrain.
        // 1.31.0 - the Cleric, and support abilities. An ability can carry Healing (with who it lands
        //   on), a heal-target count, a support radius and a ward, all cloned from the template and
        //   reachable by upgrades. PartyPowerCalculator prices healing 1:1 with damage, so a Cleric's
        //   garrison, raid and siege strength include what it mends; a 1.30.0 client would price one
        //   on its damage alone.
        // 1.32.0 - companies (docs/design/parties-and-travel.md). CompanyRules: a company is four, a
        //   player may form roster cap / 4. PvE begin names the characters who fight, and the server
        //   refuses one that is garrisoned, held prisoner or locked into a siege - it checked none of
        //   those before, so a sieging army could slip off and run dungeons.
        // 1.33.0 - travel (parties-and-travel.md §3). The road network moved into the shared assembly
        //   (RegionRoadNetwork) so the server times a journey on the road the client paints; TravelRules
        //   times it (1-5 minutes). PvE begin names a company, which must be standing at the site.
        // 1.34.0 - ambushes (parties-and-travel.md §4). AmbushRules: the server rolls a journey when it
        //   sets out; a company that reaches its ambush halts until its player fights (a tier-1 skirmish
        //   at the land's level, paying half) or flees (walking back the way it came).
        // 1.35.0 - travel between regions (parties-and-travel.md §6, phase 4). Every region has a road out
        //   toward each hex neighbour, on the side facing it; a journey is planned region by region
        //   (TravelRules.PlanRoute) and stored as legs, each walked on its own roads with a 20s crossing
        //   between. Ambush odds combine over the legs; fleeing walks every leg back.
        // 1.36.0 - the Trainer (design 6c): permanent talents, a point a level plus one at 10, 20 and 30,
        //   spent on one stat tree for every class (TalentRules). A character's talents are priced at 25
        //   power a point, and Hold the Line raises what it is worth on a garrison.
        // 1.37.0 - the Crossroads Bazaar (design 12d). BazaarAssay prices every item from its power and
        //   every material from its tier, and the house keeps a tenth; the Sell tab quotes the seller what
        //   the server will pay, so the two must agree.
        // 1.38.0 - goods spent on war (Hiring Hall phases 3-4). Fortifying spends stone, timber and ore
        //   for a level of entrenchment (FortifyRules), and declaring a siege spends grain, timber, hides
        //   and ore scaled by the target's hold (SiegeSupplyRules); the dossier and the codex quote both.
        // 1.39.0 - site rotation (SiteRotationRules). A clear is per player, not written into the shared
        //   world: it locks that player out of the site for ten minutes, and its realm rewards (resolve,
        //   a recruit, refresh resets, season points) come once per player per site every eight hours.
        //   SiteRespawnRules is gone.
        // 1.40.0 - auto-fight (docs/design/auto-fight.md, Unity repo). AutoFightRules: a side company
        //   fights only sites below its average level, wins by the gap, pays a third and gear a rarity
        //   down; BloodiedRules bar a loser from every fight for 30 minutes; ProvisionRules spend Grain
        //   and Hides; a patrolled region halves the ambush chance.
        // 1.41.0 - Bloodied in fights the player chose (Mike, 2026-10-04). A Bloodied hero may fight by
        //   hand at a quarter less (BloodiedRules.Penalty) and marches on a raid or siege at a quarter of
        //   their power less (BloodiedRules.Weaken); auto mode and garrisons still bar them. A lost
        //   ambush, an abandoned run, a lost raid and a repelled siege now Bloody too; a ransom does not.
        // 1.42.0 - Planned waves in the open field (WavePlan; Mike, 2026-10-04). Each wave is a roster
        //   that grows by wave and tier, the next comes on a clock or when the field is clear, and the
        //   run ends on an empty field. Open-field sites are paid from that roster at a share per enemy
        //   (1.75x the old run in all); placed fights and ambushes are paid as before. Bosses have
        //   3x the health (BossRules.HealthMultiplier 12 -> 36), so a boss's experience rises with it.
        // 1.43.0 - NPC factions have strength (docs/design/npc-factions.md phase 1; Mike, 2026-10-06).
        //   FactionStrengthRules: a faction's cap is what its land supports (hold floor x entrenchment per
        //   region), it refills over 24h (half while Bloodied for 8h), and a ransom paid for heroes a
        //   faction holds is banked as its strength. Nothing acts on it yet.
        // 1.44.0 - NPC factions raid (npc-factions.md phase 2). FactionDecisionRules: every 15 minutes a
        //   ready, unbloodied faction may act, by chance and its temperament; its raid marches 30% of its
        //   strength on a bordering region (a player's, never a seat or land under truce, or another
        //   faction's) through RaidResolver, takes resolve only, and costs a tenth of the march, or half
        //   and Bloodied if repelled. A Bloodied faction's land holds at a quarter less.
        // 1.45.0 - NPC factions lay sieges (npc-factions.md phase 3). FactionSiegeRules: a faction may
        //   besiege a bordering player region worn to resolve 50 or below, marching 60% of its strength,
        //   when that clears the gate. The 8h muster is settled by the server at its close: a hold raised
        //   past the gate turns it away, otherwise PassivePvPResolver decides. Falling, the region goes
        //   to the faction wrecked, its garrison captured, and the faction loses a tenth of its march;
        //   failing, it loses all of it and is Bloodied. The defender may BREAK THE SIEGE once: a sortie
        //   fought as a siege assault turned round (SortieEncounter). A mustering faction does not act.
        // 1.46.0 - NPC factions grow and fight each other (npc-factions.md phase 4). FactionGrowthRules: a
        //   faction may expand into wild tier-3+ land on its border that touches no capital (20% of its
        //   strength), or fortify its most threatened region (15%: walls +1, resolve +15). It may besiege
        //   another faction's land as it does a player's, and a Bloodied faction defends a siege at a quarter less.
        // 1.47.0 - The season's end (season-end.md). SeasonEndRules: a finish earns a chest whose rarity follows
        //   the season's average points an hour, and the factions score their land at the players' rates.
        //   FirstStepsRules.RollPiece rolls a chest piece of any rarity.
        // 1.48.0 - Quests (quests.md). QuestRules: village elders and the Hall offer a seeded board that turns over
        //   hourly; a PvE or ambush claim carries a kill tally by people, clamped to the run's plan
        //   (RunRewardCalculator.PlannedEnemies); a finished quest pays a chest of a weighted tier.
        // 1.49.0 - Quest-givers in the regions (quests.md §13). QuestRules: up to 3 wandering givers (a hunter, pilgrim,
        //   pedlar or scout, "r12:npc1") offer beside the villages; the calling shapes the ask. The board changes.
        // 1.50.0 - Worker veterancy (Workers spec). WorkerLevelRules: workers gain levels from hours at work (+4% each),
        //   roll a perk at 3, 6 and 9 weighted by tier, may be promoted a tier at 5 and 10; up to two veterans carry
        //   into the next season at half their level. The rates and goods gathered change.
        // 1.51.0 - Camps and ruins (playtest 2026-10-09). LocationType.Camp: two per region, placed after every other
        //   site (so no existing site moves), a tier-1 open-field fight at the region's level. Ruins and camps are
        //   fightable (RegionLayout.IsFightableType); a ruin brings a recruit, a camp does not. The site list changes.
        // 1.52.0 - Fairs and storms (Active Content C, hourly). RegionConditionRules: each hour a held region may
        //   carry a Harvest Fair (its workers bring in +50% goods) or Hunting Season (ambushes 1.5x as likely there,
        //   and pay 1.5x). The goods gathered, the ambush chance a route shows, and what an ambush pays change.
        // 1.53.0 - Rifts, phase 1 (Invasions spec R1–R7). RiftRules: Great Rifts (4 a day, a realm's shared Breach,
        //   erupt if unsealed) and Lesser Rifts (6–8 a day in an online player's region, invade it if unsealed); their
        //   timing, placement, Breach and pay. New letter kinds, SeasonDeed.RiftSealed.
        // 1.54.0 - The Forge, phase 1 (Forge spec). ForgeRules: Temper (tier +1, capped by the best hero's level), Ascend
        //   (rarity +1 to Legendary, eating a second piece of the slot) and Salvage; an upgrade keeps each value's roll
        //   quality, drifting ±5%, and rolls the slots it opens. Gear can now change after it drops.
        // 1.55.0 - The Warrior, phase 3 (Warrior spec §5). PartyPowerCalculator prices a strike's shape: an arc sweep
        //   as 3 targets, an aura as its cuts x 3, and a Warrior's Bulwark as 15% more of the health term. Garrison,
        //   raid and siege power for Warriors (and any arc or aura) change. GameAbility.AuraTicks is modifiable.
        // 1.56.0 - The Forge, phase 2 (Forge spec). ForgeRules.Imbue (an affinity star from a crystal: Minor up to 2,
        //   Major up to 4, Perfect up to 5; five on a piece in all; its bonus attribute rolled fresh) and Reforge (the
        //   ordinary explicit attributes re-rolled, the implicit and influences kept). Gear can change in two more ways.
        // 1.57.0 - Rifts, phase 3 (Invasions spec §4, R3). RiftRules: rift sites (rift:{id}:{n}) are fought as open-field
        //   wave clearings at their tier (the Hollow and Heart one higher), with a donor biome's roster and 1-2 mutators
        //   rolled from the rift; a win pays x1.25 and wears the Breach down (40/60/100; a Lesser Rift seals on one win).
        // 1.58.0 - Rifts, phase 4: the Invasion (spec R4). RiftRules.Invasion: an invaded region's roads are twice as
        //   likely to be ambushed (by Riftborn: the rift's donor roster and first mutator), and its workers are harried
        //   every hour, patrol or not, until the rift is sealed. Ambush chances and goods gathered change.
        // 1.59.0 - Rifts, phase 5: Rift contracts (spec R7). RiftRules.MayCloseLesser: a contract's holder closes a
        //   Lesser Rift while the hold stands, its lord otherwise. New letter kinds.
        // 1.60.0 - Factions 2, step 1: FactionCatalog replaces the hard-coded Grimjaw/Ashkin pair (no behaviour change,
        //   but generation now names the Grimjaw "The Grimjaw", as every other writer did, not "Grimjaw Clan").
        // 1.61.0 - Invasions phase 6: the Riftborn faction (FactionId.Riftborn, catalogue row), eruptions seize, besiege or
        //   surge (RiftRules.EruptionFor), the factions chip a Great Rift, no Great Rift in a season's last day.
        // 1.62.0 - Invasions phase 7: rifts roll all eight mutators (Grasping, Starless, Echoing, Fractured added), the
        //   Rift Heart's Rift Lord (RiftRules.HasRiftLord, LordMutator, Naming.ForRiftLord).
        // 1.63.0 - Fairs and storms, phase 2 (Active Content C). RegionCondition Storm (journeys through it x1.5, an ambush
        //   beaten there counts twice for a quest), PlagueOfRats (caves and ruins +25% enemies, their clears pay +25%) and
        //   Pilgrimage (both of its wandering givers out); a fair's Gather quests pay +50% gold. Travel times, quest
        //   boards and clear pay change.
        // 1.64.0 - Factions 2, step 2. Four new factions (Drowned Court, Bone Synod, Thornwood Pact, Horned Kin); a new
        //   world draws a cast of three (FactionCatalog.DrawCast, always a raider) and seats them (each holds 3+ regions);
        //   fights and Slay quests in a faction's land draw its peoples (QuestRules.PeoplesOf with a faction). The Ashkin fly
        //   the swallowtail. Existing worlds keep the Grimjaw and Ashkin until their next season reset.
        // 1.65.0 - Factions 2, step 3. Signature acts (FactionSignatureRules): the Grimjaw's warband rides on after a
        //   raid lands, the Ashkin's fortify restores 25 resolve, the Drowned Court's won siege floods a neighbour (-20),
        //   the Bone Synod's lost land raids its new holder once, the Thornwood expand into tier 2, the Horned Kin
        //   stampede past the raid cooldown once a day.
        // 1.66.0 - Factions 2, step 4. A faction scores a quarter of the players' rate for its land
        //   (SeasonEndRules.FactionScoreShare), and the standings list only the world's cast.
        // 1.67.0 - Bounties, phase 1 (Active Content A). BountyRules: two wanted champions a day walk a seeded path for
        //   36 hours; fights at bounty:{slot} (tier +1, at least 3, +2 levels, two mutators); the first win claims the
        //   bounty (3x a clear's gold, a Rare+ chest, SeasonDeed.BountyClaimed 80 points).
        // 1.68.0 - The evening pace (Mike, 2026-10-15): a player's siege musters 1h (was 8), assault window 3h (12),
        //   truce and redeclare 4h (24), cut-off 6h (24); a player's raid cooldown 1h (4); a site's realm rewards every
        //   2h (8); prisoners home in 2h (8); a faction Bloodied 2h (8); a bounty attempt every 1h (2). A faction's
        //   siege keeps its 8h muster, 24h redeclare and 24h cut-off (FactionSiegeRules), and its raid cooldown 4h
        //   (FactionDecisionRules.RaidCooldown).
        // 1.69.0 - Realm goals, phase 3 (Active Content B). A reached goal turns on the realm's boon until the UTC
        //   day ends: gold from site clears x1.10 (RealmGoalRules.BoonOn / WithBoon), by hand and in auto mode. Each
        //   paid share scores SeasonDeed.RealmGoalReached: 50 points with a Magic chest, 100 with a Rare. Bounty
        //   and realm-goal points count as clearing.
        // 1.70.0 - Treasure maps (Active Content D). TreasureMapRules: a dungeon clear finds a map at 2%, a portal at
        //   0.5% (at most 3 held); it points to a cache in a seeded region near the holder's land, beside a seeded site.
        //   The cache is a ruin's rooms at the site's tier and a level above, fought at cache:{map id}; the win opens it:
        //   twice a clear's gold, a Rare (1 in 5 Legendary) chest, and at 10% another map.
        // 1.71.0 - The Weekly Trial (Active Content E). TrialRules: a week (Monday 00:00 UTC) rolls its land, arena
        //   seed, two rift twists and four level-15 heroes (one per class); endless open-field waves at trial:{week};
        //   score = kills x seconds, held to what the server's clock allows (TrialRules.Check); 3 tries a UTC day;
        //   chest by finish (top 1% Legendary, 10% Rare, 50% Magic, else Uncommon). LetterKind.TrialChest.
        // 1.72.0 - Caravans phase 2 (Active Content F): QuestKind.Escort (village elders, a good to a village 1-3 hexes
        //   away, QuestOffer.DestinationSiteId), the board's village weights gain escort 25; CaravanRules: pace x1.5, a
        //   guaranteed ambush (0.2-0.45 of the walk), a second always on a 3-hex escort (0.55-0.8); gold x1.5/x2/x2.5 and
        //   cargo +0/25/50% by hexes; delivery pays the chest, gold and goods by the share of wagons standing, +25% gold if perfect.
        // 1.73.0 - Caravans phase 3 (Active Content F): LetterKind.CaravanAmbushed (flagged while halted),
        //   CaravanDelivered (flagged until handed in; detail "{company}|{wagons}|{perfect}") and CaravanLost. A caravan's
        //   ambush now writes CaravanAmbushed in place of CompanyAmbushed, so an older client would show a bare kind.
        // 1.74.0 - Escorts on the Hall's NOTICES board (Mike 2026-11-04): QuestOffer.OriginSiteId and QuestRules.OriginOf
        //   (a Hall escort's caravan waits at a village in a region the player holds); Escort joins the Hall's draw as a
        //   fourth kind when such a village has a good and a destination (HallEscortOrigins), so those boards change.
        // 1.75.0 - The Marketplace (Mike 2026-10-10, 2026-11-04): BazaarAssay gains the listing deposit (DepositOn, 2%,
        //   back as it sells: DepositBack), ListingHours (72), MaxListings (100), MaxOrders (20), MaxOrderQuantity (999)
        //   and DemandDays (7). Prices stay at the assay; buy orders hold the assay price at posting.
        // 1.76.0 - Walking a region (Exploration, phase 1): WalkRules (CellsBetween, Floor, CellsPerSecond 1.2, SlackSeconds 2)
        //   and the walk/begin + walk/arrive routes; a walked arrival stands the company at a site with no ambush.
        // 1.77.0 - Reclaiming (Mike 2026-11-10): WorldRegionData.Horde (HordeState) and HordeRules. A new seat starts overrun;
        //   horde:{siteId} runs free its sites, the lair last; overrun land can't march out, earn, or be attacked.
        // 1.78.0 - Reclaiming phase 1b: HordeRules.Packs (up to 10 seeded on the roads between sites, 3-6 strong, the ramp's
        //   levels), hordepack:{packId} runs paid at their share of a camp; the lair now waits for the packs too, and the
        //   count (Total, FreedCount) includes them.
        // 1.79.0 - Reclaiming phase 1c. More warbands (Mike 2026-11-12, "the more the merrier"): PackCount 15, PackSpacing 2,
        //   PackClearOfSites 1 (2 for the keep, where a walk starts), and packs may stand on open land a cell beside a road (PackBesideRoad), so a seat has 15
        //   where it had 3-10 (about 6); pack ids and levels re-roll. FirstStepsRules gains Reclaim (seven steps; a seat
        //   not overrun counts it done). The lair's win gives a Skilled worker (HordeRules.ReclaimWorkerTier).
        // 1.80.0 - Rarity by level (Mike 2026-11-12, after a first fight dropped a Celestial): a drop can be Legendary
        //   only from creature level 8 (ItemDropCalculator.LegendaryFromLevel), Celestial from 18, GodLike from 26; below,
        //   the best is Rare. Odds above a gate are unchanged. The rolls take the caller's Random (one per thread otherwise).
        // 1.81.0 - Reclaiming phase 1 wrap-up (Mike 2026-11-12): the warlord's guard, a sixteenth warband (the largest, a level
        //   under the lair) at the lair's door (HordeRules.GuardSuffix), which the lair waits for; HordeState.LairTries, and
        //   from the third loss the warlord stands a level lower per loss, at most 3 (HordeRules.LairEase). Packs re-roll.
        // 1.82.0 - Reclaiming phase 2a-i, wild land (Mike 2026-11-12): every neutral region starts overrun by a wild horde
        //   (HordeState.Wild, HordeRules.NewWildHorde): 4/6/8/10 warbands by tier plus the guard, levels by tier
        //   (WildBaseLevel), the warlord in the strongest site. Anyone may fight it; the warlord's fall cleanses the
        //   region for everyone and pays a chest to each stakeholder (2+ warbands, HordeState.Stakes). Overrun wild
        //   land locks its sites and keep (KeepLocked); factions skip it. SeasonDeed.RegionCleansed, LetterKind.RegionCleansed.
        // 1.83.0 - Reclaiming phase 2a-ii, the claim rules (Mike 2026-11-12, rows P2-9 and P2-10, StewardRules): a cleansed
        //   wild keep is claimed only from your border; land claimed beyond your seat's ring needs a steward (a hero of
        //   warlord level - 2 at its keep, WorldRegionData.StewardNeeded/StewardId), or it is unruly: no gold, no points,
        //   and no further wild claims. A claim needs a hero free and strong enough. Regions touching the seat need none.
        // 1.84.0 - Reclaiming phase 2b, the bigger map (row P2-11): new worlds are a hexagon of 127 regions (radius 6, was
        //   78); capitals seat in rings 3-5 (was 2-4), late joiners too; tier 3 spans rings 4-5 and tier 4 is the rim.
        //   Stored worlds keep their size; a season reset regenerates at the new one.
        // 1.85.0 - Reclaiming phase 3a, the horde returns (spec §6): land unruly or invaded for 12h gathers a horde
        //   (WorldRegionData.Gathering, UnrulySinceUtcTicks, HordeSafeUntilUtcTicks); 8h on, the garrison's hold (a
        //   patrol's power added) faces 1,200 x tier with a siege's dice. Fallen land is the holder's but overrun by a
        //   returned horde (HordeState.Returned: warbands by tier, owner-only, no chest), lapsing to the wild in 3 days.
        //   HordeRules routes the tiered shape through IsTiered; StewardRules.IsUnruly excludes overrun land.
        // 1.86.0 - Reclaiming phases 3b and 3c: a gathering stands 2/3/4/5 warbands by tier plus a chieftain's band
        //   ({region}:w{n}, {region}:chief; HordeReturnRules.GatheringPacks), fought on the walk by its holder; each one
        //   broken weakens it (StrengthOf), and breaking all scatters it. Cleansed land nobody claims grows a fresh wild
        //   horde a day after its cleansing (ShouldRegrow). HordeRules.StandingPacks and FindPack include a gathering's.
        // 1.87.0 - Reclaiming phase 4: a steward gives its land a bonus by class, growing with its level (StewardBonusRules):
        //   Warrior hold +10..20%, Archer goods +15..30%, Mage gold +15..30%, Cleric resolve loss -30..50% and clears +30..50%.
        //   WorldRegionData.StewardClass/StewardLevel; RegionHoldCalculator.Hold/Assess and RaidResolver.Resolve take the factors.
        // 1.88.0 - The realm at 127: a faction is seated on at most 6 regions (WorldMapGenerator.MaximumFactionRegions; the
        //   rest of its rolled banners stay wild), and the Hall offers a third quest while fewer than 2 villages can give one
        //   (QuestRules.FewVillages).
        // 1.89.0 - The Trainer redesigned (design 19): one tree per class (TalentRules.Trees), six rows with oaths at
        //   10/20/30 spent (pick one of two). Talents shape the class basic and touch the signature through
        //   TalentRules.UpgradesFor/CarryElements; new stats Dodge and StatusPotency. Old-tree ids fail IsLegal and are
        //   unlearnt (TalentService.ResetIllegal) with a TalentsReset letter. LetterKind.TalentsReset.
        // 1.90.0 - The Guided Path (phase 1): GuidedPathRules, 18 steps in 4 chapters replacing First Steps' seven; a step
        //   is done when recorded or when the realm shows it (Derived), and the chest waits on ReadyForChest. New step keys
        //   (p-walk, p-hiring, p-walk2 client-reported). Chapter 3 names a region (PickTarget).
        // 1.91.0 - Dungeons ~3x (Party Combat 3.6): a cave or ruin (WavePlan.IsDungeon) places and is paid by its own table,
        //   RunTuning.DungeonWaves 9/12/15/18 (WavePlan.PlacedWaves), not WavesRequired 3/4/5/6. The Slay quest keeps the old size.
        // 1.92.0 - One replay order (ClickUp 16): UpgradeModifierHandler.ApplyUpgrades applies the modifiers of all the
        //   upgrades in one priority order, so a later % pick or talent no longer wipes an earlier flat one. Hero power
        //   moves where talents mix flat and % on one stat. UpgradeModifierHandler.Reset is public.
        // 1.93.0 - Trainer build directions (ClickUp 12): TalentDirectionRules, two a class (Tank/Slayer, Sharpshooter/Volley,
        //   Elementalist/Storm, Healer/Crusader). A hero following one (CharacterSaveData.TalentDirection, written only by
        //   POST talents/direction) has its free points spent by the server (NextRanks) and its oaths sworn by it.
        // 1.94.0 - Run drops (ClickUp 32, server-run-drops.md): a site, horde or warband run rolls its drops when it opens
        //   (RunDropPlan, stored on the run) and the claim grants those up to the kills made (PveClaimRequest.KillCount),
        //   rolling no gear or materials of its own. RunRewardCalculator and MaterialRewardCalculator roll through the plan.
        // 1.95.0 - Cleansed land's keep (ClickUp 18): a wild claim's keep fight always ends on a boss, whatever the tier
        //   (StewardRules.ClaimEndsOnBoss, BossRules.HasBoss's forced, RunRewardCalculator's forceBoss prices it). The
        //   warlord's killer (HordeState.CleansedBy) has the first claim for StewardRules.FirstClaimHours; WhyNotClaim
        //   refuses anyone else until then.
        // 1.96.0 - The Forge step (ClickUp 21/22): GuidedPathRules.AscendGift ("Ascend Hobb's gift") before the chest, recorded
        //   by any ascent; Hobb's gift (GuidedPathRules.Gift: two Common tier-1 pieces and one ascent's cost) given once at it.
        //   A chest already opened counts the step done.
        // 1.98.0 - Run drops, phase 2 (ClickUp 32): rifts, bounties and caches roll their plan when they open, like sites.
        //   Ambushes and caravan fights do too (AmbushFightResponse.Drops; AmbushClaimRequest.KillCount): a tier-1 open
        //   field, or a caravan's waves (RunDropPlan.Roll's waves, OpenFieldEnemies), kept at the skirmish's half
        //   (RunDropPlan.Kept). (1.97.0 was taken by an unmerged branch.)
        // 1.99.0 - Beefier mobs: EnemyStatScaling.HealthPerLevel 0.15 -> 0.25 (with content enemy health x1.5 and
        //   SurvivalData BaseEnemyHealth 75, per-level 0.25). Enemies, elites and bosses all take more to kill; a kill's
        //   experience (health / 10) rises a little with it.
        //   Gear balance with it: flat damage attributes roll at FlatDamageBaseMax 1.5 (was 5; old ones rescaled by the
        //   API's migration), a piece rolls from its kind's pool (ItemData ExplicitPool: weapons damage + evasion, armour
        //   defense + evasion + health) and so do its influence stars (InfluenceTypesFor), and a weapon's own damage
        //   counts on every damaging ability (WeaponRules.Damage, +15% a tier, x RarityFactor: 0.25 white, 0.5 green ... 1
        //   purple ... 2 godlike, so a green set no longer fights like a purple one).
        // 2.0.0 - Rift fights a step up (design rift-fights, ClickUp T14): a rift site fights one tier above its land (the
        //   Hollow and the Heart two; RiftRules.TierStep/EffectiveTier), at a portal level of 5 x that tier (SiteLevel(kind,
        //   regionTier, index); Tier IV land Breach 25, Heart 30), its waves and drops at the capped tier (SiteTier). Two
        //   mutators at the Breach and a Lesser Rift, three at the Hollow and Heart, rolled from RiftRolledMutators (no
        //   Starless); the Rift Lord always brings Starless. An ambush in invaded land and a fight in Riftborn land are
        //   fought one tier up (SteppedLevel) with one mutator; so is an ambush in Riftborn land, and a site fought there.
        // 2.1.0 - Auto mode fights sites at the company's level, not only below (API #185): CanFight is site <= company.
        // 2.2.0 - Rift loot (design rift-fights §7, major-items #2): every rift run plans a rift drop one rarity up (at least
        //   Magic) and Rift Shards (RiftLoot: 1-3, the Hollow 2-4, the Heart 3-5; each wave's elite a chance at a shard and at
        //   another drop; the Lord a chance at one more). Shards rift-touch a piece at the Forge (ForgeRules.RiftTouch: one
        //   Dark or Arcane line at 1.5x an ordinary one's range, kept by a reforge, outside the main count: IsOrdinary).
        // 2.3.0 - Other Worlds (design earth-kingdom §2-§3, queue earth-kingdom #1): OtherWorldRules (world:earth, its places
        //   world:earth:{n}), CompanyState.Abroad. A company in its capital region steps through the portal at once
        //   (WhyNotSend); a company abroad is on no hex, and its heroes fight, garrison and march nowhere at home.
        // 2.4.0 - Tester QoL (Mike 2026-12-06): Bloodied lasts a minute a hero level, none below level 5, at most 30
        //   (BloodiedRules.RecoveryFor / RecoversAt(at, level)); an escort's road takes at most 5 minutes
        //   (CaravanRules.LongestEscort); a company can HALT on the road at the nearest site of the region it has reached
        //   (TravelRules.CellAlong / HaltSite).
        // 2.5.0 - The Deep Envoy (design earth-kingdom §4, queue earth-kingdom #2): QuestKind.Seek (handed in where the giver
        //   stands, with a company at rest there; never done by deeds), EnvoyRules (due after the Guided Path with a hero at
        //   level 10; waits on the nearest ring at least 5 hexes from the capital), LetterKind.EnvoyCalls.
        // 2.6.0 - The delve (design earth-kingdom §5, queue earth-kingdom #3): DelveRules. Leg n is world:earth:n, a cave
        //   fight at level 8+2n, tier II/III/IV, a boss every 5th, a stratum every 10th; modifiers stack 0/1/2/3, +1 per 10,
        //   at most 6 (the rift mutators, in the realm's order for the season).
        // 2.7.0 - Glimmer (design earth-kingdom §6, queue earth-kingdom #4): MaterialCategory.Fuel, GlimmerRules. A leg burns
        //   1/2/3 by depth; diggers turn up 1 per 40 goods; a cleared cave drops 1-3 by tier, a delve boss chamber 1 or 2.
        // 2.8.0 - Geodes and gems (design earth-kingdom §7, queue earth-kingdom #5): GemRules, MaterialCategory.Geode/Gem,
        //   ItemExplicitTypes.DamagePercent/CooldownPercent, ItemExplicitAttribute.Gem. A set gem is a line worth 25 power (a
        //   Flawless one 40) in place of 15; it is never re-scaled, re-rolled or counted as an ordinary line.
        // 2.9.0 - The deep's modifiers and a slower curve (queue earth-kingdom #12, Mike 2026-12-07): a leg is level 10+d/2,
        //   tier II/III/IV to 10/20/beyond, elites 2/3/4 to 10/20/40 then +1 every 20; modifiers 0/1/2/3/4 to 5/20/40/80 and
        //   beyond, drawn by place (a stat, then a stat or one hazard, then Pitch Dark may come). RiftMutator.Tremors, CaveIn,
        //   PitchDark.
        // 2.10.0 - Boss influences and delve trophies (queue earth-kingdom #13, Mike 2026-12-08): BossInfluenceRules,
        //   IItemData.BossInfluence (an influence id on the piece, worth 40 power), SeasonDeed.DelveBossDefeated. A live stratum boss drops an influenced
        //   piece 25% a kill, at least Magic (+1 tier a pass of 40); first defeats pay 40/60/80/100 +80 a pass.
        // 2.11.0 - Stratum II, the Glimmer Deeps (queue earth-kingdom #9): the Crystal Matriarch is live
        //   (BossInfluenceRules.LiveLooks 0 and 1), so a won leg at 20, 60, 100... may drop a Crystal Split weapon.
        // 2.12.0 - Stratum III, the Sunken Kingdom (queue earth-kingdom #10): the Deposed King's Champion is live (LiveLooks 0, 1
        //   and 2), so a won leg at 30, 70, 110... may drop the Royal Standard. EnemyCharacter.ArmorFront is client content only.
        // 2.13.0 - Stratum IV, the Molten Root (queue earth-kingdom #11): the Heart Wyrm is live (LiveLooks 0-3), so a won leg
        //   at 40, 80, 120... may drop Tremor Step boots.
        // 2.14.0 - A stratum boss always drops its influence on its first defeat this season (Mike, 2026-12-10); a replay
        //   still drops one 25% of the time.
        // 2.15.0 - Gear balance (Mike 2026-12-12): a piece with no pool never rolls the gem-only lines (RolledTypes; old ones
        //   re-rolled by the API's migration); health lines roll half as much (HealthBaseMax 20, old ones halved); enemies
        //   fight with more health from level 6 (EnemyStatScaling.Toughness), and pay the same.
        // 2.16.0 - Healing grows (design cleric-healing, Mike 2026-12-12): HealingRules, +6% of base a level on every heal, so
        //   Clerics are worth more power; gear's % damage also feeds the heal, client side only. AbilityResolver.Resolve
        //   takes the character's level.
        // 2.17.0 - Ascend's feed (Mike 2026-12-12): the piece it eats is at least the raised piece's own rarity and at most one
        //   tier below it (ForgeRules.FeedFloor); it was one rarity below, any tier.
        // 2.18.0 - The travel pace (company-ux, Mike 2026-12-12): a company its player sends marches 4x faster, at most 3
        //   minutes, 1 minute home (TravelRules.Marched / IsHome), escorts too (CaravanRules.LongestEscort is gone). Ambush
        //   odds still go by the road (PlanRoute), and so does auto mode's walk.
        // 2.19.0 - Empowered Great Rift fights (Mike 2026-12-12): RiftEmpowerRules, levels 0-10 paid in Dark crystals for tougher
        //   enemies, +25% Breach and +10% pay a level; RunDrop.Empower. A rift's site rests 10 minutes (was 20).
        // 2.20.0 - Class gear (Mike 2026-12-12): weapons and armour belong to classes (ItemTemplate.Classes, GearClassRules), and
        //   every drop and chest picks evenly across them. Enemies' extra health eases past level 20 (x2.75 at 30, was x3.5).
        // 2.21.0 - No site is out of reach (far-marches, Mike 2026-12-12): where water or rock rings a site, a company fords or
        //   climbs the fewest cells it must instead of finding no road (TravelRules.Plan). Every other route is unchanged.
        // 2.22.0 - Armour identity (Mike 2026-12-12): each weight rolls its own defense (plate Defense, mail both at half:
        //   ItemExplicitAttribute.IsHalf, leather evasion, cloth ItemExplicitTypes.AuraShield). Flat evasion rolls half as much
        //   (EvasionFlatBaseMax 10); owned gear is converted by the API's migration. Empowered rift enemies hit 12% harder a
        //   level (was 7%), and a rift that closes mid-fight still pays the empowered win in full.
        // 2.23.0 - Wrong-class gear comes off (Mike 2026-12-12): worn pieces a hero's class can't use are put back in the stash by
        //   the API's take-off-wrong-gear command, with a letter (LetterKind.GearTakenOff).
        // 2.24.0 - Co-op (Mike 2026-12-14): CoopRules, two players on a leg of the delve with two heroes each, every player paid
        //   for their own run at half the experience (a company of four's pace). A leg alone is unchanged.
        // 2.25.0 - Great Rifts in hard land, without a Breach (next-direction #16; Mike 2026-12-15): tier III land and up, the
        //   season's first once a hero in the realm is level 15. Its places are won in order; one Heart win seals it for the
        //   realm and it stays open its four hours. A Heart win gives its own chest (Rare, Legendary from empower 5) and
        //   points. Breach, shares and the factions' chip are gone; an eruption is always at full strength.
        //   Before its release it also gained RiftRules.MinimumFightSeconds (#56): the server refuses a rift win faster than that.
        // 2.26.0 - A region's rule set (bases B1): WorldRegionData.RuleSet and RegionGenerator's second set, one village and no
        //   resource sites. No world has it outside Development, and every layout of set 1 is unchanged.
        // 2.27.0 - The full season reset (next-direction #52; Mike 2026-12-16): SeasonResetRules (a Common weapon for four heroes,
        //   chests at tier 1, veterans at level 1) and CharacterProgression.LevelFor, which holds heroes to the experience the
        //   server paid. Nothing changes before Season:FullResetFrom.
        // 2.28.0 - What the player sees of the reset (next-direction #53; Mike 2026-12-16): LetterKind.SeasonEnding, sent
        //   SeasonResetRules.Notice (three days) before a season that ends in a full reset.
        // 2.29.0 - The Bazaar sells gear only up to the tier the buyer's best hero could temper to (next-direction #54; Mike
        //   2026-12-16): BazaarAssay.TooStrongFor. Selling and materials are not limited.
        // 2.31.0 - Buildings on the server (bases B4, next-direction #34): BuildGrid, BuildingRules, DefenceRules,
        //   WorldRegionData.Built in the hold, FortifyRules.DurationFor. Only in a bases realm; every other is unchanged.
        // 2.32.0 - The long road, chapters V to VIII (next-direction #24, tried as 2.30.0; Mike 2026-12-15): RoadRules; GuidedPathRules leaves a chapter
        //   finished before only its deeds; the Deep Envoy writes once chapter V is done, not after the path at level 10.
        // 2.33.0 - The Warlord of the Marches, chapter V's boss (next-direction #25; Mike 2026-12-15): MarchesRules.
        // 2.34.0 - The Riftborn's gate and its trial (riftborn-world step 2, next-direction #18): OtherWorld.Riftborn is offered,
        //   the gate's fights (RiftbornWorldRules.Gate*), LetterKind.RiftbornGate.
        // 2.35.0 - The Riftborn's roads (riftborn-world step 3b, next-direction #19): a player's road, its places fought from abroad,
        //   freed, refilled a step stronger and eased by losses (RiftbornWorldRules road section); RiftEncounterDto.Step.
        // 2.36.0 - Hunts from the village (bases B3b, next-direction #37): HuntRules, UnrestRules.IsOpen. In a bases realm a cleansed
        //   region's caves, ruins, camps and portals stand closed but to the player's own open hunts. Every other realm is unchanged.
        // 2.37.0 - Works (bases B6, next-direction #40): farms, mines, quarries, timber stands and trapping grounds are built
        //   pieces (BuildKind 10-14, WorksRules): founded with gold, capped by the Keep, lifted by fitting land, worked as sites
        //   of their own (RegionLayout.Works). Every other realm is unchanged.
        // 2.38.0 - The new map (bases B2, next-direction #46): in a bases world the middle 19 regions are uninhabitable
        //   (WorldRuleSets.IsInhabitable): tiers 4/3 there, 1-2 round the seats, 3 on the rim; no horde, keep, village, seat or
        //   faction in the middle, and an eruption there only surges; Great Rifts and champions lean to it; no heartland premium.
        //   Every set-1 world is unchanged. (2.37.0 is bases B6, next-direction #40.) Hunts' places in the middle stay open: it is not cleansed land.
        // 2.39.0 - Works (2.37.0) merged after the new map (2.38.0): both together.
        // 2.40.0 - What the Riftborn's world pays (riftborn-world step 4, next-direction #21; 2.38.0 on its branch): a lowest gear tier
        //   through every roller (1, as before, everywhere but here), RiftbornWorldRules.LowestGearTier and DelveRules.LowestGearTier,
        //   the lords' influences (rift-tear, step-aside, dodge-echo), a region's first freeing (chest, SeasonDeed.RiftbornRegionFreed).
        // 2.41.0 - Trouble (bases B3c, next-direction #38): TroubleRules; WorldRegionData.Troubles and Unrest; UnrestRules.IsOpen
        //   with the player and the time opens a settled trouble's place to the land's owner; LetterKind.TroubleCame. Every other
        //   realm is unchanged.
        // 2.42.0 - Halls (bases B9a, next-direction #43): BuildKind Barracks/Storehouse/Study (BuildGroup.Hall), HallRules (timed, one of
        //   each to a region, to V but never above the Keep), WorldRegionData.Halls, studies of workers' output and building cost (the Keep
        //   too), barracks room in RosterCapRules.CapFor, storehouse mending; prices take a discount. Land that changes hands is bare (Mike, 2026-12-18).
        // 2.45.0 - The run studies (bases B9b, next-direction #60; 2.43.0 and 2.44.0 were never merged): a study teaches experience, luck in level-up
        //   picks, a class's damage or an affinity's (HallRules.FocusesOf), frozen as RunStudies when a run begins. Never in the delve, the
        //   Weekly Trial or co-op. Every realm without studies is unchanged.
        // 2.46.0 - Soldiers and the strength study (bases B9c, next-direction #61): a barracks sends SoldierRules' guards to its own region, who
        //   count in DefenceRules.Built; a study teaches strength (towers and walls +2% a level, the whole kingdom), worked out when a hold is
        //   read (DefenceRules.BuiltAt, WorldRegionData.Toughened). AssessRegion and HordeReturnRules.Hold ask for the moment.
        //   Every realm where nothing is built is unchanged.
        // 2.47.0 - The long road's chapter V in a bases realm (R6, next-direction #29): RoadRules.StepsIn. There "Found a farm and a mine" and
        //   "Build a wall and a tower" stand in place of "Fortify a region"; StepsOf and Current ask which realm. Every other realm's road is unchanged.
        // 2.49.0 - GUARD (bases B3d, next-direction #39): AutoOrder.Guard and GuardRules, the one order of a
        //   bases realm in place of ROAM, PATROL and garrisons; WorldRegionData.GuardId; the steward is a hero of the guarding company
        //   (StewardRules.HasSteward); LetterKind.TroubleAbove and GuardDriven. TroubleTimeline: trouble comes strictly in order of time,
        //   so a kingdom's hour never goes over its limit. Every other realm is unchanged.
        // 2.50.0 - The Sovereign Beyond (riftborn-world step 5, next-direction #22): SovereignRules
        //   (its pool, weeks, attempts, what the server believes, what it pays), the long-vigil influence on leg armour,
        //   SeasonDeed.SovereignHurt, LetterKind.SovereignWoke and SovereignFell.
        // 2.52.0 - The long road's chapters IX and X (R7, next-direction #30): the player's road in the Riftborn's world, then the Sovereign.
        //   Chapter VIII may be passed over: RoadRules.Current and Finished go on without it, and Closed says whether a chapter is itself done.
        // 2.53.0 - Trouble against what you built (bases B8a, next-direction #41): TroubleStrikes. A trouble marches on a work, a hall
        //   or the Keep (its own dice: the place and kind roll as before), is weighed there against the defence rating, and is killed or breaks
        //   what it came for; TroubleStanding's target, hold and Judged; SettlesAt in place of ArrivesAt; FoundedWork.BrokenAtUtcTicks;
        //   trouble met on the road (TroubleRoad); LetterKind.TroubleReport. Every other realm is unchanged.
        // 2.54.0 - Uprisings against what you built (bases B8b, next-direction #42): in a bases realm full unrest gathers the horde in place of a missing
        //   steward (HordeCause.Uprising), and it scatters under half; a settled trouble cleared takes 20 off at once. A seat can be struck once its holder has
        //   a second region, and never falls. UprisingRules: the holder fights it at their walls once, what a horde that wins breaks, its bands.
        //   HordeGathering.MetUntilUtcTicks; DefenceRules.FightLevel; LetterKind.SeatStruck. Every other realm is unchanged.
        // 2.54.1 - A fight with the horde that is left (the game closed, the line lost) is the horde's win: HordeGathering.FoughtOut, UprisingRules.WasLeft.
        // 2.54.2 - In a bases realm land that beat a horde is safe 4 hours, not 24: HordeReturnRules.SafeAfterBeating.
        // 2.55.0 - Sieges between players in a bases realm (bases B10a, next-direction #44): BaseSiegeRules (who may besiege what and when, the
        //   price, the side, which broken pieces are believed, rests and shields), BuildingRules.OwedForLoss, DefenceRules.PointsOf,
        //   UprisingRules.WhyNot asks about a siege, LetterKind.BaseBesieged. Every other realm is unchanged.
        // 2.56.0 - A siege won takes the land (bases B10b, next-direction #45), bare: BaseSiegeRules.PointsFor and WorstBlows, SiegeLetter, and the report.
        //   Taken land beyond the seat's ring needs a steward as claimed land does. Every other realm is unchanged.
        // 2.57.0 - Factions build (bases B11, next-direction #47): FactionBaseRules, a base on every faction's land in a bases realm, worked out
        //   from its seed and counted in its hold. There a faction's raid on a player goes as trouble in its colours (TroubleStanding.Faction, From, Share,
        //   RodeOn), and its siege is fought once at the walls (FactionSiegeRules.SiteIdOf, WallsFight) and no longer waits for worn resolve. Every other
        //   realm is unchanged.
        // 2.58.0 - No site is walled off: RegionGenerator cuts a pass two cells wide to any site that water and rock shut off from the keep
        //   (a few home regions in a hundred). Sites never move, so the world format is not bumped; in those regions only, the ground, the roads,
        //   the horde's packs on them and the walking floor change. Every whole region is unchanged.
        // 2.59.0 - An auto win (ROAM, PATROL, GUARD's hunting and its trouble, the skirmishes) pays half a hand clear's experience, not a third:
        //   AutoFightRules.ExperienceShare, ExperienceOf. Gold, items and materials stay at a third (RewardShare).
        // 2.61.0 - A delve leg pays DelveRules.PayShare of a run at its level and tier: 35% at leg 1, all of it from depth 40
        //   (experience, gold, the planned pieces and materials kept). Glimmer, Geodes and influenced pieces uncut.
        // 2.62.0 - Friends in game (co-op): LetterKind.FriendAsked (needs you while the request is pending) and FriendAccepted, both
        //   letters of the realm. No gameplay result changes.
        // 2.63.0 - Goods flow (testers: costs far above what workers make). In a bases realm: the Keep's bill is halved
        //   (FortifyRules.CostFor(region, ...), BasesShare); a base siege's goods go by tier and Keep (BaseSiegeRules.Supplies, no Hides),
        //   not strength; chapter V's step wants a farm and a timber stand (RoadRules.SecondWork; a mine still counts). The house sells
        //   goods at BazaarAssay.GoodsHousePrice; the hiring board leans to wanted trades (HiringRules.Roll(..., wanted)). Older realms unchanged.
        // 2.65.0 - A base siege takes no Grain (guards eat it hunting): BaseSiegeRules.Supplies is Timber 40, Ore 30, Stone 20 per tier, and
        //   GoodsFor's floor is what the holder gets back for the loss (1x BuildingRules.OwedForLoss), not twice it.
        // 2.66.0 and 2.67.0 were claimed by other branches (no-capture, tester feedback) while this one merged first.
        // 2.68.0 - Chapter V in a bases realm (testers: the wall step wasted the tower's goods). RoadRules.Found asks for one of each
        //   work (FoundKinds; SecondWork gone), Walls for a tower alone (Facts.Walled reads one from before); RoadRules.BuildLock keeps
        //   BUILD to the step's pieces and holds raises and the Keep. WorksRules.Cap is Keep + 4. New players' gifts go by trade
        //   (FirstStepsRules.FreeWorkKey/FreeWorkerKey: the first work of each trade free, with a Skilled worker); a player with an old
        //   gift mark keeps the old two (IsLegacy). Beds: HiringRules.StartingBeds 5 plus BedsPerRegion 5 a region (was 2 a region).
        // 2.69.0 - A won siege's prisoners walk home after 30 minutes, not 2 hours (CaptivityRules.PrisonerReturnHours). (A lost run
        //   takes nobody any more; that is the client's.) Claimed as 2.66.0, renumbered on top of main.
        // 2.70.0 - Co-op beyond the delve (coop-fights #2): CoopRules.Protocol 5, CoopRules.Kinds; a fight of two pays each player
        //   half (CoopRules.Share, GoldFor: gold and loot too now, not only experience), the delve included (Mike, 2026-12-21).
        // 2.71.0 - A piece takes ForgeRules.MostReforges (2) reforges in its life: IItemData.Reforges counts those used, CantReforge refuses past it.
        //   Pieces from before start at 0. Nothing gives one back.
        // 2.72.0 - In a bases realm, unruly land no longer blocks claiming wild land (StewardRules.WhyNotClaim; testers, Mike 2026-12-21).
        //   A claim beyond the seat's ring still needs a company that guards nothing with a hero of the steward's level.
        // 2.73.0 - One top rarity a core world (underworld #6, worlds-story §6). ItemRarityTypes 5 is renamed Riftforged (it was Celestial:
        //   same number, same strength), and Deathless 7, Celestial 8 and Infernal 9 are new. The numbers are no longer the order:
        //   ItemRarityRules ranks them and holds every strength. RarityOdds, a realm's by season: under Worlds ordinary drops, rift drops
        //   and the delve's influences stop at Legendary, and Riftforged falls on the Riftborn's road by one roll a fight
        //   (TopRarityRules), from its lords and in the Sovereign's chest. GodLike drops nowhere. A season already running keeps BeforeWorlds.
        // 2.74.0 - The level cap is the realm's, by season (underworld #7, worlds-story §5): CharacterProgression.MaxLevel, the highest there
        //   will ever be, is 45, and CapFor(lifts) what a hero may reach now (30, and 5 more for each core world's last lord fallen).
        //   A level past 30 costs 6 wins at its level, half a win more each (WinsFor); 1 to 30 cost what they did. MostHeld: experience
        //   won at a cap buys nothing past it later. TalentRules.Spendable: points a full tree has no room for are saved, not to spend.
        //   No realm's cap is lifted until the server's LevelCap:Lifts is on.
        // 2.75.0 - The Sovereign's first pass (underworld #8, worlds-story §4.4): SovereignRules.FirstSiteId is the Sovereign itself, one
        //   winnable fight for each player who has finished their road, alone or with a friend (CoopRules.Kinds.Sovereign). Today's realm
        //   fight is its Echo, unchanged, and first wakes 18 hours after the realm's first win. Chapter X: stand against it, fell it, then
        //   stand against its Echo (RoadRules.Echo in place of Share). LetterKind.SovereignFelled.
        // 2.76.0 - Dual Casting works for every Mage (underworld #14): the second element is Fire, or Water for a Fire Mage. It was Arcane,
        //   which Magic Missile is already, so only an Arcane Mage got anything.
        // 2.78.0 - The Underworld's rules (underworld #9; 2.77.0 was never used): OtherWorld.Underworld (2), UnderworldRules (six regions of three
        //   places and a Great Gate, ids world:underworld:r{n}:{place}, what they pay), a region's land from a random stream of its own
        //   (no other land moves). PathRules is what it shares with the Riftborn's road, whose results are the same, and FightStrength was
        //   RiftbornWorldRules.Strength. Two influences (risen-servant, soul-ring), SeasonDeed.UnderworldRegionFreed. OtherWorldInfo.LeastLevel:
        //   every hero needs level 25 there (OtherWorldRules.WhyTooLow, asked by WhyNotSend). Closed until the server's Underworld:Open is on.
        //   A level past 30 costs 10 wins at its level, not 6 (CharacterProgression.WinsPastFirstCap); still half a win more each.
        // 2.79.0 - CoopRules.Protocol 8 (combat-feel #8; 6 and 7 are the lobby's): reactions and the timed shield are told to the guest. No other rule changes.
        // 2.80.0 - Parties (docs/design/party.md). Up to four friends in a lasting party (SocialPartyRules, PlayerPlaces),
        //   a lobby before every shared fight, and fights of up to four players with four heroes among them (CoopRules.Protocol 9). One run's
        //   gold and drops split by player, its experience over the heroes who fought. The leader alone pays. A Great Rift's places and chest,
        //   the trial at the gate and the delve's checkpoints count for every player in the fight (PartyDeeds); land and roads are the leader's.
        // 2.81.0 - The fourth oath (underworld #13, docs/design/level-40-talents.md). Every class's tree has a fourth tier and a fourth oath, both
        //   from level 40 (TalentRules.RowLevel) and by points spent; one more bonus point at 40. A tree holds 54. The fourth oath is a
        //   deed (OathDeed), run by the client (CoopRules.Protocol 10). A hero has one free respec a season from level 40 (CharacterSaveData.FreeRespecUsed).
        // 2.82.0 - Chapter XI of the long road, The gates of the dead (underworld #12): RoadRules' steps, their order beside chapters VIII to X, which now
        //   asks whether the Underworld is open, and its pay. LetterKind.UnderworldOpen and LordOfDeathFelled.
        // 2.83.0 - The Forge past its limits (furnace F2, docs/design/furnace.md §7): FireTemperRules. Overtemper steps on a tier 10 piece
        //   (IItemData.FireTemper), 6% each on its lines, implicit and own base, applied when it is read and worth a tier of power each.
        //   Rekindle: a third reforge, once. MaterialCategory.Cinder/Ember/Ash; BazaarAssay prices Embers and Ash, sells them to a
        //   player with a level 27 hero, and trades no Cinders.
        // 2.85.0 - Elemental towers (bases B13): a mage tower is built with an element (TowerElementRules: Fire, Air, Dark, Arcane, Light), kept as its
        //   BuiltPiece.Focus, and may be given another for half its worth (CostToAttune). One without (0) throws Fire, as all did.
        // 2.86.0 - The Furnace on the server (furnace F6, docs/design/furnace.md §6, §10): OtherWorld.Furnace (3), OtherWorldStyle.Defense.
        //   FurnaceRules moved here from the client, its waves unchanged, with the checkpoints, what a run is believed and paid, and the
        //   Workshop's prices. LeaderboardBoard.AshLine. Shut until the server's Furnace:Open is on.
        // 2.87.0 - The way into the Furnace (furnace F10): LetterKind.FurnaceCalls, FurnaceRules.OpensAtDepth.
        // 2.89.0 - The Furnace's husks are tougher (furnace F5): FurnaceRules.HuskHealthIn(wave) in place of HuskHealth, 0.6 of a foe's health in wave 1
        //   as before, climbing to 3 times it from wave 10. The waves' sizes, levels and pay are unchanged.
        // 2.90.0 - The Furnace's uniques (furnace F9, docs/design/furnace.md §7.3): three influences (searing, kindling, ashen-hide) left by boss waves
        //   from 40 (FurnaceRules.UniquesFor), on slots that had one: a piece still holds one. CoopRules.Protocol 13: our burning ground is told
        //   to the guest.
        // 2.91.0 - Dressing (bases B12, docs/systems/bases.md): BuildGroup.Dressing and its eight kinds, to be looked at. It may stand on a road, gives way
        //   to all else, is never raised or broken (UprisingRules.Sack leaves it out), and counts in no siege's price (BuildingRules.OwedForLoss).
        // 2.92.0 - The Furnace's creatures and bosses (furnace F8): FurnaceRules.FoesOf, the Ash Caller, the Slag Brute and the Sparkling in husks' places
        //   (a wave's size, lanes, least time and pay are unchanged), and BossOf, four bosses in turn;
        //   ModifierOf, what makes one Hasted or Warded from wave 40. FullHuskHealth 1.8 for 3, BossHealth, BossBlows.
        // 2.94.0 - Evasion by class (Mike 2026-12-28): only leather, mail (half), bows, crossbows and quivers roll it. Other weapons and spellbooks roll damage,
        //   shields damage and Defense, and a piece with no pool resistances in its place (RolledTypes). Owned gear: the API's EvasionByClass migration.
        // 2.95.0 - Healing from gear (Mike 2026-12-28): HealingRules.GearShare 0.5 -> 0.25, how much of gear's % damage also heals.
        //   And health on gear: ItemRarityRules.HealthRollScale, Legendary 1.25 times a Rare line (was 2), Riftforged 1.25 times that. Owned gear:
        //   the API's SmallerLegendaryHealth migration.
        // 2.96.0 - The Furnace's towers count (furnace F11): FurnaceRules.PieceDamage 3, so that a Workshop rank can be felt; the husks' health 1 to 2.9
        //   times a foe's (was 0.6 to 1.8) and GrowthPast 0.06 (was 0.04) against it. The waves' sizes, levels, least time and pay are unchanged.
        // 2.97.0 - The Underworld is harder past its first region (Mike 2026-12-29): UnderworldRules.StrengthOf, the regions' empower levels
        //   0/4/5/8/11/14 for 0/1/3/6/9/12. Levels, gates, chests and pay are unchanged.
        // 2.98.0 - CoopRules.Protocol 14 (boss-field-mechanics, phase A): a boss's field mechanics are told to the guest, and it answers for its
        //   own heroes. No other rule changes.
        public const string Version = "2.98.0";
    }
}
