using Google.Protobuf;
using OfflineServer.Game;
using party.model;
using party.protocol;

internal static partial class Program
{
    private static async Task CheckMonsterIds(string scenario)
    {
        using var f = new Fixture();
        var g = f.Game;
        var room = g.Room;
        room.Id = 638251;
        room.Monsters.Clear();

        static Player Create(GameRoom game, int tile = 3) =>
            (Player)Invoke(game, "CreateMonsterActor", 1001, tile);
        static long[] Sequence(long id, int n)
        {
            using var other = new Fixture();
            other.Game.Room.Id = id;
            other.Game.Room.Monsters.Clear();
            return Enumerable.Range(0, n).Select(_ => Create(other.Game).Id).ToArray();
        }
        static bool Belongs(Player actor, long roomId) =>
            actor?.Hero != null && actor.Id is >= 200000 and <= 724287 &&
            actor.RoomId == roomId && actor.Id == actor.Hero.PlayerId;

        switch (scenario)
        {
            case "identity":
            {
                var actor = Create(g);
                room.Monsters.Add(actor);
                Require(Belongs(actor, room.Id) && actor.Hero.HeroId == 1001, "Monster identity or config changed");
                Require(ReferenceEquals(Invoke(g, "GetActor", actor.Id), actor) &&
                    (bool)Invoke(g, "IsMonsterActor", actor.Clone()), "Actor lookup failed after serialization");
                break;
            }
            case "stable":
            {
                var ids = Sequence(room.Id, 32);
                Require(ids.SequenceEqual(Sequence(room.Id, 32)), "Unrelated gameplay randomness affected allocation");
                Require(ids.Zip(ids.Skip(1)).Any(p => p.First > p.Second), "Expected non-sequential allocation");
                break;
            }
            case "rooms":
            {
                var ids = Sequence(room.Id, 16);
                Require(!ids.SequenceEqual(Sequence(room.Id + 1, 16)) &&
                    !ids.SequenceEqual(Sequence(room.Id + (1L << 32), 16)), "Room identity was truncated or ignored");
                break;
            }
            case "long match":
            {
                var ids = new HashSet<long>();
                for (int i = 0; i < 4097; i++)
                {
                    var actor = Create(g);
                    Require(actor.Id is >= 200000 and <= 724287 && ids.Add(actor.Id), "Reused an ID in a long match");
                }
                break;
            }
            case "occupied":
            {
                var ids = Sequence(room.Id, 3);
                f.Player.Id = f.Player.Hero.PlayerId = ids[0];
                f.First.Id = f.First.Hero.PlayerId = ids[1];
                room.Monsters.Add(f.First);
                var newcomer = Create(g);
                Require(newcomer.Id == ids[2] && ReferenceEquals(Invoke(g, "GetActor", ids[0]), f.Player) &&
                    ReferenceEquals(Invoke(g, "GetActor", ids[1]), f.First), "An existing entity was shadowed");
                break;
            }
            case "invalid":
            {
                Require(Invoke(g, "CreateMonsterActor", -1, 3) == null && Create(g, -1) == null, "Invalid actor accepted");
                Require(Create(g).Id == Sequence(room.Id, 1)[0], "Invalid spawn consumed an ID");
                break;
            }
            case "refresh":
            case "boosted":
            {
                if (scenario == "boosted") { room.MonsterAtkAdd = 2; room.MonsterDefAdd = 1; }
                var actor = await (Task<Player>)Invoke(g, "SpawnAtAsync", 1001, 4);
                var snapshot = f.Sink.Pushes.OfType<MonsterRefreshS2C>().Single().Monster;
                Require(Belongs(snapshot, room.Id) && snapshot.Id == actor.Id &&
                    snapshot.Hero.Attack + room.MonsterAtkAdd == actor.Hero.Attack &&
                    snapshot.Hero.Defense + room.MonsterDefAdd == actor.Hero.Defense, "Refresh lost identity or base attributes");
                break;
            }
            case "clear":
            {
                var ids = Sequence(room.Id, 2);
                var first = Create(g);
                room.Monsters.Add(first);
                first.Hero.Hp = 0;
                room.Monsters.Clear();
                var second = Create(g);
                Require(first.Id == ids[0] && second.Id == ids[1] && first.Id != second.Id, "A cleared wave reused an actor");
                break;
            }
            case "opening":
            case "library":
            {
                int map = scenario == "opening" ? 82012 : 82016;
                room.MapId = map;
                room.Difficulty = map == 82012 ? 4 : 3;
                room.MapDifficultyId = _configs.GetDefaultMapDifficultyId(map, room.Difficulty);
                var board = new BoardMap(_configs.GetMapTopology(map));
                Set(g, "_board", board);
                f.Player.Hero.NodeId = board.BornNodes.First().Id;
                Invoke(g, "InitPveMissionsAndMonstersLocked");
                var copy = Room.Parser.ParseFrom(room.ToByteArray());
                var ids = copy.Monsters.Select(x => x.Id).ToArray();
                Require(ids.Length > 0 && ids.Distinct().Count() == ids.Length &&
                    copy.Monsters.All(m => Belongs(m, room.Id)) &&
                    copy.Players.All(p => !ids.Contains(p.Id)), "Opening snapshot has invalid actor IDs");
                break;
            }
            case "tie":
            case "mixed queue":
            case "mixed tile":
            {
                // 列表倒置、编号乱序及跨类型同权重均不能改变创建顺序。
                for (int n = 0; n < 12; n++)
                {
                    using var ordered = OrderRoom(scenario == "tie" ? 82014 : 82012);
                    var other = ordered.Game;
                    other.Room.Id = 625021 + n;
                    var created = new List<Player>();
                    for (int i = 0; i < 6; i++)
                    {
                        bool mixed = scenario != "tie";
                        created.Add(AddForOrder(other, !mixed ? 1034 : i % 2 != 0 ? 1023 : 1024, mixed ? 6 - i : 1));
                    }
                    other.Room.Monsters.Clear();
                    other.Room.Monsters.AddRange(created.AsEnumerable().Reverse());
                    long[] actual;
                    if (scenario == "mixed tile")
                        actual = ((IEnumerable<Player>)Invoke(other, "EncounterOrderAt", 2)).Select(m => m.Id).ToArray();
                    else
                    {
                        await Call(other, "StartMonsterPhaseLockedAsync");
                        actual = Get<Queue<long>>(other, "_monsterTurnQueue").ToArray();
                    }
                    Require(actual.SequenceEqual(created.Select(m => m.Id)), "Appearance order changed under a different room ID");
                }
                break;
            }
            case "reuse":
            {
                _ = Create(g);
                g.DisposeRoom();
                var fresh = g.CreateRoom(new CreateRoomC2S { MapId = 82012, Mode = 4 }, f.Player);
                var board = new BoardMap(_configs.GetMapTopology(82012));
                var monster = (Player)Invoke(g, "CreateMonsterActor", 1001, board.BornNodes.First().Id);
                Require(Belongs(monster, fresh.Id) && monster.Id == Sequence(fresh.Id, 1)[0], "Room replacement inherited occupied IDs");
                break;
            }
            default: throw new ArgumentOutOfRangeException(nameof(scenario));
        }
    }
}
