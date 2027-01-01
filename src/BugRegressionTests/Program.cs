using System.Reflection;
using Google.Protobuf;
using OfflineServer.Data;
using OfflineServer.Game;
using OfflineServer.Protocol;
using party.model;
using party.protocol;

// No sockets. Appearance tests use a temporary profile, never the player's save.
internal static partial class Program
{
    private const BindingFlags PrivateInstance = BindingFlags.Instance | BindingFlags.NonPublic;
    private static ConfigStore _configs;

    private static async Task<int> Main(string[] args)
    {
        string projectRoot = args.Length > 0 ? Path.GetFullPath(args[0]) : Environment.CurrentDirectory;
        string dataRoot = args.Contains("--server-data") ? projectRoot : Path.Combine(projectRoot, "ServerData");
        _configs = new ConfigStore(dataRoot, Path.Combine(dataRoot, "configs"));
        Console.WriteLine($"Assembly: {typeof(GameRoom).Assembly.Location}");
        Console.WriteLine($"Land.DrawCard Params=[{string.Join(",", _configs.GetLandParams(LandType.DrawCard))}]");
        var tests = new (string Name, Func<Task> Run)[]
        {
            ("Forest20 mushroom immediate reroll", () => ForestMushroom20(false)),
            ("Forest20 mushroom bot reroll", () => ForestMushroom20(true)),
            ("Forest20 mushroom fixed die", ForestFixed20),
            ("Forest20 starfruit final step", () => ForestStarfruit20(false)),
            ("Forest20 starfruit optional stop", () => ForestStarfruit20(true)),
            ("Forest20 passing without stopping", ForestPass20),
            ("Forest20 peach and dandelion", ForestCross20),
            ("Forest20 tree income", ForestTrees20),
            ("Forest20 cactus normal attack", () => ForestCactus20(false)),
            ("Forest20 cactus counterattack", () => ForestCactus20(true)),
            ("Forest20 guard threshold and handoff", ForestGuard20),
            ("Forest20 tenth plant and sword pulse", ForestHero20),
            ("Forest20 sword kill credit", ForestKill20),
            ("Forest20 fallen owner", ForestKnockout20),
            ("Forest20 map isolation", ForestIsolation20),
            ("Card20 first copy then bookmark", () => CardSeries20(104, 10401, 3)),
            ("Card20 bookmark before first copy", () => CardSeries20(104, 10401, 0)),
            ("Card20 three copies without bookmark", () => CardSeries20(104, 10401, -1)),
            ("Card20 normal Komachi without breakthrough", () => CardSeries20(104, 0, 3)),
            ("Card20 ordinary bookmark holder", () => CardSeries20(102, 0, 0)),
            ("Card20 duplicate grant does not stack", CardRepeatGrant20),
            ("Card20 damage ignores display value", CardDamageSource20),
            ("Buffs: timed cards and next move", StatusCards18),
            ("Buffs: energy, bookmark and Komachi", StatusResources18),
            ("Buffs: water, dragon palace and forest enemies", StatusEnemies18),
            ("Buffs: forest landing and sword missions", StatusForest18),
            ("Buffs: mind thresholds and summoned ship", StatusMind18),
            ("Buffs: treasure and relay", StatusSports18),
            ("Buffs: referee and dragon", StatusReferee18),
            ("Buffs: destiny damage consumed once", StatusDestiny18),
            ("Buffs: garden story and encouragement", StatusGarden18),
            ("Buffs: bomb passing, explosion and snapshot", StatusBomb18),
            ("Buffs: festival dango and trap coexistence", StatusDango18),
            ("Map18 Contact", Map18Contact),
            ("Map18 Fog", Map18Fog),
            ("Map18 FogCast", Map18FogCast),
            ("Map18 Cups", Map18Cups),
            ("Map18 Scales", Map18Scales),
            ("Map18 Plant", Map18Plant),
            ("Map18 Pot", Map18Pot),
            ("Map18 Dodge", Map18Dodge),
            ("Map18 Queue", Map18Queue),
            ("PvE Luka six-sided dice", () => RoleLukaDice(false)),
            ("PvE Luka six-sided dice bot", () => RoleLukaDice(true)),
            ("PvE investigation ordinary Rin", () => RoleInvestigationRewards(false)),
            ("PvE investigation kill Rin", () => RoleInvestigationRewards(true)),
            ("Garden plume attack", () => GardenPlumeAudit(false)),
            ("Garden plume defense", () => GardenPlumeAudit(true)),
            ("Garden warmth healing", GardenWarmthAudit),
            ("Palace Fang partial", () => PalaceScaleAudit(3)),
            ("Palace Fang full", () => PalaceScaleAudit(2)),
            ("Mandarin marked direction", () => MandarinTurnAudit(true)),
            ("Mandarin unmarked control", () => MandarinTurnAudit(false)),
            ("CardAudit PurpleHuman", () => CardAuditSpare(50078, false)),
            ("CardAudit GoldHuman", () => CardAuditSpare(50079, false)),
            ("CardAudit PurpleBot", () => CardAuditSpare(50078, true)),
            ("CardAudit GoldBot", () => CardAuditSpare(50079, true)),
            ("CardAudit PeacockGain", () => CardAuditPeacock(false)),
            ("CardAudit PeacockSpend", () => CardAuditPeacock(true)),
            ("CardAudit Ash", CardAuditAsh),
            ("CardAudit Fusion", CardAuditFusion),
            ("Drink normal expiry", () => DrinkExpiresOnce(13012)),
            ("Drink awakened expiry", () => DrinkExpiresOnce(13013)),
            ("Drink zero landing", DrinkAtZero),
            ("Fan, ash, healing and temporary stats", IssueThreeAsh),
            ("Fixed roll overrides turn-bound Luka dice", IssueThreeDiceOverride),
            ("Flying star lethal spare keeps encounter queue", IssueThreeSpareQueue),
            ("No peacock, no plume bonus", IssueThreeNoPlume),
            ("Fang one layer", () => PalaceScaleAudit(1)),
            ("Fang no layers", () => PalaceScaleAudit(0)),
            ("Configured map phases", MapPhaseCoverage),
            ("Monster skills by difficulty", MonsterSkillCoverage),
            ("Extreme transformation", ExtremeWater),
            ("Water preview", PlatformPreview),
            ("Thief movement", ThiefMove),
            ("King threshold", KingThreshold),
            ("Extreme Academy branches", ExtremeAcademy),
            ("Monster skill cadence", MonsterCadence),
            ("Monster status expiry", MonsterExpiry),
            ("FourSeat FixedDice", () => FourSeatCheck("FixedDice")),
            ("FourSeat NineCap", () => FourSeatCheck("NineCap")),
            ("FourSeat NineCapAllPaths", () => FourSeatCheck("NineCapAllPaths")),
            ("FourSeat WaterPlatformFixedMove", () => FourSeatCheck("WaterPlatformFixedMove")),
            ("FourSeat Clock82010", () => FourSeatCheck("Clock82010")),
            ("FourSeat Clock82015", () => FourSeatCheck("Clock82015")),
            ("FourSeat Clock82017", () => FourSeatCheck("Clock82017")),
            ("FourSeat Clock82016", () => FourSeatCheck("Clock82016")),
            ("FourSeat Down82010", () => FourSeatCheck("Down82010")),
            ("FourSeat Down82015", () => FourSeatCheck("Down82015")),
            ("FourSeat Down82017", () => FourSeatCheck("Down82017")),
            ("FourSeat Down82016", () => FourSeatCheck("Down82016")),
            ("FourSeat WaterLink", () => FourSeatCheck("WaterLink")),
            ("FourSeat WaterLinkFrames", () => FourSeatCheck("WaterLinkFrames")),
            ("FourSeat WaterStacks", () => FourSeatCheck("WaterStacks")),
            ("FourSeat WaterLion", () => FourSeatCheck("WaterLion")),
            ("FourSeat WaterFrog", () => FourSeatCheck("WaterFrog")),
            ("FourSeat WaterRefill", () => FourSeatCheck("WaterRefill")),
            ("FourSeat WaterNoDuel", () => FourSeatCheck("WaterNoDuel")),
            ("FourSeat DinoRange", () => FourSeatCheck("DinoRange")),
            ("FourSeat DinoAttack", () => FourSeatCheck("DinoAttack")),
            ("FourSeat Jelly", () => FourSeatCheck("Jelly")),
            ("FourSeat ReportThird", () => FourSeatCheck("ReportThird")),
            ("FourSeat ReportHeld", () => FourSeatCheck("ReportHeld")),
            ("FourSeat AlleyTick", () => FourSeatCheck("AlleyTick")),
            ("FourSeat WaterImmune", () => FourSeatCheck("WaterImmune")),
            ("FourSeat WaterFinish", () => FourSeatCheck("WaterFinish")),
            ("FourSeat WaterResume", () => FourSeatCheck("WaterResume")),
            ("FourSeat WaterLionHit", () => FourSeatCheck("WaterLionHit")),
            ("FourSeat WaterLionReply", () => FourSeatCheck("WaterLionReply")),
            ("FourSeat WaterMiss", () => FourSeatCheck("WaterMiss")),
            ("FourSeat WaterFire", () => FourSeatCheck("WaterFire")),
            ("FourSeat ProtectedDown", () => FourSeatCheck("ProtectedDown")),
            ("FourSeat AlleyEnd", () => FourSeatCheck("AlleyEnd")),
            ("FourSeat KingHigh", () => FourSeatCheck("KingHigh")),
            ("FourSeat KingLow", () => FourSeatCheck("KingLow")),
            ("FourSeat ReplyChoice", () => FourSeatCheck("ReplyChoice")),
            ("PVE restock threshold", RestockThreshold),
            ("PVE pull threshold", PullBoundary),
            ("PVP abyss stop", AbyssEntry),
            ("PVE skill rules 101", () => SkillRule(101, false)),
            ("PVE skill rules 107", () => SkillRule(107, false)),
            ("PVE skill rules 108", () => SkillRule(108, false)),
            ("PVE skill rules 109", () => SkillRule(109, false)),
            ("PVE skill rules 111", () => SkillRule(111, false)),
            ("PVE skill rules 112", () => SkillRule(112, false)),
            ("PVE skill rules 113", () => SkillRule(113, false)),
            ("PVE skill rules 114", () => SkillRule(114, false)),
            ("PVE skill rules 115", () => SkillRule(115, false)),
            ("PVE skill rules 118", () => SkillRule(118, false)),
            ("PVE skill rules 119", () => SkillRule(119, false)),
            ("PVE skill rules 120", () => SkillRule(120, false)),
            ("PVE skill rules 121", () => SkillRule(121, false)),
            ("PVE skill rules 122", () => SkillRule(122, false)),
            ("PVE skill rules 123", () => SkillRule(123, false)),
            ("PVE skill rules 124", () => SkillRule(124, false)),
            ("PVE skill rules 125", () => SkillRule(125, false)),
            ("PVE skill rules 127", () => SkillRule(127, false)),
            ("PVE skill rules 130", () => SkillRule(130, false)),
            ("PVE skill rules 303", () => SkillRule(303, false)),
            ("PVE skill rules 306", () => SkillRule(306, false)),
            ("PVE skill rules 307", () => SkillRule(307, false)),
            ("PVE skill rules 308", () => SkillRule(308, false)),
            ("PVP skill rules 109", () => SkillRule(109, true)),
            ("PVP skill rules 111", () => SkillRule(111, true)),
            ("PVP skill rules 114", () => SkillRule(114, true)),
            ("PVP skill rules 120", () => SkillRule(120, true)),
            ("PVP skill rules 123", () => SkillRule(123, true)),
            ("PVP skill rules 124", () => SkillRule(124, true)),
            ("PVP skill rules 125", () => SkillRule(125, true)),
            ("PVP skill rules 126", () => SkillRule(126, true)),
            ("PVP skill rules 128", () => SkillRule(128, true)),
            ("PVP skill rules 129", () => SkillRule(129, true)),
            ("PVP skill rules 301", () => SkillRule(301, true)),
            ("PVP skill rules 304", () => SkillRule(304, true)),
            ("PVP skill rules 305", () => SkillRule(305, true)),
            ("PVP skill rules 306", () => SkillRule(306, true)),
            ("LAN interaction pirate", () => CheckInteraction("pirate")),
            ("LAN interaction pass", () => CheckInteraction("pass")),
            ("LAN interaction stop", () => CheckInteraction("stop")),
            ("LAN interaction other", () => CheckInteraction("other")),
            ("LAN interaction zero", () => CheckInteraction("zero")),
            ("LAN interaction death", () => CheckInteraction("death")),
            ("LAN interaction displaced", () => CheckInteraction("displaced")),
            ("LAN interaction shop", () => CheckInteraction("shop")),
            ("LAN interaction basic", () => CheckInteraction("basic")),
            ("LAN interaction select", () => CheckInteraction("select")),
            ("LAN interaction auto", () => CheckInteraction("auto")),
            ("LAN interaction gamble", () => CheckInteraction("gamble")),
            ("LAN interaction award", () => CheckInteraction("award")),
            ("LAN interaction mutator", () => CheckInteraction("mutator")),
            ("LAN identity roster", () => CheckLanIdentity("roster")),
            ("LAN identity pvp", () => CheckLanIdentity("pvp")),
            ("LAN identity bond", () => CheckLanIdentity("bond")),
            ("LAN identity give", () => CheckLanIdentity("give")),
            ("Monster IDs identity", () => CheckMonsterIds("identity")),
            ("Monster IDs stable", () => CheckMonsterIds("stable")),
            ("Monster IDs rooms", () => CheckMonsterIds("rooms")),
            ("Monster IDs long match", () => CheckMonsterIds("long match")),
            ("Monster IDs occupied", () => CheckMonsterIds("occupied")),
            ("Monster IDs invalid", () => CheckMonsterIds("invalid")),
            ("Monster IDs refresh", () => CheckMonsterIds("refresh")),
            ("Monster IDs boosted", () => CheckMonsterIds("boosted")),
            ("Monster IDs clear", () => CheckMonsterIds("clear")),
            ("Monster IDs opening", () => CheckMonsterIds("opening")),
            ("Monster IDs library", () => CheckMonsterIds("library")),
            ("Monster IDs reuse", () => CheckMonsterIds("reuse")),
            ("Monster IDs tie", () => CheckMonsterIds("tie")),
            ("Monster IDs mixed queue", () => CheckMonsterIds("mixed queue")),
            ("Monster IDs mixed tile", () => CheckMonsterIds("mixed tile")),
            ("Skill continuation empty", () => SkillFollowUp("empty")),
            ("Skill continuation legal", () => SkillFollowUp("legal")),
            ("Skill continuation spent", () => SkillFollowUp("spent")),
            ("Skill continuation extra", () => SkillFollowUp("extra")),
            ("Skill continuation shop", () => SkillFollowUp("shop")),
            ("Skill continuation pvp", () => SkillFollowUp("pvp")),
            ("Skill continuation gift", () => SkillFollowUp("gift")),
            ("Skill continuation card", () => SkillFollowUp("card")),
            ("Emma 5403 battle out of range keeps empty menu", () => EmmaAfterDiscovery(10006, 6, 0, CmdIds.UseEffectCardC2S)),
            ("Emma 5403 battle at range keeps cannon", () => EmmaAfterDiscovery(10006, 5, 0, CmdIds.UseEffectCardC2S, 21001)),
            ("Emma 5403 playable Growth copy", () => EmmaAfterDiscovery(20006, 6, 0, CmdIds.UseEffectCardC2S, 20006)),
            ("Emma 5403 spent limit rolls despite copy", () => EmmaAfterDiscovery(20006, 6, 1, CmdIds.ThrowDiceC2S)),
            ("LAN identity death", () => CheckLanIdentity("death")),
            ("LAN identity death-odd", () => CheckLanIdentity("death-odd")),
            ("LAN identity death-bond", () => CheckLanIdentity("death-bond")),
            ("LAN identity attack", () => CheckLanIdentity("attack")),
            ("LAN identity defense", () => CheckLanIdentity("defense")),
            ("LAN timeout reuses bot battle cards, rejects stale actions and returns control", BattleTimeout),
            ("Damaged preferences survive load and updates", () => PreferenceSafety(true)),
            ("Valid preferences are saved atomically with backup", () => PreferenceSafety(false)),
            ("Attack waits after last card with spare cost", () => CombatConfirmation(true, 3, 1)),
            ("Attack waits after spending all cost", () => CombatConfirmation(true, 1, 1)),
            ("Defense waits after spending all cost", () => CombatConfirmation(false, 1, 1)),
            ("Multiple battle cards then confirm", () => CombatConfirmation(true, 2, 2)),
            ("Unaffordable battle card keeps prompt", () => CombatConfirmation(true, 0, 1, invalid: true)),
            ("Both humans must confirm battle cards", () => CombatConfirmation(true, 3, 1, duel: true)),
            ("PvE deck progress limits", PveDeckLimits),
            ("PvE deck normal and generated", PveDeckNormal),
            ("PvE deck charge and derived", PveDeckDerived),
            ("PvE deck events and passive", PveDeckEvents),
            ("PvE deck Misaki", PveDeckMisaki),
            ("Effect card presentation 21001", () => CardPresentation(21001)),
            ("Effect card presentation 21012", () => CardPresentation(21012)),
            ("Effect card presentation 21013", () => CardPresentation(21013)),
            ("Effect card presentation 21007", () => CardPresentation(21007)),
            ("Effect card presentation 20002", () => CardPresentation(20002)),
            ("Effect card presentation 21002", () => CardPresentation(21002)),
            ("Effect card presentation 21003", () => CardPresentation(21003)),
            ("Laser counter presentation 0", () => CounterPresentation(0)),
            ("Laser counter presentation 20003", () => CounterPresentation(20003)),
            ("Laser counter presentation 20015", () => CounterPresentation(20015)),
            ("Appearance defaults and missing or invalid options", () => CheckAppearance("defaults")),
            ("Appearance inventory and all six slots", () => CheckAppearance("inventory")),
            ("Appearance legacy profile round trip", () => CheckAppearance("restore")),
            ("Appearance hero selection and skin confirmation", () => CheckAppearance("room")),
            ("PVE NancyRemote", () => CheckEdge("NancyRemote")),
            ("PVE NancyUpgrade", () => CheckEdge("NancyUpgrade")),
            ("PVE NancyFinish", () => CheckEdge("NancyFinish")),
            ("PVE HiroFinish", () => CheckEdge("HiroFinish")),
            ("PVE HiroSword", () => CheckEdge("HiroSword")),
            ("PVE ShadowSword", () => CheckEdge("ShadowSword")),
            ("PVE BannerDeath", () => CheckEdge("BannerDeath")),
            ("PVE IndependentCounters", () => CheckEdge("IndependentCounters")),
            ("PVE CardCap", () => CheckEdge("CardCap")),
            ("PVE FriendStew", () => CheckEdge("FriendStew")),
            ("PVE Bombardment", () => CheckEdge("Bombardment")),
            ("PVE PrecisionStrike", () => CheckEdge("PrecisionStrike")),
            ("PVE Abyss", () => CheckEdge("Abyss")),
            ("PVE AbyssEnd", () => CheckEdge("AbyssEnd")),
            ("PVE HannaPass", () => CheckEdge("HannaPass")),
            ("PVE HannaTrap", () => CheckEdge("HannaTrap")),
            ("PVE CandySpeed", () => CheckEdge("CandySpeed")),
            ("PVE CandyInvalid", () => CheckEdge("CandyInvalid")),
            ("PVE PlantOverflow", () => CheckEdge("PlantOverflow")),
            ("PVE PlantWrongSlot", () => CheckEdge("PlantWrongSlot")),
            ("PVE MoveProgress", () => CheckEdge("MoveProgress")),
            ("PVE EnergySpeed", () => CheckEdge("EnergySpeed")),
            ("PVE ReplayCard", () => CheckEdge("ReplayCard")),
            ("PVE BeyondCardLimit", () => CheckEdge("BeyondCardLimit")),
            ("PVE relic keyword cap, inactive items and exhausted build", RelicKeywordCap),
            ("PVE mission keyword bias and fresh rerolls", RelicKeywordBias),
            ("PVE role points and held relics affect first slot", RelicRoleSlot),
            ("PVE shop, upgrade, and delayed reward protocols", RelicSourcePrompts),
            ("PVE bot scores the offered set", RelicBotDecision),
            ("PVE pirate queued build rewards", () => RelicMapRewards(82007)),
            ("PVE garden queued build rewards", () => RelicMapRewards(82017)),
            ("PVE mission relic tier weights", MissionRelicWeights),
            ("PVE mission relic exclusions and exhausted pools", MissionRelicPool),
            ("PVE mission relic reroll and queue", MissionRelicReroll),
            ("PVE empty relic shop and passing movement", EmptyRelicShop),
            ("PVE empty relic upgrade and turn rewards", EmptyRelicRewards),
            ("PVE last relic and empty reroll", EmptyRelicLastPick),
            ("PVE GardenWaves", () => MonsterWaveTest("GardenWaves")),
            ("PVE GardenRewind", () => MonsterWaveTest("GardenRewind")),
            ("PVE GardenMission", () => MonsterWaveTest("GardenMission")),
            ("PVE GardenDeath", () => MonsterWaveTest("GardenDeath")),
            ("PVE GardenSummon", () => MonsterWaveTest("GardenSummon")),
            ("PVE GardenQueue", () => MonsterWaveTest("GardenQueue")),
            ("PVE LibraryWaves", () => MonsterWaveTest("LibraryWaves")),
            ("PVE LibraryOccupied", () => MonsterWaveTest("LibraryOccupied")),
            ("PVE PirateWaves", () => MonsterWaveTest("PirateWaves")),
            ("PVE PirateSummon", () => MonsterWaveTest("PirateSummon")),
            ("PVE GhostWaves", () => MonsterWaveTest("GhostWaves")),
            ("PVE FestivalWaves", () => MonsterWaveTest("FestivalWaves")),
            ("PVE AcademyDirector", () => MonsterWaveTest("AcademyDirector")),
            ("PVE AcademySafety", () => MonsterWaveTest("AcademySafety")),
            ("PVE LobsterWave", () => MonsterWaveTest("LobsterWave")),
            ("PVE SportsBoss", () => MonsterWaveTest("SportsBoss")),
            ("PvE order route guard revival", LibraryGuardDirection),
            ("PvE order route taunt", MonsterTauntDirection),
            ("PvE order route directions", MonsterJunctions),
            ("PvE order route shark spawn", () => SpawnDirection(82007,1002,16,17,14)),
            ("PvE order route teapot spawn", () => SpawnDirection(82016,1069,39,27,40)),
            ("PvE order route remainder", () => MonsterContactPath(82007,false)),
            ("PvE order route library remainder", () => MonsterContactPath(82016,false)),
            ("PvE order route dead actor", () => MonsterContactPath(82007,true)),
            ("PvE order route speaker", () => DragonPartner(1031)),
            ("PvE order route guardian", () => DragonPartner(1032)),
            ("PvE order route guardian queue", DragonGuardQueue),
            ("PvE order route dragon ally", () => DragonFriendlyWalk(2026)),
            ("PvE order route carp ally", () => DragonFriendlyWalk(2027)),
            ("PvE order route equal ranks", MonsterWeightPairs),
            ("PvE order dragon palace live rounds", PveDragonLiveOrder),
            ("PvE order pirate summons and next round", PvePirateLiveOrder),
            ("PvE deck real shop unlock and exhaustion", PveShopStock),
            ("PvE order alley phases", PveAlleyOrdinaryOrder),
            ("PvE order encounter", PveEncounterOrder),
            ("PvE order family ties", PveMixedTypes),
            ("PvE order late arrivals", PveLateArrivals),
            ("PvE order Tea Party", () => PveKnockoutGroup(82012,32047)),
            ("PvE order strong helpers", () => PveKnockoutGroup(82014,32062)),
            ("PvE order bird wave", () => PveKnockoutGroup(82015,32087)),
            ("PvE order library death progress", PveLibraryKnockoutProgress),
            ("PvE order creation revival", PveCreationOrder),
            ("PvE order normal wave control", PveOrdinaryWaveControl),
            ("PVE SceneRoutes", () => MonsterWaveTest("SceneRoutes")),
            ("PVE AllMaps", () => MonsterWaveTest("AllMaps")),
            ("PVE SceneTown", () => MonsterWaveTest("SceneTown")),
            ("PVE SceneSports", () => MonsterWaveTest("SceneSports")),
            ("PVE BranchAlley", () => MonsterWaveTest("BranchAlley")),
            ("PVE AcademyPreview", () => MonsterWaveTest("AcademyPreview")),
            ("PVE BranchAcademy", () => MonsterWaveTest("BranchAcademy")),
            ("PVE BranchDragon", () => MonsterWaveTest("BranchDragon")),
            ("PVE BranchGarden", () => MonsterWaveTest("BranchGarden")),
            ("PVE BranchPhoenix", () => MonsterWaveTest("BranchPhoenix")),
            ("PVE BranchDucks", () => MonsterWaveTest("BranchDucks")),
            ("PVE ExtremeWaves", () => MonsterWaveTest("ExtremeWaves")),
            ("PVE EventAtCapacity", () => MonsterWaveTest("EventAtCapacity")),
            ("PVE LibraryOrder", () => MonsterWaveTest("LibraryOrder")),
            ("PVE BossGold", () => MonsterWaveTest("BossGold")),
            ("PVE PiratePositions", () => MonsterWaveTest("PiratePositions")),
            ("PVE SpiritPositions", () => MonsterWaveTest("SpiritPositions")),
            ("PVE SpiritLinks", () => MonsterWaveTest("SpiritLinks")),
            ("PVE SpiritAbsorb", () => MonsterWaveTest("SpiritAbsorb")),
            ("PVE SpiritExtreme", () => MonsterWaveTest("SpiritExtreme")),
            ("PVE ExtremeStats", () => MonsterWaveTest("ExtremeStats")),
            ("PVE ExtremeSoul", () => MonsterWaveTest("ExtremeSoul")),
            ("PVE ExtremeMission", () => MonsterWaveTest("ExtremeMission")),
            ("PVE ExtremeBlue", () => MonsterWaveTest("ExtremeBlue")),
            ("PVE ExtremeRed", () => MonsterWaveTest("ExtremeRed")),
            ("PVE ExtremeElite", () => MonsterWaveTest("ExtremeElite")),
            ("PVE SpiritSkill", () => MonsterWaveTest("SpiritSkill")),
            ("PVE SpawnDirection", () => MonsterWaveTest("SpawnDirection")),
            ("PVE BoardIsolation", () => MonsterWaveTest("BoardIsolation")),
            ("PVE LibraryTerrain", () => MonsterWaveTest("LibraryTerrain")),
            ("PVE BearAtZero", () => MonsterWaveTest("BearAtZero")),
            ("PVE NoFreeTile", () => MonsterWaveTest("NoFreeTile")),
            ("PVE ChipRoundRewards", ChipRoundRewards),
            ("PVE ChipMovement", ChipMovement),
            ("PVE ChipCardGains", ChipCardGains),
            ("PVE ChipGroupTargets", ChipGroupTargets),
            ("PVE ChipSpray", ChipSpray),
            ("PVE ChipQuiverPreMarkOrder", ChipQuiverPreMarkOrder),
            ("PVE ChipRebirth", ChipRebirth),
            ("PVE ChipChoice", ChipChoice),
            ("PVE ChipDamage", ChipDamage),
            ("PVE ChipMonsterStatuses", ChipMonsterStatuses),
            ("PVE ChipCannon", ChipCannon),
            ("PVE ChipVendor", ChipVendor),
            ("PVE ChipFeather", ChipFeather),
            ("PVE ChipRoundExpiry", ChipRoundExpiry),
            ("PVE ChipCurse", ChipCurse),
            ("PVE HeroPromptTests", HeroPromptTests),
            ("PVE RejectDuplicate", RejectDuplicate),
            ("PVE IronGuardTests", IronGuardTests),
            ("PVE PadmanTests", PadmanTests),
            ("PVE PandaTests", PandaTests),
            ("PVE ShadowTests", ShadowTests),
            ("PVE QueenTests", QueenTests),
            ("PVE DragonTests", DragonTests),
            ("PVE ChargeTests", ChargeTests),
            ("PVE BlockTests", BlockTests),
            ("PVE AngelTests", AngelTests),
            ("PVE StreamerTests", StreamerTests),
            ("PVE DorothyTests", DorothyTests),
            ("Dorothy 82008 full health and max HP", DorothyHealing),
            ("Dorothy 82008 teleport to two allies", DorothyTeleport),
            ("Dorothy 82008 movement and badge", DorothyMovement),
            ("Dorothy 82008 charged skill", DorothyCharged),
            ("PVE PartnerTests", PartnerTests),
            ("PVE SplitChargeTests", SplitChargeTests),
            ("PVE Capture Healing", CaptureHealing),
            ("PVE Moses Skill", MosesSkill),
            ("PVE Descent Skill", DescentSkill),
            ("PVE Event Red Heat", EventRedHeat),
            ("PVE Event Shop", EventShop),
            ("PVE Event Food", EventFood),
            ("PVE Event Connected", EventConnected),
            ("PVE Event Relic Sale", EventRelicSale),
            ("PVE Event Money Bomb", EventMoneyBomb),
            ("PVE Investigation", Investigation),
            ("PVE Monster Statuses", MonsterStatuses),
            ("PVE Merchant Shop", MerchantShop),
            ("PVE Foxlight", Foxlight),
            ("PVE seven recorded foxlight pursuit outcomes", RecordedPursuits),
            ("PVE movement, double dice, fixed roll and PVP range", MovementDice),
            ("Monster battle weights and Moses weakness scope", BattleDice),
            ("draw tile grants configured two cards and sends both to client", DrawTile),
            ("draw tile grants full reward before hand-limit discard", DrawTileOverflow),
            ("passing stacked monsters offers both and resumes remaining movement", PassTwoMonsters),
            ("last-step stacked monsters finish all encounters before landing", LastStepTwoMonsters),
            ("killing first stacked monster offers second after strike finalization", KillFirstMonster),
            ("counterattack completion preserves stacked encounters and movement", CounterattackThenSecondMonster),
            ("queued monster killed before its encounter is skipped", SkipDeadSecondMonster),
            ("player defeated during counterattack receives no next encounter", PlayerDefeated),
            ("unstoppable movement damages every monster sharing a tile", UnstoppableTwoMonsters),
            ("Sherry proactive PVE challenge stacks attack after battle and caps at four", SherryChallenge),
            ("Sherry reasoning loses one stack per turn and expires cleanly", SherryTurnEnd),
            ("Sherry counterattacks do not grant proactive challenge stacks", SherryCounterattack),
            ("Sherry sparing a monster does not grant reasoning", SherryDecline),
            ("Sherry PVP reasoning requires an enemy player challenge", SherryPvp),
            ("Sherry guards Hanna within four tiles while alive in PVE", SherryFriendGuard),
            ("PvE table attacker", () => PveTableBudget(true)),
            ("PvE table defender", () => PveTableBudget(false)),
            ("PvE table PvP control", PveNoBudgetLeak),
            ("PvE table high-cost shelf", PveShopPool),
            ("PvE table paid overflow", () => PvePaidOverflow(false)),
            ("PvE table spent overflow", () => PvePaidOverflow(true)),
            ("normal monster base movement spans one through ten", NormalMonsterMovement),
            ("boss base movement spans one through ten", BossMovement),
            ("monster movement applies positive and negative modifiers once", MonsterMovementModifiers),
            ("zero-step monster action preserves its base roll without moving", MonsterZeroMovement),
            ("monster pursuit stops on a player before spending all movement", MonsterStopsAtPlayer),
            ("Lulu breakthrough skill slows the next monster action by three", LuluSlowsMonster),
            ("nonlethal allied chain damage finishes its protocol and enters the second battle", () => AlliedChainThenSecondBattle(false)),
            ("lethal allied chain damage finishes its protocol and enters the second battle", () => AlliedChainThenSecondBattle(true)),
            ("Cangli(130), Hiro(307), and Emma(308) unlock with default standing paintings across 38 playable heroes", CangliUnlockedWithDefaultPainting),
            ("Cangli PVE skill places Hulu Drink, stops passersby, heals, grants buff, decays after two turns, and clears on death", CangliPveDrinkStopHealBuffAndDecay),
            ("Cangli PVE counterattack stacks up to four, awakens on fourth counter, grants ATK and DEF immediately, and ignores fifth or lethal hits", CangliCounterStacksAndAwakening),
            ("Cangli awakened PVE skill places XianNiang and grants non-stacking MoveAgain after landing resolution", CangliAwakenedXianNiangAndMoveAgain),
            ("Cangli PVP drink heals without PVE buff and Zhenmengzi PVE skill draw grants Cangli one counter", CangliPvpAndZhenmengziSynergy),
            ("PVE human passes downed ally without pausing", () => PassDownedAlly(false)),
            ("PVE bot passes downed ally without pausing", () => PassDownedAlly(true)),
            ("PVE all down through monster end and scheduled Hiro revival", AllDownThroughMonsterPhase),
            ("Library all down still grants round rewards", () => LibraryEndWithNoChase(false)),
            ("Library frozen monsters still grant round rewards", () => LibraryEndWithNoChase(true)),
            ("Round cap preserves PVP scores and final PVE boss wins", RoundLimitOutcome),
            ("Hiro excludes ally 2026", () => HiroMapTarget(2026)),
            ("Hiro excludes ally 2027", () => HiroMapTarget(2027)),
            ("Hiro excludes protected scientist until shield breaks", () => HiroMapTarget(1033)),
            ("Hiro can still target the water platform", () => HiroMapTarget(1014)),
            ("Hero 307 Hiro PVE and PVP passives, active skill remote fight, forced battle, revive, and 308 bond", Hero307HiroPveAndPvp),
            ("Hero 308 Emma discover 5403/5404 courage/wisdom buffs, growth cap, and 30813 teammate bonds", Hero308EmmaDiscoverGrowthAndBonds),
            ("Library crime suspect menu", () => LibraryCrimeSuspect("menu")),
            ("Library crime suspect targets", () => LibraryCrimeSuspect("targets")),
            ("Library crime suspect handoff", () => LibraryCrimeSuspect("handoff")),
            ("Library crime suspect relay", () => LibraryCrimeSuspect("relay")),
            ("Map 82016 progression limits, 5 clues, 4 missions, progress events, Warden two phases, and Guard gravestone", Library82016ProgressionBossAndGuard),
            ("Map 82016 clue 1/3 RelicContend evolution, new monsters 1069/1070/1076, and new cards 10014/21032/21033/21034", Library82016CluesContendMonstersAndCards),
            ("New relics 50097-50103 pool isolation, 50093 Purple quality, evolution balance, and all relic effects", NewRelics50097To50103AndPoolIsolation),
            ("Map 82016 bandit 1070 steals gold without proactive attacks and still counterattacks when challenged", Library82016BanditNeverAttacksAndCanCounter),
            ("Map 82016 player death advancing progress into spawn event 32123 and limit loss does not stall", Library82016PlayerDeathTriggersSpawnEventNoStall),
        };
        if (args.Contains("--coop-fixes")) tests = CoopRepairCases().ToArray();
        else if (args.Contains("--audit-only")) tests = tests.Take(22).ToArray();
        else if (args.Contains("--coop-only")) tests = CoopCases;
        else if (args.Contains("--panel-only")) tests = PanelTests().ToArray();
        else if (args.Contains("--review-only")) tests = FollowupCases().ToArray();
        else if (args.Contains("--hero-audit")) tests = HeroAuditCases;
        else tests = tests.Concat(CoopCases).Concat(PanelTests()).Concat(FollowupCases()).Concat(HeroAuditCases).Concat(IssueFiveCases())
            .Concat(CoopTransportCases()).Concat(CoopHeadingCases()).Concat(SportsAndRewardCases()).Concat(CoopRepairCases()).Concat(Release121Cases()).Concat(Release122Cases()).Concat(Release123Cases()).Concat(Audit124Cases()).Concat(Repair125Cases()).Concat(Repair126Cases()).Concat(Repair131Cases()).Concat(Repair132Cases()).ToArray();
        if (args.Contains("--transport-forest"))
            tests = tests.Where(t => t.Name.StartsWith("Transport ") || t.Name.StartsWith("Card20 ") || t.Name.StartsWith("Forest20 ")).ToArray();
        if (args.Contains("--pve-report"))
        {
            string[] groups = { "Library crime suspect ", "PvE table ", "PvE order ", "PvE deck ", "PvE relic list " };
            tests = tests.Where(t => groups.Any(prefix => t.Name.StartsWith(prefix, StringComparison.Ordinal))).ToArray();
        }
        if (args.Contains("--release121")) tests = Release121Cases().ToArray();
        if (args.Contains("--release122")) tests = Release122Cases().ToArray();
        if (args.Contains("--release123")) tests = Release123Cases().ToArray();
        if (args.Contains("--audit124")) tests = Audit124Cases().ToArray();
        if (args.Contains("--repair126")) tests = Repair126Cases().ToArray();
        if (args.Contains("--skill-followup")) tests = tests.Where(t => t.Name.StartsWith("Skill continuation ", StringComparison.Ordinal)).ToArray();
        if (args.Contains("--monster-ids")) tests = tests.Where(t => t.Name.StartsWith("Monster IDs ", StringComparison.Ordinal)).ToArray();
        if (args.Contains("--repair132")) tests = Repair132Cases().ToArray();
        if (args.Contains("--repair131")) tests = Repair131Cases().Append(("Academy preview", (Func<Task>)(() => MonsterWaveTest("AcademyPreview")))).ToArray();
        if (args.Contains("--repair129"))
            tests = tests.Where(t => t.Name.StartsWith("Monster IDs ", StringComparison.Ordinal) ||
                t.Name.StartsWith("Skill continuation ", StringComparison.Ordinal) ||
                t.Name.StartsWith("Emma 5403 ", StringComparison.Ordinal)).Concat(Repair126Cases()).ToArray();
        if (args.Contains("--repair128"))
            tests = tests.Where(t => t.Name.StartsWith("Skill continuation ", StringComparison.Ordinal) ||
                t.Name.StartsWith("Emma 5403 ", StringComparison.Ordinal)).Concat(Repair126Cases()).ToArray();
        if (args.Contains("--repair127"))
            tests = tests.Where(t => t.Name.StartsWith("Emma 5403 ", StringComparison.Ordinal)).Concat(Repair126Cases()).ToArray();
        if (args.Contains("--repair125")) tests = Repair125Cases().ToArray();
        if (args.Contains("--appearance")) tests = tests.Where(t => t.Name.StartsWith("Appearance ", StringComparison.Ordinal)).ToArray();
        int failures = 0;
        foreach (var test in tests)
        {
            try
            {
                await test.Run();
                Console.WriteLine($"PASS {test.Name}");
            }
            catch (Exception ex)
            {
                failures++;
                Console.WriteLine($"FAIL {test.Name}: {ex.GetBaseException().Message}");
            }
        }
        Console.WriteLine($"{tests.Length - failures}/{tests.Length} regression scenarios passed.");
        return failures == 0 ? 0 : 1;
    }

