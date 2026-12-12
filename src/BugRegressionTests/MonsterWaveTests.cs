using OfflineServer.Data;
using OfflineServer.Game;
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
                Require(room.MapMissions.Any(x => x.MissionId == 321210 && x.MissionState == MapMission.Types.State.Complete)
                    && room.GameProgress == 1 && Count(1071) == 0, "Early boss from task reward");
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
            case "ExtremeWaves":
                Init(82010, 0, 4);
                await Advance(2);
                Require(room.Monsters.Count == 8 && Count(1013) == 1 && Count(1014) == 1 && Count(1003) == 0, "Wrong extreme boss pair");
                break;
            default: throw new ArgumentException(name);
        }
    }
}
