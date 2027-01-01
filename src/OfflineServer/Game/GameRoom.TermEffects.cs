using OfflineServer.Data;
using party.model;
using party.protocol;
using OfflineServer.Protocol;

namespace OfflineServer.Game;

public sealed partial class GameRoom
{
    private readonly Dictionary<int,int> _refereeNextRound = new();
    private readonly Dictionary<long,(long Player,int Atk,int Def)> _penalties = new();
    private readonly HashSet<long> _barrelRewards = new();
    private readonly HashSet<long> _term60005Triggered = new();
    private readonly HashSet<long> _term60011DefReduced = new();
    private readonly Dictionary<long, int> _term60009CopiesThisRound = new();
    private readonly HashSet<long> _term60155CopyUsed = new();
    private readonly HashSet<long> _term60155DiscardUsed = new();
    private readonly HashSet<long> _term60001SpokeThisRound = new();
    private readonly HashSet<int> _term60013Nodes = new();
    private bool _dragonReward;
    private bool _term60012Opened;
    private bool _term60012ProgressPending;
    private int _relayTransferredRound = -1;
    private bool _term60111Checked;
    private bool _term60113RewardPending;
    private bool _term60113Rewarded;
    private bool _term60114ApexTriggered;
    private int _term60251LastRound = -1;
    private bool _term60252Rewarded, _resumeTurnAfterTermReward;
    private readonly Dictionary<long, int> _electedSpeed = new();
    private int _lastTermRound;
    private int _barrelTermAddedRound = -1;

    private void ResetTermState()
    {
        _refereeNextRound.Clear();
        _penalties.Clear();
        _barrelRewards.Clear();
        _term60005Triggered.Clear();
        _term60011DefReduced.Clear();
        _term60009CopiesThisRound.Clear();
        _term60155CopyUsed.Clear();
        _term60155DiscardUsed.Clear();
        _term60001SpokeThisRound.Clear();
        _term60013Nodes.Clear();
        _dragonReward = false;
        _term60012Opened = false;
        _term60012ProgressPending = false;
        _relayTransferredRound = -1;
        _term60111Checked = false;
        _term60113RewardPending = false;
        _term60113Rewarded = false;
        _term60114ApexTriggered = false;
        _term60251LastRound = -1;
        _term60252Rewarded = _resumeTurnAfterTermReward = false;
        _electedSpeed.Clear();
        _lastTermRound = -1;
        _barrelTermAddedRound = -1;
    }

    private void InitTermStartRoundTrackingLocked()
    {
        _barrelTermAddedRound = Room != null && Room.RoomTerms.Contains(60008) ? Math.Max(1, Room.Round) : -1;
    }

    private void ApplyOpeningTermEffectsLocked(List<HeroAttrEffect> fx)
    {
        if (Room == null) return;

        if (Room.RoomTerms.Contains(60157) && !Room.Players.Any(IsRelayHolder))
            MoveRelayLocked(fx);

        // 60012 打劫：开局所有角色额外获得 6 星币、进度 +1；商店价格不会上涨
        if (Room.RoomTerms.Contains(60012) && !_term60012Opened)
        {
            _term60012Opened = true;
            foreach (var p in Room.Players.Where(x => x.Hero != null))
            {
                int ori = p.Hero.Gold;
                p.Hero.Gold += 6;
                fx.Add(new HeroAttrEffect
                {
                    PlayerId = p.Id,
                    Gold = new HeroGoldChangeS2C { PlayerId = p.Id, ChangeGold = 6, OriGold = ori, CurrGold = p.Hero.Gold }
                });
            }
            _term60012ProgressPending = true;
        }

        // 60013 雷云：随机 2 个区域（节点）出现雷云
        if (Room.RoomTerms.Contains(60013) && _term60013Nodes.Count == 0 && _board != null)
        {
            var candidates = _board.Nodes.Values
                .Where(n => n.LandType != (int)LandType.Born)
                .OrderBy(_ => Random.Shared.Next())
                .Take(2)
                .Select(n => n.Id);
            foreach (int nid in candidates) _term60013Nodes.Add(nid);
        }

        // 60202 魔法课堂：追加地图任务 321300（击倒 2 个果冻巫师，全员获得 50050 古老法杖）
        if (Room.RoomTerms.Contains(60202))
        {
            InitTerm60202MissionLocked();
        }
    }

    private void InitTerm60202MissionLocked()
    {
        if (Room == null || !IsPveRoom) return;
        if (Room.MapMissions.Any(m => m.MissionId == 321300)) return;
        var mm = new MapMission
        {
            MissionId = 321300,
            MissionState = MapMission.Types.State.Accept
        };
        mm.Targets.Add(new MapMissionTarget
        {
            TargetType = MapMissionTarget.Types.Type.KillMonster,
            TargetId = { 1022 },
            TargetNum = 2
        });
        Room.MapMissions.Add(mm);
    }

    private int GetFixedBossIdForRoomTerms()
    {
        if (Room == null) return 0;
        if (Room.RoomTerms.Contains(60106)) return 3003; // 化龙固定首领：天川真梦梓(3003)
        if (Room.RoomTerms.Contains(60107)) return 3004; // 不醉不归固定首领：天川苍鲤(3004)
        if (Room.RoomTerms.Contains(60101)) return 3002; // 院长的茶会固定首领：代理院长
        if (Room.RoomTerms.Contains(60102)) return 3001; // 安全官检查固定首领：学院安全官
        return 0;
    }