    private static Buff Status(Player p, int id) => p.Hero.Buffs.Values.SingleOrDefault(b => b.BuffId == id);

    private static Task GroupEvent(Fixture f, int id) => Call(f.Game, "ApplyGroupEventLocked", id,
        f.Game.Room.Players.Where(p => p.Hero.Hp > 0).ToList(), new List<HeroAttrEffect>());

    private static async Task CaptureHealing()
    {
        using var f = new Fixture();
        var h = f.Player.Hero;
        h.SelectRelics[50022] = true;
        h.Hp = 2;
        h.CureNum = 2;
        await Call(f.Game, "ProcessTurnStartBuffsLockedAsync", f.Player);
        Require(h.Hp == 7 && h.CureNum == 5, "2 + 3 stacks should heal 5 before decay");
        await Call(f.Game, "ClearTurnTempBonusesLockedAsync", f.Player.Id);
        Require(h.CureNum == 2, "5 stacks should leave 2");
        h.SelectRelics[50021] = true;
        h.Hp = h.MaxHp;
        await Call(f.Game, "ProcessTurnStartBuffsLockedAsync", f.Player);
        var heal = f.Sink.Pushes.OfType<UpdateHeroAttrS2C>().Last().EffectDatas.Last(e => e.Hp != null).Hp;
        Require(h.Hp == 10 && h.CureNum == 6 && heal.ChangeHp == 6 && heal.RealChangeHp == 6 && heal.CurrHp == 10,
            "Full HP must cap health, not the advertised healing amount");
        await Call(f.Game, "ClearTurnTempBonusesLockedAsync", f.Player.Id);
        Require(h.CureNum == 3, "6 stacks should leave 3");
        h.Hp = 0;
        await Call(f.Game, "HandleHeroKilledLocked", null, f.Player, new List<HeroAttrEffect>());
        Require(h.CureNum == 0, "Cure stacks survived knockout");
    }

    private static async Task MosesSkill()
    {
        using var f = new Fixture();
        var p = f.Player;
        p.Hero.HeroId = 125;
        await Call(f.Game, "ResolveActiveSkillLockedAsync", p,
            new UseEffectCardC2S { SkillId = 12502, TargetIds = { f.First.Id } }, 1L);
        Require(p.Hero.Attack == 2 && Status(f.First, 1250201) is { Progress: 0, KeepRound: 0 }, "Weakness changed ATK or has wrong duration");
        Require((bool)Invoke(f.Game, "HasMosesWeakness", f.First, p) && !(bool)Invoke(f.Game, "HasMosesWeakness", f.Second, p), "Wrong counter eligibility");
        var effects = new List<HeroAttrEffect>();
        await Call(f.Game, "ResolveStrikeBuffsLocked", f.First, p, true, false, true, effects);
        Require(Status(f.First, 1250201) != null && p.Hero.Attack == 4, "Mark lost before counter or dodge missing precision");
        await Call(f.Game, "ResolveStrikeBuffsLocked", p, f.First, false, true, false, effects);
        Require(Status(f.First, 1250201) == null && p.Hero.Attack == 6 && Status(p, 1251201)?.Progress == 2, "Counter didn't settle both buffs");
        for (int i = 0; i < 2; i++) await Call(f.Game, "ResolveStrikeBuffsLocked", p, f.First, false, true, false, effects);
        Require(p.Hero.Attack == 8 && Status(p, 1251201)?.Progress == 3, "Precision did not cap");
        for (int i = 0; i < 3; i++) await Call(f.Game, "ClearTurnTempBonusesLockedAsync", p.Id);
        Require(p.Hero.Attack == 2 && Status(p, 1251201) == null, "Precision did not fully decay");
    }

