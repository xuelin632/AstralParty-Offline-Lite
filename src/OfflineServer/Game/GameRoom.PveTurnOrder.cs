using party.model;

namespace OfflineServer.Game;

public sealed partial class GameRoom
{
    // The normal queue is a snapshot. Only entities which joined later receive
    // temporary entries; a new round drops these without rewriting Hero fields.
    private readonly Dictionary<long, (int Group, int Batch, int Position)> _lateMonsterOrder = new();
    private int _lateOrderRound = -1;
    private int _knockoutBatch;
    private bool _collectingKnockoutWave;

    private void ResetLateMonsterOrder()
    {
        _lateMonsterOrder.Clear();
        _lateOrderRound = -1;
        _knockoutBatch = 0;
        _collectingKnockoutWave = false;
    }

    private static int DragonWeight(int id, bool boss) => id switch
    {
        2026 or 2027 => 10,
        1026 or 1027 or 1032 => 20,
        1031 => 30,
        1030 => 60,
        _ => SpawnActionWeight(id, boss)
    };

    // 仅调整常规序列。倒地进度事件按该批实际生成顺序入队。
    private int PveTypeRank(Hero h)
    {
        int id = h.HeroId;
        if (Room.MapId == 82013) return DragonWeight(id, h.MonsterType == Hero.Types.MonsterType.PveBoss);
        if (Room.MapId == 82016 || AcademyElection) return h.ActionWeight;
        if (id == 1001) return -1;
        if (Room.MapId == 82007 && Room.Difficulty >= 3)
        {
            // The Wiki lists the two Sea Kings on opposite sides of the first pair
            // of elites. Use the display index within the species, never the entity ID.
            switch (id)
            {
                case 1059: return 10;
                case 1025: return h.MonsterIndex <= 1 ? 20 : 36;
                case 1005: return h.MonsterIndex <= 2 ? 30 : 40;
                case 1058: return 34;
                case 1056: return 55;
            }
        }
        return (Room.MapId, id) switch
        {
            // 海盗精锐、海盗鲨鱼、海盗王使用已有权重 40、50、90。
            (82007, 1052) => 50,
            (82007, 1006) => 40,
            (82007, 1025) => 60,
            (82007, 1051 or 1060) => 90,
            (82008, 1012) => 40,
            (82010, 1014) => 10,
            (82010, 1013) => 20,
            (82010, 1055) => 23,
            (82010, 1054) => 26,
            (82010, 1016) => 30,
            (82010, 1015) => 40,
            (82010, 1017) => 50,
            (82012, 1022) => 10,
            (82012, 1019) => 20,
            (82012, 1018) => 30,
            (82012, 1023 or 1024) => 40,
            (82012, 1020) => 50,
            (82012, 1021) => 60,
            (82014, 1040) => 10,
            (82014, 1035) => 20,
            (82014, 1034) => 30,
            (82014, 1036) => 40,
            (82014, 1033) => 50,
            (82014, 1037) => 60,
            (82014, 1038) => 70,
            (82014, 1039) => 80,
            (82015, 1043) => 40,
            (82015, 1044) => 50,
            // 1047/1048/1053 具体权重待补录；1047 暂与 1046 同组 80，按登场先后排序
            (82015, 1046 or 1047) => 80,
            (82015, 1048 or 1049 or 1053) => 100,
            (82015, 1045) => 110,
            _ => h.ActionWeight
        };
    }

    private (int Group, int Batch, int Rank, long Index, long Appearance) PveOrderKey(Player monster)
    {
        var late = _lateOrderRound == Room.Round ? _lateMonsterOrder.GetValueOrDefault(monster.Id) : default;
        // MonsterIndex 仅在同类中递增。混合组与最终平局按创建先后排序，不能比较临时编号。
        int rank = late.Group == 2 ? late.Position : PveTypeRank(monster.Hero);
        bool mixed = (Room.MapId,rank) is (82012,40) or (82013,10 or 20 or 50) or
            (82015,80 or 100) or (82016,10 or 20 or 50) or (82017,20);
        long appearance = _monsterSpawnOrder.GetValueOrDefault(monster.Id, monster.Id);
        return (late.Group, late.Batch, rank, AcademyElection || mixed ? appearance : monster.Hero.MonsterIndex, appearance);
    }

    private IEnumerable<Player> EncounterOrderAt(int nodeId) =>
        Room.Monsters.Where(m => m.Hero?.Hp > 0 && m.Hero.NodeId == nodeId &&
            !SkipBranchEncounter(m) && !IsAlanaIronMaidenActiveLocked(m))
            .OrderBy(PveOrderKey);

    private bool IsDormantBoss(Player m) => !_bossAwakened &&
        (Room.MapId == 82007 && m.Hero.HeroId == 1004 || Room.MapId == 82008 && m.Hero.HeroId == 1011);

    private bool EligibleForMonsterPhase(Player monster) =>
        monster?.Hero?.Hp > 0 && monster.Hero.HeroId != 1050 && (AcademyElection || monster.Hero.HeroId != 1059) && (IsLibrary82016Room || _bossAwakened || IsDormantBoss(monster) ||
            monster.Hero.MonsterType != Hero.Types.MonsterType.PveBoss);

    private void RegisterLateMonster(Player monster, int batch = 0, int position = 0)
    {
        if (!IsPveRoom || monster?.Hero == null) return;
        // 轮初宝藏桶和玩家事件 30203 的小偷按常规权重参战，倒地增援仍保留独立批次。
        if (AcademyElection && !_inMonsterPhase && batch == 0 && monster.Hero.HeroId is 1001 or 1059) return;
        if (_lateOrderRound != Room.Round)
        {
            _lateMonsterOrder.Clear();
            _lateOrderRound = Room.Round;
        }
        int group = batch == 0 ? 1 : 2;
        if (!_lateMonsterOrder.TryAdd(monster.Id, (group, batch, position))) return;
        if (!_inMonsterPhase || !EligibleForMonsterPhase(monster) || monster.Id == _actingMonsterId ||
            _monsterTurnQueue.Contains(monster.Id)) return;

        // Never rebuild from Room.Monsters: an actor that has already acted or
        // is resuming after a battle must not receive a second turn.
        var pending = _monsterTurnQueue.ToArray();
        _monsterTurnQueue.Clear();
        bool placed = false;
        var key = PveOrderKey(monster);
        foreach (long id in pending)
        {
            var next = GetActor(id);
            if (!placed && next?.Hero != null && key.CompareTo(PveOrderKey(next)) < 0)
            {
                _monsterTurnQueue.Enqueue(monster.Id);
                placed = true;
            }
            _monsterTurnQueue.Enqueue(id);
        }
        if (!placed) _monsterTurnQueue.Enqueue(monster.Id);
    }

    private void RegisterKnockoutWave(List<Player> spawned)
    {
        if (!_collectingKnockoutWave || spawned.Count == 0) return;
        int batch = ++_knockoutBatch;
        // 图书馆 32123 实测为看守、潮流巫师、大盗、果冻巫师。不能按常规权重重排。
        for (int i = 0; i < spawned.Count; i++) RegisterLateMonster(spawned[i], batch, i);
    }
}