    private async Task FlushRobberyProgressAsync()
    {
        if (!_term60012ProgressPending) return;
        _term60012ProgressPending = false;
        await AdvancePveProgressLockedAsync(1);
    }

    private bool IsRelayHolder(Player p) =>
        p.Hero != null && (HasStatus(p, 6015702) || HasStatus(p, 6015701));

    // 按原顺位查找，持棒人即使倒地也不能先从队列删掉。
    private void MoveRelayLocked(List<HeroAttrEffect> fx)
    {
        var order = Room.Players.ToList();
        int last = order.FindIndex(IsRelayHolder);
        var prev = last < 0 ? null : order[last];
        var next = Enumerable.Range(1, order.Count)
            .Select(i => order[(last + i) % order.Count])
            .FirstOrDefault(p => p.Hero?.Hp > 0);
        if (prev == next) return;
        if (prev != null)
        {
            bool boosted = HasStatus(prev, 6015702);
            RemoveBuffByIdLocked(prev, 6015701, fx);
            RemoveBuffByIdLocked(prev, 6015702, fx);
            if (boosted) AdjustHeroStats(prev, -2, -2, fx);
            AppendAddMoveSyncEffectLocked(prev, fx);
        }
        if (next == null) return;
        PutHeroStatus(next, 6015701, 60157, 1, 0, fx, buff_source.Types.source.Terms);
        PutHeroStatus(next, 6015702, 60157, 1, 0, fx, buff_source.Types.source.Terms);
        AdjustHeroStats(next, 2, 2, fx);
        AppendAddMoveSyncEffectLocked(next, fx);
    }

    private async Task TransferRelayAtRoundEndAsync()
    {
        if (!Room.RoomTerms.Contains(60157) || _relayTransferredRound == Room.Round) return;
        _relayTransferredRound = Room.Round;
        var fx = new List<HeroAttrEffect>();
        MoveRelayLocked(fx);
        if (fx.Count > 0) await PushHeroAttrsLockedAsync(fx[0].PlayerId, CauseOrigin.Types.source.RoomTerms, 60157, fx);
    }

    private async Task ProcessTermRoundAsync(bool hadBarrelTerm, List<HeroAttrEffect> fx)
    {
        if (_lastTermRound == Room.Round) return;
        _lastTermRound = Room.Round;

        // 每轮重置轮内词条计数
        _term60005Triggered.Clear();
        _term60011DefReduced.Clear();
        _term60155CopyUsed.Clear();
        _term60155DiscardUsed.Clear();

        // 60008 神秘宝藏：记录首次观察到 60008 的轮次，严格按 (Round - addedRound) % 5 == 0 周期刷桶，避免 R5/R6 连刷
        if (Room.RoomTerms.Contains(60008))
        {
            bool shouldSpawn = false;
            if (_barrelTermAddedRound < 0)
            {
                _barrelTermAddedRound = Room.Round;
                shouldSpawn = !LivingMonsters(1059).Any();
            }
            else if (Room.Round > _barrelTermAddedRound && (Room.Round - _barrelTermAddedRound) % 5 == 0)
            {
                shouldSpawn = true;
            }
            else if (!hadBarrelTerm && !LivingMonsters(1059).Any())
            {
                _barrelTermAddedRound = Room.Round;
                shouldSpawn = true;
            }
            if (shouldSpawn)
            {
                var nodes = PickMonsterTiles(1, AcademyElection);
                if (nodes.Count > 0) await SpawnAtAsync(1059, nodes[0]);
            }
        }

        // 60201 特化防御：每轮为随机 1 个果冻护卫施加【餐点护盾】
        if (Room.RoomTerms.Contains(60201))
        {
            var guards = LivingMonsters(1021).ToArray();
            foreach (var m in guards) RemoveBuffByIdLocked(m,6020102,fx);
            if (guards.Length > 0)
                PutHeroStatus(guards[Random.Shared.Next(guards.Length)],6020102,60201,1,1,fx,buff_source.Types.source.Terms);
        }

        // 60251 检查作业：每轮随机指定 1 名角色，使其随机 1 张手牌变为临时牌
        if (Room.RoomTerms.Contains(60251) && _term60251LastRound != Room.Round)
        {
            _term60251LastRound = Room.Round;
            var holders = Room.Players.Where(p => p.Hero?.Hp > 0 && p.Hero.Cards.Any(c => !c.IsTemp)).ToList();
            if (holders.Count > 0)
            {
                var target = holders[Random.Shared.Next(holders.Count)];
                var nonTemp = target.Hero.Cards.Where(c => !c.IsTemp).ToList();
                var card = nonTemp[Random.Shared.Next(nonTemp.Count)];
                card.IsTemp = true;
                fx.Add(BuildCardChangeEffect(target.Id, target.Hero));
            }
        }
    }

    private void RestoreTermPenaltyForMonsterLocked(Player m, List<HeroAttrEffect> fx)
    {
        if (m == null) return;
        if (_penalties.Remove(m.Id, out var penalty))
        {
            if (GetPlayer(penalty.Player) is Player p && p.Hero != null)
            {
                AdjustHeroStats(p, penalty.Atk, penalty.Def, fx);
                RemoveBuffByIdLocked(p, penalty.Atk > 0 ? 6015202 : 6015203, fx);
            }
            if (m.Hero != null)
                RemoveBuffByIdLocked(m, penalty.Atk > 0 ? 6015204 : 6015205, fx);
        }
    }

