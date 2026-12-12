using OfflineServer.Data;
using OfflineServer.Protocol;
using party.model;
using party.protocol;

namespace OfflineServer.Game;

public sealed partial class GameRoom
{
    // Recorded action weights. On maps without samples preserve boss-first ordering.
    private static int SpawnActionWeight(int id, bool boss) => id switch
    {
        1001 or 1070 => 10,
        1007 or 1022 or 1073 or 1075 or 1076 => 20,
        1008 or 1068 or 1074 => 30,
        1005 or 1011 or 1069 => 40,
        1002 or 1009 or 1023 or 1024 => 50,
        1010 => 51,
        1067 or 1072 => 60,
        1071 => 70,
        1004 => 90,
        _ => boss ? 0 : 50
    };

    // Index 0 is a valid tile. A missing position means the event has no verified fixed tile.
    private readonly record struct WaveEntry(int Id, int? Tile = null);

    private List<WaveEntry> ReadMonsterWave(int id)
    {
        var wave = new List<WaveEntry>();
        if (_configs.MapEvent == null || !_configs.MapEvent.InfoDict.TryGetValue(id, out var e)) return wave;
        void Fixed(params (int Monster, int Tile)[] slots)
        {
            foreach (var (monster, tile) in slots) wave.Add(new(monster, tile));
        }
        void Units(params int[] ids)
        {
            foreach (int monster in ids) wave.Add(new(monster));
        }

        // Legacy maps use several different layouts. Params2 can end with stat bonuses.
        // Newer maps reference scene units. Match the complete event, never a name substring.
        switch (id)
        {
            case 32001: case 32007:
                // These events specify the pirate boss's relic tile. No other wave is pinned here.
                int configured = e.Params2.FirstOrDefault();
                int? relic = _board.Nodes.Values.Where(n => n.LandType == (int)LandType.Relic)
                    .Select(n => (int?)n.Id).FirstOrDefault();
                wave.Add(new(1004, _board.GetNode(configured)?.LandType == (int)LandType.Relic
                    ? configured : relic ?? configured));
                break;
            case 32021:
                // Params2 lists the boss first, but the two spirits enter before the boss.
                Fixed((1007, e.Params2[1]), (1007, e.Params2[2]), (1011, e.Params2[0]));
                break;
            case 32023: case 32024: case 32029:
            case 32035: case 32036: case 32042: case 32043: case 32044:
            case 32045: case 32046: case 32048: case 32050: case 32051: case 32052:
                for (int i = 0; i < Math.Min(e.Params1.Count, e.Params2.Count); i++)
                    if (_configs.Monster.InfoDict.ContainsKey(e.Params1[i]))
                        wave.Add(new(e.Params1[i], e.Params2[i]));
                break;
            case 32002: case 32005: case 32006: case 32008: case 32010: case 32011:
            case 32012: case 32013: case 32022: case 32027: case 32028: case 32037:
            case 32038: case 32039: case 32040: case 32041: case 32047: case 32049:
            case 32053: case 32054: case 32055:
                for (int i = 0; i + 1 < e.Params1.Count; i += 2)
                {
                    int count = e.Params1[i + 1];
                    if (!_configs.Monster.InfoDict.ContainsKey(e.Params1[i]) || count <= 0 || count > _board.Nodes.Count) continue;
                    for (int j = 0; j < count; j++) wave.Add(new(e.Params1[i]));
                }
                break;
            case 32060: Units(1033); break;
            case 32061: Units(1034, 1034, 1034, 1035); break;
            case 32062: Units(1034, 1034, 1036); break;
            case 32063: Units(1036, 1035); break;
            case 32064: case 32065: Units(1036, 1036, 1035); break;
            case 32066: case 35003: Units(1040, 1040); break;
            case 32067: Units(1011, 1007, 1007, 1007, 1008); break;
            case 32068: Units(1007, 1008, 1009); break;
            case 32069: Units(1007, 1008, 1009, 1010); break;
            case 32071: case 32072: Units(1009, 1010); break;
            case 32081: Units(1046, 1043, 1043); break;
            case 32082: Units(1047, 1047, 1043, 1043); break;
            case 32083: Units(1049, 1045); break;
            case 32084: Units(1048, 1045); break;
            case 32085: Units(1046, 1045); break;
            case 32086: Units(1047, 1047, 1045); break;
            case 32087: Units(1043, 1043, 1045, 1045); break;
            case 32088: Units(1053, 1046, 1043, 1043); break;
            case 32089: Units(1047, 1047); break;
            case 32090: Units(1046, 1047); break;
            case 32101: Units(1015, 1017, 1016, 1016, 1016, 1016); break;
            case 32102: Units(1013, 1014); break;
            case 32103: Units(1015, 1017, 1054, 1054); break;
            case 32104: case 32105: Units(1015, 1017, 1054); break;
            case 32111: Units(1056, 1057); break;
            case 32112: Units(1056, 1058); break;
            case 32121: case 32122: case 32123: case 32124:
                Fixed(GetLibraryEventFixedSpawns(id).ToArray());
                break;
            // 82017 opening and progress waves, including their order in MonsterRefreshS2C.
            case 32131: Fixed((1074, 35),(1074, 11),(1074, 21),(1072, 25)); break;
            case 32132: Fixed((1071, 4),(1073, 38),(1074, 52)); break;
            case 32133: Fixed((1075, 31),(1073, 15),(1072, 23)); break;
            case 32134: Fixed((1072, 37),(1075, 9),(1072, 19),(1073, 27)); break;
            case 32141: Units(1021, 1022, 1023, 1023, 1023); break;
            case 32142: case 32152: case 32162: case 35004: case 35014: Units(1021, 1022); break;
            case 32151: case 35021: Units(1018); break;
            case 32153: Units(1020, 1022); break;
            case 32154: Units(1020, 1021); break;
            case 32161: Units(1019); break;
            case 32163: Units(1022, 1022, 1023, 1023); break;
            case 32164: Units(1021, 1022, 1022); break;
            case 35001: Units(1061, 1023, 1023, 1020); break;
            case 35002: Units(1019, 1022); break;
            case 35011: Units(1061, 1021, 1021, 1023); break;
            case 35012: Units(1018, 1022); break;
            case 35013: Units(1021, 1021); break;
            case 35031: case 35041: Units(1061, 1031, 1032); break;
            case 35032: Units(1026, 1028, 1028); break;
            case 35033: Units(1029, 1002, 1002); break;
            case 35034: Units(1025, 1029); break;
            case 35042: Units(1027, 1002, 1002); break;
            case 35043: Units(1030, 1002); break;
            case 35044: Units(1025, 1030, 1002); break;
            case 35051: Units(1027); break;
            case 35061: Units(1065, 1061, 1062, 1062, 1062); break;
            case 35062: Units(1064); break;
            case 35063: Units(1063, 1064); break;
            case 35064: Units(1063, 1064, 1064); break;
            // Wake-up, reinforcement and absorption events do not create any monsters.
        }
        return wave;
    }