    private static async Task DescentSkill()
    {
        using var f = new Fixture();
        var ally = Actor(2, 101, 2, false);
        f.Game.Room.Players.Add(ally);
        f.Player.Hero.HeroId = 124;
        ally.Hero.Attack = 11;
        await Call(f.Game, "ResolveActiveSkillLockedAsync", f.Player,
            new UseEffectCardC2S { SkillId = 12402, TargetIds = { ally.Id } }, 1L);
        Require(Status(f.Player, 1240201)?.KeepRound == 1 && Status(ally, 1240202)?.KeepRound == 1, "Descent must mark both players");
        Require(f.Player.Hero.Attack == 8 && f.Player.Hero.Defense == 2, "Descent did not round upward");
    }

    private static async Task EventRedHeat()
    {
        using var f = new Fixture();
        await GroupEvent(f, 30202);
        await Call(f.Game, "ClearTurnTempBonusesLockedAsync", f.Player.Id);
        var effects = new List<HeroAttrEffect>();
        await Call(f.Game, "ResolveStrikeBuffsLocked", f.First, f.Player, false, false, false, effects);
        Require(f.Player.Hero.Attack == 7 && Status(f.Player, 3020201) != null, "Red heat expired on turn end or defense");
        await Call(f.Game, "StartFightLockedAsync", f.Player, f.First, false, true, 0);
        Require(f.Sink.Pushes.OfType<BattleS2C>().Last().Battle.Attacker.InitAtk == 7, "Red heat not included in battle");
        for (int i = 0; i < 2; i++) await Call(f.Game, "ResolveStrikeBuffsLocked", f.Player, f.First, false, false, false, effects);
        Require(f.Player.Hero.Attack == 2 && Status(f.Player, 3020201) == null, "Red heat must be spent once");
    }

    private static async Task EventShop()
    {
        using var f = new Fixture();
        await GroupEvent(f, 30012);
        for (int i = 3; i > 0; i--)
        {
            await Call(f.Game, "ProcessTurnStartBuffsLockedAsync", f.Player);
            Require(Status(f.Player, 3001201)?.KeepRound == i, "Shop timer changed on personal turn");
            await Call(f.Game, "OpenShopForPlayerLockedAsync", f.Player);
            Require(Get<List<int>>(f.Game, "_currentShopOffers").Count == 5, "Shop event missing extra cards");
            await Call(f.Game, "TickRoundEventsLockedAsync");
        }
        await Call(f.Game, "OpenShopForPlayerLockedAsync", f.Player);
        Require(Get<List<int>>(f.Game, "_currentShopOffers").Count == 3 && Status(f.Player, 3001201) == null, "Shop bonus survived expiry");
    }

    private static async Task EventFood()
    {
        using var f = new Fixture();
        var ally = Actor(2, 101, 3, false);
        f.Game.Room.Players.Add(ally);
        await GroupEvent(f, 30006);
        Require(f.Player.Hero.Hp == 9 && ally.Hero.Hp == 9, "Missing immediate damage");
        for (int i = 0; i < 3; i++)
        {
            await Call(f.Game, "ProcessTurnStartBuffsLockedAsync", f.Player);
            Invoke(f.Game, "DecayFoodPoisonOnActionEndLocked", f.Player, new List<HeroAttrEffect>());
            await Call(f.Game, "ProcessTurnStartBuffsLockedAsync", ally);
            Invoke(f.Game, "DecayFoodPoisonOnActionEndLocked", ally, new List<HeroAttrEffect>());
            Require(f.Player.Hero.Hp == 9 - Math.Min(i + 1, 2) && ally.Hero.Hp == f.Player.Hero.Hp, "Food damage tick mismatch");
        }
        Require(f.First.Hero.Hp == 10 && Status(f.Player, 3000601) == null && Status(ally, 3000601) == null, "Food damaged a monster or failed to expire");
    }

    private static async Task EventConnected()
    {
        using var f = new Fixture();
        for (int i = 2; i <= 4; i++) f.Game.Room.Players.Add(Actor(i, 101, 1, false));
        var party = f.Game.Room.Players;
        for (int i = 0; i < 20; i++)
        {
            await GroupEvent(f, 30013);
            var ids = party.Select(p => p.Hero.NodeId).Distinct().Order().ToArray();
            Require(ids.Length == 4 && ids[3] - ids[0] == 3, "Players did not land on four connected cells");
            Require(party.All(p => p.Hero.BackNodeId == -1 && p.Hero.FrontNodeIds.Count == (p.Hero.NodeId is 1 or 7 ? 1 : 2)), "Invalid directions after teleport");
        }
        party[3].Hero.Hp = 0;
        var notice = (TriggerEventS2C)Invoke(f.Game, "BuildEventNoticeLocked", 1L, 30013);
        Require(notice.TargetIds.SequenceEqual(new long[] { 1, 2, 3 }), "Knocked-out player targeted");
    }

    private static async Task EventRelicSale()
    {
        using var f = new Fixture();
        var p = f.Player;
        int normal = (int)Invoke(f.Game, "RelicPriceLocked", p);
        await GroupEvent(f, 30209);
        Require(p.Hero.ReRollNum == 1 && (int)Invoke(f.Game, "RelicPriceLocked", p) == normal - 5, "Sale did not apply");
        p.Hero.Gold = normal - 5;
        await Call(f.Game, "TriggerRelicLandLockedAsync", p);
        await f.Game.HandleBuyRelicAsync(11, new BuyRelicC2S { Select = 2 }, p.Id);
        Require(p.Hero.Gold == 0 && (int)Invoke(f.Game, "RelicPriceLocked", p) == normal + 5, "Discount must be spent once after purchase");
    }

    private static async Task EventMoneyBomb()
    {
        using var f = new Fixture();
        var ally = Actor(2, 101, 3, false);
        f.Game.Room.Players.Add(ally);
        f.Second.Hero.NodeId = 6;
        var effects = new List<HeroAttrEffect>();
        await Call(f.Game, "GrantEventStatusLocked", f.Player, 30208, 3, effects);
        await Call(f.Game, "TickMoneyBombLockedAsync", f.Player);
        await Call(f.Game, "OnRelicAtmTransferLocked", f.Player, ally, effects);
        Require(Status(f.Player, 3020801) == null && Status(ally, 3020801)?.KeepRound == 2, "Transfer reset or duplicated countdown");
        await Call(f.Game, "ProcessTurnStartBuffsLockedAsync", ally);
        await Call(f.Game, "TickMoneyBombLockedAsync", ally);
        Require(ally.Hero.Hp == 10 && Status(ally, 3020801)?.KeepRound == 1, "Bomb exploded early");
        await Call(f.Game, "TickMoneyBombLockedAsync", ally);
        Require(ally.Hero.Hp == 7 && f.Player.Hero.Hp == 7 && f.First.Hero.Hp == 7 && f.Second.Hero.Hp == 10 && Status(ally, 3020801) == null, "Bomb range or damage mismatch");
    }

    private static async Task Investigation()
    {
        using var f = new Fixture();
        var ally = Actor(2, 101, 2, false);
        f.Game.Room.Players.Add(ally);
        var p = f.Player;
        p.Hero.HeroId = 127;
        var effects = new List<HeroAttrEffect>();
        await Call(f.Game, "AddMarkStacksLocked", f.First, 1, effects);
        await Call(f.Game, "ResolveActiveSkillLockedAsync", p,
            new UseEffectCardC2S { SkillId = 12702, TargetIds = { f.First.Id } }, 1L);
        Require(f.First.Hero.MarkNum == 2 && p.Hero.Gold == 4 && Status(f.First, 1270201)?.KeepRound == 0, "Bonnie ignored existing relic marks");
        Require((int)Invoke(f.Game, "ApplyDirectDamageModsLocked", f.First, 3, effects) == 4, "Marks add one damage, not one per stack");
        f.First.Hero.Hp = 0;
        await Call(f.Game, "OnMonsterKilledInPveLockedAsync", ally, f.First);
        Require(Status(ally, 1270202) != null && Status(p, 1270202) != null && f.Second.Hero.MarkNum == 1,
            "Investigation missing stealth or marks");
        Require(Get<int>(f.Game, "_investigationEvent") == 12703 && f.Sink.Pushes.OfType<TriggerEventS2C>().Last().EventId == 12702, "Wrong stage");
        Require((int)Invoke(f.Game, "InvestigationAttackLocked", p, f.Second, false, effects) == 4 &&
            Status(p, 1270202) == null && Status(ally, 1270202) != null, "Stealth spent on wrong player");
        await Call(f.Game, "ApplyInvestigationLocked", 12703, p, effects);
        Require(p.Hero.Cards.Count == 1 && f.Second.Hero.MarkNum == 2, "Stage two must not give two cards to Bonnie");
        f.Second.Hero.MonsterType = Hero.Types.MonsterType.PveBoss;
        await Call(f.Game, "ApplyInvestigationLocked", 12704, p, effects);
        Require(f.Second.Hero.MarkNum == 2, "Stage three marked boss");
        await Call(f.Game, "ApplyInvestigationLocked", 12705, p, effects);
        Require(f.Second.Hero.MarkNum == 4 && ally.Hero.Cards.Count == 1, "Final investigation stage mismatch");
    }

    private static async Task MonsterStatuses()
    {
        using var f = new Fixture();
        var p = f.Player;
        p.Hero.HeroId = 114;
        await Call(f.Game, "ResolveActiveSkillLockedAsync", p,
            new UseEffectCardC2S { SkillId = 11403, TargetIds = { f.First.Id } }, 1L);
        await Call(f.Game, "AddMarkStacksLocked", f.First, 3, new List<HeroAttrEffect>());
        for (int i = 1; i <= 2; i++)
        {
            Set(f.Game, "_actingMonsterId", f.First.Id);
            await Call(f.Game, "FinishMonsterStatusesLockedAsync");
            await Call(f.Game, "FinishMonsterStatusesLockedAsync");
            Require(f.First.Hero.MarkNum == 3 - i && (Status(f.First, 1140102)?.KeepRound ?? 0) == 2 - i,
                "Monster status decayed incorrectly");
            Require(Get<Dictionary<long, int>>(f.Game, "_vulnerableTargets").GetValueOrDefault(f.First.Id) == 2 - i, "Weakness remained after timer");
        }
        await Call(f.Game, "ResolveActiveSkillLockedAsync", p,
            new UseEffectCardC2S { SkillId = 11402, TargetIds = { f.Second.Id } }, 2L);
        f.Second.Hero.Hp = 0;
        int before = p.Hero.Gold;
        await Call(f.Game, "OnMonsterKilledInPveLockedAsync", null, f.Second);
        Require(p.Hero.Gold == before + 3, "Base weakness did not reward caster");
    }

    private static async Task MerchantShop()
    {
        using var f = new Fixture();
        var merchant = Actor(2, 101, 1, false);
        f.Game.Room.Players.Add(merchant);
        merchant.Hero.PveHeroStrengthen = new PveHeroStrengthen();
        await Call(f.Game, "OpenShopForPlayerLockedAsync", merchant);
        Require(Get<List<int>>(f.Game, "_currentShopOffers").Count == 4, "Base merchant lost personal bonus");
        merchant.Hero.PveHeroStrengthen.Talent.Add(10101);
        f.Player.Hero.SelectRelics[50026] = true;
        await Call(f.Game, "OpenShopForPlayerLockedAsync", f.Player);
        var action = f.Sink.Pushes.OfType<PredictActionS2C>().Last().Actions.Single(a => a.Id == CmdIds.PVEShopBuyC2S);
        var prompt = PVEShopBuyC2S.Parser.ParseFrom(action.Data);
        Require(prompt.Cards.Count == 4 && prompt.DisCountGold == 1 && prompt.Gold == 3, "Team merchant bonus or visible discount missing");
        await GroupEvent(f, 30012);
        await Call(f.Game, "OpenShopForPlayerLockedAsync", f.Player);
        var cards = Get<List<int>>(f.Game, "_currentShopOffers");
        Require(cards.Count == 5 && cards.Take(3).All(c => c >= 20000) && cards.Skip(3).All(c => c < 20000), "Sale with merchant must have 3 effects and 2 combat cards");
    }

    private static async Task RecordedPursuits()
    {
        using var f = new Fixture();
        var p = f.Player;
        p.Hero.HeroId = 124;
        var ally = Actor(2, 115, 6, false);
        f.Game.Room.Players.Add(ally);
        await Call(f.Game, "ResolveActiveSkillLockedAsync", p,
            new UseEffectCardC2S { SkillId = 12402, TargetIds = { ally.Id } }, 1L);
        await Call(f.Game, "GainFoxlightLocked", ally, 2, new List<HeroAttrEffect>());
        // ATK, foxlight, DEF, primary damage, original HP, relic 50010, cure, marks, pursuit damage
        var captures = new[]
        {
            (7, 1, 2, 1, 26, false, 0, 0, 6),
            (13, 5, 2, 22, 138, true, 0, 0, 16),
            (13, 4, 2, 13, 100, true, 0, 0, 15),
            (5, 1, 1, 6, 9, false, 0, 0, 5),
            (8, 1, 2, 11, 13, true, 0, 0, 7),
            (21, 1, 4, 30, 32, true, 1, 1, 20),
            (21, 2, 10, 23, 193, true, 1, 1, 15)
        };
        foreach (var (atk, stacks, def, hit, hp, knife, cure, marks, expected) in captures)
        {
            p.Hero.Attack = atk;
            p.Hero.CureNum = cure;
            p.Hero.SelectRelics[50010] = knife;
            Status(p, 1241201).Progress = stacks;
            f.First.Hero.Hp = hp;
            f.First.Hero.Defense = def;
            f.First.Hero.MarkNum = marks;
            var result = ((long, int))Invoke(f.Game, "TryResolvePveChainAttackLocked", ally, f.First, hit);
            Require(result == (p.Id, expected), $"Pursuit expected {expected}, got {result.Item2}");
        }
    }

    private static async Task Foxlight()
    {
        using var f = new Fixture();
        var p = f.Player;
        p.Hero.HeroId = 124;
        var ally = Actor(2, 115, 6, false);
        f.Game.Room.Players.Add(ally);
        await Call(f.Game, "ResolveActiveSkillLockedAsync", p,
            new UseEffectCardC2S { SkillId = 12402, TargetIds = { ally.Id } }, 1L);
        await Call(f.Game, "ClearTurnTempBonusesLockedAsync", p.Id);
        await Call(f.Game, "ProcessTurnStartBuffsLockedAsync", ally);
        Require(p.Hero.Attack == 3 && Status(ally, 1240202) != null, "Buff expired before ally could play");
        var effects = new List<HeroAttrEffect>();
        await Call(f.Game, "GainFoxlightLocked", ally, 1, effects);
        Require(Status(p, 1241201) == null, "Cheap card granted foxlight");
        await Call(f.Game, "GainFoxlightLocked", ally, 2, effects);
        var lethal = ((long, int))Invoke(f.Game, "TryResolvePveChainAttackLocked", ally, f.First, 10);
        var chain = ((long, int))Invoke(f.Game, "TryResolvePveChainAttackLocked", ally, f.First, 1);
        Require(lethal == (0L, 0) && chain == (p.Id, 3), "Pursuit damage or lethal check wrong");
        await Call(f.Game, "SpendFoxlightLocked", ally, p.Id, effects);
        Require(Status(p, 1241201)?.Progress == 0, "No foxlight spent on pursuit");
        await Call(f.Game, "ProcessTurnStartBuffsLockedAsync", p);
        Require(p.Hero.Attack == 2 && p.Hero.Defense == 1 && Status(ally, 1240202) == null && Status(p, 1240201) == null, "Descent failed to expire");
    }

    private static async Task MovementDice()
    {
        using var f = new Fixture(30);
        var roll = typeof(GameRoom).GetMethod("RollMovementDie", PrivateInstance).CreateDelegate<Func<int>>(f.Game);
        void CheckRange(int max)
        {
            var faces = Enumerable.Range(0, 1024).Select(_ => roll()).Distinct().Order();
            Require(faces.SequenceEqual(Enumerable.Range(1, max)), $"Expected d{max} movement");
        }
        CheckRange(10);
        f.Game.Room.MapType = 1;
        CheckRange(6);
        f.Game.Room.MapType = 4;
        Get<Dictionary<long, bool>>(f.Game, "_turnDoubleDice")[f.Player.Id] = true;
        await f.Game.HandleThrowDiceAsync(1, new ThrowDiceC2S(), f.Player.Id);
        var d = f.Sink.Frames.Select(x => x.Message).OfType<ThrowDiceS2C>().Single();
        Require(d.Vals.Count == 2 && d.Vals.All(x => x is >= 1 and <= 10) && d.MovePoint == d.Vals.Sum(), "Double movement roll mismatch");
        using var fixedRoom = new Fixture();
        Get<Dictionary<long, int>>(fixedRoom.Game, "_turnFixedDice")[fixedRoom.Player.Id] = 5;
        await fixedRoom.Game.HandleThrowDiceAsync(2, new ThrowDiceC2S(), fixedRoom.Player.Id);
        var chosen = fixedRoom.Sink.Frames.Select(x => x.Message).OfType<ThrowDiceS2C>().Single();
        Require(chosen.IsControlMovePoint && chosen.Vals.Single() == 5, "Fixed movement roll changed");
    }

    private static Task BattleDice()
    {
        var face = typeof(GameRoom).GetMethod("MonsterBattleFace", BindingFlags.NonPublic | BindingFlags.Static).CreateDelegate<Func<int,int>>();
        var counts = Enumerable.Range(0, 200).Select(face).GroupBy(x => x).OrderBy(x => x.Key);
        Require(counts.Select(g => g.Key).SequenceEqual(Enumerable.Range(1, 6)) && counts.Select(g => g.Count()).SequenceEqual(new[] {43,43,43,43,24,4}), "Monster weights mismatch");
        using var f = new Fixture();
        var roll = typeof(GameRoom).GetMethod("RollBattleDie", PrivateInstance).CreateDelegate<Func<Player,Player,int>>(f.Game);
        f.First.Hero.Buffs[11] = new Buff { UniqueId = 11, BuffId = 1250201 };
        Require(roll(f.First, f.Player) is >= 1 and <= 6, "Weakness leaked to another opponent");
        f.Player.Hero.HeroId = 125;
        Require(roll(f.First, f.Player) == 0 && roll(f.Second, f.Player) > 0 && roll(f.Player, f.First) > 0, "Moses weakness scope mismatch");
        return Task.CompletedTask;
    }

    private static async Task DrawTile()
    {
        using var f = new Fixture();
        f.Player.Hero.NodeId = 2;
        Set(f.Game, "_currentTurnIndex", -1);
        Require(_configs.GetLandParams(LandType.DrawCard).SequenceEqual(new[] { 2 }), "Expected shipped draw-tile configuration [2].");
        await Call(f.Game, "ResolveLandingNodeLockedAsync", f.Player);
        Require(f.Player.Hero.Cards.Count == 2, $"Expected 2 cards, got {f.Player.Hero.Cards.Count}.");
        var updates = f.Sink.Pushes.OfType<UpdateHeroAttrS2C>().SelectMany(x => x.EffectDatas).Where(x => x.Card != null).ToList();
        Require(updates.Any(x => x.Card.Cards.Count == 2), "Client did not receive both drawn cards.");
        Require(f.Player.Hero.Cards.Select(x => x.UniqueId).Distinct().Count() == 2, "Drawn cards must have different unique IDs.");
    }

    private static async Task DrawTileOverflow()
    {
        using var f = new Fixture();
        f.Player.Hero.NodeId = 2;
        int limit = _configs.GetHandCardLimit(f.Game.Room.MapType);
        for (int i = 0; i < limit - 1; i++)
            f.Player.Hero.Cards.Add(new CardInfo { CardId = 10001, UniqueId = 100 + i, BattleCost = 1 });
        await Call(f.Game, "ResolveLandingNodeLockedAsync", f.Player);
        Require(f.Player.Hero.Cards.Count == limit + 1, $"Expected full two-card reward before discard ({limit + 1}), got {f.Player.Hero.Cards.Count}.");
        Require(PendingCommand(f.Game) == CmdIds.AbandonCardC2S, "Overflow did not prompt a discard.");
        await f.Game.HandleAbandonCardAsync(11, new AbandonCardC2S(), f.Player.Id);
        Require(f.Player.Hero.Cards.Count == limit, "Discard did not restore the mode hand limit.");
    }

    private static async Task PassTwoMonsters()
    {
        using var f = new Fixture();
        await f.EnterMonsterTile(2);
        await f.Decline();
        f.RequireTarget(f.Second.Id);
        Require(Get<int>(f.Game, "_currentMoveRemaining") == 1, "Second encounter consumed movement.");
        await f.Decline();
        await ConfirmSingleExitMoveAsync(f);
        Require(f.Player.Hero.NodeId == 3, "Movement did not resume beyond the occupied tile.");
        Require(f.Sink.BattlePrompts().SequenceEqual(new[] { f.First.Id, f.Second.Id }), "A monster was repeated or omitted.");
    }