    private async Task ResolveTermDefeatAsync(Player killer, Player m, List<HeroAttrEffect> fx)
    {
        // 60008 宝藏桶：从全部可用筹码池等权随机抽取，不偏流派
        if (m.Hero.HeroId == 1059 && killer?.Hero != null && !IsMonsterActor(killer) && _barrelRewards.Add(m.Id))
        {
            var pool = _configs.Relic?.Infos
                .Where(r => IsRelicEligibleForRandomPoolLocked(r, killer.Hero) &&
                            r.Id != Lib82016RelicUnsolvedForm &&
                            !Lib82016EvolvedRelicIds.Contains(r.Id))
                .ToList() ?? new List<RelicInfoConfigure>();
            if (pool.Count == 0)
            {
                var build = GetRelicBuild(killer.Hero);
                pool = AvailableRelics(killer.Hero, build).ToList();
            }
            if (pool.Count != 0)
            {
                int id = pool[Random.Shared.Next(pool.Count)].Id;
                await _sink.SendPushAsync(CmdIds.SelectRelicS2C, new SelectRelicS2C { PlayerId = killer.Id, RelicId = id });
                await GrantAndApplyRelicLockedAsync(killer, id);
            }
        }

        // 60152 返还属性（击杀与非击杀离场均走同一入口）
        RestoreTermPenaltyForMonsterLocked(m, fx);

        if (Room.RoomTerms.Contains(60101) && m.Hero.HeroId is 1023 or 1024 &&
            killer?.Hero != null && !IsMonsterActor(killer))
        {
            // The description leaves the distribution unspecified. Use one point on one combat stat.
            int delta = Random.Shared.Next(2) == 0 ? 1 : -1;
            bool attack = Random.Shared.Next(2) == 0;
            if ((attack ? killer.Hero.Attack : killer.Hero.Defense) == 0) delta = 1;
            AdjustHeroStats(killer, attack ? delta : 0, attack ? 0 : delta, fx);
        }

        // 60108 家有锦鲤：天川苍鲤被击败时清空真梦梓的化龙层数
        if (m.Hero.HeroId is 3006 or 3004 or 1027 && Room.RoomTerms.Contains(60108))
            foreach (var boss in LivingMonsters(3003,1026)) RemoveBuffByIdLocked(boss,6010602,fx);

        // 60002 机械回归：非首领怪物被击倒后，20% 概率原地刷新一个智械海盗鲨(1056)
        if (Room.RoomTerms.Contains(60002) &&
            m.Hero.HeroId != 1059 &&
            m.Hero.MonsterType is not (Hero.Types.MonsterType.PveBoss or Hero.Types.MonsterType.Boss) &&
            Random.Shared.Next(1000) < 200)
        {
            await SpawnAtAsync(1056, m.Hero.NodeId);
        }

        // 60113 亲切裁判：击倒裁判艾米后，所有角色获得 1 张人机交融(21024)，并标记轮末额外选 1 次筹码
        if (Room.RoomTerms.Contains(60113) && m.Hero.HeroId == 1061 && !_term60113Rewarded)
        {
            _term60113Rewarded = true;
            _term60113RewardPending = true;
            foreach (var p in Room.Players.Where(x => x.Hero != null))
            {
                GrantSkillCard(p, 21024, fx);
            }
        }

        // 50072 电击枪击倒精英加心智已在 ChipEffects.OnChipDeath 统一结算，此处不再重复叠加。
    }

    private void AdvanceDragon(Player boss, int count, List<HeroAttrEffect> fx)
    {
        if (boss?.Hero == null || count <= 0 || !Room.RoomTerms.Contains(60106) || HasStatus(boss,6010603)) return;
        // 60106 化龙固定绑定首领天川真梦梓(3003)（兼容旧 1026）。
        if (boss.Hero.HeroId is not (3003 or 1026)) return;
        int total = Layers(boss,6010602) + count;
        if (total < 5) PutHeroStatus(boss,6010602,60106,total,0,fx,buff_source.Types.source.Terms);
        else
        {
            RemoveBuffByIdLocked(boss,6010602,fx);
            PutHeroStatus(boss,6010603,60106,1,0,fx,buff_source.Types.source.Terms);
            AdjustHeroStats(boss,4,0,fx);
        }
    }

    private async Task<bool> OfferDragonRewardAsync()
    {
        int term = Room.RoomTerms.FirstOrDefault(x => x is 60101 or 60102 or 60106 or 60107);
        if (_dragonReward || Room.Round != 1 || term == 0) return false;
        _dragonReward = true;
        return await BeginMissionChoicesAsync(term, 1);
    }

    private async Task<bool> TryOfferTerm60113RewardAsync()
    {
        if (!_term60113RewardPending) return false;
        _term60113RewardPending = false;
        return await BeginMissionChoicesAsync(60113, 1);
    }

    private async Task<bool> TryOfferTerm60252FirstRoundRewardAsync()
    {
        if (_term60252Rewarded || !Room.RoomTerms.Contains(60252)) return false;
        var payout = _configs.GetRoundDistributeRewardForSeat(Room.MapType, Room.Round, Room.Difficulty, 0);
        if (payout.Gold <= 0 && payout.Cards <= 0) return false;
        _term60252Rewarded = true;
        _resumeTurnAfterTermReward = await BeginMissionChoicesAsync(60252, 1);
        return _resumeTurnAfterTermReward;
    }

