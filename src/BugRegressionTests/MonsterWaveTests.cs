using OfflineServer.Data;
using OfflineServer.Game;
using OfflineServer.Protocol;
using party.model;
using party.protocol;

internal static partial class Program
{
    private static async Task MonsterWaveTest(string name)
    {
        using var f = new Fixture();
        var g = f.Game;
        var room = g.Room;
        var p = f.Player;
        void Init(int map, int variation = 0, int difficulty = 3, int? occupied = null)
        {
            room.MapId = map;
            room.MapDifficultyId = variation != 0 ? variation : map;
            room.Difficulty = difficulty;
            var board = new BoardMap(_configs.GetMapTopology(map));
            Set(g, "_board", board);
            p.Hero.NodeId = occupied ?? board.BornNodes.First().Id;
            Invoke(g, "InitPveMissionsAndMonstersLocked");
        }
        Task Advance(int delta) => Call(g, "AdvancePveProgressLockedAsync", delta);
        int Count(int id) => room.Monsters.Count(m => m.Hero.HeroId == id);
        void Positions(params (int Id, int Tile)[] expected)
        {
            var actual = room.Monsters.TakeLast(expected.Length).Select(m => (m.Hero.HeroId, m.Hero.NodeId));
            Require(actual.SequenceEqual(expected), "Unexpected wave " + string.Join(", ", actual));
        }
        async Task Summon(int casterId, int allyId)
        {
            var caster = room.Monsters.First(m => m.Hero.HeroId == casterId);
            int before = Count(allyId);
            Set(g, "_inMonsterPhase", true);
            for (int i = 0; i < 4; i++)
            {
                await Call(g, "TryCastMonsterActiveSkillLockedAsync", caster);
                Require(Count(allyId) == before + (i < 3 ? 1 : 2), "Wrong summon cooldown at turn " + i);
            }
            Require(Get<Queue<long>>(g, "_monsterTurnQueue").Count == 2, "Summons missed their first turn");
            Require(p.Hero.Hp == 10, "Summon cast dealt unrelated damage");
        }
        switch (name)
        {
            case "PiratePositions":
            case "SpiritPositions":
            {
                bool pirate = name == "PiratePositions";
                var used = new HashSet<int>();
                for (int i = 0; i < 20; i++)
                {
                    Init(pirate ? 82007 : 82008, occupied: pirate ? 27 : 38);
                    var board = Get<BoardMap>(g, "_board");
                    var fixedTiles = pirate ? new[] { 27 } : new[] { 8, 32, 48 };
                    if (pirate)
                    {
                        Require(board.GetNode(27).LandType == (int)LandType.Relic, "Not a relic tile");
                    }
                    else
                    {
                        Positions((1007, 8), (1007, 32), (1011, 48));
                    }
                    await Advance(2);
                    Require(Count(pirate ? 1004 : 1011) == 1, "Boss count");
                    if (pirate) Positions((1004, 27));
                    var random = (pirate ? room.Monsters.Take(4) : room.Monsters.Skip(3)).ToArray();
                    Require(random.Length == (pirate ? 4 : 3) && random.Select(x => x.Hero.NodeId).Distinct().Count() == random.Length,
                        "Random wave repeated a tile");
                    foreach (var unit in random)
                    {
                        int id = unit.Hero.NodeId;
                        Require(id != p.Hero.NodeId && board.GetNode(id).LandType != (int)LandType.Born &&
                            (pirate || !fixedTiles.Contains(id)), "Random wave overlapped occupied tile");
                        used.Add(id);
                    }
                }
                Require(used.Any(id => Get<BoardMap>(g, "_board").GetNode(id).LandType is not
                    ((int)LandType.Monster) and not ((int)LandType.MonsterPursuit)), "Ordinary tiles never selected");
                break;
            }
            case "SpiritLinks":
            {
                Init(82008);
                var festivalBoss = room.Monsters.Single(x => x.Hero.HeroId == 1011);
                Require(!Get<bool>(g, "_bossAwakened"), "Boss awake at start");
                await Advance(5);
                Require(Get<bool>(g, "_bossAwakened"), "Boss stayed asleep");
                var sword = room.Monsters.Single(x => x.Hero.HeroId == 1009);
                var spear = room.Monsters.Single(x => x.Hero.HeroId == 1010);
                Require(B(sword).Contains(10091101) && B(sword).Contains(10091201) && B(spear).Contains(10101101)
                    && B(room.Monsters.Single(x => x.Hero.HeroId == 1008)).Contains(10081101), "Missing spawn passives");
                Require(festivalBoss.Hero.Attack == 7 && festivalBoss.Hero.Defense == 4, "Wave six aura");
                var extra = (Player)Invoke(g, "CreateMonsterActor", 1010, 35);
                room.Monsters.Add(extra);
                await Call(g, "PublishMonsterSpawnLockedAsync", extra);
                Require(festivalBoss.Hero.Attack == 9 && B(festivalBoss).Count(id => id == 10101102) == 2, "Stacked halberds");
                Require(extra.Hero.Attack == 8 && extra.Hero.Defense == 9, "Late spawn growth");
                spear.Hero.Hp = 0;
                Invoke(g, "HandleHeroKilledLocked", p, spear, new List<HeroAttrEffect>());
                await Call(g, "OnMonsterKilledInPveLockedAsync", p, spear);
                Require(festivalBoss.Hero.Hp == 216 && festivalBoss.Hero.Attack == 7 && B(festivalBoss).Count(id => id == 10101102) == 1,
                    "One defeat must remove exactly one link and 24 HP");
                break;
            }
            case "SpiritAbsorb":
            {
                Init(82008);
                await Advance(5);
                var festivalBoss = room.Monsters.Single(x => x.Hero.HeroId == 1011);
                var spear = room.Monsters.Single(x => x.Hero.HeroId == 1010);
                spear.Hero.Hp = 0;
                await Call(g, "OnMonsterKilledInPveLockedAsync", p, spear);
                festivalBoss.Hero.Hp = 133;
                Require(festivalBoss.Hero.Attack == 5 && festivalBoss.Hero.Defense == 4, "Before absorption");
                int start = f.Sink.Pushes.Length;
                await Advance(4);
                var hp = f.Sink.Pushes.Skip(start).OfType<UpdateHeroAttrS2C>().SelectMany(x => x.EffectDatas)
                    .Where(e => e.PlayerId == festivalBoss.Id && e.Hp != null).Select(e => e.Hp.CurrHp);
                Require(hp.SequenceEqual(new[] { 109, 145 }), "Recorded round ten HP sequence");
                Require(room.Monsters.Where(x => x.Hero.HeroId is 1009 or 1010).All(x => x.Hero.Hp == 0), "Spirit still alive");
                Require(festivalBoss.Hero.Hp == 145 && festivalBoss.Hero.Attack == 8 && festivalBoss.Hero.Defense == 5 &&
                    !B(festivalBoss).Contains(10091102), "Wrong round ten boss stats");
                var red = (Player)Invoke(g, "CreateMonsterActor", 1008, 1);
                Require(red.Hero.Attack == 9 && red.Hero.Defense == 9, "Late red spirit growth");
                await Call(g, "RunWaveEventLockedAsync", 32026);
                Require(festivalBoss.Hero.Hp == 145 && festivalBoss.Hero.Attack == 8, "Event applied twice");
                break;
            }
            case "SpiritExtreme":
            {
                Init(82008, difficulty: 4);
                await Advance(5);
                var festivalBoss = room.Monsters.Single(x => x.Hero.HeroId == 1011);
                var live = room.Monsters.Where(x => x.Hero.HeroId is 1009 or 1010).ToArray();
                int atk = festivalBoss.Hero.Attack, def = festivalBoss.Hero.Defense;
                festivalBoss.Hero.Hp = 120;
                await Advance(4);
                Require(live.Length == 3 && live.All(x => x.Hero.Hp > 0), "Extreme should keep spirits alive");
                Require(festivalBoss.Hero.Hp == 120 + live.Length * (festivalBoss.Hero.MaxHp * 5 / 100)
                    && festivalBoss.Hero.Attack == atk + 5 && festivalBoss.Hero.Defense == def + 5, "Extreme event parameters");
                break;
            }


            case "ExtremeStats":
            {
                Init(82008, difficulty: 4);
                Positions((1011, 48), (1007, 58), (1007, 32), (1007, 50), (1008, 8));
                Require(room.MapMissions.Count == 4 && Get<int>(g, "_pveProgressLimit") == 17, "Extreme objectives");
                foreach (var (config, blood, atk, def) in new[] { (1011,444,4,1), (1007,12,5,0), (1008,6,6,6),
                    (1009,33,5,2), (1010,15,9,10), (1041,66,8,5), (1042,44,11,11) })
                {
                    var unit = (Player)Invoke(g, "CreateMonsterActor", config, 0);
                    Require((unit.Hero.MaxHp, unit.Hero.Attack, unit.Hero.Defense) == (blood,atk,def), "Wrong base stats " + config);
                }
                await Advance(2);
                Positions((1007,25), (1008,15), (1009,1));
                await Advance(3);
                Positions((1007, 6), (1008, 34), (1009, 60), (1010, 55));
                await Advance(5);
                Positions((1009,55), (1010,60));
                await Advance(3);
                Positions((1009, 63), (1010, 52));
                Require(room.MonsterAtkAdd == 5 && room.MonsterDefAdd == 5, "Late growth");
                break;
            }
            case "ExtremeSoul":
            {
                foreach (bool swords in new[] { true, false })
                {
                    Init(82008, difficulty: 4);
                    p.Hero.Cards.Clear();
                    var owner = room.Monsters.Single(x => x.Hero.HeroId == 1011);
                    foreach (int cfg in swords ? new[] {1009,1009,1010} : new[] {1010,1010,1009})
                    {
                        var m = (Player)Invoke(g, "CreateMonsterActor", cfg, 4);
                        room.Monsters.Add(m);
                        await Call(g, "PublishMonsterSpawnLockedAsync", m);
                        m.Hero.Hp = 0;
                        Invoke(g, "HandleHeroKilledLocked", p, m, new List<HeroAttrEffect>());
                        await Call(g, "OnMonsterKilledInPveLockedAsync", p, m);
                    }
                    Require(Cards(p).Count(i => i == 21017) == 3 && Count(1041) + Count(1042) == 0, "Reward once per kill");
                    Require(Buff(owner, 10111202) == (swords ? 14 : 25), "Three spirit slots");
                    await Call(g, "FestivalRoundStartLockedAsync");
                    var advanced = room.Monsters.Last();
                    Require(advanced.Hero.HeroId == (swords ? 1041 : 1042) && Buff(owner,10111202) == 0, "Majority and reset");
                    int before = owner.Hero.Hp;
                    advanced.Hero.Hp = 0;
                    await Call(g, "OnMonsterKilledInPveLockedAsync", p, advanced);
                    Require(owner.Hero.Hp == before - 44 && Cards(p).Count(i => i == 21017) == 3, "Advanced spirit death");
                }
                break;
            }
            case "ExtremeMission":
            {
                Init(82008, difficulty: 4);
                var ally = Add(f, 102, 48);
                ally.IsBot = true;
                await Advance(5);
                foreach (var m in room.Monsters.Where(x => x.Hero.HeroId == 1009).ToList())
                {
                    m.Hero.Hp = 0;
                    await Call(g, "OnMonsterKilledInPveLockedAsync", p, m);
                }
                Require(Cards(p).Count(i => i == 21017) == 2 && !Cards(ally).Contains(21017), "Personal reward");
                int oldRound = room.Round;
                await Call(g, "BeginNextRoundLockedAsync");
                Require(room.Round == oldRound && Get<int>(g, "_roundMissionRelicTier") == 2, "Reward selection");
                Require(Cards(p).Count(i => i == 21017) == 3 && Cards(ally).Contains(21017), "Team reward");
                p.Hero.ReRollNum = 1;
                await g.HandleSelectRelicAsync(1, new SelectRelicC2S { IsReroll = true }, p.Id);
                Require(room.Round == oldRound && Get<int>(g, "_roundMissionRelicTier") == 2, "Reroll kept reward tier");
                await g.HandleSelectRelicAsync(2, new SelectRelicC2S { Idx = 0 }, p.Id);
                Require(room.Round == oldRound + 1 && Get<int>(g, "_roundMissionRelicTier") == 0, "Resume after reward");
                foreach (int cfg in new[] { 1010,1009,1010,1042 })
                {
                    var victim = (Player)Invoke(g, "CreateMonsterActor", cfg, 10);
                    room.Monsters.Add(victim);
                    victim.Hero.Hp = 0;
                    await Call(g, "OnMonsterKilledInPveLockedAsync", p, victim);
                }
                int previous = room.GameProgress;
                await Call(g, "BeginNextRoundLockedAsync");
                Require(Get<int>(g, "_roundMissionRelicTier") == 2, "Elite mission");
                await g.HandleSelectRelicAsync(3, new SelectRelicC2S { Idx = 0 }, p.Id);
                Require(Get<int>(g, "_roundMissionRelicTier") == 3 && room.GameProgress == previous - 1,
                    "Five mixed kills reduce progress exactly once, before advancing");
                await g.HandleSelectRelicAsync(4, new SelectRelicC2S { Idx = 0 }, p.Id);
                Require(room.Round == oldRound + 2 && Get<int>(g, "_roundMissionRelicTier") == 0, "Two rewards, one round");
                break;
            }
            case "ExtremeBlue":
            {
                Init(82008, difficulty: 4);
                var target = room.Monsters.Single(x => x.Hero.HeroId == 1008);
                Card(f, p, 21017);
                await g.HandleUseEffectCardAsync(1, new UseEffectCardC2S { CardId = 21017, TargetIds = {target.Id}, UseSelectCardIndex = 1 }, p.Id);
                var strike = f.Sink.Pushes.OfType<BattleS2C>().Last().Battle;
                Require(strike.Attacker.InitAtk == 3 && target.Hero.Attack == 6 && target.Hero.Defense == 6, "Monster strikes with -3");
                await Call(g, "StartFightLockedAsync", p, target, true, false, 0);
                Require(f.Sink.Pushes.OfType<BattleS2C>().Last().Battle.Defender.InitDef == 3, "Counter with -3 defense");
                Invoke(g, "EndFestivalBattle", p, target, new List<HeroAttrEffect>());
                Require(Get<long>(g, "_blueSoulAttacker") == 0 && !Cards(p).Contains(21017), "Challenge ended");
                break;
            }
            case "ExtremeRed":
            {
                Init(82008, difficulty: 4);
                var target = room.Monsters.Single(x => x.Hero.HeroId == 1011);
                p.Hero.NodeId = 0;
                Card(f, p, 21017);
                var req = new UseEffectCardC2S { CardId = 21017, TargetIds = {target.Id}, UseSelectCardIndex = 2 };
                await g.HandleUseEffectCardAsync(1, req, p.Id);
                Require(Cards(p).Contains(21017) && p.Hero.Hp == 10, "Range check before consumption");
                p.Hero.NodeId = 49;
                Seed(f, 10081102, 1);
                Seed(f, 10091202, 1);
                await g.HandleUseEffectCardAsync(2, req, p.Id);
                Require(p.Hero.Hp == 9 && target.Hero.Hp == 435 && !Cards(p).Contains(21017) &&
                    !B(p).Contains(10081102) && !B(p).Contains(10091202), "Red deals 3x3, removes both statuses");
                break;
            }
            case "ExtremeElite":
            {
                Init(82008, difficulty: 4);
                var owner = room.Monsters.Single(x => x.Hero.HeroId == 1011);
                owner.Hero.Hp = 300;
                var war = (Player)Invoke(g, "CreateMonsterActor", 1041, 1);
                var poison = (Player)Invoke(g, "CreateMonsterActor", 1042, 2);
                room.Monsters.Add(war);
                room.Monsters.Add(poison);
                p.Hero.NodeId = 1;
                await Call(g, "FestivalRoundStartLockedAsync");
                Require(Buff(p, 10081102) == 0, "Poison aura should wait for 1042 own turn start");
                await Call(g, "StartMapMonsterAsync", poison);
                Require(Buff(p, 10081102) == 1, "Poison aura");
                var fx = new List<HeroAttrEffect>();
                Invoke(g,"PutHeroStatus",war,10410101,104101,4,0,fx,buff_source.Types.source.Skill);
                await Call(g, "TryCastMonsterActiveSkillLockedAsync", war);
                Require(owner.Hero.Hp == 344 && Buff(p,10091202) == 1, "Heal boss, not elite");
                await Call(g, "TryCastMonsterActiveSkillLockedAsync", poison);
                Require(p.Hero.Hp == 7, "Highest HP target and poison follow-up");
                Require(Buff(war,10410101) == 5, "Healing threshold does not consume the curse");
                Invoke(g, "EndFestivalBattle", war, p, fx);
                Require(Buff(war,10410101) == 4, "One stack lost on battle end");
                await Call(g, "StartFightLockedAsync", p, war, false, true, 0);
                Require(f.Sink.Pushes.OfType<BattleS2C>().Last().Battle.Defender.InitDef == 8, "Challenged elite defense");
                break;
            }
            case "SpiritSkill":
            {
                Init(82008);
                await Advance(2);
                var caster = room.Monsters.Single(m => m.Hero.HeroId == 1011);
                for (int i = 0; i < 4; i++)
                {
                    await Call(g, "TryCastMonsterActiveSkillLockedAsync", caster);
                    Require(Count(1009) + Count(1010) == (i < 3 ? 1 : 2), "Spirit cooldown");
                }
                Require(f.Sink.Pushes.OfType<UseEffectCardS2C>().Count(x => x.SkillId == 101102) == 2,
                    "Difficulty skill ID missing");
                break;
            }
            case "SpawnDirection":
            {
                Init(82008);
                var board = Get<BoardMap>(g, "_board");
                foreach (var m in room.Monsters)
                {
                    int tile = m.Hero.NodeId;
                    var exits = board.GetNode(tile).NeighborLandIds;
                    Require(m.Hero.BackNodeId == -1 && exits.Contains(m.Hero.FrontNodeIds.Single()), "Invalid new monster direction");
                    foreach (int next in exits)
                        Require(board.PickStepToward(tile, m.Hero.BackNodeId, next) == next, "First step blocked");
                }
                break;
            }
            case "BoardIsolation":
            {
                var topo = _configs.GetMapTopology(82017);
                var board = new BoardMap(topo);
                int original = board.GetNode(3).LandType;
                board.GetNode(3).LandType = (int)LandType.Monster;
                Require(new BoardMap(topo).GetNode(3).LandType == original && original != (int)LandType.Monster,
                    "Changed terrain leaked into next room");
                break;
            }
            case "LibraryTerrain":
            {
                Init(82016);
                var board = Get<BoardMap>(g, "_board");
                Require(board.GetNode(39).LandType == (int)LandType.MoveAgain && board.GetNode(40).LandType == (int)LandType.Monster,
                    "Outdated library terrain");
                await Advance(3);
                Positions((1070, 17), (1069, 39), (1069, 37), (1069, 1));
                break;
            }
            case "BearAtZero":
            {
                Init(82017);
                await Advance(2);
                var bearCaster = room.Monsters.Single(m => m.Hero.HeroId == 1071);
                bearCaster.Hero.NodeId = 1;
                p.Hero.NodeId = 2;
                await Call(g, "TryCastMonsterActiveSkillLockedAsync", bearCaster);
                Positions((1073, 0));
                break;
            }
            case "NoFreeTile":
            {
                Init(82007);
                var board = Get<BoardMap>(g, "_board");
                foreach (var node in board.Nodes.Values) node.LandType = (int)LandType.Born;
                int prior = room.Monsters.Count;
                await Call(g, "SpawnMonstersBatchLockedAsync", new List<(int,int)> { (1002, 2) }, "test");
                Require(room.Monsters.Count == prior, "Placed a random monster on a forbidden tile");
                break;
            }
            case "LibraryOrder":
                Init(82016);
                await Advance(6);
                var ordered = (List<Player>)Invoke(g, "GetLibrary82016MonsterTurnOrderLocked");
                var weights = ordered.Select(m => m.Hero.ActionWeight).ToArray();
                Require(weights.SequenceEqual(new[] { 10, 10, 20, 20, 30, 30, 40, 40, 40, 50, 50, 50, 60 }), "Wrong library order");
                break;
            case "BossGold":
                Init(82007);
                await Advance(2);
                var boss = room.Monsters.Single(m => m.Hero.HeroId == 1004);
                Require(boss.Hero.Gold == 0 && boss.Hero.BeBornNodeId == -1 && boss.Hero.NodeId == 27, "Boss spawn fields");
                boss.Hero.Hp = 0;
                Require((int)Invoke(g, "HandleHeroKilledLocked", p, boss, new List<HeroAttrEffect>()) == 0 && p.Hero.Gold == 0,
                    "Phantom gold awarded");
                break;
            case "GardenWaves":
                Init(82017);
                Require(room.Monsters.Count == 4, "Opening count");
                Positions((1074, 35), (1074, 11), (1074, 21), (1072, 25));
                await Advance(2);
                Positions((1071, 4), (1073, 38), (1074, 52));
                await Advance(4);
                Positions((1075, 31), (1073, 15), (1072, 23));
                await Advance(3);
                Positions((1072, 37), (1075, 9), (1072, 19), (1073, 27));
                Require(room.Monsters.Count == 14 && room.Monsters.Select(x => x.Id).Distinct().Count() == 14 &&
                    Count(1003) == 0 && room.MonsterAtkAdd == 2 && room.MonsterDefAdd == 2, "Missing wave or extra boss");
                Require(room.Monsters.Last().Hero.Attack == room.Monsters.First(m => m.Hero.HeroId == 1073).Hero.Attack,
                    "New arrivals lost earlier bonuses");
                Require(f.Sink.Pushes.OfType<MonsterRefreshS2C>().Count() == 10, "Incorrect refresh count");
                break;
            case "GardenRewind":
                Init(82017);
                await Advance(6);
                await Call(g, "ApplyMissionProgressLockedAsync", 321230);
                Require(room.GameProgress == 6 && room.GameMaxProgress == 7, "Mission rewind");
                await Advance(1);
                Require(room.Monsters.Count == 10 && room.MonsterAtkAdd == 1, "Repeated event after rewind");
                break;
            case "GardenMission":
                Init(82017);
                Require(room.MapMissions.Count == 4, "Opening missions");
                foreach (var m in room.Monsters.Where(x => x.Hero.HeroId == 1074).ToArray())
                {
                    m.Hero.Hp = 0;
                    await Call(g, "OnMonsterKilledInPveLockedAsync", p, m);
                }
                Require(room.MapMissions.Any(x => x.MissionId == 321210 && x.MissionState == MapMission.Types.State.Accept &&
                    x.Targets.All(t => t.TargetNum == 0)) && room.GameProgress == 1 && Count(1071) == 0, "Early boss from task reward");
                await Call(g, "OfferRoundMissionRewardsLockedAsync");
                Require(room.MapMissions.Any(x => x.MissionId == 321210 && x.MissionState == MapMission.Types.State.Complete)
                    && Count(1071) == 0, "Mission did not settle or spawned a boss");
                break;
            case "GardenDeath":
                Init(82017);
                await Advance(1);
                room.Players.Add(Actor(2, 102, 6, false));
                p.Hero.Hp = 0;
                Invoke(g, "HandleHeroKilledLocked", room.Monsters[0], p, new List<HeroAttrEffect>());
                await Call(g, "CheckVictoryLockedAsync");
                await Call(g, "CheckVictoryLockedAsync");
                Require(room.GameProgress == 3 && Count(1071) == 1, "Death wave skipped or doubled");
                break;
            case "GardenSummon":
                Init(82017);
                await Advance(2);
                await Summon(1071, 1073);
                break;
            case "EventAtCapacity":
                Init(82017);
                await Advance(6);
                await Call(g, "SpawnMonstersBatchLockedAsync", new List<(int, int)> { (1001, 2) }, "test");
                Require(Count(1001) == 2 && room.Monsters.Count == 12, "Random map event truncated after eight units");
                break;
            case "GardenQueue":
                Init(82017);
                await Advance(6);
                await Call(g, "StartMonsterPhaseLockedAsync");
                var queue = Get<Queue<long>>(g, "_monsterTurnQueue");
                Require(queue.Count == 10, "Queue cut off after fifth monster");
                Require(queue.Last() == room.Monsters.Single(m => m.Hero.HeroId == 1071).Id, "Garden boss went first");
                break;
            case "LibraryWaves":
                Init(82016);
                await Advance(9);
                Require(room.Monsters.Count == 16 && room.MonsterAtkAdd == 2 && room.MonsterDefAdd == 2, "Library used generic waves");
                Positions((1068, 29), (1076, 7), (1076, 16));
                Require(f.Sink.Pushes.OfType<DelayProgressMapEventS2C>().Count() == 3, "Library delay messages");
                break;
            case "LibraryOccupied":
                Init(82016);
                p.Hero.NodeId = 17;
                await Advance(3);
                Positions((1070, 17), (1069, 39), (1069, 37), (1069, 1));
                break;
            case "PirateWaves":
                Init(82007);
                Require(Count(1002) == 4 && room.Monsters.Count == 4, "Wrong shark wave");
                await Advance(8);
                Require(Count(1004) == 1 && Count(1005) == 2 && room.Monsters.Count == 7 &&
                    room.Monsters.Single(x => x.Hero.HeroId == 1004).Hero.NodeId == 27, "Wrong pirate boss");
                Require(f.Sink.Pushes.OfType<MapEventS2C>().Select(x => x.EventId).SequenceEqual(new[] { 32007, 32008, 32009 }),
                    "Unsorted progress events");
                break;
            case "PirateSummon":
                Init(82007);
                await Advance(4);
                await Summon(1005, 1002);
                break;
            case "GhostWaves":
                Init(82008);
                Require(Count(1011) == 1 && Count(1007) == 2, "Boss ID interpreted as count");
                Positions((1007, 8), (1007, 32), (1011, 48));
                await Advance(5);
                Positions((1009, 55), (1010, 60));
                await Advance(4);
                Require(room.Monsters.Count == 8, "Absorption created new spirits");
                break;
            case "FestivalWaves":
                Init(82010);
                Positions((1015, 51), (1016, 33), (1016, 24), (1016, 42));
                await Advance(2);
                Positions((1013, 33), (1014, 42));
                Require(room.Monsters.Count == 6, "Missing command platform");
                break;
            case "AcademyDirector":
            case "AcademySafety":
                bool director = name == "AcademyDirector";
                Init(82012, director ? 8201201 : 8201202);
                Require(Count(1020) == 1 && room.Monsters[0].Hero.NodeId == 0, "Academy start tile 0");
                var soldier = room.Monsters[0];
                soldier.Hero.Hp = 0;
                await Call(g, "OnMonsterKilledInPveLockedAsync", p, soldier);
                Require(Count(director ? 1019 : 1018) == 0, "Mission boss appeared during movement");
                int initialGold = p.Hero.Gold, initialCards = p.Hero.Cards.Count;
                await Call(g, "OfferRoundMissionRewardsLockedAsync");
                Require(p.Hero.Gold == initialGold + 6 && p.Hero.Cards.Count == initialCards + (director ? 0 : 1),
                    "Incorrect academy gold or route card");
                Require(Count(director ? 1019 : 1018) == 1 && room.GameProgress == 1, "Missing mission boss");
                if (!director) Require(p.Hero.Cards.Any(x => x.CardId == 21010), "Missing safety card");
                break;
            case "LobsterWave":
                Init(82013);
                Require(Count(1028) == 4 && Count(1031) == 1 && Count(1032) == 1 && room.Monsters.Count == 6, "Wrong lobster wave");
                break;
            case "SportsBoss":
                Init(83003, 8300301);
                Require(Count(1065) == 1 && Count(1061) == 1 && Count(1062) == 3 && Count(1003) == 0, "Extra boss from substring");
                break;
            case "SceneRoutes":
            {
                foreach (var (map,first,second,extra) in new[]{ (82012,8201201,8201202,0), (83001,8300101,8300102,3005), (83002,8300201,8300202,3006) })
                {
                    Init(map,first);
                    Invoke(g,"PickRoomWaveRoute");
                    int route = room.MapDifficultyId;
                    Require(route == first || route == second, "Unknown branch");
                    Invoke(g,"InitPveMissionsAndMonstersLocked");
                    Require(room.MapDifficultyId == route && room.MapEventIds.SequenceEqual(
                        _configs.GetMapDifficultyItem(map,route,room.Difficulty).ProgressEvents),"Lost branch after initialization");
                    if (extra == 0) continue;
                    Init(map,first);
                    room.RoomTerms.Clear();
                    room.RoomTerms.Add(map==83001 ? 60103 : 60108);
                    Invoke(g,"AddTermSpawns");
                    await Advance(4);
                    Require(Count(extra)==1 && room.Monsters.Single(m=>m.Hero.HeroId==extra).Hero.MonsterType==Hero.Types.MonsterType.PveEliteMonster,
                        "Event companion substituted for a boss");
                    room.RoomTerms.Clear();
                }
                break;
            }
            case "AllMaps":
            {
                int tested = 0;
                var openings = new Dictionary<int,int[]> {
                    [82007]=new[]{4,4,4,4,5}, [82008]=new[]{3,3,3,3,5}, [82010]=new[]{4,4,4,4,6},
                    [8201201]=new[]{4,4,4,4,5}, [8201202]=new[]{3,3,3,3,5}, [82013]=new[]{6,6,6,6},
                    [82014]=new[]{5,5,5,5}, [82015]=new[]{4,4,4,4}, [82016]=new[]{5,5,5,5},
                    [82017]=new[]{4,4,4,4}, [8300101]=new[]{4,4,4,4}, [8300102]=new[]{4,4,4,4},
                    [8300201]=new[]{3,3,3,3}, [8300202]=new[]{3,3,3,3}, [8300301]=new[]{5,5,5,5}
                };
                foreach (var (key, expected) in openings)
                for (int difficulty = 0; difficulty < expected.Length; difficulty++)
                {
                    int map = key > 100000 ? key / 100 : key;
                    Init(map,key,difficulty);
                    var board = Get<BoardMap>(g, "_board");
                    Require(room.Monsters.Count == expected[difficulty], $"Opening {key}/{difficulty} got {room.Monsters.Count}");
                    await Advance(12);
                    Require(room.Monsters.Select(m => m.Id).Distinct().Count() == room.Monsters.Count, "Duplicate actor");
                    foreach (var m in room.Monsters)
                    {
                        var h = m.Hero;
                        var node = board.GetNode(h.NodeId);
                        Require(h.MaxHp > 0 && node != null && h.FrontNodeIds.Count != 0 &&
                            h.FrontNodeIds.All(i => node.NeighborLandIds.Contains(i)), $"Invalid spawn {map}/{difficulty}/{h.HeroId}");
                    }
                    Require(Count(1003) == 0, "Unexpected fallback boss");
                    tested++;
                }
                Require(tested == 65, "Coverage");
                break;
            }
            case "SceneTown":
                Init(82010, difficulty:4, occupied:33);
                Positions((1016,3),(1016,13),(1016,33),(1017,24),(1016,42),(1015,51));
                await Advance(12);
                Positions((1013,33),(1014,42),(1015,51),(1054,53),(1017,34),(1054,22),
                    (1015,41),(1054,26),(1017,9),(1015,6),(1054,8),(1017,11));
                Require(room.Monsters.Count == 18 && room.MonsterAtkAdd == 2, "Town count and growth");
                break;
            case "SceneSports":
            {
                Init(83001,8300101);
                await Advance(8);
                Positions((3002,23),(1022,35),(1040,31),(1040,15),(1022,20),(1021,4));
                Init(83001,8300102);
                await Advance(8);
                Positions((1022,35),(3001,12),(1021,10),(1021,26),(1021,24),(1022,11));
                Init(83002,8300201);
                await Advance(8);
                Positions((1028,33),(1028,37),(3003,2),(1029,30),(1002,24),(1002,8),(1029,18),(1025,4));
                Init(83002,8300202);
                await Advance(8);
                Positions((1002,20),(1002,12),(3004,16),(3051,22),(1002,10),(3051,26),(1002,6),(1025,35));
                Init(83003,8300301);
                await Advance(9);
                Positions((1061,15),(1062,20),(1062,27),(1065,0),(1062,6),(1064,4),
                    (1063,18),(1064,20),(1063,4),(1064,29),(1064,39));
                break;
            }
            case "BranchAlley":
            {
                Init(82014);
                Positions((1033,5),(1037,22),(1034,12),(1034,32),(1035,38));
                var scientist = room.Monsters.First();
                Require(Buff(scientist,10331101) == 3 && (int)Invoke(g,"LimitBranchDamage",scientist,100) == 0,"Initial immunity");
                foreach (int id in new[]{1037,1038,1039})
                {
                    var unit = room.Monsters.Single(m => m.Hero.HeroId == id);
                    unit.Hero.Hp = 0;
                    await Call(g,"OnMonsterKilledInPveLockedAsync",p,unit);
                    await Call(g,"OnMonsterKilledInPveLockedAsync",p,unit);
                    if (id == 1037) Positions((1036,5),(1035,35));
                    if (id == 1038) Positions((1035,35),(1036,30),(1036,14));
                    scientist.Hero.NodeId = 7;
                    await Call(g,"ReviveCreationAsync",scientist);
                    await Call(g,"ReviveCreationAsync",scientist);
                    if (id < 1039) Positions((id+1,7));
                }
                Require(Buff(scientist,10331101) == 0 && (int)Invoke(g,"LimitBranchDamage",scientist,12) == 12,"No permanent immunity");
                await Advance(9);
                Positions((1034,2),(1034,8),(1034,38),(1035,22),(1040,5),(1040,22),(1036,35),(1034,0),(1034,10));
                break;
            }
            case "AcademyPreview":
            {
                foreach (int route in new[] { 8201201, 8201202 })
                foreach (bool guard in new[] { true, false })
                {
                    room.Round = 1;
                    Init(82012, route, 4);
                    Require(room.DelayProgressMapEvent.Count == 0, "Election schedule leaked from last game");
                    var events = room.MapEventIds.ToArray();
                    void CheckCard(int id, IEnumerable<Player> wave, params int[] expected)
                    {
                        var actual = wave.Select(m => m.Hero.HeroId).OrderBy(x => x).ToArray();
                        Require(actual.SequenceEqual(expected.OrderBy(x => x)), $"Wrong wave {id}: {string.Join(",", actual)}");
                        var text = _configs.GetMapEventDesc(id);
                        foreach (var group in expected.GroupBy(x => x))
                        {
                            var nameInCard = group.Key switch
                            {
                                1018 => "安全官登场",
                                1019 => "大院长登场",
                                _ => $"{group.Count()}个{_configs.GetMonsterName(group.Key)}"
                            };
                            Require(text.Contains(nameInCard), $"Card {id} disagrees with roster: {text}");
                        }
                    }
                    CheckCard(32141, room.Monsters, 1021, 1022, 1023, 1023, 1023);
                    Require(room.Monsters.Select(m => m.Hero.NodeId).Distinct().Count() == 5, "Stacked opening monsters");
                    int begin = f.Sink.Pushes.Length;
                    await Advance(2);
                    CheckCard(32142, f.Sink.Pushes.Skip(begin).OfType<MonsterRefreshS2C>().Select(x => x.Monster), 1021, 1022);
                    await Advance(route == 8201201 ? 1 : 2);
                    int start = room.GameProgress;
                    room.Round = 4;
                    if (guard) room.Monsters.First(m => m.Hero.HeroId == 1022).Hero.Hp = 0;
                    int basis = guard ? 32151 : 32161;
                    int[] offsets = { 0, 3, 5, 8 };
                    int[][] roster = guard
                        ? new[] { new[] { 1018 }, new[] { 1021,1021 }, new[] { 1020,1022 }, new[] { 1020,1021 } }
                        : new[] { new[] { 1019 }, new[] { 1021,1022 }, new[] { 1022,1022,1023,1023 }, new[] { 1021,1022,1022 } };
                    int election = f.Sink.Pushes.Length;
                    await Call(g, "BranchRoundStartAsync");
                    await Call(g, "BranchRoundStartAsync");
                    var electionFrames = f.Sink.Pushes.Skip(election).ToArray();
                    int resultIndex = Array.FindIndex(electionFrames, x => x is S4ElectionResultS2C);
                    int waveIndex = Array.FindIndex(electionFrames, x => x is MapEventS2C m && m.EventId == basis);
                    Require(electionFrames.OfType<S4ElectionResultS2C>().Count() == 1 && resultIndex < waveIndex,
                        "Academy must show one election result before the winning branch");
                    var forecast = f.Sink.Pushes.Skip(election).OfType<DelayProgressMapEventS2C>().Single().DelayProgressMapEvent;
                    Require(forecast.Count == 3 && room.DelayProgressMapEvent.Count == 3 && !forecast.ContainsKey(basis),
                        "Election preview should include only future events");
                    for (int i = 0; i < offsets.Length; i++)
                    {
                        int id = basis + i, step = start + offsets[i];
                        Require(events.Contains(id) && (i == 0 || forecast[id] == step && room.DelayProgressMapEvent[id] == step),
                            $"Preview and room snapshot disagree on {id} at {step}");
                        int marker = election;
                        if (i > 0)
                        {
                            marker = f.Sink.Pushes.Length;
                            await Advance(step - room.GameProgress - 1);
                            Require(!f.Sink.Pushes.Skip(marker).OfType<MonsterRefreshS2C>().Any(), "Early reinforcement");
                            await Advance(1);
                        }
                        var pushed = f.Sink.Pushes.Skip(marker).ToArray();
                        Require(pushed.OfType<MapEventS2C>().Single().EventId == id && room.GameProgress == step, "Wrong preview event");
                        CheckCard(id, pushed.OfType<MonsterRefreshS2C>().Select(x => x.Monster), roster[i]);
                        var current = pushed.OfType<DelayProgressMapEventS2C>().Single().DelayProgressMapEvent;
                        Require(current.Count == 3 - i && room.DelayProgressMapEvent.Count == current.Count &&
                            current.All(kv => kv.Key > id && forecast[kv.Key] == kv.Value && room.DelayProgressMapEvent[kv.Key] == kv.Value),
                            "Consumed wave still forecast or snapshot differs");
                    }
                    int old = room.Monsters.Count;
                    room.GameProgress = start;
                    await Advance(8);
                    Require(room.Monsters.Count == old, "Rewinding duplicated the wave");
                }
                break;
            }

            case "BranchAcademy":
            {
                foreach (bool guardWins in new[]{true,false})
                {
                    Init(82012,8201201,4);
                    await Advance(2);
                    room.Round = 4;
                    if (guardWins) room.Monsters.First(m => m.Hero.HeroId == 1022).Hero.Hp = 0;
                    await Call(g,"BranchRoundStartAsync");
                    var head = room.Monsters.Last();
                    Require(head.Hero.HeroId == (guardWins ? 1018 : 1019),"Election winner");
                    int floor = guardWins ? 140 : 156;
                    head.Hero.Hp -= (int)Invoke(g,"LimitBranchDamage",head,999);
                    Require(head.Hero.Hp == floor, "Deputy threshold");
                    room.Round++;
                    await Call(g,"BranchRoundStartAsync");
                    await Call(g,"BranchRoundStartAsync");
                    Require(Count(guardWins ? 1077 : 1078) == 1 && (int)Invoke(g,"LimitBranchDamage",head,99)==99,"Deputy once");
                    int guards=Count(1021);
                    await Advance(3);
                    Require(Count(1021) == guards + (guardWins ? 2 : 1), "First election reinforcement");
                    await Advance(5);
                    Require(room.MonsterAtkAdd == 3 && Count(1018)+Count(1019)==1,"Only elected branch active");
                }
                break;
            }
            case "BranchDragon":
            {
                foreach (int allyId in new[]{2026,2027})
                {
                    Init(82013);
                    foreach (var m in room.Monsters.Where(m => m.Hero.HeroId is 1031 or 1032).ToArray())
                    {
                        m.Hero.Hp = 0;
                        await Call(g,"OnMonsterKilledInPveLockedAsync",p,m);
                    }
                    await Call(g,"BeginNextRoundLockedAsync");
                    Require(PendingCommand(g) == CmdIds.SelectRelicC2S && Get<int>(g,"_roundMissionRelicTier") == 2,
                        "Missing tier 2 reward before vote");
                    await g.HandleSelectRelicAsync(4, new SelectRelicC2S { Idx = 0 }, p.Id);
                    Require(PendingCommand(g)==5309 && room.VoteIds.Count==2,"Vote not offered");
                    var originalVote = f.Sink.Pushes.OfType<PredictActionS2C>().SelectMany(x => x.Actions)
                        .Last(x => x.Id == CmdIds.VoteC2S && x.PlayerId == p.Id);
                    await g.HandleBranchVoteAsync(900, p.Id, 0, true, originalVote.Sn + 1);
                    var retryVote = f.Sink.Pushes.OfType<PredictActionS2C>().Last().Actions.Single();
                    Require(retryVote.Equals(originalVote) && PendingCommand(g) == CmdIds.VoteC2S &&
                        f.Sink.Frames.Last().UpSn == 0, "Expired confirmation must restore the ballot");
                    await g.HandleBranchVoteAsync(1,p.Id,allyId,false);
                    await Call(g, "TryBotDecisionAsync", retryVote);
                    Require(room.CampId == allyId && !p.IsBot, "Auto-confirm must keep the highlighted option");
                    await g.HandleBranchVoteAsync(3,p.Id,0,true);
                    Require(PendingCommand(g) != CmdIds.SelectRelicC2S, "Duplicate vote reward");
                    var head = room.Monsters.Single(m=>m.Hero.HeroId is 1026 or 1027);
                    Require(room.CampId==allyId && head.Hero.NodeId==47 && head.Hero.HeroId != allyId - 1000 &&
                        room.Monsters.Single(m=>m.Hero.HeroId==allyId).Hero.NodeId==27,"Wrong camp");
                    int prior=room.Monsters.Count;
                    head.Hero.Hp = head.Hero.MaxHp/2+1;
                    await Call(g,"CheckDragonHealthAsync");
                    Require(room.Monsters.Count==prior,"Too early");
                    head.Hero.Hp--;
                    await Call(g,"CheckDragonHealthAsync");
                    await Call(g,"CheckDragonHealthAsync");
                    Require(room.Monsters.Count==prior+(allyId==2026?3:2),"HP wave skipped or doubled");
                }
                break;
            }
            case "BranchGarden":
            case "BranchPhoenix":
            {
                Init(82015);
                Positions((1044,28),(1043,20),(1043,19),(1043,23));
                var waiter=room.Monsters[0];
                waiter.Hero.Hp=0;
                await Call(g,"OnMonsterKilledInPveLockedAsync",p,waiter);
                await Call(g,"BeginNextRoundLockedAsync");
                Require(Cards(p).Contains(21020) && room.VoteIds.SequenceEqual(new[]{1046,1053}),"Garden vote");
                bool investigate=name=="BranchPhoenix";
                var originalVote = f.Sink.Pushes.OfType<PredictActionS2C>().SelectMany(x => x.Actions)
                    .Last(x => x.Id == CmdIds.VoteC2S && x.PlayerId == p.Id);
                await g.HandleBranchVoteAsync(900, p.Id, 0, true, originalVote.Sn + 1);
                var retryVote = f.Sink.Pushes.OfType<PredictActionS2C>().Last().Actions.Single();
                Require(retryVote.Equals(originalVote) && PendingCommand(g) == CmdIds.VoteC2S &&
                    f.Sink.Frames.Last().UpSn == 0, "Expired confirmation must restore the ballot");
                await g.HandleBranchVoteAsync(1,p.Id,investigate?1053:1046,false);
                await g.HandleBranchVoteAsync(2,p.Id,0,true);
                if (investigate)
                {
                    Require(Count(1053)==0 && room.CampId==0,"Investigation should not summon phoenix yet");
                    foreach(int tile in new[]{11,11,12})
                    {
                        p.Hero.NodeId=tile;
                        await Call(g,"CollectGardenEggAsync",p);
                    }
                    await Call(g,"OfferRoundMissionRewardsLockedAsync");
                    Positions((1053,23),(1046,28),(1043,31),(1043,32));
                    await Advance(7);
                    Require(Count(1053)==1 && Count(1047)==3 && Count(1046)==2,"Phoenix reinforcement");
                }
                else
                {
                    Positions((1046,23),(1043,16),(1043,15));
                    var peacock=room.Monsters.Single(m=>m.Hero.HeroId==1046);
                    peacock.Hero.Hp=0;
                    await Call(g,"OnMonsterKilledInPveLockedAsync",p,peacock);
                    await Call(g,"OfferRoundMissionRewardsLockedAsync");
                    Positions((1049,0),(1045,3));
                    await Advance(3);
                    Positions((1046,10),(1045,9));
                }
                break;
            }
            case "BranchDucks":
            {
                Init(82015);
                foreach(int node in new[]{11,12})
                {
                    p.Hero.NodeId=node;
                    await Call(g,"CollectGardenEggAsync",p);
                }
                await Call(g,"BeginNextRoundLockedAsync");
                Require(room.VoteIds.SequenceEqual(new[]{1047,1053}),"Egg route");
                await g.HandleBranchVoteAsync(1,p.Id,1047,false);
                await g.HandleBranchVoteAsync(2,p.Id,0,true);
                Positions((1047,13),(1047,14),(1043,27),(1043,26));
                foreach(var m in room.Monsters.Where(m=>m.Hero.HeroId==1047).ToArray())
                {
                    m.Hero.Hp=0;
                    await Call(g,"OnMonsterKilledInPveLockedAsync",p,m);
                }
                await Call(g,"OfferRoundMissionRewardsLockedAsync");
                Positions((1048,0),(1045,3));
                await Advance(3);
                Positions((1047,13),(1047,14),(1045,28));
                break;
            }
            case "ExtremeWaves":
                Init(82010, 0, 4);
                await Advance(2);
                Require(room.Monsters.Count == 8 && Count(1013) == 1 && Count(1014) == 1 && Count(1003) == 0, "Wrong extreme boss pair");
                break;
            default: throw new ArgumentException(name);
        }
    }
}