    private static async Task LastStepTwoMonsters()
    {
        using var f = new Fixture();
        await f.EnterMonsterTile(1);
        await f.Decline();
        f.RequireTarget(f.Second.Id);
        Require(f.Player.Hero.Cards.Count == 0, "Landing resolved before the second encounter.");
        await f.Decline();
        Require(f.Player.Hero.NodeId == 2 && f.Player.Hero.Cards.Count == 2, "Final landing did not resolve exactly once after both encounters.");
    }

    private static async Task KillFirstMonster()
    {
        using var f = new Fixture();
        await f.EnterMonsterTile(2);
        await f.Accept();
        object battle = Get<object>(f.Game, "_battle");
        Set(battle, "PendingDamage", f.First.Hero.Hp);
        Set(battle, "PendingNeedFightBack", false);
        await Call(f.Game, "FinalizeSingleStrikeAndNextAsync");
        Require(f.First.Hero.Hp == 0, "First monster was not killed by strike finalization.");
        f.RequireTarget(f.Second.Id);
        Require(Get<int>(f.Game, "_currentMoveRemaining") == 1, "Battle did not restore remaining movement.");
    }

    private static async Task CounterattackThenSecondMonster()
    {
        using var f = new Fixture();
        await f.EnterMonsterTile(2);
        await f.Accept();
        object battle = Get<object>(f.Game, "_battle");
        Set(battle, "PendingDamage", 1);
        Set(battle, "PendingNeedFightBack", true);
        await Call(f.Game, "FinalizeSingleStrikeAndNextAsync");
        await Until(() => Get<object>(f.Game, "_battle") is object b && Get<bool>(b, "IsFightBackPhase"), "Counterattack did not start.");
        battle = Get<object>(f.Game, "_battle");
        Set(battle, "PendingDamage", 0);
        Set(battle, "PendingNeedFightBack", false);
        await Call(f.Game, "FinalizeSingleStrikeAndNextAsync");
        f.RequireTarget(f.Second.Id);
        Require(Get<int>(f.Game, "_currentMoveRemaining") == 1, "Counterattack lost remaining movement.");
    }

    private static async Task SkipDeadSecondMonster()
    {
        using var f = new Fixture();
        await f.EnterMonsterTile(2);
        f.Second.Hero.Hp = 0;
        await f.Decline();
        await ConfirmSingleExitMoveAsync(f);
        Require(f.Player.Hero.NodeId == 3, "Dead queued monster blocked resuming movement.");
        Require(f.Sink.BattlePrompts().SequenceEqual(new[] { f.First.Id }), "Dead monster was offered as a new battle.");
    }

    private static async Task PlayerDefeated()
    {
        using var f = new Fixture();
        await f.EnterMonsterTile(2);
        await f.Accept();
        object battle = Get<object>(f.Game, "_battle");
        Set(battle, "PendingDamage", 1);
        Set(battle, "PendingNeedFightBack", true);
        await Call(f.Game, "FinalizeSingleStrikeAndNextAsync");
        await Until(() => Get<object>(f.Game, "_battle") is object b && Get<bool>(b, "IsFightBackPhase"), "Counterattack did not start.");
        battle = Get<object>(f.Game, "_battle");
        Set(battle, "PendingDamage", f.Player.Hero.Hp);
        Set(battle, "PendingNeedFightBack", false);
        await Call(f.Game, "FinalizeSingleStrikeAndNextAsync");
        Require(f.Player.Hero.Hp == 0, "Counterattack did not defeat the player.");
        Require(f.Sink.BattlePrompts().SequenceEqual(new[] { f.First.Id }), "Defeated player was offered the next monster.");
    }

    private static async Task UnstoppableTwoMonsters()
    {
        using var f = new Fixture();
        f.Player.Hero.HeroId = 119;
        f.First.Hero.Hp = 1;
        Get<HashSet<long>>(f.Game, "_turnUnstoppable").Add(f.Player.Id);
        Set(f.Game, "_currentMoveRemaining", 2);
        await Call(f.Game, "ExecuteMoveStepsLockedAsync", f.Player, 2);
        Require(f.First.Hero.Hp == 0, "First monster did not receive the movement hit.");
        Require(f.Second.Hero.Hp == 6, $"Expected second monster to also receive 4 damage, got HP {f.Second.Hero.Hp}.");
        Require(f.Player.Hero.NodeId == 3 && f.Sink.BattlePrompts().Length == 0, "Unstoppable movement unexpectedly stopped for battle.");
    }

    private static async Task SherryChallenge()
    {
        using var f = new Fixture();
        f.Player.Hero.HeroId = 306;
        f.Player.Hero.NodeId = 2;
        for (int i = 1; i <= 5; i++)
        {
            await Call(f.Game, "StartFightLockedAsync", f.Player, f.First, false, true, 0);
            Battle proto = Get<Battle>(Get<object>(f.Game, "_battle"), "Proto");
            int before = Math.Min(i - 1, 4);
            Require(proto.Attacker.InitAtk == 2 + before && SherryStacks(f.Player) == before, "Premature reasoning bonus");
            await SettleTestStrike(f);
            int stacks = Math.Min(i, 4);
            Require(SherryStacks(f.Player) == stacks, $"Expected reasoning stack {stacks} after challenge {i}.");
            Require(f.Player.Hero.Attack == 2 + stacks, "Reasoning attack did not match its stack count.");
        }
        Require(f.Sink.Pushes.OfType<UpdateHeroAttrS2C>().Any(x => x.EffectDatas.Any(e => e.PlayerId == f.Player.Id && e.Buff?.Buff?.BuffId == 3061201)),
            "Reasoning buff was not sent to the client.");
    }

    private static async Task SherryTurnEnd()
    {
        using var f = new Fixture();
        f.Player.Hero.HeroId = 306;
        f.Player.Hero.NodeId = 2;
        for (int i = 0; i < 2; i++)
            {
                await Call(f.Game, "StartFightLockedAsync", f.Player, f.First, false, true, 0);
                await SettleTestStrike(f);
            }
        Require(SherryStacks(f.Player) == 2 && f.Player.Hero.Attack == 4, "Challenge did not establish two reasoning stacks.");
        await Call(f.Game, "ClearTurnTempBonusesLockedAsync", f.Player.Id);
        Require(SherryStacks(f.Player) == 1 && f.Player.Hero.Attack == 3, "Turn end did not remove exactly one reasoning stack and its attack.");
        await Call(f.Game, "ClearTurnTempBonusesLockedAsync", f.Player.Id);
        Require(SherryStacks(f.Player) == 0 && f.Player.Hero.Attack == 2, "Last reasoning stack did not expire cleanly.");
        await Call(f.Game, "ClearTurnTempBonusesLockedAsync", f.Player.Id);
        Require(f.Player.Hero.Attack == 2, "Repeated expiry subtracted attack twice.");
    }

    private static async Task SherryCounterattack()
    {
        using var f = new Fixture();
        f.Player.Hero.HeroId = 306;
        f.Player.Hero.NodeId = 2;
        await Call(f.Game, "StartFightLockedAsync", f.Player, f.First, true, false, 0);
        await SettleTestStrike(f);
        Require(SherryStacks(f.Player) == 0 && f.Player.Hero.Attack == 2, "Counterattack incorrectly granted a reasoning stack.");
    }

    private static async Task SherryDecline()
    {
        using var f = new Fixture();
        f.Player.Hero.HeroId = 306;
        await f.EnterMonsterTile(2);
        await f.Decline();
        Require(SherryStacks(f.Player) == 0 && f.Player.Hero.Attack == 2, "Sparing a monster incorrectly granted reasoning.");
    }

    private static async Task SherryPvp()
    {
        using var f = new Fixture();
        f.Player.Hero.HeroId = 306;
        f.Player.Hero.NodeId = 2;
        f.Game.Room.MapType = 1;
        await Call(f.Game, "StartFightLockedAsync", f.Player, f.First, false, true, 0);
        await SettleTestStrike(f);
        Require(f.Player.Hero.Attack == 2, "PVP reasoning triggered against a monster.");
        Player opponent = Actor(3, 102, 2, false);
        opponent.Hero.TeamId = 11;
        f.Game.Room.Players.Add(opponent);
        await Call(f.Game, "StartFightLockedAsync", f.Player, opponent, false, true, 0);
        Require(f.Player.Hero.Attack == 2, "PVP reasoning triggered before battle end.");
        await SettleTestStrike(f);
        Require(f.Player.Hero.Buffs.Values.Any(b => b.BuffId == 3061101 && b.Progress == 1) && f.Player.Hero.Attack == 3,
            "PVP enemy-player challenge did not grant one reasoning stack.");
    }

    private static async Task SherryFriendGuard()
    {
        using var f = new Fixture();
        f.Player.Hero.HeroId = 305;
        Player sherry = Actor(2, 306, 1, false);
        f.Game.Room.Players.Add(sherry);
        f.Player.Hero.NodeId = 5;
        Require(DirectDamage(f, 3) == 2, "Hanna at distance four did not receive Sherry's one-point guard.");
        Require(DirectDamage(f, 1) == 0, "One incoming damage was not fully absorbed by the one-point guard.");
        f.Player.Hero.NodeId = 6;
        Require(DirectDamage(f, 3) == 3, "Sherry guarded Hanna outside distance four.");
        f.Player.Hero.NodeId = 2;
        sherry.Hero.Hp = 0;
        Require(DirectDamage(f, 3) == 3, "A defeated Sherry still provided guard.");
        sherry.Hero.Hp = 10;
        f.Game.Room.MapType = 1;
        Require(DirectDamage(f, 3) == 3, "PVE friend guard incorrectly applied in PVP.");
    }

    private static int DirectDamage(Fixture f, int damage) => (int)(typeof(GameRoom)
        .GetMethod("ApplyDirectDamageModsLocked", PrivateInstance)
        .Invoke(f.Game, new object[] { f.Player, damage, new List<HeroAttrEffect>() }));

    private static int SherryStacks(Player player) => player.Hero.Buffs.Values.FirstOrDefault(b => b.BuffId == 3061201)?.Progress ?? 0;

    private static Task NormalMonsterMovement() => MonsterMovementRange(Hero.Types.MonsterType.PveMonster);
    private static Task BossMovement() => MonsterMovementRange(Hero.Types.MonsterType.PveBoss);

    private static async Task MonsterMovementRange(Hero.Types.MonsterType monsterType)
    {
        using var f = MonsterFixture(monsterType);
        var observed = new HashSet<int>();
        // Exercise the real random roll without adding a production random-injection interface.
        // At 256 samples, missing either endpoint of a fair ten-sided roll has probability < 4e-12.
        for (int i = 0; i < 256; i++)
        {
            MonsterTurn turn = await RunMonsterTurn(f);
            VerifyMonsterMovement(f, turn, 0);
            observed.Add(turn.Dice.Vals[0]);
        }
        Require(observed.Contains(1) && observed.Contains(10), $"Observed {monsterType} base rolls [{string.Join(",", observed.Order())}], expected endpoints 1 and 10.");
    }

    private static async Task MonsterMovementModifiers()
    {
        using var f = MonsterFixture();
        var modifiers = Get<Dictionary<long, int>>(f.Game, "_turnMoveBonus");
        modifiers[f.First.Id] = -3;
        VerifyMonsterMovement(f, await RunMonsterTurn(f), -3);
        Require(!modifiers.ContainsKey(f.First.Id), "The negative movement modifier was not consumed.");
        VerifyMonsterMovement(f, await RunMonsterTurn(f), 0);
        modifiers[f.First.Id] = 4;
        VerifyMonsterMovement(f, await RunMonsterTurn(f), 4);
        Require(!modifiers.ContainsKey(f.First.Id), "The positive movement modifier was not consumed.");
        VerifyMonsterMovement(f, await RunMonsterTurn(f), 0);
    }

    private static async Task MonsterZeroMovement()
    {
        using var f = MonsterFixture();
        Get<Dictionary<long, int>>(f.Game, "_turnMoveBonus")[f.First.Id] = -100;
        MonsterTurn turn = await RunMonsterTurn(f);
        VerifyMonsterMovement(f, turn, -100);
        Require(turn.Dice.Vals[0] > 0 && turn.Dice.MovePoint == 0, "The raw base roll must remain visible when slowing clamps movement to zero.");
        Require(turn.Move == null && f.First.Hero.NodeId == 1, "A zero-step monster sent an empty move or changed position.");
    }

    private static async Task MonsterStopsAtPlayer()
    {
        using var f = MonsterFixture();
        f.Player.Hero.NodeId = 3;
        Get<Dictionary<long, int>>(f.Game, "_turnMoveBonus")[f.First.Id] = 9;
        MonsterTurn turn = await RunMonsterTurn(f);
        VerifyMonsterMovement(f, turn, 9, stopAfter: 2);
        Require(turn.Dice.MovePoint >= 10 && turn.Move.NodeIds.Count == 2 && f.First.Hero.NodeId == f.Player.Hero.NodeId,
            "Pursuit did not stop exactly on the encountered player while preserving its movement roll.");
    }

    private static async Task LuluSlowsMonster()
    {
        using var f = MonsterFixture();
        f.Player.Hero.HeroId = 112;
        f.Player.Hero.PveHeroStrengthen = new PveHeroStrengthen { Talent = { 11201 } };
        Set(f.Game, "_inMonsterPhase", false);
        f.Player.Hero.NodeId = 5; // Exactly four tiles from the monster.
        var request = new UseEffectCardC2S { UseSkill = true, SkillId = 11203 };
        request.TargetIds.Add(f.Player.Id);
        await f.Game.HandleUseEffectCardAsync(20, request, f.Player.Id);
        var modifiers = Get<Dictionary<long, int>>(f.Game, "_turnMoveBonus");
        Require(modifiers.GetValueOrDefault(f.First.Id) == -3, "Lulu's actual breakthrough skill did not apply -3 monster movement.");
        Require(Status(f.First, 1120301)?.KeepRound == 0 && Status(f.First, 1120101) == null,
            "Lulu's slowing buff must use the PVE icon.");
        Set(f.Game, "_inMonsterPhase", true);
        f.Player.Hero.NodeId = 128; // Let the monster spend its full slowed movement without an early collision.
        VerifyMonsterMovement(f, await RunMonsterTurn(f), -3);
        Require(!modifiers.ContainsKey(f.First.Id), "Lulu's slowing modifier was not consumed by the next monster action.");
        Require(Status(f.First, 1120301) == null, "Lulu slow icon persisted after movement.");
        VerifyMonsterMovement(f, await RunMonsterTurn(f), 0);
    }

    private static async Task AlliedChainThenSecondBattle(bool lethal)
    {
        using var f = new Fixture();
        var ally = Actor(90003, 124, 2, false);
        // A real descent link: ATK 21 + 1 light - 20 DEF = 2 follow-up damage.
        ally.Hero.Attack = 21;
        var light = (Buff)Invoke(f.Game, "CreateBuff", 1241201, 0, 1, buff_source.Types.source.Skill, 12412);
        ally.Hero.Buffs[light.UniqueId] = light;
        Get<Dictionary<long, long>>(f.Game, "_descentTargets")[ally.Id] = f.Player.Id;
        f.Game.Room.Players.Add(ally);
        f.First.Hero.Hp = lethal ? 2 : 10;
        f.First.Hero.Defense = 20;
        f.First.Hero.CanCounter = false;
        f.Second.Hero.Defense = 20;
        f.Second.Hero.CanCounter = false;
        int originalHp = f.First.Hero.Hp;
        await f.EnterMonsterTile(2);
        // Advance the real animation-boundary handlers explicitly, without racing their delayed copies.
        Get<CancellationTokenSource>(f.Game, "_roomCts").Cancel();
        await f.Accept();
        Battle firstBattle = Get<Battle>(Get<object>(f.Game, "_battle"), "Proto");
        await Call(f.Game, "StartBattleUseCardPhaseAsync", firstBattle.BattleId);
        long cardSn = Get<long>(Get<object>(f.Game, "_pending"), "Sn");
        await f.Game.HandleBattleUseCardAsync(30, new BattleUseCardC2S { Info = new ActionInfo { Sn = cardSn }, CardUid = 0 }, f.Player.Id);
        await f.Game.HandleBattleThrowDiceAsync(31, new BattleThrowDiceC2S { DevPoint = 1 }, f.Player.Id);
        await f.Game.HandleBattleChoiceAsync(32, new BattleChoiceC2S { DevPoint = 6, Dodge = false }, f.First.Id);
        object active = Get<object>(f.Game, "_battle");
        Require(Get<int>(active, "PendingDamage") == 1 && Get<int>(active, "PendingChainDamage") == 2,
            "The real defend-choice calculation did not preserve primary and allied chain damage separately.");
        await Call(f.Game, "SendBattleStrikeResultAsync");
        var endFrame = f.Sink.Frames.Last(x => x.Message is BattleS2C b && b.Battle.BattleId == firstBattle.BattleId && b.Battle.IsEnd);
        Battle ending = ((BattleS2C)endFrame.Message).Battle;
        Require(ending.Defender.IncHp == -3 && ending.Defender.ChainAttacker == 0 && ending.Defender.ChainAttackDamage == 0,
            "The result packet still requires the unsafe client chain-animation branch or omits allied damage.");
        Require(f.First.Hero.Hp == originalHp, "Official HP was changed before the client received the result animation packet.");
        await Call(f.Game, "FinalizeSingleStrikeAndNextAsync");
        int expectedHp = Math.Max(0, originalHp - 3);
        Require(f.First.Hero.Hp == expectedHp && Math.Max(0, originalHp + ending.Defender.IncHp) == expectedHp,
            "The result preview and formal HP settlement disagree on total allied damage.");
        f.RequireTarget(f.Second.Id);
        var frames = f.Sink.Frames;
        int askAck = Array.FindIndex(frames, x => x.UpSn == 13 && x.Message is AskBattleS2C a && a.IsBattle);
        int choiceAck = Array.FindIndex(frames, x => x.UpSn == 32 && x.Message is BattleChoiceS2C);
        int result = Array.FindIndex(frames, x => ReferenceEquals(x, endFrame));
        int hpUpdate = Array.FindIndex(frames, x => x.Message is UpdateHeroAttrS2C u && u.EffectDatas.Any(e => e.PlayerId == f.First.Id && e.Hp?.CurrHp == expectedHp));
        Require(askAck >= 0 && choiceAck > askAck && result > choiceAck && hpUpdate > result,
            "The ACK/push stream does not order battle acceptance, defender choice, result animation, and official HP correctly.");
        await f.Game.HandleAskBattleAsync(41, new AskBattleC2S { IsBattle = true }, f.Player.Id);
        Battle secondBattle = Get<Battle>(Get<object>(f.Game, "_battle"), "Proto");
        Require(secondBattle.BattleId != firstBattle.BattleId && secondBattle.Defender.PlayerId == f.Second.Id,
            "Accepting the second encounter did not create a new battle against the second monster.");
        await Call(f.Game, "StartBattleUseCardPhaseAsync", secondBattle.BattleId);
        Require(Get<bool>(Get<object>(f.Game, "_battle"), "InCardPhase") && PendingCommand(f.Game) == CmdIds.BattleUseCardC2S,
            "The second battle did not enter its actual playable card phase.");
        Require(f.Sink.Frames.Any(x => x.UpSn == 41 && x.Message is AskBattleS2C a && a.IsBattle && a.AskPlayerId == f.Second.Id),
            "The client did not receive acknowledgement of accepting the second battle.");
        Require(f.Sink.Pushes.OfType<PredictActionS2C>().Last().Actions.Any(a => a.Id == CmdIds.BattleUseCardC2S && a.PlayerId == f.Player.Id),
            "The client did not receive a card-selection action for the second battle.");
    }

    private sealed record MonsterTurn(ThrowDiceS2C Dice, MoveS2C Move, IMessage[] Pushes);

    private static Fixture MonsterFixture(Hero.Types.MonsterType monsterType = Hero.Types.MonsterType.PveMonster)
    {
        var f = new Fixture(128);
        f.Game.Room.Monsters.Clear();
        f.Game.Room.Monsters.Add(f.First);
        f.First.Hero.HeroId = 1002; // The thief has its own movement and encounter rules.
        f.First.Hero.MonsterType = monsterType;
        f.Player.Hero.NodeId = 128;
        Set(f.Game, "_inMonsterPhase", true);
        return f;
    }

    private static async Task<MonsterTurn> RunMonsterTurn(Fixture f)
    {
        f.First.Hero.NodeId = 1;
        f.First.Hero.BackNodeId = 0;
        f.First.Hero.FrontNodeIds.Clear();
        f.First.Hero.FrontNodeIds.Add(2);
        // Keep unrelated monster active skills on cooldown while exercising movement itself.
        Get<Dictionary<long, int>>(f.Game, "_monsterSkillCd")[f.First.Id] = int.MaxValue;
        Get<Queue<long>>(f.Game, "_monsterTurnQueue").Enqueue(f.First.Id);
        int before = f.Sink.Pushes.Length;
        await Call(f.Game, "ExecuteNextMonsterTurnAsync");
        IMessage[] pushes = f.Sink.Pushes.Skip(before).ToArray();
        var dice = pushes.OfType<ThrowDiceS2C>().SingleOrDefault(x => x.PlayerId == f.First.Id);
        Require(dice != null, "The monster action did not publish its base roll and final movement points.");
        var move = pushes.OfType<MoveS2C>().SingleOrDefault(x => x.PlayerId == f.First.Id);
        return new MonsterTurn(dice, move, pushes);
    }