    // 60111 量子时空：第 7 轮怪物行动前若任意角色心智 >= 5，进度 -1 并跳过本轮全部怪物行动；否则全员 -1 心智。
    private async Task<bool> TryProcessTerm60111BeforeMonsterTurnLockedAsync()
    {
        if (Room == null || !Room.RoomTerms.Contains(60111) || _term60111Checked || Room.Round != 7) return false;
        _term60111Checked = true;
        var alive = Room.Players.Where(p => p.Hero?.Hp > 0).ToList();
        if (alive.Any(p => Mind(p) >= 5))
        {
            Room.GameProgress = Math.Max(0, Room.GameProgress - 1);
            await _sink.SendPushAsync(CmdIds.GameProgressChangeS2C,
                new GameProgressChangeS2C { Progress = Room.GameProgress, MaxProgress = Room.GameMaxProgress });
            Console.WriteLine("[Term/60111] 量子时空触发：存在角色心智>=5，进度-1并跳过本轮怪物行动");
            return true;
        }
        var fx = new List<HeroAttrEffect>();
        foreach (var p in alive) ChangeMindStacksLocked(p, -1, fx);
        if (fx.Count > 0) await PushHeroAttrsLockedAsync(alive[0].Id, CauseOrigin.Types.source.RoomTerms, 60111, fx);
        return false;
    }

    // 60113 亲切裁判：裁判艾米登场时强化属性并加入战斗
    private void EnhanceRefereeForTerm60113Locked(Player referee, List<HeroAttrEffect> fx)
    {
        if (Room == null || !Room.RoomTerms.Contains(60113) || referee?.Hero == null || referee.Hero.HeroId != 1061) return;
        if (!_joinedBattle.Add(referee.Id) && HasStatus(referee, 6011301)) return;
        referee.Hero.NotSelect = false;
        int oriHp = referee.Hero.Hp;
        referee.Hero.MaxHp += 8;
        referee.Hero.Hp = referee.Hero.MaxHp;
        int gain = AnalysisStats(_mindLost);
        AdjustHeroStats(referee, 2 + gain, 1 + gain, fx);
        PutHeroStatus(referee, 6011301, 60113, 1, 0, fx, buff_source.Types.source.Terms);
        fx.Add(new HeroAttrEffect
        {
            PlayerId = referee.Id,
            Hp = new HeroHpChangeS2C
            {
                PlayerId = referee.Id,
                ChangeHp = referee.Hero.Hp - oriHp,
                OriHp = oriHp,
                CurrHp = referee.Hero.Hp,
                RealChangeHp = referee.Hero.Hp - oriHp,
                RealHp = referee.Hero.Hp,
                MaxHp = referee.Hero.MaxHp
            }
        });
    }

    // 60114 全力全开：首领常驻受伤 -2；每次施放主动技能 +1 层【超量解析】，达 12 层获得强力增益
    private int GetTerm60114BossDamageReductionLocked(Player defender) =>
        Room != null && Room.RoomTerms.Contains(60114) && defender?.Hero?.MonsterType is Hero.Types.MonsterType.PveBoss or Hero.Types.MonsterType.Boss
            ? 2
            : 0;

    private void OnTerm60114BossCastSkillLocked(Player boss, List<HeroAttrEffect> fx)
    {
        if (Room == null || !Room.RoomTerms.Contains(60114) || boss?.Hero == null) return;
        if (boss.Hero.MonsterType is not (Hero.Types.MonsterType.PveBoss or Hero.Types.MonsterType.Boss)) return;
        TrackLostMind(1, fx);
    }

    private void ResolveAnalysisApex(Player boss, List<HeroAttrEffect> fx)
    {
        if (Room.RoomTerms.Contains(60114) && !_term60114ApexTriggered && _mindLost >= 12)
        {
            _term60114ApexTriggered = true;
            PutHeroStatus(boss, 6011402, 60114, 1, 0, fx, buff_source.Types.source.Terms);
            int oriHp = boss.Hero.Hp;
            boss.Hero.MaxHp += 50;
            boss.Hero.Hp = Math.Min(boss.Hero.MaxHp, boss.Hero.Hp + 50);
            AdjustHeroStats(boss, 4, 4, fx);
            fx.Add(new HeroAttrEffect
            {
                PlayerId = boss.Id,
                Hp = new HeroHpChangeS2C
                {
                    PlayerId = boss.Id,
                    ChangeHp = boss.Hero.Hp - oriHp,
                    OriHp = oriHp,
                    CurrHp = boss.Hero.Hp,
                    RealChangeHp = boss.Hero.Hp - oriHp,
                    RealHp = boss.Hero.Hp,
                    MaxHp = boss.Hero.MaxHp
                }
            });
        }
    }

    // 60001 精神混乱：记录发言并结算轮末未发言惩罚
    private async Task ResolveSpecialMonsterCastTermsAsync(Player monster)
    {
        var fx = new List<HeroAttrEffect>();
        OnTerm60011SkillUsedLocked(monster, fx);
        OnTerm60114BossCastSkillLocked(monster, fx);
        if (monster.Hero.MonsterType is Hero.Types.MonsterType.PveBoss or Hero.Types.MonsterType.Boss)
            OnTerm60015BossCastSkillLocked(fx);
        if (fx.Count > 0) await PushHeroAttrsLockedAsync(monster.Id, CauseOrigin.Types.source.RoomTerms, 60011, fx);
    }