    private List<Player> AddProgressWaveLocked(int eventId)
    {
        var added = new List<Player>();
        foreach (var entry in ReadMonsterWave(eventId))
        {
            int? tile = entry.Tile;
            if (tile == null || _board.GetNode(tile.Value) == null)
            {
                var candidates = PickFreeMonsterSpawnNodes(1);
                if (candidates.Count == 0) continue;
                tile = candidates[0];
            }
            var mon = CreateMonsterActor(entry.Id, tile.Value);
            if (mon == null) continue;
            Room.Monsters.Add(mon);
            added.Add(mon);
            if (mon.Hero.MonsterType == Hero.Types.MonsterType.PveBoss) _bossSpawned = true;
        }
        return added;
    }

    private async Task RunWaveEventLockedAsync(int eventId)
    {
        if (!_triggeredProgressEvents.Add(eventId)) return;
        await _sink.SendPushAsync(CmdIds.MapEventS2C, new MapEventS2C { EventId = eventId });
        if (eventId is 32004 or 32009 or 32022 or 32068) _bossAwakened = true;
        foreach (var mon in AddProgressWaveLocked(eventId))
            await _sink.SendPushAsync(CmdIds.MonsterRefreshS2C, new MonsterRefreshS2C { Monster = mon });

        var effects = new List<HeroAttrEffect>();
        if (eventId == 32046)
        {
            foreach (var p in Room.Players.Where(p => p.Hero != null))
            {
                p.Hero.Cards.Add(CreateCardInfo(21010));
                effects.Add(BuildCardChangeEffect(p.Id, p.Hero));
            }
        }
        var desc = _configs.GetMapEventDesc(eventId) ?? "";
        string stats = desc.Replace("所有的怪物", "所有怪物").Split("所有怪物").Skip(1).LastOrDefault() ?? "";
        int attack = stats.Contains("攻击力+2") ? 2 : stats.Contains("攻击力+1") ? 1 : 0;
        int defense = stats.Contains("防御力+2") ? 2 : stats.Contains("防御力+1") ? 1 : 0;
        var config = _configs.MapEvent.InfoDict[eventId];
        if (config.MapEventEffectConfigs.TryGetValue(3, out var values) && values.Values.Count >= 2)
        {
            attack = values.Values[0];
            defense = values.Values[1];
        }
        Room.MonsterAtkAdd += attack;
        Room.MonsterDefAdd += defense;
        foreach (var m in Room.Monsters.Where(m => m.Hero?.Hp > 0))
        {
            m.Hero.Attack += attack;
            m.Hero.Defense += defense;
            if (attack != 0) effects.Add(new HeroAttrEffect { PlayerId = m.Id,
                Atk = new HeroAtkChangeS2C { PlayerId = m.Id, CurrAtk = m.Hero.Attack } });
            if (defense != 0) effects.Add(new HeroAttrEffect { PlayerId = m.Id,
                Def = new HeroDefChangeS2C { PlayerId = m.Id, CurrDef = m.Hero.Defense } });
        }
        if (effects.Count != 0) await PushHeroAttrsLockedAsync(0, CauseOrigin.Types.source.Event, eventId, effects);
    }