    private static void VerifyMonsterMovement(Fixture f, MonsterTurn turn, int modifier, int? stopAfter = null)
    {
        Require(turn.Dice.Vals.Count == 1 && turn.Dice.Vals[0] is >= 1 and <= 10, "Monster base roll is outside the user-confirmed 1..10 range.");
        int expectedSteps = Math.Max(0, turn.Dice.Vals[0] + modifier);
        Require(turn.Dice.MovePoint == expectedSteps, $"Expected final movement {expectedSteps} from base {turn.Dice.Vals[0]} and modifier {modifier}, got {turn.Dice.MovePoint}.");
        Require(f.First.Hero.MovePoint == expectedSteps, "Monster Hero.MovePoint does not match the published final movement.");
        var starts = turn.Pushes.OfType<ActionStartNotifyS2C>().Where(x => x.PlayerId == f.First.Id).ToArray();
        Require(starts.Length == 1, "A monster action must publish exactly one action-start notification, including at zero movement.");
        int actionIndex = Array.FindIndex(turn.Pushes, x => x is ActionStartNotifyS2C s && s.PlayerId == f.First.Id);
        int diceIndex = Array.FindIndex(turn.Pushes, x => ReferenceEquals(x, turn.Dice));
        Require(actionIndex < diceIndex, "Monster roll was published before its action-start notification.");
        int expectedPathLength = Math.Min(expectedSteps, stopAfter ?? int.MaxValue);
        if (expectedPathLength == 0)
            Require(turn.Move == null, "Zero-step action must not send an empty movement broadcast.");
        else
        {
            Require(turn.Move != null && !turn.Move.End, "Monster segment must use the online End=false flag.");
            Require(turn.Move.NodeIds.SequenceEqual(Enumerable.Range(2, expectedPathLength)), "Monster path does not match its allowed movement or encounter stop.");
            Require(Array.FindIndex(turn.Pushes, x => ReferenceEquals(x, turn.Move)) > diceIndex, "Monster movement was published before its roll.");
        }
        Require(f.First.Hero.NodeId == 1 + expectedPathLength, "Monster's final position does not match the broadcast path.");
    }

    private static Task PreferenceSafety(bool damaged)
    {
        var dir = Directory.CreateTempSubdirectory("ap-prefs-");
        try
        {
            var path = Path.Combine(dir.FullName, "player_save.json");
            if (damaged)
            {
                foreach (var input in new[] { "{", "null", "{\"HeroSkins\":null}" })
                {
                    File.WriteAllText(path, input);
                    var scratch = new AccountStore(_configs, dir.FullName);
                    scratch.UpdateNick("Temporary");
                    Require(File.ReadAllText(path) == input && !File.Exists(path + ".bak"), "Original was overwritten");
                }
            }
            else
            {
                var store = new AccountStore(_configs, dir.FullName);
                store.UpdateNick("Previous");
                string old = File.ReadAllText(path);
                store.UpdateNick("Current");
                Require(new AccountStore(_configs, dir.FullName).Profile.Nick == "Current" &&
                    File.ReadAllText(path + ".bak") == old && !dir.EnumerateFiles("*.tmp").Any(), "Backup or save mismatch");
            }
            return Task.CompletedTask;
        }
        finally { dir.Delete(true); }
    }

    private sealed class Fixture : IDisposable
    {
        public readonly Sink Sink = new();
        public readonly GameRoom Game;
        public readonly Player Player = Actor(1, 102, 1, false);
        public readonly Player First = Actor(200001, 1001, 2, true);
        public readonly Player Second = Actor(200002, 1001, 2, true);

        public Fixture(int boardLength = 7)
        {
            Game = new GameRoom(_configs, null, Sink);
            var room = new Room { Id = 1, MapId = 81003, MapType = 4, State = Room.Types.State.Running, Round = 1 };
            room.Players.Add(Player);
            room.Monsters.Add(First);
            room.Monsters.Add(Second);
            typeof(GameRoom).GetProperty(nameof(GameRoom.Room)).SetValue(Game, room);
            var topology = new MapTopologyData { AssetName = "Regression" };
            for (int id = 1; id <= boardLength; id++)
            {
                var neighbors = new List<int>();
                if (id > 1) neighbors.Add(id - 1);
                if (id < boardLength) neighbors.Add(id + 1);
                topology.Nodes.Add(new MapNodeData { Id = id, LandType = id == 2 ? (int)LandType.DrawCard : 0, NeighborLandIds = neighbors });
            }
            Set(Game, "_board", new BoardMap(topology));
            Set(Game, "_currentTurnIndex", 0);
            Player.Hero.UseCardMaxNum = (int)Invoke(Game, "GetPlayerUseCardMaxNum", Player);
        }

        public async Task EnterMonsterTile(int steps)
        {
            Set(Game, "_currentMoveRemaining", steps);
            await Call(Game, "ExecuteMoveStepsLockedAsync", Player, 2);
            await Until(() => PendingCommand(Game) == CmdIds.AskBattleC2S && Sink.BattlePrompts().LastOrDefault() == First.Id,
                "First monster encounter was not offered.");
            RequireTarget(First.Id);
        }

        public Task Decline() => Game.HandleAskBattleAsync(12, new AskBattleC2S { IsBattle = false }, Player.Id);
        public Task Accept() => Game.HandleAskBattleAsync(13, new AskBattleC2S { IsBattle = true }, Player.Id);

        public void RequireTarget(long targetId)
        {
            Require(PendingCommand(Game) == CmdIds.AskBattleC2S, "No battle prompt is pending.");
            object pending = Get<object>(Game, "_pending");
            Require(Get<object>(pending, "Context") is Player p && p.Id == targetId, $"Expected pending target {targetId}.");
            Require(Sink.BattlePrompts().LastOrDefault() == targetId, $"Client did not receive encounter target {targetId}.");
        }

        public void Dispose() => Game.DisposeRoom();
    }

    private sealed class Sink : GameRoom.IPushSink
    {
        private readonly List<IMessage> _pushes = new();
        private readonly List<FrameRecord> _frames = new();
        public IMessage[] Pushes { get { lock (_pushes) return _pushes.ToArray(); } }
        public FrameRecord[] Frames { get { lock (_pushes) return _frames.ToArray(); } }
        public Task SendPushAsync(int cmdId, IMessage msg) => Record(cmdId, 0, msg, 0);
        public Task SendAckAsync(int cmdId, long upSn, IMessage msg, short err = 0) => Record(cmdId, upSn, msg, err);
        private Task Record(int cmdId, long upSn, IMessage msg, short err)
        {
            // Snapshot protobuf messages so later game-state mutations cannot change the evidence.
            var snapshot = (IMessage)msg.Descriptor.Parser.ParseFrom(msg.ToByteArray());
            lock (_pushes)
            {
                _frames.Add(new FrameRecord(cmdId, upSn, err, snapshot));
                if (upSn == 0) _pushes.Add(snapshot);
            }
            return Task.CompletedTask;
        }
        public long[] BattlePrompts() => Pushes.OfType<PredictActionS2C>()
            .SelectMany(x => x.Actions).Where(x => x.Id == CmdIds.AskBattleC2S)
            .Select(x => AskBattleC2S.Parser.ParseFrom(x.Data).AskPlayerId).ToArray();
    }

    private sealed record FrameRecord(int CmdId, long UpSn, short Error, IMessage Message);

    private static Player Actor(long id, int heroId, int nodeId, bool monster) => new()
    {
        Id = id,
        Nick = $"Regression{id}",
        IsBot = false,
        Hero = new Hero
        {
            HeroId = heroId, NodeId = nodeId, BackNodeId = nodeId - 1, BeBornNodeId = 1,
            Hp = 10, MaxHp = 10, Attack = 2, Defense = 1, CanCounter = true, TeamId = monster ? 0 : 10,
            MonsterType = monster ? Hero.Types.MonsterType.PveMonster : (Hero.Types.MonsterType)0
        }
    };