    internal bool ValidExpression(int id) => _configs.IsExpression(id);
    internal bool ValidShortChat(int index) => _configs.IsShortChat(index);

    internal async Task RecordRoomSpeechAsync(long id)
    {
        await _gate.WaitAsync();
        try
        {
            if (Room?.State == Room.Types.State.Running && GetPlayer(id)?.Hero != null)
                MarkTerm60001PlayerSpoke(id);
        }
        finally { _gate.Release(); }
    }

    private void MarkTerm60001PlayerSpoke(long playerId)
    {
        if (Room != null && Room.RoomTerms.Contains(60001))
            _term60001SpokeThisRound.Add(playerId);
    }

    private async Task ResolveTerm60001RoundEndLockedAsync(List<HeroAttrEffect> fx)
    {
        if (Room == null || !Room.RoomTerms.Contains(60001)) return;
        var silent = Room.Players.Where(p => p.Hero?.Hp > 0 && !_term60001SpokeThisRound.Contains(p.Id)).ToList();
        foreach (var p in silent)
        {
            if (Random.Shared.Next(2) == 0 && p.Hero.Gold > 0)
            {
                int loss = Math.Min(3, p.Hero.Gold);
                int ori = p.Hero.Gold;
                p.Hero.Gold -= loss;
                fx.Add(new HeroAttrEffect { PlayerId = p.Id, Gold = new HeroGoldChangeS2C { PlayerId = p.Id, ChangeGold = -loss, OriGold = ori, CurrGold = p.Hero.Gold } });
            }
            else
            {
                DealEventDamageLocked(p, 1, fx);
            }
        }
        _term60001SpokeThisRound.Clear();
        if (fx.Count > 0)
            await PushHeroAttrsLockedAsync(fx[0].PlayerId, CauseOrigin.Types.source.RoomTerms, 60001, fx);
    }

    // 60003 危机四伏：所有恢复地块转变为天降横祸地块，停留后随机刷 1 个智械海盗鲨(1056)
    private bool IsTerm60003RecoveryConverted() => Room != null && Room.RoomTerms.Contains(60003);

    private async Task OnTerm60003BadLandLandedLockedAsync()
    {
        if (Room == null || !Room.RoomTerms.Contains(60003)) return;
        var nodes = PickFreeMonsterSpawnNodes(1);
        if (nodes.Count > 0) await SpawnAtAsync(1056, nodes[0]);
    }

    // 60103 安全官突击：代理院长优先追击问题学生，并在攻击后为其回复 3 点生命值
    private bool IsTerm60103DeanPrefersProblemStudent() => Room != null && Room.RoomTerms.Contains(60103);

    private void OnTerm60103DeanAttackedProblemStudentLocked(Player dean, Player target, List<HeroAttrEffect> fx)
    {
        if (Room == null || !Room.RoomTerms.Contains(60103)) return;
        if (dean?.Hero?.HeroId is not (3002 or 1019) || target?.Hero?.Hp is not > 0) return;
        if (Layers(target, 2101001) > 0)
            HealWithOverflowLocked(target, 3, fx);
    }

    // 60004 能量紊乱：角色回合开始时，其战斗卡牌费用随机变为 0-4
    private void OnTerm60004TurnStartLocked(Player player, List<HeroAttrEffect> fx)
    {
        if (Room == null || !Room.RoomTerms.Contains(60004) || player?.Hero == null) return;
        bool changed = false;
        foreach (var card in player.Hero.Cards)
        {
            if (_configs.Card != null && _configs.Card.InfoDict.TryGetValue(card.CardId, out var cc) &&
                cc.CardType is CardType.Attack or CardType.Defend)
            {
                card.BattleCost = Random.Shared.Next(0, 5);
                changed = true;
            }
        }
        if (changed) fx.Add(BuildCardChangeEffect(player.Id, player.Hero));
    }

    // 60005 百战精锐：首领与精英 MaxHp -20%；受到伤害后本轮受伤 -1、攻击力 +1（无法叠加）
    private void ApplyMonsterSpawnTermsLocked(Player monster)
    {
        if (monster?.Hero?.HeroId == 1061 && Room.RoomTerms.Contains(60113))
            EnhanceRefereeForTerm60113Locked(monster, new List<HeroAttrEffect>());
        ApplyTerm60005OnMonsterSpawnLocked(monster);
        ApplyTerm60015OnMonsterSpawnLocked(monster);
        ApplyTerm60159OnActorSpawnLocked(monster, null);
    }

    private void ApplyTerm60005OnMonsterSpawnLocked(Player m)
    {
        if (Room == null || !Room.RoomTerms.Contains(60005) || m?.Hero == null) return;
        if (m.Hero.MonsterType is not (Hero.Types.MonsterType.PveBoss or Hero.Types.MonsterType.Boss or Hero.Types.MonsterType.PveEliteMonster))
            return;
        int newMax = Math.Max(1, (int)Math.Round(m.Hero.MaxHp * 0.8));
        m.Hero.MaxHp = newMax;
        m.Hero.Hp = Math.Min(m.Hero.Hp, newMax);
    }