    private async Task ApplyMissionProgressLockedAsync(int missionId)
    {
        if (IsLibrary82016Room || _configs.PVEMission == null ||
            !_configs.PVEMission.InfoDict.TryGetValue(missionId, out var mission)) return;
        var rewards = mission.RewardParam;
        if (rewards.Count > 1 && Room.MapEventIds.Contains(rewards[1]) && _configs.MapEvent.InfoDict.ContainsKey(rewards[1]))
            await RunWaveEventLockedAsync(rewards[1]);

        int delta = mission.RewardConfigs.TryGetValue(3, out var change) && change.Values.Count > 0
            ? change.Values[0] : rewards.Count == 2 && rewards[1] == -1 ? -1 : 0;
        if (delta > 0) await AdvancePveProgressLockedAsync(delta);
        if (delta >= 0) return;
        Room.GameProgress = Math.Max(0, Room.GameProgress + delta);
        await _sink.SendPushAsync(CmdIds.GameProgressChangeS2C, new GameProgressChangeS2C
            { Progress = Room.GameProgress, MaxProgress = Room.GameMaxProgress });
    }

    private async Task SummonForMonsterSkillLockedAsync(Player source, int skillId, int cooldown)
    {
        bool spirit = skillId is 101101 or 101102;
        int id = spirit ? (Random.Shared.Next(2) == 0 ? 1009 : 1010) : skillId == 107101 ? 1073 : 1002;
        int radius = skillId == 107101 ? 1 : 4;
        var free = PickFreeMonsterSpawnNodes(_board.Nodes.Count);
        var candidates = spirit ? free : free.Where(tile => _board.GetDistance(source.Hero.NodeId, tile) <= radius).ToList();
        // Bear summons can land on unoccupied adjacent home tiles (including tile zero).
        if (skillId == 107101)
        {
            foreach (var tile in _board.BornNodes)
                if (_board.GetDistance(source.Hero.NodeId, tile.Id) == 1 &&
                    !Room.Players.Concat(Room.Monsters).Any(x => x.Hero?.Hp > 0 && x.Hero.NodeId == tile.Id))
                    candidates.Add(tile.Id);
        }
        if (candidates.Count == 0 && skillId == 107101 && free.Count > 0)
            candidates.Add(free.MinBy(tile => _board.GetDistance(source.Hero.NodeId, tile)));
        if (candidates.Count == 0) return;
        var summoned = CreateMonsterActor(id, candidates[Random.Shared.Next(candidates.Count)]);
        if (summoned == null) return;
        var cast = new UseEffectCardS2C { PlayerId = source.Id, UseSkill = true, SkillId = skillId };
        cast.SkillCds[skillId] = cooldown;
        await _sink.SendPushAsync(CmdIds.UseEffectCardS2C, cast);
        Room.Monsters.Add(summoned);
        if (_inMonsterPhase) _monsterTurnQueue.Enqueue(summoned.Id);
        await _sink.SendPushAsync(CmdIds.MonsterRefreshS2C, new MonsterRefreshS2C { Monster = summoned });
    }
}