    private static object Value(object target, string name) => target.GetType().GetField(name, PrivateInstance | BindingFlags.Public)?.GetValue(target)
        ?? (target.GetType().GetField(name, PrivateInstance | BindingFlags.Public) is null ? throw new MissingFieldException(target.GetType().Name, name) : null);
    private static T Get<T>(object target, string name) => (T)Value(target, name);
    private static void Set(object target, string name, object value) =>
        (target.GetType().GetField(name, PrivateInstance | BindingFlags.Public) ?? throw new MissingFieldException(target.GetType().Name, name)).SetValue(target, value);
    private static int PendingCommand(GameRoom room) => Get<object>(room, "_pending") is object p ? Get<int>(p, "CmdId") : 0;
    private static async Task Call(object target, string name, params object[] args)
    {
        var method = target.GetType().GetMethod(name, PrivateInstance) ?? throw new MissingMethodException(target.GetType().Name, name);
        object result = method.Invoke(target, args);
        if (result is Task task) await task;
    }
    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static Task CangliUnlockedWithDefaultPainting()
    {
        Require(_configs.GetDefaultStandingPaintingItemId(130) == 100130001,
            $"Expected Cangli default standing painting 100130001, got {_configs.GetDefaultStandingPaintingItemId(130)}.");
        Require(_configs.GetDefaultStandingPaintingItemId(307) == 100307001,
            $"Expected Hiro(307) default standing painting 100307001, got {_configs.GetDefaultStandingPaintingItemId(307)}.");
        Require(_configs.GetDefaultStandingPaintingItemId(308) == 100308001,
            $"Expected Emma(308) default standing painting 100308001, got {_configs.GetDefaultStandingPaintingItemId(308)}.");

        var playable = _configs.GetAllPlayableHeroIds();
        Require(playable.Count == 38, $"Expected 38 playable heroes in 12.08, got {playable.Count}.");
        Require(playable.Contains(130) && playable.Contains(307) && playable.Contains(308),
            "Heroes 130, 307, and 308 must all be present in playable heroes.");

        string tempRoot = Path.Combine(Path.GetTempPath(), $"hero_unlock_test_{Guid.NewGuid():N}");
        try
        {
            var account = new AccountStore(_configs, tempRoot);
            Player full = account.BuildLobbyPlayer();
            foreach (var (heroId, spId) in new[] { (130, 100130001), (307, 100307001), (308, 100308001) })
            {
                Require(full.RoleCard.TryGetValue(heroId, out var fullRole) && fullRole.UseAdorn == spId && fullRole.Collected,
                    $"Full unlocked account profile did not include Hero {heroId} with UseAdorn {spId}.");
            }
            Player host = account.BuildRoomHostPlayer();
            foreach (var (heroId, spId) in new[] { (130, 100130001), (307, 100307001), (308, 100308001) })
            {
                Require(host.RoleCard.TryGetValue(heroId, out var hostRole) && hostRole.UseAdorn == spId,
                    $"Room host profile did not include Hero {heroId} with UseAdorn {spId}.");
            }
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true);
        }
        return Task.CompletedTask;
    }

    private static async Task CangliPveDrinkStopHealBuffAndDecay()
    {
        using var f = new Fixture();
        f.First.Hero.Hp = 0; // 清走 Fixture 默认在格子 2 上的怪物，避免干扰直达格子 3
        f.Second.Hero.Hp = 0;
        f.Player.Hero.HeroId = 130;
        f.Player.Hero.NodeId = 1;
        f.Player.Hero.Hp = 5;
        f.Player.Hero.MaxHp = 10;
        f.Player.Hero.Attack = 2;
        await Call(f.Game, "InitCangliPassivesOnMatchStartLocked", f.Player);
        Require(f.Player.Hero.Buffs.Values.Any(b => b.BuffId == 1301201) && f.Player.Hero.Buffs.Values.Any(b => b.BuffId == 1301301),
            "Cangli PVE match start did not initialize passives 1301201 and 1301301.");

        // 苍鲤释放 13002 将葫芦饮放到节点 3
        await Call(f.Game, "ResolveActiveSkillLockedAsync", f.Player, new UseEffectCardC2S
        {
            UseSkill = true,
            SkillId = 13002,
            TargetNodeIds = { 3 }
        }, 100L);
        Require(f.Player.Hero.Hp == 5, "Casting 13002 must not immediately heal Cangli before anyone steps on the drink.");
        Require(f.Player.Hero.CounterNum == 1, $"Expected CounterNum=1 after 13002, got {f.Player.Hero.CounterNum}.");
        Require(f.Game.Room.LandBuffs.TryGetValue(3, out var node3Buffs)
            && node3Buffs.Buffs.Values.Any(b => b.BuffId == 1301204 && b.KeepRound == 0 && b.Params.GetValueOrDefault(31) == f.Player.Id),
            "Hulu Drink LandBuff 1301204 protocol fields did not match expected server placement.");

        // 队友真梦梓(126) 携 4 步经过节点 3（原应到 5），应停步于 3 并立即触发葫芦饮+连携觉醒
        var ally = Actor(2, 126, 1, false);
        ally.Hero.Hp = 4;
        ally.Hero.MaxHp = 10;
        ally.Hero.Attack = 3;
        f.Game.Room.Players.Add(ally);

        Set(f.Game, "_currentMoveRemaining", 4);
        await Call(f.Game, "ExecuteMoveStepsLockedAsync", ally, 2);

        Require(ally.Hero.NodeId == 3, $"Ally should stop at drink node 3, ended at {ally.Hero.NodeId}.");
        Require(Get<int>(f.Game, "_currentMoveRemaining") == 0, "Remaining movement was not zeroed by drink barricade.");
        Require(ally.Hero.Hp == 6, $"Expected ally Hp=6 after +2 heal, got {ally.Hero.Hp}.");
        Require(ally.Hero.Attack == 6, $"Expected ally Attack=6 after 1301205 (+3 ATK), got {ally.Hero.Attack}.");
        Require(f.Player.Hero.CounterNum == 2, $"Expected Cangli CounterNum=2 after ally drank, got {f.Player.Hero.CounterNum}.");
        Require(ally.Hero.Buffs.Values.Any(b => b.BuffId == 1301205 && b.KeepRound == 2),
            "Ally did not receive 1301205 with KeepRound=2.");
        Require(ally.Hero.Buffs.Values.Any(b => b.BuffId == 1261201 && b.Progress == 1),
            "Zhenmengzi did not receive awakening stack 1261201 from Cangli passive 13013.");
        Require(f.Game.Room.LandBuffs[3].Buffs.Count == 0, "Consumed drink was not removed from node 3.");
        Require(f.Sink.Pushes.OfType<UpdateHeroAttrS2C>()
            .SelectMany(x => x.EffectDatas)
            .Any(e => e.Hp != null && e.Hp.PlayerId == ally.Id && e.Hp.DamageType == 9),
            "Drink heal did not publish DamageType=9.");

        // 经过 2 个真梦梓自身回合末，1301205 到期删除并精准扣回 +3 攻击
        await Call(f.Game, "ClearTurnTempBonusesLockedAsync", ally.Id);
        Require(ally.Hero.Buffs.Values.Any(b => b.BuffId == 1301205 && b.KeepRound == 1) && ally.Hero.Attack == 6,
            "1301205 did not decrement cleanly to KeepRound=1 after first turn end.");
        await Call(f.Game, "ClearTurnTempBonusesLockedAsync", ally.Id);
        Require(!ally.Hero.Buffs.Values.Any(b => b.BuffId == 1301205) && ally.Hero.Attack == 3,
            $"1301205 did not expire cleanly after second turn end (Attack={ally.Hero.Attack}).");

        // 再次挂上 1301207，验证倒地时立即清除临时攻防 Buff
        await Call(f.Game, "ResolveActiveSkillLockedAsync", f.Player, new UseEffectCardC2S
        {
            UseSkill = true,
            SkillId = 13002,
            TargetNodeIds = { 4 }
        }, 101L);
        var traps = Get<Dictionary<int, List<(long BuffUid, int SummonId, long OwnerId)>>>(f.Game, "_landTraps");
        var drinkEntry = traps[4][0];
        traps[4][0] = (drinkEntry.BuffUid, 13013, drinkEntry.OwnerId);
        Set(f.Game, "_currentMoveRemaining", 1);
        await Call(f.Game, "ExecuteMoveStepsLockedAsync", ally, 4);
        Require(ally.Hero.Attack == 7 && ally.Hero.Buffs.Values.Any(b => b.BuffId == 1301207),
            "Ally did not obtain XianNiang 1301207 (+4 ATK) before death check.");
        ally.Hero.Hp = 0;
        var deathEffects = new List<HeroAttrEffect>();
        typeof(GameRoom).GetMethod("HandleHeroKilledLocked", PrivateInstance)!.Invoke(f.Game, new object[] { f.First, ally, deathEffects });
        Require(ally.Hero.Attack == 3 && !ally.Hero.Buffs.Values.Any(b => b.BuffId == 1301207),
            "Drink attack buff 1301207 (IsDeathClear=true) was not cleared cleanly on hero death.");
    }

    private static async Task CangliCounterStacksAndAwakening()
    {
        using var f = new Fixture();
        f.Player.Hero.HeroId = 130;
        f.Player.Hero.Hp = 15;
        f.Player.Hero.MaxHp = 15;
        f.Player.Hero.Attack = 2;
        f.Player.Hero.Defense = 1;
        f.Player.Hero.CounterNum = 5;
        f.First.Hero.Hp = 50;
        f.First.Hero.MaxHp = 50;

        for (int hit = 1; hit <= 5; hit++)
        {
            await Call(f.Game, "StartFightLockedAsync", f.First, f.Player, false, true, 0);
            object battle = Get<object>(f.Game, "_battle");
            Set(battle, "PendingDamage", 1);
            Set(battle, "PendingNeedFightBack", true);
            await Call(f.Game, "FinalizeSingleStrikeAndNextAsync");
            await Until(() => Get<object>(f.Game, "_battle") is object b && Get<bool>(b, "IsFightBackPhase"),
                $"Counterattack fight did not start on hit {hit}.");

            int expectedStacks = Math.Min(4, hit);
            Require(f.Player.Hero.CounterNum == 5 - hit,
                $"Expected CounterNum={5 - hit} after hit {hit}, got {f.Player.Hero.CounterNum}.");
            Require(f.Player.Hero.Buffs.Values.Any(b => b.BuffId == 1301202 && b.Progress == expectedStacks),
                $"Expected 1301202 Progress={expectedStacks} on hit {hit}.");
            Require(f.Player.Hero.Defense == 1 + expectedStacks,
                $"Expected Defense={1 + expectedStacks} on hit {hit}, got {f.Player.Hero.Defense}.");

            if (hit < 4)
            {
                Require(!f.Player.Hero.Buffs.Values.Any(b => b.BuffId == 1301203) && f.Player.Hero.Attack == 2,
                    "Cangli awakened prematurely before 4 counter stacks.");
            }
            else
            {
                Require(f.Player.Hero.Buffs.Values.Any(b => b.BuffId == 1301203) && f.Player.Hero.Attack == 6,
                    $"Expected awakened Attack=6 and 1301203 at hit {hit}, got Attack={f.Player.Hero.Attack}.");
            }

            // 确认本次反击战斗实时使用了刚增加的 Attack / Defense
            var fbBattle = Get<object>(f.Game, "_battle");
            var fbProto = Get<Battle>(fbBattle, "Proto");
            Require(fbProto.Attacker.InitAtk == f.Player.Hero.Attack && fbProto.Attacker.InitDef == f.Player.Hero.Defense,
                $"Counterattack battle used stale stats (InitAtk={fbProto.Attacker.InitAtk}, expected={f.Player.Hero.Attack}).");

            Set(fbBattle, "PendingDamage", 1);
            Set(fbBattle, "PendingNeedFightBack", false);
            await Call(f.Game, "FinalizeSingleStrikeAndNextAsync");
        }

        // 致命一击倒地：不叠加反击，也不清除已有永久 1301202 / 1301203
        f.Player.Hero.CounterNum = 1;
        await Call(f.Game, "StartFightLockedAsync", f.First, f.Player, false, true, 0);
        object lethal = Get<object>(f.Game, "_battle");
        Set(lethal, "PendingDamage", f.Player.Hero.Hp);
        Set(lethal, "PendingNeedFightBack", true);
        await Call(f.Game, "FinalizeSingleStrikeAndNextAsync");
        Require(f.Player.Hero.Hp == 0 && f.Player.Hero.CounterNum == 1,
            "Lethal hit wrongly consumed CounterNum without counterattacking.");
        Require(f.Player.Hero.Buffs.Values.Any(b => b.BuffId == 1301202 && b.Progress == 4)
            && f.Player.Hero.Buffs.Values.Any(b => b.BuffId == 1301203)
            && f.Player.Hero.Attack == 6 && f.Player.Hero.Defense == 5,
            "Lethal hit cleared Cangli permanent 1301202/1301203 stats.");
    }

    private static async Task CangliAwakenedXianNiangAndMoveAgain()
    {
        using var f = new Fixture();
        f.First.Hero.Hp = 0; // 清走 Fixture 默认在格子 2 上的怪物，避免移动先遇怪中断
        f.Second.Hero.Hp = 0;
        f.Player.Hero.HeroId = 130;
        f.Player.Hero.NodeId = 1;
        f.Player.Hero.Hp = 5;
        f.Player.Hero.MaxHp = 10;
        f.Player.Hero.Attack = 6;
        f.Player.Hero.Buffs[90001] = new Buff { UniqueId = 90001, BuffId = 1301203 };

        // 觉醒后施放 13002 放置仙酿 1301206 (Summon 13013)
        await Call(f.Game, "ResolveActiveSkillLockedAsync", f.Player, new UseEffectCardC2S
        {
            UseSkill = true,
            SkillId = 13002,
            TargetNodeIds = { 3 }
        }, 200L);
        Require(f.Game.Room.LandBuffs[3].Buffs.Values.Any(b => b.BuffId == 1301206),
            "Awakened Cangli did not place XianNiang 1301206.");

        // 踩中普通格 3 上的仙酿并经过：停留格结算完后触发 1 次 MoveAgainC2S，不切回合
        Set(f.Game, "_currentMoveRemaining", 3);
        await Call(f.Game, "ExecuteMoveStepsLockedAsync", f.Player, 2);
        Require(f.Player.Hero.NodeId == 3 && f.Player.Hero.Hp == 8 && f.Player.Hero.Attack == 10 && f.Player.Hero.CounterNum == 2,
            $"XianNiang trigger state mismatch (Node={f.Player.Hero.NodeId}, Hp={f.Player.Hero.Hp}, Atk={f.Player.Hero.Attack}, Ctr={f.Player.Hero.CounterNum}).");
        await Call(f.Game, "ResolveLandingNodeLockedAsync", f.Player);
        Require(PendingCommand(f.Game) == CmdIds.MoveAgainC2S && Get<int>(f.Game, "_currentTurnIndex") == 0,
            "XianNiang did not trigger MoveAgainC2S before ending turn.");

        // 再次踩中落在疾行格(2)上的仙酿：不能与疾行格叠加，只触发 1 次 MoveAgainC2S
        Get<BoardMap>(f.Game, "_board").GetNode(2).LandType = (int)LandType.MoveAgain;
        Set(f.Game, "_pending", null);
        await Call(f.Game, "ResolveActiveSkillLockedAsync", f.Player, new UseEffectCardC2S
        {
            UseSkill = true,
            SkillId = 13002,
            TargetNodeIds = { 2 }
        }, 201L);
        f.Player.Hero.NodeId = 1;
        f.Player.Hero.BackNodeId = 0;
        Set(f.Game, "_currentMoveRemaining", 2);
        await Call(f.Game, "ExecuteMoveStepsLockedAsync", f.Player, 2);
        await Call(f.Game, "ResolveLandingNodeLockedAsync", f.Player);
        Require(PendingCommand(f.Game) == CmdIds.MoveAgainC2S, "Expected MoveAgainC2S on MoveAgain tile.");
        await Call(f.Game, "EndCurrentTurnLockedAsync");
        Require(Get<int>(f.Game, "_currentTurnIndex") == 1,
            "XianNiang MoveAgain stacked with MoveAgain tile instead of advancing turn once.");
    }

    private static async Task CangliPvpAndZhenmengziSynergy()
    {
        using var f = new Fixture();
        f.Game.Room.MapType = 1; // PVP
        f.Game.Room.Monsters.Clear();
        f.Player.Hero.HeroId = 130;
        f.Player.Hero.NodeId = 1;
        f.Player.Hero.Hp = 5;
        f.Player.Hero.MaxHp = 9;
        await Call(f.Game, "InitCangliPassivesOnMatchStartLocked", f.Player);
        Require(f.Player.Hero.Buffs.Values.Any(b => b.BuffId == 1301101), "PVP Cangli missing 1301101 passive.");

        await Call(f.Game, "ResolveActiveSkillLockedAsync", f.Player, new UseEffectCardC2S
        {
            UseSkill = true,
            SkillId = 13001,
            TargetNodeIds = { 3 }
        }, 300L);
        Require(f.Game.Room.LandBuffs[3].Buffs.Values.Any(b => b.BuffId == 1301102),
            "PVP 13001 did not place LandBuff 1301102.");

        Set(f.Game, "_currentMoveRemaining", 3);
        await Call(f.Game, "ExecuteMoveStepsLockedAsync", f.Player, 2);
        Require(f.Player.Hero.NodeId == 3 && f.Player.Hero.Hp == 7 && f.Player.Hero.CounterNum == 2,
            $"PVP drink heal/counter mismatch (Hp={f.Player.Hero.Hp}, Ctr={f.Player.Hero.CounterNum}).");
        Require(!f.Player.Hero.Buffs.Values.Any(b => b.BuffId == 1301205 || b.BuffId == 1301207),
            "PVP drink must not grant PVE buff 1301205/1301207.");

        // PVE 真梦梓主动技能使 5 格内苍鲤摸牌 -> 苍鲤反击 +1
        f.Game.Room.MapType = 4;
        var zmz = Actor(2, 126, 1, false);
        f.Game.Room.Players.Add(zmz);
        int beforeCtr = f.Player.Hero.CounterNum;
        await Call(f.Game, "ResolveActiveSkillLockedAsync", zmz, new UseEffectCardC2S
        {
            UseSkill = true,
            SkillId = 12602
        }, 301L);
        Require(f.Player.Hero.CounterNum == beforeCtr + 1,
            $"Zhenmengzi skill draw did not grant Cangli +1 CounterNum (before={beforeCtr}, after={f.Player.Hero.CounterNum}).");
    }

    private static async Task Hero307HiroPveAndPvp()
    {
        // 1) PVE：开局带 308 获 1 层 3071301、怪伤友方挂 3071402、强制开战与 ATK+2、30702 远程挑战、倒地触发 30715+30812、回合始复活与进度-1
        using (var f = new Fixture())
        {
            f.Player.Hero.HeroId = 307;
            f.Player.Hero.Hp = 10;
            f.Player.Hero.MaxHp = 10;
            f.Player.Hero.Attack = 2;
            f.Player.Hero.NodeId = 1;

            var emma = Actor(2, 308, 1, false);
            emma.Hero.Hp = 10;
            emma.Hero.MaxHp = 10;
            emma.Hero.NodeId = 1;
            f.Game.Room.Players.Add(emma);
            f.Game.Room.GameProgress = 5;
            f.Game.Room.GameMaxProgress = 18;
            f.First.Hero.Hp = 15;
            f.First.Hero.MaxHp = 15;
            f.First.Hero.NodeId = 2;
            f.Second.Hero.Hp = 10;
            f.Second.Hero.MaxHp = 10;
            f.Second.Hero.NodeId = 3;

            await Call(f.Game, "InitHero307And308PassivesOnMatchStartLocked");
            Require(f.Player.Hero.Buffs.Values.Any(b => b.BuffId == 3071301 && b.Progress == 1),
                "307 PVE with 308 teammate should start with 1 stack of 3071301.");
            Require(f.Player.Hero.Buffs.Values.Any(b => b.BuffId == 3071401) && emma.Hero.Buffs.Values.Any(b => b.BuffId == 3071401),
                "307 PVE should grant 3071401 to all teammates.");

            // 怪物打伤艾玛 -> 挂 3071402【不正确】
            var dmgEffects = new List<HeroAttrEffect>();
            Invoke(f.Game, "OnMonsterDamagedPlayerForHero307Locked", f.First, emma, 2, dmgEffects);
            Require(f.First.Hero.Buffs.Values.Any(b => b.BuffId == 3071402),
                "Monster damaging ally should receive 3071402.");
            Require((bool)Invoke(f.Game, "MustHero307ForceBattleLocked", f.Player, f.First)!,
                "307 must be forced to battle monster carrying 3071402.");
            Require((int)Invoke(f.Game, "GetHero307IncorrectAtkBonusLocked", f.Player, f.First)! == 2,
                "307 should gain +2 ATK against monster with 3071402.");

            // 人类点放过(IsBattle=false)仍必须强制开战
            Set(f.Game, "_pending", Activator.CreateInstance(typeof(GameRoom).GetNestedType("PendingAction", PrivateInstance)!)!);
            var pend = Get<object>(f.Game, "_pending");
            Set(pend, "Context", f.First);
            Set(pend, "CmdId", CmdIds.AskBattleC2S);
            Set(pend, "PlayerId", f.Player.Id);
            await f.Game.HandleAskBattleAsync(500L, new AskBattleC2S { AskPlayerId = f.First.Id, IsBattle = false }, f.Player.Id);
            Require(Get<object>(f.Game, "_battle") != null, "HandleAskBattleAsync must force battle for 307 vs 3071402.");
            var bProto = Get<Battle>(Get<object>(f.Game, "_battle"), "Proto");
            Require(bProto.Attacker.InitAtk == f.Player.Hero.Attack + 2,
                $"Expected 307 InitAtk={f.Player.Hero.Attack + 2} vs 3071402, got {bProto.Attacker.InitAtk}.");
            Set(f.Game, "_battle", null);

            // 30702 主动技：3 段 1 伤 + 1 层 3071301 + 远程挑战
            int hpBefore = f.First.Hero.Hp;
            await Call(f.Game, "ResolveActiveSkillLockedAsync", f.Player, new UseEffectCardC2S
            {
                UseSkill = true,
                SkillId = 30702,
                TargetIds = { f.First.Id }
            }, 501L);
            Require(f.First.Hero.Hp == hpBefore - 3, $"30702 should deal 3x1=3 damage (before={hpBefore}, after={f.First.Hero.Hp}).");
            Require(f.Player.Hero.Buffs.Values.Any(b => b.BuffId == 3071301 && b.Progress == 2),
                "30702 should increase 3071301 stacks from 1 to 2.");
            f.RequireTarget(f.First.Id);
            var prompt = f.Sink.Pushes.OfType<PredictActionS2C>().SelectMany(x => x.Actions).Last(x => x.Id == CmdIds.AskBattleC2S);
            var ask = AskBattleC2S.Parser.ParseFrom(prompt.Data);
            Require(!ask.IsBattle && !ask.FightBack && ask.SkillPlayerId == f.Player.Id && prompt.PlayerId == f.Player.Id,
                "Remote 5047 should identify the caster without confirming battle.");
            await f.Decline();
            Require(f.Sink.Frames.Single(x => x.UpSn == 12 && x.CmdId == CmdIds.AskBattleS2C).Message is AskBattleS2C { IsBattle: true } ack &&
                ack.PlayerId == f.Player.Id && ack.AskPlayerId == f.First.Id, "Marked enemy requires a confirmed 5048.");
            Require(Get<object>(f.Game, "_battle") != null, "30702 against surviving 3071402 monster should start remote battle.");

            // 远程挑战结束存活后返回掷骰前出牌阶段（不切回合）
            var remBattle = Get<object>(f.Game, "_battle");
            Set(remBattle, "PendingDamage", 1);
            Set(remBattle, "PendingNeedFightBack", false);
            await Call(f.Game, "FinalizeSingleStrikeAndNextAsync");
            await CheckSkillMenuAndSkip(f);

            // 倒地触发 30715（308 使 307 获牌）+ 30812（308 复制同卡）
            int hiroCardsBefore = f.Player.Hero.Cards.Count;
            int emmaCardsBefore = emma.Hero.Cards.Count;
            f.Player.Hero.Hp = 0;
            var killEffects = new List<HeroAttrEffect>();
            Invoke(f.Game, "HandleHeroKilledLocked", f.First, f.Player, killEffects);
            Require(f.Player.Hero.Cards.Count == hiroCardsBefore + 1 && emma.Hero.Cards.Count == emmaCardsBefore + 1,
                $"307 death should trigger 30715+30812 card grant & copy (hiro={f.Player.Hero.Cards.Count}, emma={emma.Hero.Cards.Count}).");
            Require(f.Player.Hero.Cards[^1].CardId == emma.Hero.Cards[^1].CardId,
                "30812 should copy the exact card granted to 307.");

            // 回合开始耗 1 层 3071301 原地复活：永久 ATK/MaxHp+1、全怪挂 3071402、进度 -1
            int atkBefore = f.Player.Hero.Attack;
            int maxHpBefore = f.Player.Hero.MaxHp;
            int progBefore = f.Game.Room.GameProgress;
            await Call(f.Game, "TryReviveHero307OnTurnStartLockedAsync", f.Player);
            Require(f.Player.Hero.Hp == f.Player.Hero.MaxHp && f.Player.Hero.MaxHp == maxHpBefore + 1 && f.Player.Hero.Attack == atkBefore + 1,
                "307 PVE revive did not restore full HP or add permanent +1 ATK/+1 MaxHp.");
            Require(f.Player.Hero.Buffs.Values.Any(b => b.BuffId == 3071301 && b.Progress == 1),
                "307 PVE revive should consume 1 stack of 3071301 (2 -> 1).");
            Require(f.Second.Hero.Buffs.Values.Any(b => b.BuffId == 3071402),
                "307 PVE revive should apply 3071402 to all alive monsters.");
            Require(f.Game.Room.GameProgress == progBefore - 1,
                $"307 PVE revive should decrease GameProgress by 1 ({progBefore} -> {f.Game.Room.GameProgress}).");

            // 30702 携带 50100 仪礼剑施放 1 次仅计 1 次使用次数；且选敌过滤 NotSelect
            f.Player.Hero.SelectRelics[50100] = true;
            var swordInitFx = new List<HeroAttrEffect>();
            Invoke(f.Game, "ApplyNewRelicAcquireLocked", f.Player, 50100, swordInitFx);
            f.First.Hero.Hp = 20;
            f.First.Hero.MaxHp = 20;
            f.First.Hero.NodeId = f.Player.Hero.NodeId;
            var swordEffects = new List<HeroAttrEffect>();
            var swordKilled = new List<Player>();
            Invoke(f.Game, "ExecuteHero307ActiveSkillLocked", f.Player,
                new UseEffectCardC2S { UseSkill = true, SkillId = 30702, TargetIds = { f.First.Id } },
                30702, swordEffects, swordKilled, 0);
            var swordBuff = f.Player.Hero.Buffs.Values.FirstOrDefault(b => b.BuffId == 5010001);
            Require(swordBuff != null && swordBuff.UseTime == 1,
                $"30702 with relic 50100 should increment UseTime once, got {swordBuff?.UseTime}.");

            f.First.Hero.NotSelect = true;
            bool allowNotSelect = (bool)Invoke(f.Game, "ValidSkillSelection", f.Player,
                new UseEffectCardC2S { UseSkill = true, SkillId = 30702, TargetIds = { f.First.Id } })!;
            Require(!allowNotSelect, "307 skill selection should reject NotSelect targets.");
            int stacksBeforeInvalid = f.Player.Hero.Buffs.Values.First(b => b.BuffId == 3071301).Progress;
            Invoke(f.Game, "ExecuteHero307ActiveSkillLocked", f.Player,
                new UseEffectCardC2S { UseSkill = true, SkillId = 30702, TargetIds = { f.First.Id } },
                30702, new List<HeroAttrEffect>(), new List<Player>(), 0);
            Require(f.Player.Hero.Buffs.Values.First(b => b.BuffId == 3071301).Progress == stacksBeforeInvalid,
                "Invalid 30702 cast should not grant a free 3071301 stack.");
        }

        // 2) PVP：开局 1 层 3071101、敌方击倒挂 3071202（+3 攻）、倒地原地复活
        using (var f = new Fixture())
        {
            f.Game.Room.MapType = 1; // PVP
            f.Player.Hero.HeroId = 307;
            f.Player.Hero.Hp = 9;
            f.Player.Hero.MaxHp = 9;
            f.Player.Hero.Attack = 2;
            var enemy = Actor(2, 101, 2, true);
            enemy.Hero.TeamId = 2;
            var bystander = Actor(3, 102, 3, true);
            bystander.Hero.TeamId = 3;
            f.Game.Room.Players.Add(enemy);
            f.Game.Room.Players.Add(bystander);

            await Call(f.Game, "InitHero307And308PassivesOnMatchStartLocked");
            Require(f.Player.Hero.Buffs.Values.Any(b => b.BuffId == 3071101 && b.Progress == 1),
                "307 PVP should start with 1 stack of 3071101.");

            bystander.Hero.Hp = 0;
            Invoke(f.Game, "HandleHeroKilledLocked", enemy, bystander, new List<HeroAttrEffect>());
            Require(enemy.Hero.Buffs.Values.Any(b => b.BuffId == 3071202),
                "Enemy killing a player in PVP should receive 3071202.");
            Require((int)Invoke(f.Game, "GetHero307IncorrectAtkBonusLocked", f.Player, enemy)! == 3,
                "307 PVP should gain +3 ATK against enemy with 3071202.");

            f.Player.Hero.Hp = 0;
            await Call(f.Game, "TryReviveHero307OnTurnStartLockedAsync", f.Player);
            Require(f.Player.Hero.Hp == 10 && f.Player.Hero.MaxHp == 10 && f.Player.Hero.Attack == 3,
                "307 PVP revive did not restore full HP and add permanent +1 ATK/+1 MaxHp.");
        }
    }

    private static async Task Hero308EmmaDiscoverGrowthAndBonds()
    {
        using var f = new Fixture();
        f.Player.Hero.HeroId = 308;
        f.Player.Hero.Hp = 6;
        f.Player.Hero.MaxHp = 10;
        f.Player.Hero.Attack = 2;
        f.Player.Hero.NodeId = 1;

        var hiro = Actor(2, 307, 1, false);
        var sherry = Actor(3, 306, 1, false);
        sherry.Hero.Attack = 2;
        var hanna = Actor(4, 305, 1, false);
        f.Game.Room.Players.Add(hiro);
        f.Game.Room.Players.Add(sherry);
        f.Game.Room.Players.Add(hanna);

        // 开局羁绊 30813：307 +1 层 3071301、306 +2 层 3061201（同步加攻）、305 +1 层 3051201
        await Call(f.Game, "InitHero307And308PassivesOnMatchStartLocked");
        Require(hiro.Hero.Buffs.Values.Any(b => b.BuffId == 3071301 && b.Progress == 1), "30813 failed to grant 307 1 stack.");
        Require(sherry.Hero.Buffs.Values.Any(b => b.BuffId == 3061201 && b.Progress == 2) && sherry.Hero.Attack == 4,
            $"30813 failed to grant 306 2 stacks +2 ATK (Atk={sherry.Hero.Attack}).");
        Require(hanna.Hero.Buffs.Values.Any(b => b.BuffId == 3051201 && b.Progress == 1), "30813 failed to grant 305 1 stack.");

        // 施放 30802 发现 3 选 1：选战斗牌 -> 挂 3080101（ATK+2/全伤+1），回合末精准扣回
        await Call(f.Game, "ResolveActiveSkillLockedAsync", f.Player, new UseEffectCardC2S
        {
            UseSkill = true,
            SkillId = 30802,
            TargetIds = { f.Player.Id }
        }, 600L);
        Require(PendingCommand(f.Game) == CmdIds.SelectCardC2S, "30802 did not prompt SelectCardC2S (5403).");
        var discoverCtx = Get<object>(Get<object>(f.Game, "_pending"), "Context");
        var offerIds = (List<int>)discoverCtx.GetType().GetProperty("CandidateCardIds")!.GetValue(discoverCtx)!;
        Require(offerIds.Count == 3, $"30802 should offer 3 cards, got {offerIds.Count}.");
        int battleIdx = offerIds.FindIndex(id => _configs.Card.InfoDict.TryGetValue(id, out var c) && (c.CardType == CardType.Attack || c.CardType == CardType.Defend));
        if (battleIdx < 0)
        {
            offerIds[0] = 10001; // 保证测试确定性覆盖战斗牌分支
            battleIdx = 0;
        }

        var pickBattle = new SelectCardC2S { Idx = battleIdx };
        await f.Game.HandleHero308DiscoverCardRawAsync(601L, pickBattle.ToByteArray(), f.Player.Id);
        Require(f.Player.Hero.Buffs.Values.Any(b => b.BuffId == 3080101) && f.Player.Hero.Attack == 4,
            $"Picking battle card in 30802 should grant 3080101 and +2 ATK (Atk={f.Player.Hero.Attack}).");
        Require((int)Invoke(f.Game, "GetHero308CourageDamageBonusLocked", f.Player)! == 1,
            "3080101 should grant +1 all-source damage bonus.");
        await Call(f.Game, "ClearTurnTempBonusesLockedAsync", f.Player.Id);
        Require(!f.Player.Hero.Buffs.Values.Any(b => b.BuffId == 3080101) && f.Player.Hero.Attack == 2,
            $"3080101 should expire and revert ATK at turn end (Atk={f.Player.Hero.Attack}).");

        // 再次施放 30802 选效果牌 -> 回 2 血 + 3080102（跨回合保留，掷骰消费推 MovePointBuffS2C 后移除）
        f.Player.Hero.SkillCds[30802] = 0;
        await Call(f.Game, "ResolveActiveSkillLockedAsync", f.Player, new UseEffectCardC2S
        {
            UseSkill = true,
            SkillId = 30802,
            TargetIds = { f.Player.Id }
        }, 602L);
        var discoverCtx2 = Get<object>(Get<object>(f.Game, "_pending"), "Context");
        var offerIds2 = (List<int>)discoverCtx2.GetType().GetProperty("CandidateCardIds")!.GetValue(discoverCtx2)!;
        int effectIdx = offerIds2.FindIndex(id => _configs.Card.InfoDict.TryGetValue(id, out var c) && c.CardType == CardType.Effect);
        if (effectIdx < 0)
        {
            offerIds2[0] = 20001; // 保证测试确定性覆盖效果牌分支
            effectIdx = 0;
        }

        await f.Game.HandleHero308DiscoverCardRawAsync(603L, new SelectCardC2S { Idx = effectIdx }.ToByteArray(), f.Player.Id);
        Require(f.Player.Hero.Hp == 8, $"Picking effect card in 30802 should heal +2 HP (6 -> {f.Player.Hero.Hp}).");
        Require(f.Player.Hero.Buffs.Values.Any(b => b.BuffId == 3080102), "Picking effect card in 30802 should grant 3080102.");
        // 跨回合保留
        await Call(f.Game, "ClearTurnTempBonusesLockedAsync", f.Player.Id);
        Require(f.Player.Hero.Buffs.Values.Any(b => b.BuffId == 3080102), "3080102 must persist across turn end.");
        Require((int)Invoke(f.Game, "GetEffectiveMoveBonusLocked", f.Player)! >= 2, "3080102 should add +2 move bonus.");
        // 掷骰消费并推 MovePointBuffS2C
        await Call(f.Game, "OnPlayerMoveDiceRolledLockedAsync", f.Player, 6);
        Require(!f.Player.Hero.Buffs.Values.Any(b => b.BuffId == 3080102), "3080102 should be consumed after move dice roll.");
        Require(f.Sink.Pushes.OfType<MovePointBuffS2C>().Any(m => m.PlayerId == f.Player.Id && m.MovePoint == 2),
            "Consuming 3080102 should push MovePointBuffS2C(MovePoint=2).");

        // 手牌 > 5 回合始触发 3081202 出牌上限 +1，回合末平账恢复
        int baseMaxCards = (int)Invoke(f.Game, "GetPlayerUseCardMaxNum", f.Player)!;
        while (f.Player.Hero.Cards.Count < 6)
            f.Player.Hero.Cards.Add(new CardInfo { CardId = 10001, UniqueId = 8000 + f.Player.Hero.Cards.Count });
        await Call(f.Game, "ProcessTurnStartBuffsLockedAsync", f.Player);
        Require(f.Player.Hero.Buffs.Values.Any(b => b.BuffId == 3081202), "308 with >5 cards should gain 3081202 at turn start.");
        Require((int)Invoke(f.Game, "GetPlayerUseCardMaxNum", f.Player)! == baseMaxCards + 1,
            "3081202 should increase UseCardMaxNum by +1.");
        await Call(f.Game, "ClearTurnTempBonusesLockedAsync", f.Player.Id);
        Require(!f.Player.Hero.Buffs.Values.Any(b => b.BuffId == 3081202)
            && (int)Invoke(f.Game, "GetPlayerUseCardMaxNum", f.Player)! == baseMaxCards,
            "3081202 should clear and restore UseCardMaxNum at turn end.");
    }

    private static async Task Library82016ProgressionBossAndGuard()
    {
        // D0 进度上限 18，D3 进度上限 17，开局 5 线索 + 4 任务全部 Accept
        using (var f0 = new Fixture())
        {
            f0.Game.Room.MapId = 82016;
            f0.Game.Room.Difficulty = 0;
            f0.Game.Room.MapDifficultyId = 820160;
            await Call(f0.Game, "InitPveMissionsAndMonstersLocked");
            Require(Get<int>(f0.Game, "_pveProgressLimit") == 18, $"82016 D0 ProgressLimit should be 18, got {Get<int>(f0.Game, "_pveProgressLimit")}.");
            Require(f0.Game.Room.MapMissions.Count == 4 && f0.Game.Room.MapMissions.All(m => m.MissionState == MapMission.Types.State.Accept),
                $"82016 should accept 4 missions at start, got {f0.Game.Room.MapMissions.Count}.");
            Require(f0.Game.Room.MapClue.Count == 5 && f0.Game.Room.MapClue.All(c => c.State == Clue.Types.State.Accept),
                $"82016 should accept 5 clues at start, got {f0.Game.Room.MapClue.Count}.");
        }

        using var f = new Fixture();
        f.Game.Room.MapId = 82016;
        f.Game.Room.Difficulty = 3;
        f.Game.Room.MapDifficultyId = 820163;
        f.Game.Room.Round = 1;
        await Call(f.Game, "InitPveMissionsAndMonstersLocked");
        Require(Get<int>(f.Game, "_pveProgressLimit") == 17, $"82016 D3 ProgressLimit should be 17, got {Get<int>(f.Game, "_pveProgressLimit")}.");

        // 进度 1/4/7/10 依次触发 32121~32124 并推 MapEventS2C & DelayProgressMapEventS2C
        await Call(f.Game, "MaintainPveMonstersOnRoundStartLockedAsync");
        await Call(f.Game, "AdvanceLibrary82016ProgressLockedAsync", 3, "test_prog_4");
        await Call(f.Game, "AdvanceLibrary82016ProgressLockedAsync", 3, "test_prog_7");
        await Call(f.Game, "AdvanceLibrary82016ProgressLockedAsync", 3, "test_prog_10");
        var triggeredEvents = Get<HashSet<int>>(f.Game, "_triggeredProgressEvents");
        Require(new[] { 32121, 32122, 32123, 32124 }.All(id => triggeredEvents.Contains(id)),
            $"Expected progress events 32121~32124 triggered, got [{string.Join(",", triggeredEvents)}].");
        Require(f.Sink.Pushes.OfType<MapEventS2C>().Any() && f.Sink.Pushes.OfType<DelayProgressMapEventS2C>().Any(),
            "82016 progress events must push MapEventS2C and DelayProgressMapEventS2C.");

        // 典狱长 1067 一阶段击倒：满血复活且 MaxHp/ATK/DEF+1，不判胜
        var warden = f.Game.Room.Monsters.FirstOrDefault(m => m.Hero?.HeroId == 1067);
        Require(warden != null, "82016 should spawn Warden (1067).");
        int wMaxHp = warden!.Hero.MaxHp;
        int wAtk = warden.Hero.Attack;
        int wDef = warden.Hero.Defense;
        warden.Hero.Hp = 0;
        await Call(f.Game, "OnMonsterKilledInPveLockedAsync", f.Player, warden);
        Require(warden.Hero.Hp == wMaxHp + 1 && warden.Hero.MaxHp == wMaxHp + 1 && warden.Hero.Attack == wAtk + 1 && warden.Hero.Defense == wDef + 1,
            "Warden phase-1 kill should revive with +1 MaxHp/+1 ATK/+1 DEF.");
        Require(!Get<bool>(f.Game, "_bossDefeated") && f.Game.Room.State == Room.Types.State.Running,
            "Warden phase-1 kill must NOT trigger victory.");

        // 看守 1068：线索 < 2 死亡留 Buff 250101 (KeepRound=2)，2 轮后原地复活 MaxHp+2 带 10681202
        var guard = f.Game.Room.Monsters.FirstOrDefault(m => m.Hero?.HeroId == 1068);
        Require(guard != null, "82016 should spawn Guard (1068).");
        int guardNode = guard!.Hero.NodeId;
        int guardMaxHp = guard.Hero.MaxHp;
        guard.Hero.Hp = 0;
        await Call(f.Game, "OnMonsterKilledInPveLockedAsync", f.Player, guard);
        Require(f.Game.Room.LandBuffs.TryGetValue(guardNode, out var lb) && lb.Buffs.Values.Any(b => b.BuffId == 250101 && b.KeepRound == 2),
            "Guard(1068) killed with <2 clues should leave gravestone Buff 250101(KeepRound=2).");
        await Call(f.Game, "TickLibrary82016GuardGravestonesLockedAsync");
        Require(!f.Game.Room.Monsters.Any(m => m.Hero.HeroId == 1068 && m.Hero.Hp > 0 && m.Hero.NodeId == guardNode),
            "Guard gravestone should not revive after only 1 round.");
        await Call(f.Game, "TickLibrary82016GuardGravestonesLockedAsync");
        var revivedGuard = f.Game.Room.Monsters.FirstOrDefault(m => m.Hero.HeroId == 1068 && m.Hero.Hp > 0 && m.Hero.NodeId == guardNode);
        Require(revivedGuard != null && revivedGuard.Hero.MaxHp == guardMaxHp + 2 && revivedGuard.Hero.Buffs.Values.Any(b => b.BuffId == 10681202),
            "Guard gravestone should revive after 2 rounds with MaxHp+2 and 10681202.");

        // 线索 >= 2 后看守死亡不再埋墓碑
        f.Game.Room.MapClue.First(c => c.ClueId == 1001).State = Clue.Types.State.Complete;
        f.Game.Room.MapClue.First(c => c.ClueId == 1002).State = Clue.Types.State.Complete;
        guard.Hero.Hp = 0;
        await Call(f.Game, "OnMonsterKilledInPveLockedAsync", f.Player, guard);
        Require(!f.Game.Room.LandBuffs.TryGetValue(guardNode, out var lb2) || !lb2.Buffs.Values.Any(b => b.BuffId == 250101),
            "Guard(1068) killed with >=2 clues must NOT leave a gravestone.");

        // 4 线索触发【真凶揭露】：典狱长削弱（每条线索扣 20 伤），随后击倒判胜
        f.Game.Room.MapClue.First(c => c.ClueId == 1003).State = Clue.Types.State.Complete;
        f.Game.Room.MapClue.First(c => c.ClueId == 1004).State = Clue.Types.State.Complete;
        f.Game.Room.Round = 5;
        await Call(f.Game, "MaintainPveMonstersOnRoundStartLockedAsync");
        Require(Get<bool>(f.Game, "_libCulpritRevealed"), "4 completed clues should trigger True Culprit Reveal.");
        warden.Hero.Hp = 0;
        await Call(f.Game, "OnMonsterKilledInPveLockedAsync", f.Player, warden);
        Require(Get<bool>(f.Game, "_bossDefeated"), "Killing Warden after True Culprit Reveal must mark _bossDefeated = true.");
    }

    private static async Task Library82016CluesContendMonstersAndCards()
    {
        using var f = new Fixture();
        f.Game.Room.MapId = 82016;
        f.Game.Room.Difficulty = 0;
        f.Game.Room.MapDifficultyId = 820160;
        f.Player.Hero.HeroId = 307;
        f.Player.Hero.Hp = 10;
        f.Player.Hero.MaxHp = 10;
        f.Player.Hero.Attack = 2;
        f.Player.Hero.NodeId = 1;
        for (int i = 2; i <= 4; i++)
        {
            var bot = Actor(i, 100 + i, 1, false);
            bot.IsBot = true;
            bot.Hero.Hp = 10;
            bot.Hero.MaxHp = 10;
            f.Game.Room.Players.Add(bot);
        }
        await Call(f.Game, "InitPveMissionsAndMonstersLocked");
        await Call(f.Game, "InitHero307And308PassivesOnMatchStartLocked");

        // 线索 1 档全员获 50097（移速+1）
        f.Game.Room.MapClue.First(c => c.ClueId == 1001).State = Clue.Types.State.Complete;
        await Call(f.Game, "GrantLibraryUnsolvedFormToAllLockedAsync");
        Set(f.Game, "_libMilestone1Granted", true);
        Require(f.Game.Room.Players.All(p => p.Hero.SelectRelics.TryGetValue(50097, out bool on) && on),
            "Clue milestone 1 should grant 50097 to all players.");

        // 线索 3 档触发 RelicContend*（5413/5415/5417/1125）互斥进化 50097 -> 50098~50101
        f.Game.Room.MapClue.First(c => c.ClueId == 1002).State = Clue.Types.State.Complete;
        f.Game.Room.MapClue.First(c => c.ClueId == 1003).State = Clue.Types.State.Complete;
        Set(f.Game, "_libMilestone3EvolveTriggered", true);
        Set(f.Game, "_libMilestone3EvolvePending", true);
        await Call(f.Game, "PromptLibrary82016ClueRelicEvolveLockedAsync", f.Player);
        Require(PendingCommand(f.Game) == CmdIds.RelicContendC2S, "Clue milestone 3 should prompt RelicContendC2S (5413).");

        await f.Game.HandleRelicContendSelectAsync(701L, new RelicContendSelectC2S { RelicId = 50098 }, f.Player.Id);
        var ticket = Get<Dictionary<long, long>>(f.Game, "_libContendSn")[f.Player.Id];
        await f.Game.HandleRelicContendAsync(702L, new RelicContendC2S { Info = new ActionInfo { Sn = ticket + 1 } }, f.Player.Id);
        Require(PendingCommand(f.Game) == CmdIds.RelicContendC2S, "Stale evolution must not lock a choice.");
        await f.Game.HandleRelicContendAsync(704L, new RelicContendC2S { Info = new ActionInfo { Sn = ticket } }, f.Player.Id);
        await f.Game.HandleRelicContendPkEndAsync(703L, new RelicContendPkEndC2S(), f.Player.Id);

        Require(f.Sink.Pushes.OfType<RelicContendResultS2C>().Any(), "RelicContend must broadcast RelicContendResultS2C (1125).");
        var evolvedIds = f.Game.Room.Players.Select(p => new[] { 50098, 50099, 50100, 50101 }.FirstOrDefault(id => p.Hero.SelectRelics.GetValueOrDefault(id))).ToList();
        Require(evolvedIds.Distinct().Count() == 4 && evolvedIds.All(id => id != 0),
            $"All 4 players must receive mutually exclusive evolved relics, got [{string.Join(",", evolvedIds)}].");
        Require(f.Player.Hero.SelectRelics.TryGetValue(50097, out bool active50097) && !active50097
            && !f.Player.Hero.Buffs.Values.Any(b => b.BuffId == 5009701),
            "After evolution, 50097 must be false and Buff 5009701 must be removed.");
        int selectPushCount = f.Sink.Pushes.OfType<SelectRelicS2C>().Count(x => x.PlayerId == f.Player.Id && x.RelicId == 50098);
        int syncPushCount = f.Sink.Pushes.OfType<SyncRelicsS2C>().Count(x => x.PlayerId == f.Player.Id && x.SelectRelics.GetValueOrDefault(50098));
        Require(selectPushCount == 1 && syncPushCount == 1,
            $"Evolution must send SelectRelicS2C and SyncRelicsS2C exactly once (select={selectPushCount}, sync={syncPushCount}).");

        // 新怪验证：1069 罪恶茶壶死亡转罪证、1070 大盗死亡返赃+6、1076 潮流巫师技能伤人并触发 307【不正确】
        var teapot = SpawnMonsterForTest(f.Game, 1069, 2);
        var crimeDict = Get<Dictionary<long, int>>(f.Game, "_actorCrimeStacks");
        crimeDict[teapot.Id] = 2;
        teapot.Hero.Hp = 0;
        await Call(f.Game, "OnMonsterKilledInPveLockedAsync", f.Player, teapot);
        Require(crimeDict.GetValueOrDefault(f.Player.Id) >= 2, "Killing 1069 Teapot should transfer its crime stacks to killer.");

        var thief = SpawnMonsterForTest(f.Game, 1070, 2);
        int goldBefore = f.Player.Hero.Gold;
        thief.Hero.Hp = 0;
        await Call(f.Game, "OnMonsterKilledInPveLockedAsync", f.Player, thief);
        Require(f.Player.Hero.Gold >= goldBefore + 6, $"Killing 1070 Thief with 0 loot should grant +6 bonus gold ({goldBefore} -> {f.Player.Hero.Gold}).");

        // 1076 潮流巫师技能：攻击 6 格外最高血角色造成 max(1, 6 - 罪证) 伤，并触发 307【不正确】
        var libBoard = new BoardMap(_configs.GetMapTopology(82016));
        Set(f.Game, "_board", libBoard);
        int farNodeId = libBoard.Nodes.Values.First(n => libBoard.GetDistance(1, n.Id) > 6).Id;
        var wizard = SpawnMonsterForTest(f.Game, 1076, farNodeId);
        f.Player.Hero.NodeId = 1;
        f.Player.Hero.Hp = 12;
        f.Player.Hero.MaxHp = 12;
        foreach (var b in f.Game.Room.Players.Skip(1)) { b.Hero.NodeId = 1; b.Hero.Hp = 8; }
        crimeDict[f.Player.Id] = 2; // max(1, 6 - 2) = 4 伤
        int pHpBefore = f.Player.Hero.Hp;
        Set(f.Game, "_monsterSkillCd", new Dictionary<long, int> { [wizard.Id] = 0 });
        await Call(f.Game, "TryCastMonsterActiveSkillLockedAsync", wizard);
        Require(f.Player.Hero.Hp == pHpBefore - 4, $"1076 Wizard skill with 2 crime should deal 4 dmg ({pHpBefore} -> {f.Player.Hero.Hp}).");
        Require(wizard.Hero.Buffs.Values.Any(b => b.BuffId == 3071402),
            "82016 monster skill damaging player must trigger 3071402 [Incorrect].");

        // 4 张新卡验证：21032 鼓舞(2 回合不双减)、21033 甜甜圈(半血回5)、21034 突击挑战、10014 闪避反击
        var ally = f.Game.Room.Players[1];
        ally.Hero.NodeId = 1;
        int allyAtkBefore = ally.Hero.Attack;
        f.Player.Hero.Cards.Add(new CardInfo { CardId = 21032, UniqueId = 9101 });
        await Call(f.Game, "ResolveEffectCardLockedAsync", f.Player, new UseEffectCardC2S { CardId = 21032, TargetIds = { ally.Id } }, false, false);
        Require(ally.Hero.Attack == allyAtkBefore + 2 && ally.Hero.Buffs.Values.Any(b => b.BuffId == 2103201 && b.KeepRound == 2),
            "Card 21032 Inspire should grant +2 ATK and KeepRound=2.");
        await Call(f.Game, "ProcessTurnStartBuffsLockedAsync", ally);
        Require(ally.Hero.Attack == allyAtkBefore + 2 && ally.Hero.Buffs.Values.Any(b => b.BuffId == 2103201 && b.KeepRound == 1),
            "Card 21032 Inspire must decrement once (2 -> 1), not double-decrement.");
        await Call(f.Game, "ProcessTurnStartBuffsLockedAsync", ally);
        Require(ally.Hero.Attack == allyAtkBefore && !ally.Hero.Buffs.Values.Any(b => b.BuffId == 2103201),
            "Card 21032 Inspire should expire and revert ATK after 2 turns.");

        ally.Hero.Hp = 3; // 半血以下回 5
        f.Player.Hero.Cards.Add(new CardInfo { CardId = 21033, UniqueId = 9102 });
        await Call(f.Game, "ResolveEffectCardLockedAsync", f.Player, new UseEffectCardC2S { CardId = 21033, TargetIds = { ally.Id } }, false, false);
        Require(ally.Hero.Hp == 8, $"Card 21033 Donut below half HP should heal +5 (3 -> {ally.Hero.Hp}).");

        // 10014 闪避反击：DodgePoint += 2，不加 Def
        int nearNodeId = libBoard.Nodes.Values.First(n => libBoard.GetDistance(1, n.Id) == 2).Id;
        var dummyMon = SpawnMonsterForTest(f.Game, 1001, nearNodeId);
        await Call(f.Game, "StartFightLockedAsync", dummyMon, f.Player, false, true, 0);
        var bt = Get<object>(f.Game, "_battle");
        var defRole = Get<Battle>(bt, "Proto").Defender;
        int defBefore10014 = defRole.Def;
        var card10014 = new CardInfo { CardId = 10014, UniqueId = 9103, BattleCost = 1 };
        f.Player.Hero.Cards.Add(card10014);
        Invoke(f.Game, "ApplyBattleCardEffectLocked", f.Player, dummyMon, defRole, Get<Battle>(bt, "Proto").Attacker, false, card10014, _configs.Card.InfoDict[10014], 1, new List<HeroAttrEffect>());
        Require(defRole.DodgePoint == 2 && defRole.Def == defBefore10014,
            $"Card 10014 should set DodgePoint=2 without increasing Def (DodgePoint={defRole.DodgePoint}, Def={defRole.Def}).");
        Set(f.Game, "_battle", null);

        // 21034 突击挑战：瞬移至 6 格内怪物格并下发 AskBattleC2S(IsPursuit=true)，确认后开战
        f.Player.Hero.NodeId = 1;
        dummyMon.Hero.NodeId = nearNodeId;
        f.Player.Hero.Cards.Add(new CardInfo { CardId = 21034, UniqueId = 9104 });
        await Call(f.Game, "ResolveEffectCardLockedAsync", f.Player, new UseEffectCardC2S { CardId = 21034, TargetIds = { dummyMon.Id } }, false, false);
        var pursuitAsk = f.Sink.Pushes.OfType<PredictActionS2C>()
            .SelectMany(x => x.Actions)
            .Where(x => x.Id == CmdIds.AskBattleC2S)
            .Select(x => AskBattleC2S.Parser.ParseFrom(x.Data))
            .LastOrDefault();
        Require(f.Player.Hero.NodeId == nearNodeId && pursuitAsk != null && pursuitAsk.IsPursuit && pursuitAsk.AskPlayerId == dummyMon.Id,
            "Card 21034 Assault Challenge should teleport to monster tile and prompt AskBattleC2S(IsPursuit=true).");
        await f.Game.HandleAskBattleAsync(9105, new AskBattleC2S { AskPlayerId = dummyMon.Id, IsBattle = true, IsPursuit = true }, f.Player.Id);
        Require(Get<object>(f.Game, "_battle") != null,
            "Card 21034 Assault Challenge should start battle after confirming AskBattleC2S.");
    }

    private static async Task NewRelics50097To50103AndPoolIsolation()
    {
        // 1) 50093 品质为 Purple；随机抽池隔离（50097~50101 永不出；50102~50103 仅 82012 出）
        Require(_configs.Relic.InfoDict[50093].RelicQualityType == RelicQualityType.Purple,
            $"Relic 50093 should be Purple in 12.08, got {_configs.Relic.InfoDict[50093].RelicQualityType}.");

        using (var f = new Fixture())
        {
            foreach (int mapId in new[] { 82016, 82017, 82012 })
            {
                f.Game.Room.MapId = mapId;
                var seen = new HashSet<int>();
                for (int i = 0; i < 60; i++)
                {
                    var offers = (List<int>)Invoke(f.Game, "PickRelicOffers", f.Player, 3, false, null)!;
                    foreach (int id in offers) seen.Add(id);
                }
                for (int id = 50097; id <= 50101; id++)
                    Require(!seen.Contains(id), $"Story relic {id} must never appear in random pool (map={mapId}).");
                if (mapId != 82012)
                {
                    Require(!seen.Contains(50102) && !seen.Contains(50103),
                        $"Dessert relics 50102/50103 must not appear on map {mapId}.");
                }
            }
            // 验证 IsRelicEligibleForRandomPoolLocked 对 82012 放行 50102/50103
            f.Game.Room.MapId = 82012;
            Require((bool)Invoke(f.Game, "IsRelicEligibleForRandomPoolLocked", _configs.Relic.InfoDict[50102], f.Player.Hero, null)!
                && (bool)Invoke(f.Game, "IsRelicEligibleForRandomPoolLocked", _configs.Relic.InfoDict[50103], f.Player.Hero, null)!,
                "50102 and 50103 should be eligible on map 82012.");
        }

        // 2) 50097 -> 50098 进化平账 & 50098 转账移速 +1/+2
        using (var f = new Fixture())
        {
            var ally = Actor(2, 102, 1, false);
            f.Game.Room.Players.Add(ally);
            int baseMove = (int)Invoke(f.Game, "GetEffectiveMoveBonusLocked", f.Player)!;
            await Call(f.Game, "GrantAndApplyRelicLockedAsync", f.Player, 50097);
            Require((int)Invoke(f.Game, "GetEffectiveMoveBonusLocked", f.Player)! == baseMove + 1, "50097 should add +1 move.");
            await Call(f.Game, "EvolveUnresolvedFormRelicLockedAsync", f.Player, 50098);
            Require(!f.Player.Hero.SelectRelics[50097] && !(bool)Invoke(f.Game, "HasRelic", f.Player, 50097)!,
                "50097 must be inactive after evolution.");
            Require((int)Invoke(f.Game, "GetEffectiveMoveBonusLocked", f.Player)! == baseMove + 2,
                $"50097 -> 50098 net move bonus should be +2, got {(int)Invoke(f.Game, "GetEffectiveMoveBonusLocked", f.Player)! - baseMove}.");
            var fx = new List<HeroAttrEffect>();
            for (int t = 1; t <= 4; t++)
                Invoke(f.Game, "OnRelicAtmTransferLocked", f.Player, ally, fx);
            Require((int)Invoke(f.Game, "GetEffectiveMoveBonusLocked", f.Player)! == baseMove + 4,
                "50098 after 4 transfers should grant +2 base +2 bonus = +4 move.");
        }

        // 3) 50099 小白鸟（主动挑战 ATK+1，反击不加） & 50100 仪礼剑（初始+1 倒地+1）
        using (var f = new Fixture())
        {
            await Call(f.Game, "GrantAndApplyRelicLockedAsync", f.Player, 50099);
            await Call(f.Game, "GrantAndApplyRelicLockedAsync", f.Player, 50100);
            int atk0 = f.Player.Hero.Attack;
            var fx = new List<HeroAttrEffect>();
            Invoke(f.Game, "OnNewRelicBattleResolvedLocked", f.Player, f.First, false, fx);
            Require(f.Player.Hero.Attack == atk0 + 1, "50099 proactive challenge should add +1 permanent ATK.");
            Invoke(f.Game, "OnNewRelicBattleResolvedLocked", f.Player, f.First, true, fx);
            Require(f.Player.Hero.Attack == atk0 + 1, "50099 counterattack must not add ATK.");

            Require((int)Invoke(f.Game, "GetNewRelicAllDamageBonusLocked", f.Player, f.First, false)! == 1,
                "50100 initial damage bonus should be +1.");
            f.Player.Hero.Hp = 0;
            Invoke(f.Game, "HandleHeroKilledLocked", f.First, f.Player, fx);
            Require((int)Invoke(f.Game, "GetNewRelicAllDamageBonusLocked", f.Player, f.First, false)! == 2,
                "50100 damage bonus should increase to +2 after owner death.");
        }

        // 4) 50101 花型头饰（出牌+1、回合始给手牌最少存活友方发牌、并联动 30812 复制）
        using (var f = new Fixture())
        {
            f.Player.Hero.HeroId = 308;
            var ally = Actor(2, 102, 1, false);
            f.Game.Room.Players.Add(ally);
            await Call(f.Game, "InitHero307And308PassivesOnMatchStartLocked");
            f.Player.Hero.Cards.Add(new CardInfo { CardId = 10001, UniqueId = 9201 });
            f.Player.Hero.Cards.Add(new CardInfo { CardId = 10001, UniqueId = 9202 });
            // ally 手牌 0 张（最少）
            int baseMax = (int)Invoke(f.Game, "GetPlayerUseCardMaxNum", f.Player)!;
            await Call(f.Game, "GrantAndApplyRelicLockedAsync", f.Player, 50101);
            Require((int)Invoke(f.Game, "GetPlayerUseCardMaxNum", f.Player)! == baseMax + 1, "50101 should add +1 UseCardMaxNum.");
            await Call(f.Game, "ProcessTurnStartBuffsLockedAsync", f.Player);
            Require(ally.Hero.Cards.Count == 1, $"50101 should draw 1 card for lowest-hand ally, got {ally.Hero.Cards.Count}.");
            Require(f.Player.Hero.Cards.Count == 3 && f.Player.Hero.Cards[^1].CardId == ally.Hero.Cards[0].CardId,
                "50101 granting card to ally must trigger 30812 copy for Emma.");
        }

        // 5) 50102 甜点旗帜（回合始得 20002，使用后出牌+2/造伤+1，回合末清 5010201） & 50103 剑盾挂坠（攻防+1，每轮首次强反击）
        using (var f = new Fixture())
        {
            int atk0 = f.Player.Hero.Attack;
            int def0 = f.Player.Hero.Defense;
            await Call(f.Game, "GrantAndApplyRelicLockedAsync", f.Player, 50102);
            await Call(f.Game, "GrantAndApplyRelicLockedAsync", f.Player, 50103);
            Require(f.Player.Hero.Attack == atk0 + 1 && f.Player.Hero.Defense == def0 + 1, "50103 should add +1 ATK and +1 DEF.");

            await Call(f.Game, "ProcessTurnStartBuffsLockedAsync", f.Player);
            var cake = f.Player.Hero.Cards.FirstOrDefault(c => c.CardId == 20002);
            Require(cake != null, "50102 should grant Chocolate Cake (20002) at turn start.");
            await Call(f.Game, "ResolveEffectCardLockedAsync", f.Player, new UseEffectCardC2S { CardId = 20002, TargetIds = { f.Player.Id } }, false, false);
            Require(f.Player.Hero.Buffs.Values.Any(b => b.BuffId == 5010201)
                && (int)Invoke(f.Game, "GetNewRelicAllDamageBonusLocked", f.Player, f.First, false)! == 1,
                "Using 20002 with 50102 should grant 5010201 and +1 damage bonus.");
            var endFx = new List<HeroAttrEffect>();
            Invoke(f.Game, "OnRelicTurnEndLocked", f.Player, endFx);
            Require(f.Player.Hero.Buffs.Values.FirstOrDefault(b => b.BuffId == 5010201)?.Progress == 0
                && (int)Invoke(f.Game, "GetNewRelicAllDamageBonusLocked", f.Player, f.First, false)! == 0,
                "50102 turn end must reset 5010201 progress to 0 and clear damage bonus.");

            // 50103 每轮首次被禁反击仍强制反击，同轮第二次不强制，下轮重置
            bool c1 = (bool)Invoke(f.Game, "TryApplyRelic50103ForceCounterLocked", f.Player, false, true, false)!;
            bool c2 = (bool)Invoke(f.Game, "TryApplyRelic50103ForceCounterLocked", f.Player, false, true, false)!;
            Invoke(f.Game, "OnNewRelicRoundStartLocked");
            bool c3 = (bool)Invoke(f.Game, "TryApplyRelic50103ForceCounterLocked", f.Player, false, true, false)!;
            Require(c1 && !c2 && c3, $"50103 force counter pattern expected true/false/true, got {c1}/{c2}/{c3}.");
        }
    }

    private static async Task Library82016BanditNeverAttacksAndCanCounter()
    {
        // 1) 82016 怪物阶段：大盗(1070) 移动经过持有星币的玩家，只偷 4 星币并推送 HeroSkillMoveEffectS2C，绝不主动发起战斗
        using (var f = new Fixture())
        {
            f.Game.Room.MapId = 82016;
            f.Game.Room.Difficulty = 3;
            f.Game.Room.MapDifficultyId = 820163;
            var libBoard = new BoardMap(_configs.GetMapTopology(82016));
            Set(f.Game, "_board", libBoard);
            Set(f.Game, "_monsterTurnQueue", new Queue<long>());

            int startNode = 17;
            int step1Node = libBoard.GetForwardCandidates(startNode, 0).First();
            f.Player.Hero.HeroId = 307;
            f.Player.Hero.Hp = 10;
            f.Player.Hero.MaxHp = 10;
            f.Player.Hero.Gold = 10;
            f.Player.Hero.NodeId = step1Node;

            var bandit = SpawnMonsterForTest(f.Game, 1070, startNode);
            Invoke(f.Game, "InitLibrary82016MonsterSpawnStateLocked", bandit, false);
            var alivePlayers = new List<Player> { f.Player };

            Set(f.Game, "_inMonsterPhase", true);
            bool handled = await CallBool(f.Game, "TryExecuteLibrary82016MonsterMoveLockedAsync", bandit, alivePlayers);
            Require(handled, "Bandit move in 82016 should be handled by Library82016 AI.");
            Require(Get<object>(f.Game, "_battle") == null, "Bandit (1070) must never start a proactive battle.");
            Require(!f.Sink.Pushes.OfType<BattleS2C>().Any(), "Bandit move must not push any proactive BattleS2C.");

            if (f.Sink.Pushes.OfType<MoveS2C>().Any(m => m.PlayerId == bandit.Id && m.NodeIds.Contains(step1Node)))
            {
                Require(f.Sink.Pushes.OfType<HeroSkillMoveEffectS2C>().Any(e => e.PlayerId == bandit.Id),
                    "Bandit passing player with gold should push HeroSkillMoveEffectS2C.");
                Require(f.Player.Hero.Gold == 6, $"Bandit passing player should steal 4 gold (10 -> {f.Player.Hero.Gold}).");
            }
            // 等待 10 步动画延迟 + ExecuteNextMonsterTurnAsync(最大约 10*360+350 = 3950ms) 完成清队，避免超过 3 秒超时
            await Task.Delay(4500);
            await Until(() => !Get<bool>(f.Game, "_inMonsterPhase"), "Bandit non-combat move did not advance monster phase.");
        }

        // 2) 玩家主动挑战大盗(1070) 且大盗未倒地时，大盗依然正常进入被动反击阶段 (FightBack = true)
        using (var f = new Fixture())
        {
            f.Game.Room.MapId = 82016;
            f.Game.Room.Difficulty = 3;
            f.Game.Room.MapDifficultyId = 820163;
            f.Player.Hero.NodeId = 17;
            f.Player.Hero.Hp = 10;
            f.Player.Hero.MaxHp = 10;

            var bandit = SpawnMonsterForTest(f.Game, 1070, 17);
            bandit.Hero.Hp = 16;
            bandit.Hero.MaxHp = 16;
            Invoke(f.Game, "InitLibrary82016MonsterSpawnStateLocked", bandit, false);

            await Call(f.Game, "StartFightLockedAsync", f.Player, bandit, false, true, 0);
            object battle = Get<object>(f.Game, "_battle");
            Require(battle != null, "Challenging bandit 1070 should start battle.");
            Set(battle, "PendingDamage", 3);
            Set(battle, "PendingNeedFightBack", true);
            await Call(f.Game, "FinalizeSingleStrikeAndNextAsync");

            await Until(() =>
            {
                var curBattle = Get<object>(f.Game, "_battle");
                return curBattle != null && Get<bool>(curBattle, "IsFightBackPhase");
            }, "Challenged bandit 1070 did not enter FightBack phase.");

            Require(f.Sink.Pushes.OfType<BattleS2C>().Any(b => b.Battle.FightBack && b.Battle.Attacker.PlayerId == bandit.Id),
                "Bandit 1070 must counterattack with FightBack=true when challenged by player.");
        }
    }

    private static async Task Library82016PlayerDeathTriggersSpawnEventNoStall()
    {
        // 1) 82016 怪物阶段玩家倒地使进度从 6 -> 7 触发 32123 刷怪事件，之后队列与轮次继续正常推进不卡死
        using (var f = new Fixture())
        {
            f.Game.Room.MapId = 82016;
            f.Game.Room.Difficulty = 3;
            f.Game.Room.MapDifficultyId = 820163;
            f.Game.Room.Round = 4;
            var libBoard = new BoardMap(_configs.GetMapTopology(82016));
            Set(f.Game, "_board", libBoard);
            await Call(f.Game, "InitPveMissionsAndMonstersLocked");
            await Call(f.Game, "InitHero307And308PassivesOnMatchStartLocked");

            // 再加一名存活 Bot 避免全队全灭，模拟主人(307)和队友(103)倒地推进进度 6->7 的场景
            var ally = Actor(2, 101, 5, false);
            ally.IsBot = true;
            // Keep a legal target alive during all four additional monster turns.
            ally.Hero.Hp = ally.Hero.MaxHp = 100;
            f.Game.Room.Players.Add(ally);

            f.Player.Hero.HeroId = 103;
            f.Player.Hero.Hp = 6;
            f.Player.Hero.MaxHp = 11;
            f.Player.Hero.NodeId = 5;

            f.Game.Room.GameProgress = 6;
            f.Game.Room.GameMaxProgress = 6;
            var triggered = Get<HashSet<int>>(f.Game, "_triggeredProgressEvents");
            triggered.Add(32122);

            var teapot = f.Game.Room.Monsters.First(m => m.Hero != null && m.Hero.Hp > 0);
            int monsterCountBefore = f.Game.Room.Monsters.Count;
            Set(f.Game, "_inMonsterPhase", true);
            Set(f.Game, "_monsterTurnQueue", new Queue<long>());
            await Call(f.Game, "StartFightLockedAsync", teapot, f.Player, false, false, 0);

            object battle = Get<object>(f.Game, "_battle");
            Set(battle, "PendingDamage", 6);
            Set(battle, "PendingNeedFightBack", false);
            await Call(f.Game, "FinalizeSingleStrikeAndNextAsync");

            Require(f.Player.Hero.Hp == 0, "Target player should be defeated by the lethal strike.");
            Require(Get<object>(f.Game, "_battle") == null, "_battle must be cleared after lethal strike and progress event.");
            Require(f.Game.Room.GameProgress == 7, $"Expected GameProgress=7, got {f.Game.Room.GameProgress}.");
            Require(f.Sink.Pushes.OfType<GameProgressChangeS2C>().Any(p => p.Progress == 7), "Expected GameProgressChangeS2C(7).");
            Require(f.Sink.Pushes.OfType<MapEventS2C>().Any(e => e.EventId == 32123), "Expected MapEventS2C(32123).");

            var refreshedCfgIds = f.Sink.Pushes.OfType<MonsterRefreshS2C>().Select(m => m.Monster.Hero.HeroId).ToList();
            foreach (int expectedCfgId in new[] { 1068, 1076, 1070, 1022 })
            {
                Require(refreshedCfgIds.Contains(expectedCfgId), $"Event 32123 must push MonsterRefreshS2C for {expectedCfgId}.");
            }
            Require(f.Sink.Pushes.OfType<DelayProgressMapEventS2C>().Any(), "Event 32123 must push DelayProgressMapEventS2C.");
            Require(f.Game.Room.Monsters.Count == monsterCountBefore + 4, "Event 32123 must spawn 4 monsters.");

            // 验证紧接着不会卡在 Round 4：队列消费完毕后应能顺利进入 Round 5 且下发行动通知
            // Verify that the late group actually acts, not just that the board refreshed.
            var arrivals = f.Game.Room.Monsters.Skip(monsterCountBefore).ToArray();
            var expectedTurns = new[] { 1068, 1076, 1070, 1022 }
                .Select(kind => arrivals.Single(m => m.Hero.HeroId == kind).Id).ToArray();
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            while (Get<bool>(f.Game, "_inMonsterPhase") || f.Game.Room.Round < 5)
                await Task.Delay(20, deadline.Token);
            var acted = f.Sink.Pushes.OfType<ActionStartNotifyS2C>()
                .Where(a => expectedTurns.Contains(a.PlayerId)).Select(a => a.PlayerId).ToArray();
            Require(acted.SequenceEqual(expectedTurns), "Event 32123 must act once each in order before Round 5.");
            await Until(() => f.Sink.Pushes.OfType<RoundStartS2C>().Any(r => r.Round == 5),
                "RoundStartS2C(5) was not pushed after event 32123.");
        }

        // 2) 边界情况：玩家倒地使进度达到 limit 时立即判负结束，不残留 _battle 也不推进后续回合
        using (var f = new Fixture())
        {
            f.Game.Room.MapId = 82016;
            f.Game.Room.Difficulty = 3;
            f.Game.Room.MapDifficultyId = 820163;
            f.Game.Room.Round = 9;
            await Call(f.Game, "InitPveMissionsAndMonstersLocked");
            int limit = Get<int>(f.Game, "_pveProgressLimit");
            f.Game.Room.GameProgress = limit - 1;
            f.Game.Room.GameMaxProgress = limit - 1;
            f.Player.Hero.Hp = 3;
            f.Player.Hero.MaxHp = 10;

            var mon = f.Game.Room.Monsters.First(m => m.Hero != null && m.Hero.Hp > 0);
            Set(f.Game, "_inMonsterPhase", true);
            Set(f.Game, "_monsterTurnQueue", new Queue<long>());
            await Call(f.Game, "StartFightLockedAsync", mon, f.Player, false, false, 0);

            object battle = Get<object>(f.Game, "_battle");
            Set(battle, "PendingDamage", 3);
            Set(battle, "PendingNeedFightBack", false);
            await Call(f.Game, "FinalizeSingleStrikeAndNextAsync");

            Require(Get<object>(f.Game, "_battle") == null, "_battle must be cleared when defeat reaches progress limit.");
            Require(f.Game.Room.State != Room.Types.State.Running, "Room must leave Running state immediately when progress hits limit.");
            Require(f.Game.Room.Round == 9, $"Defeat game must stop at Round 9, got {f.Game.Room.Round}.");
        }
    }

    private static async Task<bool> CallBool(object target, string name, params object[] args)
    {
        var method = target.GetType().GetMethod(name, PrivateInstance | BindingFlags.Static)
            ?? throw new MissingMethodException(target.GetType().Name, name);
        return await (Task<bool>)method.Invoke(target, args)!;
    }

    private static Player SpawnMonsterForTest(GameRoom game, int monsterCfgId, int nodeId)
    {
        var mon = new Player
        {
            Id = 250000 + Random.Shared.Next(1, 9000),
            Nick = $"Mon{monsterCfgId}",
            IsBot = true,
            Hero = new Hero
            {
                HeroId = monsterCfgId,
                Hp = 12,
                MaxHp = 12,
                Attack = 2,
                Defense = 1,
                NodeId = nodeId,
                TeamId = 2,
                CanCounter = true,
                MonsterType = Hero.Types.MonsterType.PveMonster
            }
        };
        game.Room.Monsters.Add(mon);
        return mon;
    }

    private static object Invoke(object target, string name, params object[] args)
    {
        var method = target.GetType().GetMethod(name, PrivateInstance | BindingFlags.Static)
            ?? throw new MissingMethodException(target.GetType().Name, name);
        return method.Invoke(method.IsStatic ? null : target, args);
    }

    private static async Task Until(Func<bool> condition, string message)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        while (!condition())
        {
            if (deadline.IsCancellationRequested) throw new InvalidOperationException(message);
            await Task.Delay(20);
        }
    }
}