    private void OnTerm60005MonsterDamagedLocked(Player m, List<HeroAttrEffect> fx)
    {
        if (Room == null || !Room.RoomTerms.Contains(60005) || m?.Hero == null) return;
        if (m.Hero.MonsterType is not (Hero.Types.MonsterType.PveBoss or Hero.Types.MonsterType.Boss or Hero.Types.MonsterType.PveEliteMonster))
            return;
        if (!_term60005Triggered.Add(m.Id)) return;
        TimedStats(m, 60005, 1, 0, 1, fx);
    }

    private int GetTerm60005DamageReductionLocked(Player m) =>
        Room != null && Room.RoomTerms.Contains(60005) && m != null && _term60005Triggered.Contains(m.Id) ? 1 : 0;

    // 60006 狂风：全员/怪移速 +2，最终点数 > 10 主动技能 CD -1
    private int GetTermMoveSpeedBonusLocked() => Room != null && Room.RoomTerms.Contains(60006) ? 2 : 0;

    private void OnTerm60006MoveFinishedLocked(Player actor, int finalSteps, List<HeroAttrEffect> fx)
    {
        if (Room == null || !Room.RoomTerms.Contains(60006) || actor?.Hero == null || finalSteps <= 10) return;
        if (IsMonsterActor(actor))
        {
            if (_monsterSkillCd.TryGetValue(actor.Id, out int mcd) && mcd > 0)
                _monsterSkillCd[actor.Id] = mcd - 1;
        }
        else
        {
            ReduceHeroSkillCdLocked(actor, 1, fx);
        }
    }

    // 60007 暴雨：使用效果牌时受 1 点伤害，本回合攻击力 +1
    private void OnTerm60007EffectCardUsedLocked(Player player, List<HeroAttrEffect> fx)
    {
        if (Room == null || !Room.RoomTerms.Contains(60007) || player?.Hero?.Hp is not > 0) return;
        DealEventDamageLocked(player, 1, fx);
        if (player.Hero.Hp > 0)
        {
            AdjustHeroStats(player, 1, 0, fx);
            _turnTempAtk[player.Id] = _turnTempAtk.GetValueOrDefault(player.Id) + 1;
        }
    }

    // 60009 灵光一闪：获得卡牌时 33% 概率复制该牌加入手牌（每回合最多 3 次）
    private bool TryTerm60009CopyCardLocked(Player player, CardInfo source)
    {
        if (Room == null || !Room.RoomTerms.Contains(60009) || player?.Hero == null || source == null || source.CardId <= 0) return false;
        int used = _term60009CopiesThisRound.GetValueOrDefault(player.Id);
        if (used >= 3 || Random.Shared.Next(1000) >= 330) return false;
        _term60009CopiesThisRound[player.Id] = used + 1;
        player.Hero.Cards.Add(CopyCardInstance(source.CardId, source));
        return true;
    }

    private CardInfo CopyCardInstance(int id, CardInfo source)
    {
        var copy = CreateGeneratedCard(id);
        if (source?.CardId == id)
        {
            copy.IsTemp = source.IsTemp;
            copy.BattleCost = source.BattleCost;
        }
        return copy;
    }

    // 60010 敏捷：玩家闪避成功后获得 1 层反击(Hero.CounterNum)
    private bool ShouldEnableCounterFromTerm60010PreviewLocked(Player attacker, Player defender, bool dodgeSucceeded, bool defAlive)
    {
        return dodgeSucceeded && defAlive && Room != null && Room.RoomTerms.Contains(60010)
            && IsPveRoom && _battle != null && !_battle.IsFightBackPhase
            && attacker?.Hero != null && defender?.Hero != null
            && IsMonsterActor(attacker) && !IsMonsterActor(defender)
            && defender.Hero.CanCounter
            && !_battle.Proto.Attacker.CanNotFightBack
            && !IsAlanaDamageImmuneLocked(attacker);
    }

    private void OnTerm60010DodgeSucceededLocked(Player player, List<HeroAttrEffect> fx)
    {
        if (Room == null || !Room.RoomTerms.Contains(60010) || player?.Hero?.Hp is not > 0 || IsMonsterActor(player)) return;
        AddCounterStacksLocked(player, 1, fx);
    }

    // 60011 过载模式：CD -1，使用主动技能后本轮防 -1；出牌数 +1（最大限制为 3）
    private int GetTermCoolDownFixLocked() => Room != null && Room.RoomTerms.Contains(60011) ? -1 : 0;

    private int GetTerm60011UseCardBonusLocked(int baseMax) =>
        Room != null && Room.RoomTerms.Contains(60011) ? Math.Max(baseMax, Math.Min(3, baseMax + 1)) : baseMax;

    private void OnTerm60011SkillUsedLocked(Player actor, List<HeroAttrEffect> fx)
    {
        if (Room == null || !Room.RoomTerms.Contains(60011) || actor?.Hero == null) return;
        if (!_term60011DefReduced.Add(actor.Id)) return;
        TimedStats(actor, 60011, 0, -1, 1, fx);
    }

    // 60012 打劫：筹码商店价格不上浮
    private bool IsTerm60012ShopPriceFrozen() => Room != null && Room.RoomTerms.Contains(60012);

    // 60013 雷云：角色停留受 2 伤，智械怪物停留回 3 血
    private async Task ResolveMonsterCloudStopAsync(Player monster)
    {
        if (!Room.RoomTerms.Contains(60013)) return;
        var fx = new List<HeroAttrEffect>();
        ResolveTerm60013StayLocked(monster, fx);
        if (fx.Count > 0) await PushHeroAttrsLockedAsync(monster.Id, CauseOrigin.Types.source.RoomTerms, 60013, fx);
    }

