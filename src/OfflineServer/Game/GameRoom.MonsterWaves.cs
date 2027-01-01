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
        1061 => 15,
        1007 or 1022 or 1073 or 1075 or 1076 or 3002 or 3003 or 3004 or 3006 => 20,
        1064 => 25,
        1008 or 1066 or 1068 or 1074 or 3001 or 3005 => 30,
        1062 => 35,
        1005 or 1011 or 1069 => 40,
        1063 => 45,
        1002 or 1009 or 1023 or 1024 => 50,
        1010 => 51,
        1067 or 1072 or 3051 => 60,
        1071 => 70,
        1065 => 80,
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
            // BWIKI MediaWiki:Map/016, 017, 010, 019, 022 and 020.json.
            // Type 1 groups describe actors. Type 2 groups are board objects.
            case 32060: Fixed((1033, 5), (1037, 22), (1034, 12), (1034, 32), (1035, 38)); break;
            case 32061: Fixed((1034, 2), (1034, 8), (1034, 38), (1035, 22)); break;
            case 32062: Fixed((1036, 35), (1034, 0), (1034, 10)); break;
            case 32063: Fixed((1036, 5), (1035, 35)); break;
            case 32064: Fixed((1035, 35), (1036, 30), (1036, 14)); break;
            case 32065: Fixed((1035, 35), (1036, 30), (1036, 14)); break;
            case 35003: Fixed((1040, 31), (1040, 15)); break;
            case 32066: Fixed((1040, 5), (1040, 22)); break;
            // Festival Extreme, BWIKI MediaWiki:Map/008.json units 11-16 use native node IDs.
            case 32067: Fixed((1011, 48), (1007, 58), (1007, 32), (1007, 50), (1008, 8)); break;
            case 32068: Fixed((1007, 25), (1008, 15), (1009, 1)); break;
            case 32069: Fixed((1007, 6), (1008, 34), (1009, 60), (1010, 55)); break;
            case 32071: Fixed((1009, 55), (1010, 60)); break;
            case 32072: Fixed((1009, 63), (1010, 52)); break;
            case 32080: Fixed((1044, 28), (1043, 20), (1043, 19), (1043, 23)); break;
            case 32081: Fixed((1046, 23), (1043, 16), (1043, 15)); break;
            case 32082: Fixed((1047, 13), (1047, 14), (1043, 27), (1043, 26)); break;
            case 32083: Fixed((1049, 0), (1045, 3)); break;
            case 32084: Fixed((1048, 0), (1045, 3)); break;
            case 32085: Fixed((1046, 10), (1045, 9)); break;
            case 32086: Fixed((1047, 13), (1047, 14), (1045, 28)); break;
            case 32087: Fixed((1045, 0), (1045, 8), (1043, 2), (1043, 3)); break;
            case 32088: Fixed((1053, 23), (1046, 28), (1043, 31), (1043, 32)); break;
            case 32089: Fixed((1047, 13), (1047, 14)); break;
            case 32090: Fixed((1046, 23), (1047, 28)); break;
            case 32101: Fixed((1016, 3), (1016, 13), (1016, 33), (1017, 24), (1016, 42), (1015, 51)); break;
            case 32102: Fixed((1013, 33), (1014, 42)); break;
            case 32103: Fixed((1015, 51), (1054, 53), (1017, 34), (1054, 22)); break;
            case 32104: Fixed((1015, 41), (1054, 26), (1017, 9)); break;
            case 32105: Fixed((1015, 6), (1054, 8), (1017, 11)); break;
            case 32111: Fixed((1056, 5), (1057, 17)); break;
            case 32112: Fixed((1056, 17), (1058, 5)); break;
            case 32121: case 32122: case 32123: case 32124:
                Fixed(GetLibraryEventFixedSpawns(id).ToArray());
                break;
            // 82017 opening and progress waves, including their order in MonsterRefreshS2C.
            case 32131: Fixed((1074, 35),(1074, 11),(1074, 21),(1072, 25)); break;
            case 32132: Fixed((1071, 4),(1073, 38),(1074, 52)); break;
            case 32133: Fixed((1075, 31),(1073, 15),(1072, 23)); break;
            case 32134: Fixed((1072, 37),(1075, 9),(1072, 19),(1073, 27)); break;
            // 只固定多局重复出现的学院极限事件落点。32164 只有一局实刷，沿用原规则。
            case 32141 when AcademyElection: Fixed((1021,34),(1022,3),(1023,22),(1023,24),(1023,29)); break;
            case 32142 when AcademyElection: Fixed((1022,19),(1021,26)); break;
            case 32151 when AcademyElection: Fixed((1018,16)); break;
            case 32152 when AcademyElection: Fixed((1021,9),(1021,28)); break;
            case 32153 when AcademyElection: Fixed((1020,0),(1022,12)); break;
            case 32154 when AcademyElection: Fixed((1020,31),(1021,25)); break;
            case 32161 when AcademyElection: Fixed((1019,16)); break;
            case 32162 when AcademyElection: Fixed((1022,12),(1021,31)); break;
            case 32163 when AcademyElection: Fixed((1022,6),(1023,25),(1022,46),(1023,34)); break;
            case 32141: Units(1021, 1022, 1023, 1023, 1023); break;
            case 32152: Units(1021, 1021); break;
            case 32142: case 32162: Units(1021, 1022); break;
            case 35014: Fixed((1021, 24), (1022, 11)); break;
            case 35004: Fixed((1022, 20), (1021, 4)); break;
            case 32151: Units(1018); break;
            case 35021: Units(3005); break;
            case 32153: Units(1020, 1022); break;
            case 32154: Units(1020, 1021); break;
            case 32161: Units(1019); break;
            case 32163: Units(1022, 1022, 1023, 1023); break;
            case 32164: Units(1021, 1022, 1022); break;
            case 35001: Fixed((1023, 20), (1023, 28), (1020, 24), (1061, 8)); break;
            case 35002: Fixed((3002, 23), (1022, 35)); break;
            case 35011: Fixed((1021, 4), (1021, 20), (1023, 23), (1061, 8)); break;
            case 35012: Fixed((1022, 35), (3001, 12)); break;
            case 35013: Fixed((1021, 10), (1021, 26)); break;
            case 35031: Fixed((1031, 20), (1032, 12), (1061, 35)); break;
            case 35041: Fixed((1031, 20), (1032, 12), (1061, 35)); break;
            case 35032: Fixed((1028, 33), (1028, 37), (3003, 2)); break;
            case 35033: Fixed((1029, 30), (1002, 24), (1002, 8)); break;
            case 35034: Fixed((1029, 18), (1025, 4)); break;
            case 35042: Fixed((1002, 20), (1002, 12), (3004, 16)); break;
            case 35043: Fixed((3051, 22), (1002, 10)); break;
            case 35044: Fixed((3051, 26), (1002, 6), (1025, 35)); break;
            case 35051: Units(3006); break;
            case 35061: Fixed((1061, 15), (1062, 20), (1062, 27), (1065, 0), (1062, 6)); break;
            // Current event definitions omit the extra pitcher and replace two pitchers
            // with a single monitor. Keep the known pad, never mix the old and new counts.
            case 35062: Fixed((1064, 4)); break;
            case 35063: Fixed((1063, 18), (1064, 20)); break;
            case 35064: Fixed((1063, 4), (1064, 29), (1064, 39)); break;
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
                if (eventId == 32047)
                {
                    // 32047 茶话会允许同格双怪，仅避开出生格与存活玩家所在格。
                    var playerTiles = Room.Players.Where(p => p.Hero?.Hp > 0).Select(p => p.Hero.NodeId).ToHashSet();
                    var pool = _board.Nodes.Values
                        .Where(n => n.LandType != (int)LandType.Born && !playerTiles.Contains(n.Id))
                        .Select(n => n.Id).ToArray();
                    if (pool.Length == 0) continue;
                    tile = pool[Random.Shared.Next(pool.Length)];
                }
                else
                {
                    var candidates = PickFreeMonsterSpawnNodes(1);
                    if (candidates.Count == 0) continue;
                    tile = candidates[0];
                }
            }
            var mon = CreateMonsterActor(entry.Id, tile.Value);
            if (mon == null) continue;
            if (IsBranchAlly(mon))
            {
                mon.Hero.TeamId = 10;
                mon.Hero.NotSelect = true;
            }
            if (eventId == 32060 && entry.Id == 1033)
            {
                mon.Hero.NotSelect = true;
                var shield = CreateBuff(10331101, 0, 3, buff_source.Types.source.Skill, 103311);
                mon.Hero.Buffs[shield.UniqueId] = shield;
            }
            Room.Monsters.Add(mon);
            added.Add(mon);
            if (mon.Hero.MonsterType == Hero.Types.MonsterType.PveBoss) _bossSpawned = true;
        }
        if (added.Any(m => m.Hero.HeroId is 1013 or 1014)) InitWaterPair();
        return added;
    }

    // Room creation has no branch selector. Pick once at the start of a match, before
    // building missions, and reuse the selected ID for every subsequent lookup.
    private void PickRoomWaveRoute()
    {
        if (!IsPveRoom || Room.MapId is not (82012 or 83001 or 83002) || AcademyElection) return;
        if (!_configs.Map.InfoDict.TryGetValue(Room.MapId, out var map) || map.DifficultyIds.Count < 2) return;
        Room.MapDifficultyId = map.DifficultyIds[Random.Shared.Next(map.DifficultyIds.Count)];
        var route = _configs.GetMapDifficultyItem(Room.MapId,Room.MapDifficultyId,Room.Difficulty);
        Room.MapEventIds.Clear();
        Room.MapEventIds.AddRange(route.ProgressEvents);
    }

    private void AddTermEvent(int term)
    {
        int eventId = (Room.MapId,term) switch
        {
            (83001,60103) => 35021,
            (83002,60108) => 35051,
            (82007,60001 or 60002) => 32112,
            (82007,60003) => 32111,
            _ => 0
        };
        if (eventId != 0 && !Room.MapEventIds.Contains(eventId)) Room.MapEventIds.Add(eventId);
    }

    private void AddTermSpawns()
    {
        if (!AcademyElection && Room.RoomTerms.Contains(60008) && !LivingMonsters(1059).Any())
        {
            AddOpeningBarrel();
        }
        foreach (int term in Room.RoomTerms.Distinct())
        {
            AddTermEvent(term);
            if (!AcademyElection || term is not (60201 or 60202)) continue;
            var free = PickMonsterTiles(1, term == 60201);
            if (free.Count == 0) continue;
            var extra = CreateMonsterActor(term == 60201 ? 1021 : 1022,free[0]);
            if (extra != null) Room.Monsters.Add(extra);
        }
        if (AcademyElection && Room.RoomTerms.Contains(60008) && !LivingMonsters(1059).Any())
            AddOpeningBarrel();

        void AddOpeningBarrel()
        {
            var nodes = PickMonsterTiles(1, AcademyElection);
            if (nodes.Count > 0 && CreateMonsterActor(1059, nodes[0]) is Player barrel)
                Room.Monsters.Add(barrel);
        }
    }

    // Progress events can be anchored to a vote, a kill objective, or a previous event.
    private readonly Dictionary<int, int> _waveStart = new();
    private readonly HashSet<long> _waveDefeats = new();
    private int _nextCreation, _branchChoice, _academyWinner;
    private long _pirateBossChaseTargetId;
    private readonly HashSet<int> _pendingGardenEggPickupNodes = new();
    private bool _investigatingPhoenix, _deputySummoned;
    private bool AcademyElection => Room?.MapId == 82012 && Room.Difficulty == 4;

    private void ResetWaveBranches()
    {
        foreach (var list in _landTraps.Values) list.RemoveAll(t => t.SummonId == 2400);
        collected = 0;
        dragonMilestone = 0;
        foreach (var list in _landTraps.Values) list.RemoveAll(t => t.SummonId == 2300);
        _waveStart.Clear();
        Room.DelayProgressMapEvent.Clear();
        _waveDefeats.Clear();
        _nextCreation = _branchChoice = _academyWinner = 0;
        _pirateBossChaseTargetId = 0;
        _pendingGardenEggPickupNodes.Clear();
        _investigatingPhoenix = _deputySummoned = false;
        _academyCurfew = 0;
        _academyPursuit = null;
        ResetCrabEventState();
        Room.CampId = 0;
        Room.VoteIds.Clear();
        Room.VoteInfo.Clear();
        foreach (var array in Room.LandBuffs.Values)
            foreach (var b in array.Buffs.Values.Where(b => b.BuffId is 260001 or 240001 or 230001).ToList())
                array.Buffs.Remove(b.UniqueId);
    }

    private void PlaceWaveObjects()
    {
        if (Room.MapId is not (82014 or 82015)) return;
        int id = Room.MapId == 82014 ? 2400 : 2600;
        foreach (int node in id == 2400 ? new[] {37,38,39,40,41} : new[] {11,12})
        {
            if (_board.GetNode(node) == null) continue;
            if (!Room.LandBuffs.TryGetValue(node, out var arr)) Room.LandBuffs[node] = arr = new BuffArray();
            var b = CreateBuff(id * 100 + 1, 0, id == 2600 ? 0 : 1, buff_source.Types.source.Summon, id);
            b.NodeId = node;
            b.BuffIndex = ++_landBuffIndexCounter;
            b.Chain.Add(b.Source.Clone());
            arr.Buffs[b.UniqueId] = b;
        }
    }

    private bool IsBranchAlly(Player unit) => Room?.MapId == 82013 && unit?.Hero?.HeroId is 2026 or 2027 ||
        Room?.MapId == 82015 && unit?.Hero?.HeroId == 1050;
    private bool CanBranchAllyInitiateAttack(Player unit) => Room?.MapId == 82013 && unit?.Hero?.HeroId == 2027;
    private bool IsProtectedScientist(Player unit) =>
        Room.MapId == 82014 && unit.Hero.HeroId == 1033 && Layers(unit,10331101) > 0;

    private bool SkipBranchEncounter(Player unit) => IsWaterTrial && unit.Hero.HeroId == 1014 || HasMonsterPassive(unit,101711) || HasMonsterPassive(unit,105811) || IsBranchAlly(unit) ||
        IsProtectedScientist(unit);

    private int LimitBranchDamage(Player target, int amount)
    {
        if (amount <= 0 || !IsMonsterActor(target) || target.Hero == null) return amount;
        if (IsBranchAlly(target) || IsProtectedScientist(target) ||
            HasMonsterPassive(target,106111) && !_joinedBattle.Contains(target.Id)) return 0;
        if (!AcademyElection || _deputySummoned || target.Hero.HeroId is not (1018 or 1019)) return amount;
        int floor = AcademyHpFloor(target.Hero);
        return Math.Clamp(target.Hero.Hp - floor, 0, amount);
    }

    private async Task OnBranchDefeatAsync(Player killer, Player unit)
    {
        int id = unit.Hero.HeroId;
        var effects = new List<HeroAttrEffect>();
        if (Room.MapId == 82014 && id is 1037 or 1038 or 1039)
        {
            var scientist = Room.Monsters.FirstOrDefault(m => m.Hero?.HeroId == 1033 && m.Hero.Hp > 0);
            if (scientist == null) return;
            int layers = Layers(scientist,10331101);
            if (layers <= 0 || id != 1040 - layers) return;
            _nextCreation = id == 1039 ? 0 : id + 1;
            if (layers > 1) PutHeroStatus(scientist,10331101,103311,layers - 1,0,effects);
            else RemoveBuffByIdLocked(scientist, 10331101, effects);
            await PushHeroAttrsLockedAsync(scientist.Id, CauseOrigin.Types.source.Skill,103711,effects);
        }
        if (Room.MapId == 82015 && HasMonsterPassive(unit,104411) && killer?.Hero != null && !IsMonsterActor(killer))
        {
            killer.Hero.Cards.Add(CreateCardInfo(21020));
            effects.Add(BuildCardChangeEffect(killer.Id,killer.Hero));
            await PushHeroAttrsLockedAsync(unit.Id,CauseOrigin.Types.source.Skill,104411,effects);
        }
        if (Room.MapId == 82015)
        {
            var eggEffects = new List<HeroAttrEffect>();
            TransferGardenEggsOnMonsterDefeatLocked(killer, unit, eggEffects);
            if (eggEffects.Count > 0)
                await PushHeroAttrsLockedAsync(unit.Id, CauseOrigin.Types.source.Mission, 320810, eggEffects);
        }
    }

    private void PlaceGardenEggBuffOnNode(int node)
    {
        if (_board.GetNode(node) == null) return;
        if (!Room.LandBuffs.TryGetValue(node, out var arr))
            Room.LandBuffs[node] = arr = new BuffArray();
        var egg = CreateBuff(260001, 0, 0, buff_source.Types.source.Summon, 2600);
        egg.NodeId = node;
        egg.BuffIndex = ++_landBuffIndexCounter;
        egg.Chain.Add(egg.Source.Clone());
        arr.Buffs[egg.UniqueId] = egg;
    }

    private Buff InsertGardenEggCarryBuff(Player holder, List<HeroAttrEffect> effects)
    {
        var carry = CreateBuff(260002, 0, 0, buff_source.Types.source.Summon, 2600);
        holder.Hero.Buffs[carry.UniqueId] = carry;
        effects.Add(new HeroAttrEffect
        {
            PlayerId = holder.Id,
            Buff = new HeroBuffChangeS2C
            {
                PlayerId = holder.Id,
                Buff = carry.Clone(),
                Op = HeroBuffChangeS2C.Types.Oper.Insert
            }
        });
        return carry;
    }

    private void AdjustGardenEggMissionLocked(int delta, long lastProgressPlayerId)
    {
        var mission = Room.MapMissions.FirstOrDefault(m => m.MissionId == 320810 && m.MissionState == MapMission.Types.State.Accept);
        if (mission == null || mission.Targets.Count == 0 || delta == 0) return;
        mission.Targets[0].TargetNum += delta;
        if (lastProgressPlayerId > 0) mission.LastProgressPlayerId = lastProgressPlayerId;
        // 保持 Accept 状态，等待轮末统一结案；此处仅通知剩余目标数变化。
        _ = PushOnArrivalAsync(CmdIds.MapMissionNotifyS2C, new MapMissionNotifyS2C { Mission = mission.Clone() });
    }

    private void TransferGardenEggsOnMonsterDefeatLocked(Player killer, Player monster, List<HeroAttrEffect> effects)
    {
        if (Room?.MapId != 82015 || monster?.Hero == null) return;
        var heldEggs = monster.Hero.Buffs.Values.Where(b => b.BuffId == 260002).ToList();
        if (heldEggs.Count == 0) return;

        bool killerIsLivingPlayer = killer?.Hero?.Hp > 0 && !IsMonsterActor(killer);
        int node = monster.Hero.NodeId;
        foreach (var egg in heldEggs)
        {
            monster.Hero.Buffs.Remove(egg.UniqueId);
            effects.Add(new HeroAttrEffect
            {
                PlayerId = monster.Id,
                Buff = new HeroBuffChangeS2C
                {
                    PlayerId = monster.Id,
                    Buff = egg.Clone(),
                    Op = HeroBuffChangeS2C.Types.Oper.Delete
                }
            });
            if (killerIsLivingPlayer)
            {
                InsertGardenEggCarryBuff(killer, effects);
                AdjustGardenEggMissionLocked(-1, killer.Id);
            }
            else
            {
                PlaceGardenEggBuffOnNode(node);
            }
        }
        if (!killerIsLivingPlayer)
            _ = BroadcastLandBuffNodeLockedAsync(node);
    }

    private async Task DropGardenEggsOnPlayerDeathAsync(Player victim)
    {
        if (Room?.MapId != 82015 || victim?.Hero == null) return;
        var heldEggs = victim.Hero.Buffs.Values.Where(b => b.BuffId == 260002).ToList();
        if (heldEggs.Count == 0) return;

        int node = victim.Hero.NodeId;
        var effects = new List<HeroAttrEffect>();
        foreach (var egg in heldEggs)
        {
            victim.Hero.Buffs.Remove(egg.UniqueId);
            effects.Add(new HeroAttrEffect
            {
                PlayerId = victim.Id,
                Buff = new HeroBuffChangeS2C
                {
                    PlayerId = victim.Id,
                    Buff = egg.Clone(),
                    Op = HeroBuffChangeS2C.Types.Oper.Delete
                }
            });
            PlaceGardenEggBuffOnNode(node);
        }
        await BroadcastLandBuffNodeLockedAsync(node);
        await PushHeroAttrsLockedAsync(victim.Id, CauseOrigin.Types.source.Mission, 320810, effects);

        var mission = Room.MapMissions.FirstOrDefault(m => m.MissionId == 320810 && m.MissionState == MapMission.Types.State.Accept);
        if (mission != null && mission.Targets.Count > 0)
        {
            for (int i = 0; i < heldEggs.Count; i++)
            {
                mission.Targets[0].TargetNum += 1;
                await PushOnArrivalAsync(CmdIds.MapMissionNotifyS2C, new MapMissionNotifyS2C { Mission = mission.Clone() });
            }
        }

        // 若倒地玩家同格有存活怪物，立即由该怪物拾取落地的金蛋。
        var sameTileMonster = Room.Monsters.FirstOrDefault(m => m.Hero?.Hp > 0 && m.Hero.NodeId == node);
        if (sameTileMonster != null)
            await CollectGardenEggAsync(sameTileMonster);
    }

    private int DropGardenEggsOnPlayerDeathLocked(Player victim, List<HeroAttrEffect> effects)
    {
        if (Room?.MapId != 82015 || victim?.Hero == null) return 0;
        var heldEggs = victim.Hero.Buffs.Values.Where(b => b.BuffId == 260002).ToList();
        if (heldEggs.Count == 0) return 0;

        int node = victim.Hero.NodeId;
        foreach (var egg in heldEggs)
        {
            victim.Hero.Buffs.Remove(egg.UniqueId);
            effects.Add(new HeroAttrEffect
            {
                PlayerId = victim.Id,
                Buff = new HeroBuffChangeS2C
                {
                    PlayerId = victim.Id,
                    Buff = egg.Clone(),
                    Op = HeroBuffChangeS2C.Types.Oper.Delete
                }
            });
            PlaceGardenEggBuffOnNode(node);
        }
        _ = BroadcastLandBuffNodeLockedAsync(node);

        var mission = Room.MapMissions.FirstOrDefault(m => m.MissionId == 320810 && m.MissionState == MapMission.Types.State.Accept);
        if (mission != null && mission.Targets.Count > 0)
        {
            for (int i = 0; i < heldEggs.Count; i++)
            {
                mission.Targets[0].TargetNum += 1;
                _ = PushOnArrivalAsync(CmdIds.MapMissionNotifyS2C, new MapMissionNotifyS2C { Mission = mission.Clone() });
            }
        }
        _pendingGardenEggPickupNodes.Add(node);
        return heldEggs.Count;
    }

    private async Task FlushGardenEggPickupsLockedAsync()
    {
        if (Room?.MapId != 82015 || _pendingGardenEggPickupNodes.Count == 0) return;
        var nodes = _pendingGardenEggPickupNodes.ToArray();
        _pendingGardenEggPickupNodes.Clear();
        foreach (int node in nodes)
        {
            var sameTileMonster = Room.Monsters.FirstOrDefault(m => m.Hero?.Hp > 0 && m.Hero.NodeId == node);
            if (sameTileMonster != null)
                await CollectGardenEggAsync(sameTileMonster);
        }
    }

    private async Task ReviveCreationAsync(Player scientist)
    {
        if (_nextCreation == 0 || scientist.Hero.Hp <= 0) return;
        var next = CreateMonsterActor(_nextCreation, scientist.Hero.NodeId);
        if (next == null) return;
        _nextCreation = 0;
        Room.Monsters.Add(next);
        RegisterLateMonster(next);
        await PublishMonsterSpawnLockedAsync(next);
    }

    private async Task CheckDragonHealthAsync()
    {
        foreach (int id in new[] { 32053, 32054 })
        {
            if (!Room.MapEventIds.Contains(id) || _triggeredProgressEvents.Contains(id)) continue;
            var p = _configs.MapEvent.InfoDict[id].Triggerparams;
            if (p.Count == 2 && Room.Monsters.Any(m => m.Hero?.HeroId == p[0] && m.Hero.Hp > 0 &&
                m.Hero.Hp * 100 <= m.Hero.MaxHp * p[1])) await RunWaveEventLockedAsync(id);
        }
    }

    private bool ObjectiveDone(int id) => Room.MapMissions.Any(m => m.MissionId == id &&
        m.MissionState == MapMission.Types.State.Complete);

    private async Task CollectGardenEggAsync(Player actor)
    {
        if (Room?.MapId != 82015 || actor?.Hero?.Hp is not > 0) return;
        int node = actor.Hero.NodeId;
        if (!Room.LandBuffs.TryGetValue(node, out var arr)) return;
        var eggs = arr.Buffs.Values.Where(b => b.BuffId == 260001).ToList();
        if (eggs.Count == 0) return;

        foreach (var egg in eggs) arr.Buffs.Remove(egg.UniqueId);
        await BroadcastLandBuffNodeLockedAsync(node);

        var effects = new List<HeroAttrEffect>();
        foreach (var _ in eggs) InsertGardenEggCarryBuff(actor, effects);
        await PushHeroAttrsLockedAsync(actor.Id, CauseOrigin.Types.source.Mission, 320810, effects);

        if (IsMonsterActor(actor)) return;
        var mission = Room.MapMissions.FirstOrDefault(m => m.MissionId == 320810 && m.MissionState == MapMission.Types.State.Accept);
        if (mission == null || mission.Targets.Count == 0) return;
        mission.LastProgressPlayerId = actor.Id;
        foreach (var _ in eggs)
        {
            mission.Targets[0].TargetNum -= 1;
            await PushOnArrivalAsync(CmdIds.MapMissionNotifyS2C, new MapMissionNotifyS2C { Mission = mission.Clone() });
        }
    }

    private async Task ActivateBranchMissionAsync(int id)
    {
        if (Room.MapMissions.Any(m => m.MissionId == id)) return;
        var m = BuildMapMissionFromConfig(id);
        if (m == null) return;
        m.MissionState = MapMission.Types.State.Accept;
        Room.MapMissions.Add(m);
        await _sink.SendPushAsync(CmdIds.MapMissionNotifyS2C,new MapMissionNotifyS2C { Mission = m });
    }

    private async Task<bool> OfferBranchVoteAsync()
    {
        if (Room.MapId is not (82013 or 82015) || Room.CampId != 0) return false;
        if (_pending?.CmdId == CmdIds.VoteC2S) return true;
        var ids = new List<int>();
        if (Room.MapId == 82013)
        {
            if (!ObjectiveDone(320500)) return false;
            ids.AddRange(new[] {2026,2027});
        }
        else
        {
            if (ObjectiveDone(320800)) ids.Add(1046);
            if (ObjectiveDone(320810)) ids.Add(1047);
            if (_investigatingPhoenix)
            {
                if (ids.Count == 2) await ResolveBranchVoteAsync(1053);
                return false;
            }
            if (ids.Count == 0) return false;
            ids.Add(1053);
        }
        var human = Room.Players.FirstOrDefault(p => !p.IsBot && p.Hero != null);
        if (human == null)
        {
            await ResolveBranchVoteAsync(ids[0]);
            return false;
        }
        _branchChoice = ids[0];
        Room.VoteIds.Clear();
        Room.VoteIds.AddRange(ids);
        _votes.Clear();
        _ballots.Clear();
        _manualVotes.Clear();
        var vote = new VoteC2S();
        vote.VoteIds.AddRange(ids);
        foreach (var voter in Room.Players.Where(p => !p.IsBot && p.Hero != null))
        {
            long serial = NextSn();
            _ballots[voter.Id] = serial;
            _votes[voter.Id] = ids[0];
            if (voter == human) _pending = new PendingAction { Sn = serial, CmdId = CmdIds.VoteC2S, PlayerId = human.Id };
            await PushPredictActionLockedAsync(CmdIds.VoteC2S, voter.Id, serial, vote);
        }
        return true;
    }

    public async Task HandleBranchVoteAsync(long upSn, long playerId, int selected, bool confirm, long sn = 0)
    {
        await _gate.WaitAsync();
        try
        {
            bool pending = _ballots.TryGetValue(playerId, out long serial) &&
                Room?.State == Room.Types.State.Running && _pending?.CmdId == CmdIds.VoteC2S;
            if (!pending || (sn != 0 && sn != serial) || (!confirm && !Room.VoteIds.Contains(selected)))
            {
                PredictActionS2C retry = null;
                if (pending)
                {
                    var options = new VoteC2S();
                    options.VoteIds.AddRange(Room.VoteIds);
                    retry = BuildPrompt(CmdIds.VoteC2S, playerId, serial, options);
                }
                if (confirm)
                    await _sink.RetryActionAsync(CmdIds.VoteS2C, upSn, new VoteS2C { PlayerId = playerId }, retry);
                else
                    await _sink.RetryActionAsync(CmdIds.VoteSelectS2C, upSn, new VoteSelectS2C { PlayerId = playerId }, retry);
                return;
            }
            if (!confirm)
            {
                _manualVotes.Add(playerId);
                _votes[playerId] = selected;
                await _sink.SendAckAsync(CmdIds.VoteSelectS2C, upSn, new VoteSelectS2C
                    { PlayerId = playerId, SelectId = selected });
                return;
            }
            await _sink.SendAckAsync(CmdIds.VoteS2C, upSn, new VoteS2C
                { PlayerId = playerId, SelectId = _votes[playerId] });
            _ballots.Remove(playerId);
            if (_ballots.Count != 0) return;
            // Most human votes wins. Break ties in seat order; bots follow that result.
            _branchChoice = _votes.Values.GroupBy(x => x).OrderByDescending(g => g.Count()).First().Key;
            _pending = null;
            foreach (var bot in Room.Players.Where(p => p.IsBot))
                await _sink.SendPushAsync(CmdIds.VoteS2C,new VoteS2C { PlayerId = bot.Id, SelectId = _branchChoice });
            await _sink.SendPushAsync(CmdIds.PkAfterVoteS2C,new PkAfterVoteS2C { CampId = _branchChoice });
            await ResolveBranchVoteAsync(_branchChoice);
            await BeginNextRoundLockedAsync();
        }
        finally { _gate.Release(); }
    }

    private async Task ResolveBranchVoteAsync(int id)
    {
        if (Room.CampId != 0) return;
        Room.VoteIds.Clear();
        if (id == 1053 && (!ObjectiveDone(320800) || !ObjectiveDone(320810)))
        {
            _investigatingPhoenix = true;
            return;
        }
        int eventId = id switch { 2026 => 32052, 2027 => 32051, 1046 => 32081, 1047 => 32082, 1053 => 32088, _ => 0 };
        if (!Room.MapEventIds.Contains(eventId)) return;
        Room.CampId = id;
        if (Room.MapId == 82013)
        {
            _crabActivePath = null;
            int voteRelicId = id switch { 2026 => 50057, 2027 => 50056, _ => 0 };
            if (voteRelicId > 0)
            {
                foreach (var member in Room.Players)
                {
                    if (member.Hero == null || HasRelic(member, voteRelicId)) continue;
                    await _sink.SendPushAsync(CmdIds.SelectRelicS2C,
                        new SelectRelicS2C { PlayerId = member.Id, RelicId = voteRelicId });
                    await GrantAndApplyRelicLockedAsync(member, voteRelicId);
                }
            }
        }
        var diff = _configs.GetMapDifficultyItem(Room.MapId, Room.MapDifficultyId, Room.Difficulty);
        foreach (int mid in diff.PveMissions)
        {
            var m = _configs.PVEMission.InfoDict[mid];
            if (m.PveMissionTriggerType == PVEMissionTriggerType.VoteResult && m.Triggerparams.Contains(id))
                await ActivateBranchMissionAsync(mid);
        }
        // 82015 投票后保留未完成的 320800/320810 与地面金蛋，允许继续争夺与结算。
        await RunWaveEventLockedAsync(eventId);
    }

    // 极限学院的第二段进度取决于选举结果。预览、房间快照和实际刷怪使用同一张表。
    private async Task ScheduleAcademyWavesLockedAsync(int electedEvent)
    {
        int start = _waveStart[electedEvent];
        var message = new DelayProgressMapEventS2C();
        foreach (int id in Room.MapEventIds)
        {
            if (!_configs.MapEvent.InfoDict.TryGetValue(id, out var evt)) continue;
            var trigger = evt.Triggerparams;
            if (trigger.Count != 2 || trigger[0] != electedEvent) continue;
            int step = start + trigger[1];
            if (step > start && step < _pveProgressLimit) message.DelayProgressMapEvent[id] = step;
        }
        foreach (var pair in message.DelayProgressMapEvent)
            Room.DelayProgressMapEvent[pair.Key] = pair.Value;
        await _sink.SendPushAsync(CmdIds.DelayProgressMapEventS2C, message);
    }

    // 在第三轮末结清奖励后投票，按推进下一轮前的实际进度安排增援。
    private async Task FinishAcademyElectionAsync()
    {
        if (!AcademyElection || _academyWinner != 0) return;
        int Votes(int id) => Room.Monsters.Count(m => m.Hero?.HeroId == id && m.Hero.Hp > 0);
        // Client ElectionWindow gives a tie to the dessert party.
        _academyWinner = Votes(1021) > Votes(1022) ? 1021 : 1022;
        int winnerVotes = Votes(_academyWinner);
        var config = _configs.PVEMission.S4ConfigDict[_academyWinner].RewardConfigs;
        await _sink.SendPushAsync(CmdIds.S4ElectionResultS2C,new S4ElectionResultS2C());
        await SwitchAcademyMapIndexLockedAsync(_academyWinner == 1021 ? 1 : 2);
        foreach (int id in config[12].Values)
        {
            await RunWaveEventLockedAsync(id);
            await ScheduleAcademyWavesLockedAsync(id);
        }
        foreach (int id in config[13].Values) await ActivateBranchMissionAsync(id);
        if (Room.RoomTerms.Contains(60203))
        {
            var electBoss = Room.Monsters.FirstOrDefault(m => m.Hero?.HeroId is 1018 or 1019 && m.Hero.Hp > 0);
            var electFx = new List<HeroAttrEffect>();
            OnTerm60203ElectionEndedLocked(winnerVotes, electBoss, electFx);
            if (electFx.Count > 0)
                await PushHeroAttrsLockedAsync(electFx[0].PlayerId, CauseOrigin.Types.source.RoomTerms, 60203, electFx);
        }
    }

    private async Task BranchRoundStartAsync()
    {
        if (Room.Round > 7 && Room.Difficulty == 4) await ObserveBossDeadlinesAsync(0);
        if (!AcademyElection) return;
        if (_academyWinner == 0 && Room.Round >= _configs.PVEMission.S4ConfigDict[1].Params[0])
            await FinishAcademyElectionAsync();
        if (_deputySummoned || _academyWinner == 0) return;
        var boss = Room.Monsters.FirstOrDefault(m => m.Hero?.HeroId is 1018 or 1019 && m.Hero.Hp > 0);
        if (boss == null) return;
        bool shield = boss.Hero.HeroId == 1018;
        if (Room.Round < 8 && !boss.Hero.IsLockHp && boss.Hero.Hp > AcademyHpFloor(boss.Hero)) return;
        int tile = PickMonsterTiles(1, shield).FirstOrDefault(-1);
        if (tile < 0) return;
        var deputy = CreateMonsterActor(shield ? 1077 : 1078,tile);
        if (deputy == null) return;
        _deputySummoned = true;
        Room.Monsters.Add(deputy);
        // 轮初副手进入常规队列。只有行动中的召唤物才排在常规队列之后。
        await PublishAcademyDeputyAsync(boss, deputy);
    }

    // Each spirit grants a separate, removable bonus, even when several have the same type.
    private readonly Dictionary<long, long> _spiritLinks = new();

    private Player FestivalBoss() => Room.Monsters.FirstOrDefault(m =>
        m.Hero?.HeroId == 1011 && m.Hero.Hp > 0);

    private bool ExtremeFestival => Room?.MapId == 82008 && Room.Difficulty == 4;
    private readonly HashSet<long> _retiredSpirits = new();
    private readonly List<int> _spiritSlots = new(3);
    private readonly HashSet<long> _manualVotes = new();
    private readonly Dictionary<long, int> _votes = new();
    private readonly Dictionary<long, long> _ballots = new();
    private int _roundMissionRelicTier;
    private long _blueSoulAttacker;

    private void ResetFestival()
    {
        _spiritLinks.Clear();
        _retiredSpirits.Clear();
        _spiritSlots.Clear();
        ClearMissionChoices();
        _missionReplies.Clear();
        _votes.Clear();
        _ballots.Clear();
        _manualVotes.Clear();
        _roundRelicRewards.Clear();
        _blueSoulAttacker = 0;
    }

    private void FestivalDefeat(Player killer, Player victim, List<HeroAttrEffect> effects)
    {
        if (Room.MapId != 82008 || victim.Hero.HeroId is not (1009 or 1010 or 1041 or 1042)
            || !_retiredSpirits.Add(victim.Id)) return;
        if (victim.Hero.HeroId is 1041 or 1042)
        {
            if (FestivalBoss() is { } owner)
            {
                effects.Add(FestivalHp(owner, -Math.Max(1, owner.Hero.MaxHp / 10), 11));
                if (owner.Hero.Hp == 0) _bossDefeated = true;
            }
            return;
        }
        ReleaseSpiritLink(victim, effects);
        if (!ExtremeFestival) return;
        if (killer?.Hero != null && !IsMonsterActor(killer))
        {
            killer.Hero.Cards.Add(CreateCardInfo(21017));
            effects.Add(BuildCardChangeEffect(killer.Id, killer.Hero));
        }
        if (FestivalBoss() is not { } boss || _spiritSlots.Count >= 3) return;
        _spiritSlots.Add(victim.Hero.HeroId == 1009 ? 1 : 2);
        int code = _spiritSlots[0] * 9 + _spiritSlots.ElementAtOrDefault(1) * 3 + _spiritSlots.ElementAtOrDefault(2);
        PutHeroStatus(boss, 10111202, 101112, code, 0, effects);
    }

    private async Task FestivalRoundStartLockedAsync()
    {
        if (!ExtremeFestival || FestivalBoss() is not { } boss) return;
        int tile = _spiritSlots.Count == 3 ? PickFreeMonsterSpawnNodes(1).FirstOrDefault(-1) : -1;
        if (tile >= 0)
        {
            // The client encodes three slots in base 3. A majority of swords summons 1041, halberds summon 1042.
            var config = _configs.Skill.InfoDict[101112];
            int id = config.Params[_spiritSlots.Count(x => x == 1) >= 2 ? 2 : 3];
            var summon = CreateMonsterActor(id, tile);
            if (summon != null)
            {
                _spiritSlots.Clear();
                var effects = new List<HeroAttrEffect>();
                PutHeroStatus(boss, 10111202, 101112, 0, 0, effects);
                await PushHeroAttrsLockedAsync(boss.Id, CauseOrigin.Types.source.Skill, 101112, effects);
                Room.Monsters.Add(summon);
                RegisterLateMonster(summon);
                await PublishMonsterSpawnLockedAsync(summon);
            }
        }
    }

    private void EndFestivalBattle(Player a, Player b, List<HeroAttrEffect> effects)
    {
        _blueSoulAttacker = 0;
        if (!ExtremeFestival) return;
        var spirit = a.Hero.HeroId == 1041 ? a : b.Hero.HeroId == 1041 ? b : null;
        if (spirit == null || spirit.Hero.Hp <= 0) return;
        int count = Layers(spirit, 10410101);
        if (count > 1) PutHeroStatus(spirit, 10410101, 104101, count - 1, 0, effects);
        else if (count == 1) RemoveBuffByIdLocked(spirit, 10410101, effects);
    }

    // 一轮内可能完成多条任务。战斗和建造结算时仅入队，避免覆盖移动/出牌的待处理指令。
    private readonly Queue<(int Mission, int Tier)> _roundRelicRewards = new();

    private bool QueueConfiguredRelicReward(int missionId)
    {
        if (IsLibrary82016Room || Room.MapId == 82008 || _configs.PVEMission == null ||
            !_configs.PVEMission.InfoDict.TryGetValue(missionId, out var mission)) return false;
        int tier = 0;
        if (mission.RewardConfigs.TryGetValue(1, out var relic) && relic.Values.Count > 0)
            tier = relic.Values[0];
        else if (mission.RewardConfigs.Count == 0)
        {
            // 旧格式的首个参数也可能是分支、事件或指定道具，只识别明确的强化筹码奖励。
            var p = mission.RewardParam;
            if (p.Count == 1 || (p.Count == 2 && (p[1] == -1 || p[1] is 32063 or 32064 or 32065 or 32083 or 32084)) ||
                (p.Count == 3 && p[1] is 3200501 or 21017))
                tier = p[0];
        }
        if (tier is < 1 or > 3) return false;
        if (!_roundRelicRewards.Any(q => q.Mission == missionId)) _roundRelicRewards.Enqueue((missionId, tier));
        return true;
    }


    private async Task<bool> GrantRoundMissionRelicsLockedAsync(int missionId, int tier)
    {
        var mission = _configs.PVEMission.InfoDict[missionId];
        var reward = mission.RewardParam;
        var effects = new List<HeroAttrEffect>();
        if (Room.MapId == 82007 && reward.Count == 3 && reward[1] == 3200501)
        {
            var boss = Room.Monsters.FirstOrDefault(m => m.Hero?.HeroId == 1004 && m.Hero.Hp > 0);
            if (boss != null)
            {
                PutHeroStatus(boss, reward[1], missionId, 0, 0, effects, buff_source.Types.source.Mission);
                boss.Hero.Defense = Math.Max(0, boss.Hero.Defense + reward[2]);
                effects.Add(new HeroAttrEffect { PlayerId = boss.Id,
                    Def = new HeroDefChangeS2C { PlayerId = boss.Id, CurrDef = boss.Hero.Defense } });
            }
        }
        foreach (var player in Room.Players.Where(p => p.Hero != null))
        {
            if (reward.Count == 3 && reward[1] == 21017)
            {
                for (int i = 0; i < reward[2]; i++) player.Hero.Cards.Add(CreateCardInfo(21017));
                effects.Add(BuildCardChangeEffect(player.Id, player.Hero));
            }
            if (mission.RewardConfigs.TryGetValue(8, out var cards) && cards.Values.Count >= 3)
            {
                // 321210：发放筹码之外的随机植物建筑牌。配置为张数、牌 ID 和权重对。
                var values = cards.Values;
                int total = 0;
                for (int i = 2; i < values.Count; i += 2) total += Math.Max(0, values[i]);
                for (int n = 0; n < values[0] && total > 0; n++)
                {
                    int roll = Random.Shared.Next(total);
                    for (int i = 2; i < values.Count; i += 2)
                    {
                        if ((roll -= Math.Max(0, values[i])) >= 0) continue;
                        player.Hero.Cards.Add(CreateCardInfo(values[i - 1]));
                        break;
                    }
                }
                effects.Add(BuildCardChangeEffect(player.Id, player.Hero));
            }
        }
        if (effects.Count > 0) await PushHeroAttrsLockedAsync(0, CauseOrigin.Types.source.Mission, missionId, effects);
        return await BeginMissionChoicesAsync(missionId, tier);
    }
    private static int SpiritCard(UseEffectCardC2S req) => req.CardId == 21017
        ? req.UseSelectCardIndex switch { 1 => 21018, 2 => 21019, _ => 0 }
        : req.CardId;


    private void InitFestivalSpirit(Hero h)
    {
        void Passive(int id)
        {
            var b = CreateBuff(id, 0, 0, buff_source.Types.source.Skill, id / 100);
            h.Buffs[b.UniqueId] = b;
        }
        if (h.HeroId == 1008) Passive(10081101);
        if (h.HeroId == 1009) { Passive(10091101); Passive(10091201); }
        if (h.HeroId == 1010) Passive(10101101);
        if (!ExtremeFestival) return;
        if (h.HeroId is 1009 or 1010) Passive(10091301);
        if (h.HeroId == 1011) Passive(10111201);
        if (h.HeroId == 1041) Passive(10411101);
        if (h.HeroId == 1042) Passive(10421101);
    }

    private async Task PublishMonsterSpawnLockedAsync(Player monster)
    {
        var h = monster.Hero;
        if (Room.MapId == 82008 && h.HeroId is 1009 or 1010 &&
            !_spiritLinks.ContainsKey(monster.Id) && FestivalBoss() is { } boss)
        {
            bool sword = h.HeroId == 1009;
            int skill = sword ? 100911 : 101011;
            var buff = CreateBuff(skill * 100 + 2, 0, 0, buff_source.Types.source.Skill, skill);
            _spiritLinks.Add(monster.Id, buff.UniqueId);
            var effects = new List<HeroAttrEffect>();
            PublishStatus(boss, buff, true, effects);
            AdjustHeroStats(boss, sword ? 0 : 2, sword ? 2 : 0, effects);
            await PushHeroAttrsLockedAsync(boss.Id, CauseOrigin.Types.source.Skill, skill, effects);
        }

        // 所有合作图(除单独管理的 82016)新刷/召唤怪统一先下发基础攻防，再紧跟一条属性更新推送全局强化值。
        bool boosted = IsPveRoom && !IsLibrary82016Room && (Room.MonsterAtkAdd != 0 || Room.MonsterDefAdd != 0);
        var snapshot = boosted ? monster.Clone() : monster;
        if (boosted)
        {
            snapshot.Hero.Attack -= Room.MonsterAtkAdd;
            snapshot.Hero.Defense -= Room.MonsterDefAdd;
        }
        await _sink.SendPushAsync(CmdIds.MonsterRefreshS2C, new MonsterRefreshS2C { Monster = snapshot });
        if (!boosted) return;
        await PushHeroAttrsLockedAsync(0, CauseOrigin.Types.source.Unknown, 0, new[]
        {
            new HeroAttrEffect { PlayerId = monster.Id, Atk = new HeroAtkChangeS2C { PlayerId = monster.Id, CurrAtk = h.Attack } },
            new HeroAttrEffect { PlayerId = monster.Id, Def = new HeroDefChangeS2C { PlayerId = monster.Id, CurrDef = h.Defense } }
        });
    }

    private static HeroAttrEffect FestivalHp(Player p, int delta, int damageType)
    {
        var h = p.Hero;
        int old = h.Hp;
        h.Hp = Math.Clamp(old + delta, 0, h.MaxHp);
        return new HeroAttrEffect { PlayerId = p.Id, Hp = new HeroHpChangeS2C
        {
            PlayerId = p.Id, OriHp = old, CurrHp = h.Hp, MaxHp = h.MaxHp,
            ChangeHp = delta, RealChangeHp = delta, DamageType = damageType
        } };
    }

    private void ReleaseSpiritLink(Player spirit, List<HeroAttrEffect> effects)
    {
        if (!_spiritLinks.Remove(spirit.Id, out long uid) || FestivalBoss() is not { } boss) return;
        bool sword = spirit.Hero.HeroId == 1009;
        AdjustHeroStats(boss, sword ? 0 : -2, sword ? -2 : 0, effects);
        if (boss.Hero.Buffs.Remove(uid, out var buff))
            effects.Add(new HeroAttrEffect { PlayerId = boss.Id, Buff = new HeroBuffChangeS2C
            {
                PlayerId = boss.Id, Buff = buff.Clone(), Op = HeroBuffChangeS2C.Types.Oper.Delete
            } });
        effects.Add(FestivalHp(boss, -Math.Max(1, boss.Hero.MaxHp / 10), 11));
        if (boss.Hero.Hp == 0) _bossDefeated = true;
    }

    private async Task ResolveSpiritEventLockedAsync(int eventId)
    {
        var boss = FestivalBoss();
        if (boss == null) return;
        var param = _configs.MapEvent.InfoDict[eventId].Params2;
        var spirits = Room.Monsters.Where(m => m.Hero?.Hp > 0 && m.Hero.HeroId is 1009 or 1010).ToArray();
        foreach (var spirit in spirits)
        {
            // Extreme counts live spirits without absorbing them.
            if (eventId != 32070)
            {
                var hp = FestivalHp(spirit, -Math.Max(99, spirit.Hero.Hp), 1);
                await PushHeroAttrsLockedAsync(spirit.Id, CauseOrigin.Types.source.MapEvent, eventId, new[] { hp });
                var loss = new List<HeroAttrEffect>();
                ReleaseSpiritLink(spirit, loss);
                RestoreTermPenaltyForMonsterLocked(spirit, loss);
                if (loss.Count > 0)
                    await PushHeroAttrsLockedAsync(boss.Id, CauseOrigin.Types.source.Skill,
                        spirit.Hero.HeroId == 1009 ? 100911 : 101011, loss);
                if (boss.Hero.Hp <= 0) break;
            }
            var gain = new List<HeroAttrEffect> { FestivalHp(boss, boss.Hero.MaxHp * param[2] / 100, 11) };
            AdjustHeroStats(boss, param[0], param[1], gain);
            await PushHeroAttrsLockedAsync(boss.Id, CauseOrigin.Types.source.MapEvent, eventId, gain);
        }
    }


    private async Task RunWaveEventLockedAsync(int eventId)
    {
        if (!_triggeredProgressEvents.Add(eventId)) return;
        _waveStart[eventId] = Room.GameProgress;
        await _sink.SendPushAsync(CmdIds.MapEventS2C, new MapEventS2C { EventId = eventId });
        if (eventId is 32004 or 32009 or 32022 or 32068) _bossAwakened = true;
        if (eventId == 32004)
        {
            var living = Room.Players.Where(p => p.Hero?.Hp > 0).ToList();
            _pirateBossChaseTargetId = living.Count > 0 ? living[Random.Shared.Next(living.Count)].Id : 0;
        }
        bool spiritEvent = Room.MapId == 82008 && eventId is 32025 or 32026 or 32070;
        if (spiritEvent) await ResolveSpiritEventLockedAsync(eventId);
        var desc = _configs.GetMapEventDesc(eventId) ?? "";
        string stats = desc.Replace("所有的怪物", "所有怪物").Split("所有怪物").Skip(1).LastOrDefault() ?? "";
        int attack = stats.Contains("攻击力+2") ? 2 : stats.Contains("攻击力+1") ? 1 : 0;
        int defense = stats.Contains("防御力+2") ? 2 : stats.Contains("防御力+1") ? 1 : 0;
        var config = _configs.MapEvent.InfoDict[eventId];
        if (spiritEvent)
        {
            // At difficulty 3 the text says +1, but the round-10 event grants +2/+2.
            attack = config.Params1[0];
            defense = config.Params1[1];
        }
        else if (config.MapEventEffectConfigs.TryGetValue(3, out var values) && values.Values.Count >= 2)
        {
            attack = values.Values[0];
            defense = values.Values[1];
        }

        // 先对当前场上已存活的老怪应用本次全局强化并推送，再刷本波新怪（新怪自动走二段推送且不会重复叠加）。
        if (attack != 0 || defense != 0)
        {
            var buffEffects = new List<HeroAttrEffect>();
            foreach (var m in Room.Monsters.Where(m => m.Hero?.Hp > 0))
            {
                m.Hero.Attack += attack;
                m.Hero.Defense += defense;
                if (attack != 0) buffEffects.Add(new HeroAttrEffect { PlayerId = m.Id,
                    Atk = new HeroAtkChangeS2C { PlayerId = m.Id, CurrAtk = m.Hero.Attack } });
                if (defense != 0) buffEffects.Add(new HeroAttrEffect { PlayerId = m.Id,
                    Def = new HeroDefChangeS2C { PlayerId = m.Id, CurrDef = m.Hero.Defense } });
            }
            Room.MonsterAtkAdd += attack;
            Room.MonsterDefAdd += defense;
            if (buffEffects.Count != 0)
                await PushHeroAttrsLockedAsync(0, CauseOrigin.Types.source.Event, eventId, buffEffects);
        }

        var newWave = AddProgressWaveLocked(eventId);
        RegisterKnockoutWave(newWave);
        foreach (var mon in newWave)
            await PublishMonsterSpawnLockedAsync(mon);

        var effects = new List<HeroAttrEffect>();
        if (eventId == 32065)
        {
            foreach (var p in Room.Players.Where(p => p.Hero?.Hp > 0))
                ApplyModification(p, 2, 103301, effects);
        }
        if (eventId == 32046)
        {
            foreach (var p in Room.Players.Where(p => p.Hero != null))
            {
                p.Hero.Cards.Add(CreateCardInfo(21010));
                effects.Add(BuildCardChangeEffect(p.Id, p.Hero));
            }
        }
        if (effects.Count != 0) await PushHeroAttrsLockedAsync(0, CauseOrigin.Types.source.Event, eventId, effects);
        // SYS-85: 82012 非极限代理院长路线 32045 切图刷怪后补发空的 DelayProgressMapEventS2C
        if (Room.MapId == 82012 && !AcademyElection && eventId == 32045)
            await _sink.SendPushAsync(CmdIds.DelayProgressMapEventS2C, new DelayProgressMapEventS2C());
        if (AcademyElection && Room.DelayProgressMapEvent.Remove(eventId))
        {
            var update = new DelayProgressMapEventS2C();
            foreach (var pair in Room.DelayProgressMapEvent)
                update.DelayProgressMapEvent[pair.Key] = pair.Value;
            await _sink.SendPushAsync(CmdIds.DelayProgressMapEventS2C, update);
        }
        if (Room.MapId == 82015) await ScheduleDependentWavesLockedAsync(eventId);
    }

    private async Task ScheduleDependentWavesLockedAsync(int parentEventId)
    {
        if (!_waveStart.TryGetValue(parentEventId, out int start)) return;
        var message = new DelayProgressMapEventS2C();
        foreach (int id in Room.MapEventIds)
        {
            if (!_configs.MapEvent.InfoDict.TryGetValue(id, out var evt)) continue;
            var trigger = evt.Triggerparams;
            if (trigger.Count != 2 || trigger[0] != parentEventId) continue;
            int step = start + trigger[1];
            if (step > start && step < _pveProgressLimit)
                message.DelayProgressMapEvent[id] = step;
        }
        if (message.DelayProgressMapEvent.Count == 0) return;
        foreach (var pair in message.DelayProgressMapEvent)
            Room.DelayProgressMapEvent[pair.Key] = pair.Value;
        await _sink.SendPushAsync(CmdIds.DelayProgressMapEventS2C, message);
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
        await ResolveSpecialMonsterCastTermsAsync(source);
        Room.Monsters.Add(summoned);
        RegisterLateMonster(summoned);
        await PublishMonsterSpawnLockedAsync(summoned);
    }
}