    private void ResolveTerm60013StayLocked(Player actor, List<HeroAttrEffect> fx)
    {
        if (Room == null || !Room.RoomTerms.Contains(60013) || actor?.Hero?.Hp is not > 0) return;
        if (!_term60013Nodes.Contains(actor.Hero.NodeId)) return;
        if (IsMonsterActor(actor))
        {
            if (actor.Hero.HeroId is 1056 or 1057 or 1058)
                ChangeMonsterHp(actor, actor.Hero.Hp + 3, fx);
        }
        else
        {
            DealEventDamageLocked(actor, 2, fx);
        }
    }

    // 60014 晕船：最终移动点数 > 8 时回合结束在所在格放置 2005【谜之物体】陷阱
    private bool ShouldPlaceTerm60014Trap(int finalSteps) =>
        Room != null && Room.RoomTerms.Contains(60014) && finalSteps > 8;

    // 60015 海盗王的号令：首领与精英 ATK+1/DEF+1；首领施放主动技能后恢复所有怪物 3 血
    private void ApplyTerm60015OnMonsterSpawnLocked(Player m)
    {
        if (Room == null || !Room.RoomTerms.Contains(60015) || m?.Hero == null) return;
        if (m.Hero.MonsterType is not (Hero.Types.MonsterType.PveBoss or Hero.Types.MonsterType.Boss or Hero.Types.MonsterType.PveEliteMonster))
            return;
        m.Hero.Attack += 1;
        m.Hero.Defense += 1;
    }

    private void OnTerm60015BossCastSkillLocked(List<HeroAttrEffect> fx)
    {
        if (Room == null || !Room.RoomTerms.Contains(60015)) return;
        foreach (var m in LivingMonsters())
            ChangeMonsterHp(m, m.Hero.Hp + 3, fx);
    }

    // 60153 精准选择：轮次基础奖励卡牌改为 4 选 1
    private int GetTermRewardCardChoiceCount() => Room != null && Room.RoomTerms.Contains(60153) ? 4 : 3;

    // 60154 意外之财：转账时 30% 概率自身额外获得 8 星币
    private void OnTerm60154TransferLocked(Player sender, List<HeroAttrEffect> fx)
    {
        if (Room == null || !Room.RoomTerms.Contains(60154) || sender?.Hero == null) return;
        if (Random.Shared.Next(1000) < 300)
        {
            int ori = sender.Hero.Gold;
            sender.Hero.Gold += 8;
            fx.Add(new HeroAttrEffect { PlayerId = sender.Id, Gold = new HeroGoldChangeS2C { PlayerId = sender.Id, ChangeGold = 8, OriGold = ori, CurrGold = sender.Hero.Gold } });
        }
    }

    // 60155 复制卡牌：一轮一次，手牌 < 4 复制第 1 张效果牌；手牌 > 5 用效果牌后随机丢弃 1 张
    private void OnTerm60155EffectCardUsedLocked(Player player, int cardId, int preHandCount, List<HeroAttrEffect> fx, CardInfo source)
    {
        if (Room == null || !Room.RoomTerms.Contains(60155) || player?.Hero == null) return;
        if (preHandCount < 4 && _term60155CopyUsed.Add(player.Id) && cardId > 0)
        {
            player.Hero.Cards.Add(CopyCardInstance(cardId, source));
            fx.Add(BuildCardChangeEffect(player.Id, player.Hero));
        }
        else if (preHandCount > 5 && _term60155DiscardUsed.Add(player.Id) && player.Hero.Cards.Count > 0)
        {
            player.Hero.Cards.RemoveAt(Random.Shared.Next(player.Hero.Cards.Count));
            fx.Add(BuildCardChangeEffect(player.Id, player.Hero));
        }
    }

    // 60156 套利：回合结束后获得自身星币 10%（向下取整）
    private void OnTerm60156TurnEndLocked(Player player, List<HeroAttrEffect> fx)
    {
        if (Room == null || !Room.RoomTerms.Contains(60156) || player?.Hero == null) return;
        int gain = player.Hero.Gold / 10;
        if (gain <= 0) return;
        int ori = player.Hero.Gold;
        player.Hero.Gold += gain;
        fx.Add(new HeroAttrEffect { PlayerId = player.Id, Gold = new HeroGoldChangeS2C { PlayerId = player.Id, ChangeGold = gain, OriGold = ori, CurrGold = player.Hero.Gold } });
    }

    // 60158 抢断：经过友方角色时自身受到 1 点伤害
    private void OnTerm60158PassAllyLocked(Player mover, List<HeroAttrEffect> fx)
    {
        if (Room == null || !Room.RoomTerms.Contains(60158) || mover?.Hero?.Hp is not > 0) return;
        DealEventDamageLocked(mover, 1, fx);
    }

    // 60159 广域标记：所有单位登场后获得 3 层标记
    private void ApplyTerm60159OnActorSpawnLocked(Player actor, List<HeroAttrEffect> fx)
    {
        if (Room == null || !Room.RoomTerms.Contains(60159) || actor?.Hero == null) return;
        int oriMark = actor.Hero.MarkNum;
        actor.Hero.MarkNum += 3;
        fx?.Add(new HeroAttrEffect { PlayerId = actor.Id, MarkNum = new HeroMarkNumChangeS2C { PlayerId = actor.Id, ChangeNum = 3, OriNum = oriMark, CurrNum = actor.Hero.MarkNum } });
    }

    // 60203 竞选募款：选举结束后，每张获胜票给全员 5 币，给当选首领永久增加 1 攻、1 防、1 移速
    private void OnTerm60203ElectionEndedLocked(int winnerVotes, Player electedBoss, List<HeroAttrEffect> fx)
    {
        if (Room == null || !Room.RoomTerms.Contains(60203)) return;
        if (winnerVotes <= 0 || electedBoss?.Hero == null || !_electedSpeed.TryAdd(electedBoss.Id, winnerVotes)) return;
        int goldGain = winnerVotes * 5;
        if (goldGain > 0)
        {
            foreach (var p in Room.Players.Where(x => x.Hero != null))
            {
                int ori = p.Hero.Gold;
                p.Hero.Gold += goldGain;
                fx.Add(new HeroAttrEffect { PlayerId = p.Id, Gold = new HeroGoldChangeS2C { PlayerId = p.Id, ChangeGold = goldGain, OriGold = ori, CurrGold = p.Hero.Gold } });
            }
        }
        if (electedBoss?.Hero != null)
        {
            AdjustHeroStats(electedBoss, winnerVotes, winnerVotes, fx);
            SyncMonsterSpeed(electedBoss, fx);
        }
    }

    // 60253 强制会费：离开商店时若没有购买卡牌，失去 2 星币
    private void OnTerm60253LeaveShopLocked(Player player, bool boughtCard, List<HeroAttrEffect> fx)
    {
        if (Room == null || !Room.RoomTerms.Contains(60253) || boughtCard || player?.Hero == null) return;
        int loss = Math.Min(2, Math.Max(0, player.Hero.Gold));
        if (loss <= 0) return;
        int ori = player.Hero.Gold;
        player.Hero.Gold -= loss;
        fx.Add(new HeroAttrEffect { PlayerId = player.Id, Gold = new HeroGoldChangeS2C { PlayerId = player.Id, ChangeGold = -loss, OriGold = ori, CurrGold = player.Hero.Gold } });
    }

    private async Task RefereeSkillsAsync(Player referee)
    {
        if (_silenced.Contains(referee.Id)) return;
        var players = Room.Players.Where(p => p.Hero?.Hp > 0 && !p.Hero.NotSelect).ToArray();
        if (players.Length == 0) return;
        foreach (int term in new[] { 60151, 60152 })
        {
            if (!Room.RoomTerms.Contains(term) || Room.Round < _refereeNextRound.GetValueOrDefault(term)) continue;
            var fx = new List<HeroAttrEffect>();
            int skill = term == 60151 ? 106101 : 106102;
            if (term == 60151)
            {
                var p = players.MaxBy(p => Distance(referee,p));
                PutHeroStatus(p,6015102,term,1,0,fx,buff_source.Types.source.Terms);
                AppendAddMoveSyncEffectLocked(p,fx);
                // 60113 亲切裁判：艾米使用主动技能时额外减少目标 1 层心智
                if (Room.RoomTerms.Contains(60113)) ChangeMindStacksLocked(p, -1, fx);
            }
            else
            {
                var candidates = LivingMonsters().Where(m => m.Id != referee.Id && m.Hero.HeroId != 1059 &&
                    m.Hero.MonsterType is not (Hero.Types.MonsterType.PveBoss or Hero.Types.MonsterType.Boss) &&
                    !_penalties.ContainsKey(m.Id)).ToArray();
                var targets = players.Where(p => !HasStatus(p,6015202) && !HasStatus(p,6015203) &&
                    (p.Hero.Attack > 0 || p.Hero.Defense > 0)).ToArray();
                if (candidates.Length == 0 || targets.Length == 0) continue;
                var m = candidates[Random.Shared.Next(candidates.Length)];
                var p = targets[Random.Shared.Next(targets.Length)];
                bool attack = p.Hero.Defense == 0 || p.Hero.Attack > 0 && Random.Shared.Next(2)==0;
                int atk = attack ? Math.Min(2,p.Hero.Attack) : 0;
                int def = attack ? 0 : Math.Min(2,p.Hero.Defense);
                int amount = attack ? atk : def;
                if (amount <= 0) continue;
                _penalties[m.Id] = (p.Id,atk,def);
                AdjustHeroStats(p,-atk,-def,fx);
                AdjustHeroStats(m,atk,def,fx);
                // 将实际转移点数写入 Progress 字段，避免扣除 1 点时误显示为 2。
                PutHeroStatus(p,attack ? 6015202 : 6015203,term,amount,0,fx,buff_source.Types.source.Terms);
                PutHeroStatus(m,attack ? 6015204 : 6015205,term,amount,0,fx,buff_source.Types.source.Terms);
                if (Room.RoomTerms.Contains(60113)) ChangeMindStacksLocked(p, -1, fx);
            }
            int cooldown = Math.Max(1, 3 + GetTermCoolDownFixLocked());
            _refereeNextRound[term] = Room.Round + cooldown;
            OnTerm60011SkillUsedLocked(referee, fx);
            var push = new UseEffectCardS2C { PlayerId = referee.Id, UseSkill = true, SkillId = skill };
            push.SkillCds[skill] = cooldown;
            await _sink.SendPushAsync(CmdIds.UseEffectCardS2C,push);
            await PushHeroAttrsLockedAsync(referee.Id,CauseOrigin.Types.source.Skill,skill,fx);
        }
    }
}
