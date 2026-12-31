using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using OfflineServer.Data;
using OfflineServer.Protocol;
using party.model;
using party.protocol;

namespace OfflineServer.Game;

/// <summary>
/// GameRoom 全高频地块与交互协议扩展模块：
/// 完整实装 RollGold(5049)、StopOrContinue(5077)、Hospital(5093)、Pursuit(5033)、
/// MonsterPursuit(5213)、Battery(5063)、Destiny(5071)、Lottery(5041/1011)、
/// Gamble(5081/5083/1022)、Divination(5069)、Vendor(5323)、Gimmick(5259)、
/// MindTraining、AskReviveTeammate(5233)、SelectEvent(5317)。
/// </summary>
public sealed partial class GameRoom
{
    private readonly Dictionary<long, int> _hospitalSkipTurns = new();
    private readonly Dictionary<long, int> _destinyNextDmgMod = new(); // 40003(-2) / 40004(+2)
    private int _lotteryPoolGold = 10;
    private int _lotteryTotalTickets;
    private readonly Dictionary<int, List<(long BuffUid, int Amount)>> _groundCoinsByNode = new();
    private Gamble _activeGamble;
    private long _activeGambleTriggerPlayerId;
    private readonly Dictionary<long, (int Cmd, long Sn)> _gamblePrompts = new();
    private int _pendingVendorPrice = 5;
    private long _pendingReviveTeammateId;

    private int GetLotteryBaseGold() => _configs.GetGlobalInt("GAME_LAND_LOTTERY_GOLD_BASE", 10);
    private int GetLotteryAddGold() => _configs.GetGlobalInt("GAME_LAND_LOTTERY_GOLD_ADD", 10);
    private int GetLotteryMaxPickNum()
    {
        var lp = _configs.GetLandParams(LandType.Lottery);
        return lp.Count > 0 && lp[0] > 0 ? lp[0] : 1;
    }

    private void ResetLandsAndEventsStateLocked()
    {
        _hospitalSkipTurns.Clear();
        _destinyNextDmgMod.Clear();
        _lotteryPoolGold = GetLotteryBaseGold();
        _lotteryTotalTickets = 0;
        _groundCoinsByNode.Clear();
        _activeGamble = null;
        _activeGambleTriggerPlayerId = 0;
        _gamblePrompts.Clear();
        _deferredPass = null;
        _pendingVendorPrice = 5;
        _pendingReviveTeammateId = 0;
    }

    // ==================== 1. 摇星币格 (LandType.RollGold -> 5049/5050) ====================

    private async Task TriggerRollGoldLandLockedAsync(Player player, MapNodeData node)
    {
        var table = _configs.GetLandParams(LandType.RollGold);
        if (table.Count == 0) table = new[] { 2, 3, 4, 5, 10 };

        if (!player.IsBot)
        {
            long sn = NextSn();
            _pending = new PendingAction { Sn = sn, CmdId = CmdIds.RollGoldC2S, PlayerId = player.Id, Context = node };
            await PushPredictActionLockedAsync(CmdIds.RollGoldC2S, player.Id, sn, new RollGoldC2S());
            return;
        }

        int idx = Random.Shared.Next(table.Count);
        await _sink.SendPushAsync(CmdIds.RollGoldS2C, new RollGoldS2C { Point = idx });
        int gain = table[idx];
        _ = RunDelayedAsync(1100, () => FinishRollGoldAsync(player.Id, node.Id, gain));
    }

    public async Task HandleRollGoldAsync(long upSn, RollGoldC2S req, long playerId)
    {
        int gain = 3;
        int nodeId = 0;
        await _gate.WaitAsync();
        try
        {
            if (Room?.State != Room.Types.State.Running || _pending?.CmdId != CmdIds.RollGoldC2S
                || _pending.PlayerId != playerId || (upSn != 0 && req.Info?.Sn != _pending.Sn))
            {
                await _sink.RetryActionAsync(CmdIds.RollGoldS2C, upSn, new RollGoldS2C());
                return;
            }
            var table = _configs.GetLandParams(LandType.RollGold);
            if (table.Count == 0) table = new[] { 2, 3, 4, 5, 10 };
            int idx = (_sink is not OfflineServer.Net.HostedRoom && req.DevPoint >= 0 && req.DevPoint < table.Count && req.DevPoint != 0)
                ? req.DevPoint
                : Random.Shared.Next(table.Count);
            gain = table[idx];
            nodeId = (_pending?.Context as MapNodeData)?.Id ?? GetPlayer(playerId)?.Hero?.NodeId ?? 0;

            _pending = null;
            await _sink.SendAckAsync(CmdIds.RollGoldS2C, upSn, new RollGoldS2C { Point = idx });
            Console.WriteLine($"[Land/RollGold] {GetPlayer(playerId)?.Nick} 摇星币下标={idx} -> +{gain} 星币");
        }
        finally { _gate.Release(); }

        _ = RunDelayedAsync(1100, () => FinishRollGoldAsync(playerId, nodeId, gain));
    }

    private async Task FinishRollGoldAsync(long playerId, int nodeId, int gain)
    {
        await _gate.WaitAsync();
        try
        {
            if (Room == null || Room.State != Room.Types.State.Running) return;
            var p = GetPlayer(playerId);
            if (p?.Hero != null)
            {
                int ori = p.Hero.Gold;
                p.Hero.Gold += gain;
                await PushHeroAttrsLockedAsync(p.Id, CauseOrigin.Types.source.Land, nodeId, new[]
                {
                    new HeroAttrEffect
                    {
                        PlayerId = p.Id,
                        Gold = new HeroGoldChangeS2C { PlayerId = p.Id, ChangeGold = gain, OriGold = ori, CurrGold = p.Hero.Gold }
                    }
                });
            }
            await EndCurrentTurnLockedAsync();
        }
        finally { _gate.Release(); }
    }

    // ==================== 2. 路过停留询问 (Born / FillingStation / Gift -> 5077/5078) ====================

    private async Task TriggerStopOrContinuePassLockedAsync(Player player, MapNodeData node)
    {
        if (!player.IsBot)
        {
            long sn = NextSn();
            _pending = new PendingAction { Sn = sn, CmdId = CmdIds.StopOrContinueC2S, PlayerId = player.Id, Context = node };
            await PushPredictActionLockedAsync(CmdIds.StopOrContinueC2S, player.Id, sn, new StopOrContinueC2S());
            return;
        }

        // Bot 决策：能升星、残血、或非对称礼物格可交/拿礼物时选择停留，否则继续前进
        var hero = player.Hero;
        var lt = (LandType)node.LandType;
        int needGold = _configs.GetUpgradeGoldNeed(Room.UpgradePlan, hero.Lv);
        bool wantStop = (lt == LandType.Gift)
            || (hero.Lv < _currentWinStarTarget && hero.Gold >= needGold)
            || (hero.Hp * 2 <= hero.MaxHp && hero.Hp < hero.MaxHp);

        await _sink.SendPushAsync(CmdIds.StopOrContinueS2C, new StopOrContinueS2C { PlayerId = player.Id, Stop = wantStop });
        if (wantStop)
        {
            _currentMoveRemaining = 0;
            await ResolveStopOrContinueLandingLockedAsync(player, node);
        }
        else
        {
            await AdvanceMovementAfterDiceLockedAsync(player);
        }
    }

    public async Task HandleStopOrContinueAsync(long upSn, StopOrContinueC2S req, long playerId)
    {
        await _gate.WaitAsync();
        try
        {
            if (Room == null || Room.State != Room.Types.State.Running)
            {
                await _sink.SendAckAsync(CmdIds.StopOrContinueS2C, upSn, new StopOrContinueS2C { PlayerId = playerId, Stop = req.Stop });
                return;
            }
            var player = GetPlayer(playerId);
            var node = _pending?.Context as MapNodeData ?? _board.GetNode(player?.Hero?.NodeId ?? 0);

            await _sink.SendAckAsync(CmdIds.StopOrContinueS2C, upSn, new StopOrContinueS2C
            {
                PlayerId = playerId,
                Stop = req.Stop
            });

            if (player == null || node == null)
            {
                await EndCurrentTurnLockedAsync();
                return;
            }

            if (req.Stop)
            {
                _currentMoveRemaining = 0;
                await ResolveStopOrContinueLandingLockedAsync(player, node);
            }
            else
            {
                await AdvanceMovementAfterDiceLockedAsync(player);
            }
        }
        finally { _gate.Release(); }
    }

    private async Task ResolveStopOrContinueLandingLockedAsync(Player player, MapNodeData node)
    {
        var lt = (LandType)node.LandType;
        if (Room.MapId == 82017 && lt == LandType.FillingStation)
            await ForestLandingAsync(player);
        if (lt == LandType.Gift && Room.MapType == 7)
        {
            await ResolveAsymmetricalGiftLandLockedAsync(player, node);
            if (await CheckVictoryLockedAsync()) return;
            await EndCurrentTurnLockedAsync();
            return;
        }
        if (await ResolveBornUpgradeLockedAsync(player, node)) return;
        if (await CheckVictoryLockedAsync()) return;
        await EndCurrentTurnLockedAsync();
    }

    // ==================== 3. 医院检查格 (LandType.Hospital -> 5093/5094) ====================

    private async Task TriggerHospitalLandLockedAsync(Player player, MapNodeData node)
    {
        if (!player.IsBot)
        {
            long sn = NextSn();
            _pending = new PendingAction { Sn = sn, CmdId = CmdIds.TriggerHospitalC2S, PlayerId = player.Id, Context = node };
            await PushPredictActionLockedAsync(CmdIds.TriggerHospitalC2S, player.Id, sn, new TriggerHospitalC2S());
            return;
        }

        bool inHospital = player.Hero.Hp < player.Hero.MaxHp || Random.Shared.Next(2) == 0;
        await _sink.SendPushAsync(CmdIds.TriggerHospitalS2C, new TriggerHospitalS2C { PlayerId = player.Id, InHospital = inHospital });
        _ = RunDelayedAsync(inHospital ? 1600 : 1200, () => FinishHospitalAsync(player.Id, node.Id, inHospital));
    }

    public async Task HandleTriggerHospitalAsync(long upSn, TriggerHospitalC2S req, long playerId)
    {
        bool inHospital = false;
        int nodeId = 0;
        await _gate.WaitAsync();
        try
        {
            if (Room == null || Room.State != Room.Types.State.Running)
            {
                await _sink.SendAckAsync(CmdIds.TriggerHospitalS2C, upSn, new TriggerHospitalS2C { PlayerId = playerId, InHospital = false });
                return;
            }
            var p = GetPlayer(playerId);
            nodeId = (_pending?.Context as MapNodeData)?.Id ?? p?.Hero?.NodeId ?? 0;
            // 残血大概率住院回血，满血 40% 被留院观察 / 60% 健康领补助
            inHospital = p?.Hero != null && (p.Hero.Hp < p.Hero.MaxHp ? Random.Shared.Next(100) < 70 : Random.Shared.Next(100) < 40);
            await _sink.SendAckAsync(CmdIds.TriggerHospitalS2C, upSn, new TriggerHospitalS2C
            {
                PlayerId = playerId,
                InHospital = inHospital
            });
            Console.WriteLine($"[Land/Hospital] {p?.Nick} 医院体检结果: {(inHospital ? "住院回血(停1回合)" : "身体健康(领星币)")}");
        }
        finally { _gate.Release(); }

        // 客户端检查动画播放 3 秒（住院额外提示 2 秒）
        _ = RunDelayedAsync(inHospital ? 3400 : 2800, () => FinishHospitalAsync(playerId, nodeId, inHospital));
    }

    private async Task FinishHospitalAsync(long playerId, int nodeId, bool inHospital)
    {
        await _gate.WaitAsync();
        try
        {
            if (Room == null || Room.State != Room.Types.State.Running) return;
            var p = GetPlayer(playerId);
            if (p?.Hero != null)
            {
                var lp = _configs.GetLandParams(LandType.Hospital);
                // 官方 Land.json Hospital.Params=[3,2]：住院回复 2 点生命（lp[1]），健康补助 2 星币（lp[1]）
                int healVal = lp.Count > 1 ? lp[1] : 2;
                int goldVal = lp.Count > 1 ? lp[1] : 2;
                var effects = new List<HeroAttrEffect>();

                if (inHospital)
                {
                    _hospitalSkipTurns[p.Id] = 1;
                    HealWithOverflowLocked(p, healVal, effects);
                }
                else
                {
                    int ori = p.Hero.Gold;
                    p.Hero.Gold += goldVal;
                    effects.Add(new HeroAttrEffect
                    {
                        PlayerId = p.Id,
                        Gold = new HeroGoldChangeS2C { PlayerId = p.Id, ChangeGold = goldVal, OriGold = ori, CurrGold = p.Hero.Gold }
                    });
                }

                if (effects.Count > 0)
                {
                    await PushHeroAttrsLockedAsync(p.Id, CauseOrigin.Types.source.Land, nodeId, effects);
                }
            }
            await EndCurrentTurnLockedAsync();
        }
        finally { _gate.Release(); }
    }

    // ==================== 4. PVP 追击格 (LandType.Pursuit -> 5033/5034) ====================

    private async Task TriggerPursuitLandLockedAsync(Player player, MapNodeData node)
    {
        var targets = Room.Players
            .Where(p => p.Id != player.Id && p.Hero != null && p.Hero.Hp > 0 && p.Hero.TeamId != player.Hero.TeamId)
            .Where(p => (_board.GetNode(p.Hero.NodeId)?.LandType ?? 0) != (int)LandType.Hospital)
            .ToList();

        if (targets.Count == 0)
        {
            await EndCurrentTurnLockedAsync();
            return;
        }

        if (!player.IsBot)
        {
            long sn = NextSn();
            _pending = new PendingAction { Sn = sn, CmdId = CmdIds.PursuitC2S, PlayerId = player.Id, Context = node };
            await PushPredictActionLockedAsync(CmdIds.PursuitC2S, player.Id, sn, new PursuitC2S());
            return;
        }

        var chosen = targets.OrderBy(t => t.Hero.Hp).First();
        await ExecutePursuitToTargetLockedAsync(player, chosen, upSn: 0, isMonsterPursuit: false);
    }

    public async Task HandlePursuitAsync(long upSn, PursuitC2S req, long playerId)
    {
        await _gate.WaitAsync();
        try
        {
            var player = GetPlayer(playerId);
            if (Room == null || Room.State != Room.Types.State.Running || player?.Hero == null)
            {
                await _sink.SendAckAsync(CmdIds.PursuitS2C, upSn, new PursuitS2C { PlayerId = playerId, Exit = true });
                return;
            }
            var target = req.SelectPlayerId > 0 ? GetPlayer(req.SelectPlayerId) : null;
            if (target?.Hero == null || target.Hero.Hp <= 0 || target.Id == playerId
                || target.Hero.TeamId == player.Hero.TeamId
                || _hospitalSkipTurns.GetValueOrDefault(target.Id) > 0
                || (_board.GetNode(target.Hero.NodeId)?.LandType ?? 0) == (int)LandType.Hospital)
            {
                var exitResp = new PursuitS2C
                {
                    PlayerId = playerId,
                    NodeId = player.Hero.NodeId,
                    BackId = player.Hero.BackNodeId,
                    Exit = true
                };
                exitResp.FrontIds.AddRange(player.Hero.FrontNodeIds);
                await _sink.SendAckAsync(CmdIds.PursuitS2C, upSn, exitResp);
                await EndCurrentTurnLockedAsync();
                return;
            }
            await ExecutePursuitToTargetLockedAsync(player, target, upSn, isMonsterPursuit: false);
        }
        finally { _gate.Release(); }
    }

    // ==================== 5. PVE 怪物追击格 (LandType.MonsterPursuit -> 5213/5214) ====================

    private async Task TriggerMonsterPursuitLandLockedAsync(Player player, MapNodeData node)
    {
        var aliveMonsters = Room.Monsters
            .Where(m => m.Hero != null && m.Hero.Hp > 0)
            .ToList();

        if (aliveMonsters.Count == 0)
        {
            // 无存活怪物时给予赏金补贴并推进 1 点进度
            int ori = player.Hero.Gold;
            player.Hero.Gold += 5;
            await PushHeroAttrsLockedAsync(player.Id, CauseOrigin.Types.source.Unknown, node.Id, new[]
            {
                new HeroAttrEffect { PlayerId = player.Id, Gold = new HeroGoldChangeS2C { PlayerId = player.Id, ChangeGold = 5, OriGold = ori, CurrGold = player.Hero.Gold } }
            });
            if (IsPveRoom) await AdvancePveProgressLockedAsync(1);
            await EndCurrentTurnLockedAsync();
            return;
        }

        if (!player.IsBot)
        {
            long sn = NextSn();
            _pending = new PendingAction { Sn = sn, CmdId = CmdIds.MonsterPursuitC2S, PlayerId = player.Id, Context = node };
            await PushPredictActionLockedAsync(CmdIds.MonsterPursuitC2S, player.Id, sn, new MonsterPursuitC2S());
            return;
        }

        var pick = aliveMonsters.OrderBy(m => m.Hero.Hp).First();
        await ExecutePursuitToTargetLockedAsync(player, pick, upSn: 0, isMonsterPursuit: true);
    }

    public async Task HandleMonsterPursuitAsync(long upSn, MonsterPursuitC2S req, long playerId)
    {
        await _gate.WaitAsync();
        try
        {
            var player = GetPlayer(playerId);
            if (Room == null || Room.State != Room.Types.State.Running || player?.Hero == null)
            {
                await _sink.SendAckAsync(CmdIds.MonsterPursuitS2C, upSn, new MonsterPursuitS2C { PlayerId = playerId, Exit = true });
                return;
            }
            if (!CurrentWalker(player) || _pending?.CmdId != CmdIds.MonsterPursuitC2S || _pending.PlayerId != playerId)
            {
                if (upSn != 0) await _sink.SendAckAsync(CmdIds.MonsterPursuitS2C, upSn, new MonsterPursuitS2C { PlayerId = playerId, Exit = true }, 1);
                return;
            }
            _pending = null;
            var monster = req.SelectId > 0 ? GetActor(req.SelectId) : null;
            if (monster?.Hero == null || monster.Hero.Hp <= 0 || !IsMonsterActor(monster))
            {
                var exitResp = new MonsterPursuitS2C
                {
                    PlayerId = playerId,
                    NodeId = player.Hero.NodeId,
                    BackId = player.Hero.BackNodeId,
                    Exit = true
                };
                exitResp.FrontIds.AddRange(player.Hero.FrontNodeIds);
                await _sink.SendAckAsync(CmdIds.MonsterPursuitS2C, upSn, exitResp);
                await EndCurrentTurnLockedAsync();
                return;
            }
            await ExecutePursuitToTargetLockedAsync(player, monster, upSn, isMonsterPursuit: true);
        }
        finally { _gate.Release(); }
    }

    private async Task ExecutePursuitToTargetLockedAsync(Player player, Player target, long upSn, bool isMonsterPursuit)
    {
        int destNodeId = target.Hero.NodeId;
        List<int> fronts;
        int back;
        if (isMonsterPursuit && IsPveRoom)
        {
            fronts = FollowCoopActor(player, target, null, support: false);
            back = -1;
        }
        else
        {
            var destNode = _board.GetNode(destNodeId);
            (fronts, back) = destNode != null ? _board.GetInitialDirection(destNode) : (new List<int>(), -1);
            player.Hero.NodeId = destNodeId;
            player.Hero.BackNodeId = back;
            player.Hero.FrontNodeIds.Clear();
            player.Hero.FrontNodeIds.AddRange(fronts);
        }

        if (isMonsterPursuit)
        {
            var s2c = new MonsterPursuitS2C
            {
                PlayerId = player.Id,
                NodeId = destNodeId,
                BackId = back,
                Exit = false
            };
            s2c.FrontIds.AddRange(fronts);
            if (upSn != 0) await _sink.SendAckAsync(CmdIds.MonsterPursuitS2C, upSn, s2c);
            else await _sink.SendPushAsync(CmdIds.MonsterPursuitS2C, s2c);
        }
        else
        {
            var s2c = new PursuitS2C
            {
                PlayerId = player.Id,
                NodeId = destNodeId,
                BackId = back,
                Exit = false
            };
            s2c.FrontIds.AddRange(fronts);
            if (upSn != 0) await _sink.SendAckAsync(CmdIds.PursuitS2C, upSn, s2c);
            else await _sink.SendPushAsync(CmdIds.PursuitS2C, s2c);
        }

        Console.WriteLine($"[Land/Pursuit] {player.Nick} 传送追击 {target.Nick} @ 格子 {destNodeId}");

        // 突击门没有普通 Place 事件，单独在接战前处理连理接触。
        if (isMonsterPursuit && IsPveRoom && Layers(player, 10470101) > 0)
        {
            var contact = new List<HeroAttrEffect>();
            ResolveLinkContact(player, contact);
            if (contact.Count > 0)
                await PushHeroAttrsLockedAsync(player.Id, CauseOrigin.Types.source.Skill, 104701, contact);
        }

        // PvE gates use the same encounter prompt as walking. The destination land does not trigger.
        _skipLandingAfterBattle = true;
        if (AcademyElection && isMonsterPursuit) _academyPursuit = (player.Id, destNodeId);
        _ = RunDelayedAsync(1300, async () =>
        {
            await _gate.WaitAsync();
            try
            {
                if (Room == null || Room.State != Room.Types.State.Running) return;
                if (player.Hero.Hp > 0 && target.Hero.Hp > 0 && player.Hero.NodeId == target.Hero.NodeId)
                {
                    if (isMonsterPursuit) await TriggerEncounterLockedAsync(player, target);
                    else await StartFightLockedAsync(player, target);
                }
                else
                {
                    _skipLandingAfterBattle = false;
                    await EndCurrentTurnLockedAsync();
                }
            }
            finally { _gate.Release(); }
        });
    }

    // ==================== 6. 炮台格 (LandType.Battery -> 5063/5064) ====================

    private async Task TriggerBatteryLandLockedAsync(Player player, MapNodeData node)
    {
        var targets = Room.Players
            .Where(p => p.Id != player.Id && p.Hero != null && p.Hero.Hp > 0 && p.Hero.TeamId != player.Hero.TeamId)
            .ToList();

        if (targets.Count == 0)
        {
            await EndCurrentTurnLockedAsync();
            return;
        }

        if (!player.IsBot)
        {
            long sn = NextSn();
            var data = new LandChoiceTargetC2S
            {
                LandType = (int)LandType.Battery,
                TargetNum = 1
            };
            foreach (var t in targets) data.CanTargetIds[t.Id] = true;
            _pending = new PendingAction { Sn = sn, CmdId = CmdIds.LandChoiceTargetC2S, PlayerId = player.Id, Context = node };
            await PushPredictActionLockedAsync(CmdIds.LandChoiceTargetC2S, player.Id, sn, data);
            return;
        }

        var pick = targets.OrderBy(t => t.Hero.Hp).First();
        await ExecuteBatteryStrikeLockedAsync(player, node.Id, new[] { pick.Id }, upSn: 0, exit: false);
    }

    public async Task HandleLandChoiceTargetAsync(long upSn, LandChoiceTargetC2S req, long playerId)
    {
        await _gate.WaitAsync();
        try
        {
            var player = GetPlayer(playerId);
            int nodeId = (_pending?.Context as MapNodeData)?.Id ?? player?.Hero?.NodeId ?? 0;
            if (Room == null || Room.State != Room.Types.State.Running || player == null)
            {
                await _sink.SendAckAsync(CmdIds.LandChoiceTargetS2C, upSn, new LandChoiceTargetS2C { PlayerId = playerId, Exit = true });
                return;
            }
            await ExecuteBatteryStrikeLockedAsync(player, nodeId, req.TargetIds, upSn, req.Exit || req.TargetIds.Count == 0);
        }
        finally { _gate.Release(); }
    }

    private async Task ExecuteBatteryStrikeLockedAsync(Player caster, int nodeId, IEnumerable<long> targetIds, long upSn, bool exit)
    {
        // 炮台仅允许指定 1 名存活敌方目标（禁止攻击自己或队友）
        var idList = (targetIds ?? Enumerable.Empty<long>())
            .Distinct()
            .Where(tid =>
            {
                var t = GetActor(tid);
                return t?.Hero != null && t.Hero.Hp > 0 && t.Id != caster.Id && t.Hero.TeamId != caster.Hero.TeamId;
            })
            .Take(1)
            .ToList();
        bool effectiveExit = exit || idList.Count == 0;
        var s2c = new LandChoiceTargetS2C { PlayerId = caster.Id, Exit = effectiveExit };
        s2c.TargetIds.AddRange(idList);
        if (upSn != 0) await _sink.SendAckAsync(CmdIds.LandChoiceTargetS2C, upSn, s2c);
        else await _sink.SendPushAsync(CmdIds.LandChoiceTargetS2C, s2c);

        if (!effectiveExit && idList.Count > 0)
        {
            var lp = _configs.GetLandParams(LandType.Battery);
            int dmg = lp.Count > 0 ? Math.Max(1, Math.Abs(lp[0])) : 2;
            var effects = new List<HeroAttrEffect>();
            var killedMonsters = new List<Player>();
            foreach (long tid in idList)
            {
                var target = GetActor(tid);
                if (target?.Hero == null || target.Hero.Hp <= 0) continue;
                int actualDmg = ApplyDirectDamageModsLocked(target, dmg, effects);
                if (actualDmg <= 0) continue;
                int ori = target.Hero.Hp;
                actualDmg = CommitMonsterDamage(target, actualDmg, effects);
            target.Hero.Hp = Math.Max(0, ori - actualDmg);
                effects.Add(new HeroAttrEffect
                {
                    PlayerId = target.Id,
                    Hp = new HeroHpChangeS2C
                    {
                        PlayerId = target.Id,
                        ChangeHp = IsPveRoom ? -actualDmg : target.Hero.Hp - ori,
                        OriHp = ori,
                        CurrHp = target.Hero.Hp,
                        RealChangeHp = target.Hero.Hp - ori,
                        RealHp = target.Hero.Hp,
                        MaxHp = target.Hero.MaxHp,
                        Killer = target.Hero.Hp == 0 ? caster.Id : 0
                    }
                });
                if (target.Hero.Hp == 0)
                {
                    HandleHeroKilledLocked(caster, target, effects);
                    if (IsMonsterActor(target)) killedMonsters.Add(target);
                }
                else if (target.Hero.Hp < ori)
                {
                    TryTriggerDamagedPassiveLocked(target, effects);
                }
            }
            if (effects.Count > 0)
            {
                await PushHeroAttrsLockedAsync(caster.Id, CauseOrigin.Types.source.Land, nodeId, effects);
            }
            foreach (var km in killedMonsters)
            {
                await OnMonsterKilledInPveLockedAsync(caster, km);
            }
            if (await CheckVictoryLockedAsync()) return;
        }
        await EndCurrentTurnLockedAsync();
    }

    // ==================== 7. 命运格 (LandType.Destiny -> 5071/5072) ====================

    private int PickRandomDestinyId()
    {
        if (_configs.Destiny != null && _configs.Destiny.Infos.Count > 0)
        {
            return _configs.Destiny.Infos[Random.Shared.Next(_configs.Destiny.Infos.Count)].Id;
        }
        return Random.Shared.Next(40001, 40013);
    }

    private async Task TriggerDestinyLandLockedAsync(Player player, MapNodeData node)
    {
        if (!player.IsBot)
        {
            long sn = NextSn();
            _pending = new PendingAction { Sn = sn, CmdId = CmdIds.TriggerDestinyC2S, PlayerId = player.Id, Context = node };
            await PushPredictActionLockedAsync(CmdIds.TriggerDestinyC2S, player.Id, sn, new TriggerDestinyC2S());
            return;
        }

        int destId = PickRandomDestinyId();
        await _sink.SendPushAsync(CmdIds.TriggerDestinyS2C, new TriggerDestinyS2C { PlayerId = player.Id, Id = destId });
        _ = RunDelayedAsync(1800, () => ResolveDestinyEffectAndEndTurnAsync(player.Id, destId));
    }

    public async Task HandleTriggerDestinyAsync(long upSn, TriggerDestinyC2S req, long playerId)
    {
        int destId;
        await _gate.WaitAsync();
        try
        {
            if (Room == null || Room.State != Room.Types.State.Running)
            {
                await _sink.SendAckAsync(CmdIds.TriggerDestinyS2C, upSn, new TriggerDestinyS2C { PlayerId = playerId });
                return;
            }
            destId = PickRandomDestinyId();
            await _sink.SendAckAsync(CmdIds.TriggerDestinyS2C, upSn, new TriggerDestinyS2C
            {
                PlayerId = playerId,
                Id = destId
            });
            Console.WriteLine($"[Land/Destiny] {GetPlayer(playerId)?.Nick} 抽到命运卡 {destId}");
        }
        finally { _gate.Release(); }

        _ = RunDelayedAsync(2100, () => ResolveDestinyEffectAndEndTurnAsync(playerId, destId));
    }

    private async Task ResolveDestinyEffectAndEndTurnAsync(long playerId, int destId)
    {
        await _gate.WaitAsync();
        try
        {
            if (Room == null || Room.State != Room.Types.State.Running) return;
            var p = GetPlayer(playerId);
            if (p?.Hero == null)
            {
                await EndCurrentTurnLockedAsync();
                return;
            }
            var h = p.Hero;
            var effects = new List<HeroAttrEffect>();
            bool needAbandonCheck = false;

            switch (destId)
            {
                case 40001: // 回复 2 点生命
                {
                    HealWithOverflowLocked(p, 2, effects);
                    break;
                }
                case 40002: // 受到 2 点伤害
                {
                    int dmg = ApplyDirectDamageModsLocked(p, 2, effects);
                    if (dmg > 0)
                    {
                        int ori = h.Hp;
                        h.Hp = Math.Max(0, ori - dmg);
                        int realDmg = ori - h.Hp;
                        effects.Add(new HeroAttrEffect { PlayerId = p.Id, Hp = new HeroHpChangeS2C { PlayerId = p.Id, ChangeHp = IsPveRoom ? -dmg : h.Hp - ori, OriHp = ori, CurrHp = h.Hp, RealChangeHp = h.Hp - ori, RealHp = h.Hp, MaxHp = h.MaxHp } });
                        if (h.Hp == 0) HandleHeroKilledLocked(null, p, effects);
                        else if (h.Hp < ori) TryTriggerDamagedPassiveLocked(p, effects);
                        if (realDmg > 0) PropagateSoulLinkDamageLocked(p, realDmg, effects, null, 0);
                    }
                    break;
                }
                case 40003: // 下次受伤 -2
                    _destinyNextDmgMod[p.Id] = -2;
                    RemoveBuffByIdLocked(p, 4000401, effects);
                    PutHeroStatus(p, 4000301, 40003, 1, 0, effects, buff_source.Types.source.Destiny);
                    break;
                case 40004: // 下次受伤 +2
                    _destinyNextDmgMod[p.Id] = +2;
                    RemoveBuffByIdLocked(p, 4000301, effects);
                    PutHeroStatus(p, 4000401, 40004, 1, 0, effects, buff_source.Types.source.Destiny);
                    break;
                case 40005: // 星币翻倍（0 币不增发）
                {
                    int gain = h.Gold;
                    if (gain > 0)
                    {
                        int ori = h.Gold;
                        h.Gold += gain;
                        effects.Add(new HeroAttrEffect { PlayerId = p.Id, Gold = new HeroGoldChangeS2C { PlayerId = p.Id, ChangeGold = gain, OriGold = ori, CurrGold = h.Gold } });
                    }
                    break;
                }
                case 40006: // 损失一半星币
                {
                    int loss = h.Gold / 2;
                    if (loss > 0)
                    {
                        int ori = h.Gold;
                        h.Gold -= loss;
                        effects.Add(new HeroAttrEffect { PlayerId = p.Id, Gold = new HeroGoldChangeS2C { PlayerId = p.Id, ChangeGold = -loss, OriGold = ori, CurrGold = h.Gold } });
                    }
                    break;
                }
                case 40007: // 抽 1 张卡
                case 40008: // 抽 3 张卡
                {
                    int cnt = destId == 40008 ? 3 : 1;
                    DrawCardsAllowOverflowLocked(p, cnt);
                    effects.Add(BuildCardChangeEffect(p.Id, h));
                    needAbandonCheck = true;
                    break;
                }
                case 40009: // 丢 1 张牌
                case 40010: // 丢 3 张牌
                {
                    int drop = Math.Min(destId == 40010 ? 3 : 1, h.Cards.Count);
                    for (int i = 0; i < drop; i++) DiscardRandomCard(p, effects);
                    if (drop > 0) effects.Add(BuildCardChangeEffect(p.Id, h));
                    break;
                }
                case 40011: // 获得 5 星币
                {
                    int ori = h.Gold;
                    h.Gold += 5;
                    effects.Add(new HeroAttrEffect { PlayerId = p.Id, Gold = new HeroGoldChangeS2C { PlayerId = p.Id, ChangeGold = 5, OriGold = ori, CurrGold = h.Gold } });
                    break;
                }
                case 40012: // 损失 5 星币并在当前格掉落地面星币实体(2200)
                {
                    int loss = Math.Min(5, h.Gold);
                    if (loss > 0)
                    {
                        int ori = h.Gold;
                        h.Gold -= loss;
                        effects.Add(new HeroAttrEffect { PlayerId = p.Id, Gold = new HeroGoldChangeS2C { PlayerId = p.Id, ChangeGold = -loss, OriGold = ori, CurrGold = h.Gold } });
                        await PlaceGroundCoinsLockedAsync(h.NodeId, loss);
                    }
                    break;
                }
            }

            if (effects.Count > 0)
            {
                await PushHeroAttrsLockedAsync(p.Id, CauseOrigin.Types.source.Destiny, destId, effects);
            }
            if (await CheckVictoryLockedAsync()) return;
            if (needAbandonCheck && await TryPromptAbandonCardIfOverflowLockedAsync(p)) return;
            await EndCurrentTurnLockedAsync();
        }
        finally { _gate.Release(); }
    }

    private async Task PlaceGroundCoinsLockedAsync(int nodeId, int amount)
    {
        if (Room == null || amount <= 0 || _board.GetNode(nodeId) == null) return;
        long uid = System.Threading.Interlocked.Increment(ref _nextBuffUid);
        if (!_groundCoinsByNode.TryGetValue(nodeId, out var list))
        {
            list = new List<(long BuffUid, int Amount)>();
            _groundCoinsByNode[nodeId] = list;
        }
        list.Add((uid, amount));

        if (!Room.LandBuffs.TryGetValue(nodeId, out var buffArr))
        {
            buffArr = new BuffArray();
            Room.LandBuffs[nodeId] = buffArr;
        }
        var coinBuff = new Buff
        {
            UniqueId = uid,
            BuffIndex = ++_landBuffIndexCounter,
            NodeId = nodeId,
            BuffId = 220001,
            Progress = amount,
            KeepRound = 0,
            Source = new buff_source { S = buff_source.Types.source.Summon, Id = 2200 }
        };
        coinBuff.Chain.Add(coinBuff.Source.Clone());
        buffArr.Buffs[uid] = coinBuff;

        await BroadcastLandBuffNodeLockedAsync(nodeId);
        Console.WriteLine($"[GroundCoin] 在格子 {nodeId} 放置地面星币 SummonId=2200 Amount={amount} Uid={uid}");
    }

    private int CollectGroundCoinsAtNodeLocked(Player collector, int nodeId, List<HeroAttrEffect> effects)
    {
        if (collector?.Hero == null || Room == null) return 0;
        if (!_groundCoinsByNode.TryGetValue(nodeId, out var list) || list.Count == 0) return 0;

        int total = 0;
        Room.LandBuffs.TryGetValue(nodeId, out var buffArr);
        foreach (var entry in list)
        {
            total += entry.Amount;
            buffArr?.Buffs.Remove(entry.BuffUid);
        }
        list.Clear();
        _groundCoinsByNode.Remove(nodeId);
        if (buffArr != null && buffArr.Buffs.Count == 0) Room.LandBuffs.Remove(nodeId);

        if (total > 0)
        {
            int ori = collector.Hero.Gold;
            collector.Hero.Gold += total;
            effects.Add(new HeroAttrEffect
            {
                PlayerId = collector.Id,
                Gold = new HeroGoldChangeS2C { PlayerId = collector.Id, ChangeGold = total, OriGold = ori, CurrGold = collector.Hero.Gold }
            });
        }
        return total;
    }

    private int CollectGroundCoinsInRangeLocked(Player collector, int range, List<HeroAttrEffect> effects, out List<int> affectedNodes)
    {
        affectedNodes = new List<int>();
        if (collector?.Hero == null || Room == null || _board == null || _groundCoinsByNode.Count == 0) return 0;
        int total = 0;
        foreach (int nodeId in _groundCoinsByNode.Keys.ToList())
        {
            if (_board.GetDistance(collector.Hero.NodeId, nodeId) > range) continue;
            int got = CollectGroundCoinsAtNodeLocked(collector, nodeId, effects);
            if (got > 0)
            {
                total += got;
                affectedNodes.Add(nodeId);
            }
        }
        return total;
    }

    private async Task CollectGroundCoinsOnPassLockedAsync(Player collector, int nodeId)
    {
        if (collector?.Hero == null || Room == null || IsMonsterActor(collector) || collector.Hero.Hp <= 0) return;
        var effects = new List<HeroAttrEffect>();
        int got = CollectGroundCoinsAtNodeLocked(collector, nodeId, effects);
        if (got <= 0) return;
        await BroadcastLandBuffNodeLockedAsync(nodeId);
        await PushHeroAttrsLockedAsync(collector.Id, CauseOrigin.Types.source.Land, nodeId, effects);
        Console.WriteLine($"[GroundCoin] {collector.Nick} 在格子 {nodeId} 拾取地面星币 +{got}");
    }

    // ==================== 8. 彩票格 (LandType.Lottery -> 5041/5042 + 1011 开奖) ====================

    private async Task TriggerLotteryLandLockedAsync(Player player, MapNodeData node)
    {
        int limit = _configs.GetGlobalInt("GAME_LAND_LOTTERY_NUMB_LIMIT", 12);
        var available = Enumerable.Range(1, limit).Where(n => !player.Hero.Lotterys.GetValueOrDefault(n)).ToList();
        if (available.Count == 0)
        {
            await EndCurrentTurnLockedAsync();
            return;
        }

        if (!player.IsBot)
        {
            long sn = NextSn();
            _pending = new PendingAction { Sn = sn, CmdId = CmdIds.LotteryChoiceC2S, PlayerId = player.Id, Context = node };
            await PushPredictActionLockedAsync(CmdIds.LotteryChoiceC2S, player.Id, sn, new LotteryChoiceC2S { Num = 1 });
            return;
        }

        int botPick = available[Random.Shared.Next(available.Count)];
        await CommitLotteryChoiceLockedAsync(player, new[] { botPick }, upSn: 0);
    }

    public async Task HandleLotteryChoiceAsync(long upSn, LotteryChoiceC2S req, long playerId)
    {
        await _gate.WaitAsync();
        try
        {
            var player = GetPlayer(playerId);
            if (Room == null || Room.State != Room.Types.State.Running || player?.Hero == null)
            {
                await _sink.SendAckAsync(CmdIds.LotteryChoiceS2C, upSn, new LotteryChoiceS2C { PlayerId = playerId });
                return;
            }
            await CommitLotteryChoiceLockedAsync(player, req.Vals, upSn);
        }
        finally { _gate.Release(); }
    }

    private async Task CommitLotteryChoiceLockedAsync(Player player, IEnumerable<int> vals, long upSn)
    {
        int limit = _configs.GetGlobalInt("GAME_LAND_LOTTERY_NUMB_LIMIT", 12);
        int maxPick = GetLotteryMaxPickNum();
        var available = Enumerable.Range(1, limit)
            .Where(n => !player.Hero.Lotterys.GetValueOrDefault(n))
            .ToList();
        var chosen = vals?
            .Where(v => v >= 1 && v <= limit && !player.Hero.Lotterys.GetValueOrDefault(v))
            .Distinct()
            .Take(maxPick)
            .ToList() ?? new List<int>();
        if (chosen.Count == 0 && available.Count > 0)
        {
            chosen.Add(available[Random.Shared.Next(available.Count)]);
        }

        var s2c = new LotteryChoiceS2C { PlayerId = player.Id };
        s2c.Vals.AddRange(chosen);
        if (upSn != 0) await _sink.SendAckAsync(CmdIds.LotteryChoiceS2C, upSn, s2c);
        else await _sink.SendPushAsync(CmdIds.LotteryChoiceS2C, s2c);

        if (chosen.Count == 0)
        {
            await EndCurrentTurnLockedAsync();
            return;
        }

        int addPerTicket = GetLotteryAddGold();
        var lotChange = new HeroLotteryChangeS2C { PlayerId = player.Id };
        foreach (int v in chosen)
        {
            player.Hero.Lotterys[v] = true;
            lotChange.Lotterys[v] = true;
            _lotteryPoolGold += addPerTicket;
            _lotteryTotalTickets++;
        }
        await PushHeroAttrsLockedAsync(player.Id, CauseOrigin.Types.source.Unknown, 0, new[]
        {
            new HeroAttrEffect { PlayerId = player.Id, Lottery = lotChange }
        });

        Console.WriteLine($"[Land/Lottery] {player.Nick} 购买彩票号码 [{string.Join(",", chosen)}]，当前奖池={_lotteryPoolGold}");

        // 累计满 3 张或每逢 3 轮时直接触发开奖大转盘！
        if (_lotteryTotalTickets >= 3)
        {
            await TriggerLotteryDrawLockedAsync();
            _ = RunDelayedAsync(7500, async () =>
            {
                await _gate.WaitAsync();
                try { if (Room != null && Room.State == Room.Types.State.Running) await EndCurrentTurnLockedAsync(); }
                finally { _gate.Release(); }
            });
            return;
        }

        await EndCurrentTurnLockedAsync();
    }

    private async Task TriggerLotteryDrawLockedAsync()
    {
        int limit = _configs.GetGlobalInt("GAME_LAND_LOTTERY_NUMB_LIMIT", 12);
        int baseGold = GetLotteryBaseGold();
        int winningVal = Random.Shared.Next(1, limit + 1);
        int prize = Math.Max(baseGold, _lotteryPoolGold);
        var winners = Room.Players
            .Where(p => p.Hero != null && p.Hero.Lotterys.GetValueOrDefault(winningVal))
            .ToList();

        var drawS2c = new LotteryDrawS2C { Val = winningVal, AwardGold = prize };
        foreach (var w in winners) drawS2c.PlayerIds.Add(w.Id);
        await _sink.SendPushAsync(CmdIds.LotteryDrawS2C, drawS2c);

        Console.WriteLine($"[LotteryDraw] 彩票开奖号码={winningVal}, 奖池={prize}, 中奖者=[{string.Join(",", winners.Select(w => w.Nick))}]");

        var effects = new List<HeroAttrEffect>();
        if (winners.Count > 0)
        {
            int each = Math.Max(1, prize / winners.Count);
            foreach (var w in winners)
            {
                int ori = w.Hero.Gold;
                w.Hero.Gold += each;
                effects.Add(new HeroAttrEffect { PlayerId = w.Id, Gold = new HeroGoldChangeS2C { PlayerId = w.Id, ChangeGold = each, OriGold = ori, CurrGold = w.Hero.Gold } });
            }
            _lotteryPoolGold = baseGold;
        }
        foreach (var p in Room.Players.Where(x => x.Hero != null))
        {
            p.Hero.Lotterys.Clear();
        }
        _lotteryTotalTickets = 0;

        if (effects.Count > 0)
        {
            await PushHeroAttrsLockedAsync(winners[0].Id, CauseOrigin.Types.source.Unknown, 0, effects);
        }
    }

    // ==================== 9. 赌场格 (LandType.Gamble -> 5081/5083/1022) ====================

    private async Task TriggerGambleLandLockedAsync(Player triggerPlayer, MapNodeData node)
    {
        var lp = _configs.GetLandParams(LandType.Gamble);
        int baseGold = lp.Count > 0 ? lp[0] : 6;
        int betGold = lp.Count > 1 ? lp[1] : 3;

        var hall = new Gamble
        {
            BaseGold = baseGold,
            BetGold = betGold,
            S = Gamble.Types.state.Guess
        };

        int joinableCount = 0;
        foreach (var p in Room.Players.Where(x => x.Hero != null))
        {
            bool isDie = p.Hero.Hp <= 0;
            bool lack = p.Hero.Gold < betGold;
            if (!isDie && !lack) joinableCount++;
            hall.Roles.Add(new GambleRole
            {
                PlayerId = p.Id,
                HeroId = p.Hero.HeroId,
                IsDie = isDie,
                GoldLack = lack,
                BetGold = (!isDie && !lack) ? betGold : 0,
                GuessCode = 0
            });
        }

        if (joinableCount == 0)
        {
            await _sink.SendPushAsync(CmdIds.NoGambleNotifyS2C, new NoGambleNotifyS2C());
            await EndCurrentTurnLockedAsync();
            return;
        }

        _gamblePrompts.Clear();
        _activeGamble = hall;
        _activeGambleTriggerPlayerId = triggerPlayer.Id;

        // Bot 提前选好单(1)/双(2)，人类决定后切入掷骰
        var humans = Room.Players.Where(p => !p.IsBot).ToArray();
        var participants = humans.Where(p => hall.Roles.Any(r => r.PlayerId == p.Id && !r.IsDie && !r.GoldLack)).ToArray();

        foreach (var role in hall.Roles)
        {
            if (humans.Any(p => p.Id == role.PlayerId)) continue;
            if (!role.IsDie && !role.GoldLack)
            {
                role.GuessCode = Random.Shared.Next(1, 3);
            }
        }

        foreach (var human in participants)
        {
            long sn = NextSn();
            _gamblePrompts[human.Id] = (CmdIds.StartGambleC2S, sn);
            await PushPredictActionLockedAsync(CmdIds.StartGambleC2S, human.Id, sn, new StartGambleC2S
            {
                Hall = hall,
                IsExec = true
            });
        }
        if (participants.Length > 0) return;

        // 人类不能参加（阵亡或钱不够）则直接播观战 + 自动结算
        if (humans.Length != 0)
        {
            await _sink.SendPushAsync(CmdIds.GambleObServeS2C, new GambleObServeS2C { Hall = hall });
        }
        await AdvanceGambleToResultLockedAsync();
    }

    private bool IsGamblePrompt(long playerId, int command, long? sn)
    {
        if (Room?.State != Room.Types.State.Running || _activeGamble == null
            || !_gamblePrompts.TryGetValue(playerId, out var expected)
            || expected.Cmd != command || sn != expected.Sn) return false;
        var role = _activeGamble.Roles.FirstOrDefault(r => r.PlayerId == playerId);
        if (role == null || role.IsDie || role.GoldLack) return false;
        return command == CmdIds.StartGambleC2S
            ? _activeGamble.S == Gamble.Types.state.Guess && role.GuessCode == 0
            : _activeGamble.S == Gamble.Types.state.Throw && role.Point == 0;
    }

    public async Task HandleStartGambleAsync(long upSn, StartGambleC2S req, long playerId)
    {
        await _gate.WaitAsync();
        try
        {
            if (!IsGamblePrompt(playerId, CmdIds.StartGambleC2S, req.Info?.Sn) || req.GuessCode is not (1 or 2))
            {
                await _sink.RetryActionAsync(CmdIds.StartGambleS2C, upSn, new StartGambleS2C());
                return;
            }
            _gamblePrompts.Remove(playerId);
            _activeGamble.Roles.First(r => r.PlayerId == playerId).GuessCode = req.GuessCode;
            await _sink.SendAckAsync(CmdIds.StartGambleS2C, upSn, new StartGambleS2C());

            if (_activeGamble.Roles.Any(r => !r.IsDie && !r.GoldLack && r.GuessCode == 0)) return;
            // 切换到 Throw 阶段，让人类点击投掷赌场骰子！
            _activeGamble.S = Gamble.Types.state.Throw;
            foreach (var r in _activeGamble.Roles)
            {
                if (GetPlayer(r.PlayerId)?.IsBot == true && !r.IsDie && !r.GoldLack)
                {
                    r.Point = Random.Shared.Next(1, 7);
                }
            }
            await _sink.SendPushAsync(CmdIds.GambleChangeS2C, new GambleChangeS2C { Hall = _activeGamble });

            foreach (var role in _activeGamble.Roles.Where(r => !r.IsDie && !r.GoldLack && GetPlayer(r.PlayerId)?.IsBot == false))
            {
                long sn = NextSn();
                _gamblePrompts[role.PlayerId] = (CmdIds.GambleThrowDicC2S, sn);
                await PushPredictActionLockedAsync(CmdIds.GambleThrowDicC2S, role.PlayerId, sn, new GambleThrowDicC2S());
            }
        }
        finally { _gate.Release(); }
    }

    public async Task HandleGambleThrowDiceAsync(long upSn, GambleThrowDicC2S req, long playerId)
    {
        await _gate.WaitAsync();
        try
        {
            if (!IsGamblePrompt(playerId, CmdIds.GambleThrowDicC2S, req.Info?.Sn))
            {
                await _sink.RetryActionAsync(CmdIds.GambleThrowDicS2C, upSn, new GambleThrowDicS2C());
                return;
            }
            _gamblePrompts.Remove(playerId);
            int pt = (_sink is not OfflineServer.Net.HostedRoom && req.DevPoint >= 1 && req.DevPoint <= 6) ? req.DevPoint : Random.Shared.Next(1, 7);
            await _sink.SendAckAsync(CmdIds.GambleThrowDicS2C, upSn, new GambleThrowDicS2C
            {
                PlayerId = playerId,
                Point = pt
            });

            _activeGamble.Roles.First(r => r.PlayerId == playerId).Point = pt;
            if (_activeGamble.Roles.Any(r => !r.IsDie && !r.GoldLack && r.Point == 0)) return;

            await AdvanceGambleToResultLockedAsync();
        }
        finally { _gate.Release(); }
    }

    private async Task AdvanceGambleToResultLockedAsync()
    {
        if (_activeGamble == null) return;
        int totalPoint = 0;
        int prizePool = _activeGamble.BaseGold;
        foreach (var r in _activeGamble.Roles)
        {
            if (r.IsDie || r.GoldLack) continue;
            if (r.Point == 0) r.Point = Random.Shared.Next(1, 7);
            totalPoint += r.Point;
            prizePool += r.BetGold;
        }
        bool isOdd = (totalPoint % 2) != 0;
        _activeGamble.IsOdd = isOdd;
        _activeGamble.S = Gamble.Types.state.Result;

        var winners = _activeGamble.Roles
            .Where(r => !r.IsDie && !r.GoldLack && ((r.GuessCode == 1 && isOdd) || (r.GuessCode == 2 && !isOdd)))
            .ToList();
        int share = winners.Count > 0 ? Math.Max(1, prizePool / winners.Count) : 0;

        var effects = new List<HeroAttrEffect>();
        foreach (var r in _activeGamble.Roles)
        {
            if (r.IsDie || r.GoldLack) continue;
            var p = GetPlayer(r.PlayerId);
            if (p?.Hero == null) continue;
            bool won = winners.Contains(r);
            int net = won ? (share - r.BetGold) : -r.BetGold;
            r.GoldChange = won ? share : 0;
            int ori = p.Hero.Gold;
            p.Hero.Gold = Math.Max(0, ori + net);
            effects.Add(new HeroAttrEffect
            {
                PlayerId = p.Id,
                Gold = new HeroGoldChangeS2C { PlayerId = p.Id, ChangeGold = p.Hero.Gold - ori, OriGold = ori, CurrGold = p.Hero.Gold }
            });
        }

        Console.WriteLine($"[Land/Gamble] 赌场开奖总点={totalPoint}({(isOdd ? "单" : "双")}), 奖池={prizePool}, 赢家={winners.Count}人(各得 {share})");
        await _sink.SendPushAsync(CmdIds.GambleChangeS2C, new GambleChangeS2C { Hall = _activeGamble });
        _activeGamble = null;
        _gamblePrompts.Clear();

        if (effects.Count > 0)
        {
            await PushHeroAttrsLockedAsync(_activeGambleTriggerPlayerId, CauseOrigin.Types.source.Unknown, 0, effects);
        }

        _ = RunDelayedAsync(2600, async () =>
        {
            await _gate.WaitAsync();
            try { if (Room != null && Room.State == Room.Types.State.Running) await EndCurrentTurnLockedAsync(); }
            finally { _gate.Release(); }
        });
    }

    // ==================== 10. 占卜格 (LandType.Divination -> 5069/5070) ====================

    private async Task TriggerDivinationLandLockedAsync(Player player, MapNodeData node)
    {
        if (_configs.Divination == null || _configs.Divination.Infos.Count < 2)
        {
            // 若本地未导出 Divination.bin，降级为命运格弹窗确保交互完整不报错
            await TriggerDestinyLandLockedAsync(player, node);
            return;
        }

        var pool = _configs.Divination.Infos.OrderBy(_ => Random.Shared.Next()).Take(2).ToList();
        if (!player.IsBot)
        {
            long sn = NextSn();
            var data = new TriggerDivinationC2S();
            foreach (var d in pool) data.CanChoiceIds.Add(d.Id);
            _pending = new PendingAction { Sn = sn, CmdId = CmdIds.TriggerDivinationC2S, PlayerId = player.Id, Context = node };
            await PushPredictActionLockedAsync(CmdIds.TriggerDivinationC2S, player.Id, sn, data);
            return;
        }

        await ExecuteDivinationChoiceLockedAsync(player, pool[0].Id, upSn: 0);
    }

    public async Task HandleTriggerDivinationAsync(long upSn, TriggerDivinationC2S req, long playerId)
    {
        await _gate.WaitAsync();
        try
        {
            var player = GetPlayer(playerId);
            if (Room == null || Room.State != Room.Types.State.Running || player?.Hero == null)
            {
                await _sink.SendAckAsync(CmdIds.TriggerDivinationS2C, upSn, new TriggerDivinationS2C { PlayerId = playerId });
                return;
            }
            await ExecuteDivinationChoiceLockedAsync(player, req.Id, upSn);
        }
        finally { _gate.Release(); }
    }

    private List<Player> ResolveDivinationTargetsLocked(int targetType)
    {
        var alive = Room.Players.Where(p => p.Hero != null && p.Hero.Hp > 0).ToList();
        if (alive.Count == 0) return alive;

        return (DivinationTargetType)targetType switch
        {
            DivinationTargetType.MaxLevel => alive.Where(p => p.Hero.Lv == alive.Max(x => x.Hero.Lv)).ToList(),
            DivinationTargetType.MinLevel => alive.Where(p => p.Hero.Lv == alive.Min(x => x.Hero.Lv)).ToList(),
            DivinationTargetType.MaxBlood => alive.Where(p => p.Hero.Hp == alive.Max(x => x.Hero.Hp)).ToList(),
            DivinationTargetType.MinBlood => alive.Where(p => p.Hero.Hp == alive.Min(x => x.Hero.Hp)).ToList(),
            DivinationTargetType.MaxGold => alive.Where(p => p.Hero.Gold == alive.Max(x => x.Hero.Gold)).ToList(),
            DivinationTargetType.MinGold => alive.Where(p => p.Hero.Gold == alive.Min(x => x.Hero.Gold)).ToList(),
            DivinationTargetType.MaxCard => alive.Where(p => p.Hero.Cards.Count == alive.Max(x => x.Hero.Cards.Count)).ToList(),
            DivinationTargetType.MinCard => alive.Where(p => p.Hero.Cards.Count == alive.Min(x => x.Hero.Cards.Count)).ToList(),
            _ => alive
        };
    }

    private async Task ExecuteDivinationChoiceLockedAsync(Player player, int divId, long upSn)
    {
        int targetType = (_configs.Divination != null && _configs.Divination.TargetDict.Count > 0)
            ? _configs.Divination.TargetDict.Keys.ElementAt(Random.Shared.Next(_configs.Divination.TargetDict.Count))
            : Random.Shared.Next((int)DivinationTargetType.MaxLevel, (int)DivinationTargetType.MinCard + 1);
        var targets = ResolveDivinationTargetsLocked(targetType);
        var s2c = new TriggerDivinationS2C { PlayerId = player.Id, Id = divId, TargetType = targetType };
        foreach (var t in targets) s2c.TargetIds.Add(t.Id);

        if (upSn != 0) await _sink.SendAckAsync(CmdIds.TriggerDivinationS2C, upSn, s2c);
        else await _sink.SendPushAsync(CmdIds.TriggerDivinationS2C, s2c);

        int rawParam = 0;
        if (_configs.Divination != null && _configs.Divination.InfoDict.TryGetValue(divId, out var divCfg) && divCfg.Params.Count > 0)
        {
            rawParam = divCfg.Params[0];
        }

        _ = RunDelayedAsync(2600, async () =>
        {
            await _gate.WaitAsync();
            try
            {
                if (Room == null || Room.State != Room.Types.State.Running) return;
                var effects = new List<HeroAttrEffect>();
                var overflowPlayers = new List<Player>();

                foreach (var t in targets)
                {
                    if (t?.Hero == null || t.Hero.Hp <= 0) continue;
                    switch (divId)
                    {
                        case 50001: // +5 星币
                        {
                            int gain = rawParam > 0 ? rawParam : 5;
                            int ori = t.Hero.Gold;
                            t.Hero.Gold += gain;
                            effects.Add(new HeroAttrEffect { PlayerId = t.Id, Gold = new HeroGoldChangeS2C { PlayerId = t.Id, ChangeGold = gain, OriGold = ori, CurrGold = t.Hero.Gold } });
                            break;
                        }
                        case 50002: // -5 星币（扣至最低 0）
                        {
                            int loss = Math.Min(t.Hero.Gold, rawParam != 0 ? Math.Abs(rawParam) : 5);
                            if (loss > 0)
                            {
                                int ori = t.Hero.Gold;
                                t.Hero.Gold -= loss;
                                effects.Add(new HeroAttrEffect { PlayerId = t.Id, Gold = new HeroGoldChangeS2C { PlayerId = t.Id, ChangeGold = -loss, OriGold = ori, CurrGold = t.Hero.Gold } });
                            }
                            break;
                        }
                        case 50003: // +2 生命
                        {
                            int heal = rawParam > 0 ? rawParam : 2;
                            HealWithOverflowLocked(t, heal, effects);
                            break;
                        }
                        case 50004: // -2 生命
                        {
                            int dmg = rawParam != 0 ? Math.Abs(rawParam) : 2;
                            DealEventDamageLocked(t, dmg, effects);
                            break;
                        }
                        case 50005: // 抽 1 张牌（允许超上限入手，回合末/后续检查弃牌）
                        {
                            int draw = rawParam > 0 ? rawParam : 1;
                            DrawCardsAllowOverflowLocked(t, draw);
                            effects.Add(BuildCardChangeEffect(t.Id, t.Hero));
                            overflowPlayers.Add(t);
                            break;
                        }
                        case 50006: // 随机弃 1 张牌
                        {
                            int drop = Math.Min(t.Hero.Cards.Count, rawParam != 0 ? Math.Abs(rawParam) : 1);
                            for (int i = 0; i < drop; i++) DiscardRandomCard(t, effects);
                            if (drop > 0) effects.Add(BuildCardChangeEffect(t.Id, t.Hero));
                            break;
                        }
                    }
                }

                if (effects.Count > 0)
                    await PushHeroAttrsLockedAsync(player.Id, CauseOrigin.Types.source.Divination, divId, effects);
                if (await CheckVictoryLockedAsync()) return;

                if (overflowPlayers.Count > 0)
                {
                    await PromptDivinationOverflowQueueLockedAsync(overflowPlayers, 0);
                    return;
                }
                await EndCurrentTurnLockedAsync();
            }
            finally { _gate.Release(); }
        });
    }

    private async Task PromptDivinationOverflowQueueLockedAsync(List<Player> queue, int startIndex)
    {
        for (int i = startIndex; i < queue.Count; i++)
        {
            var candidate = queue[i];
            int nextIndex = i + 1;
            if (await TryPromptAbandonCardIfOverflowLockedAsync(candidate, () => PromptDivinationOverflowQueueLockedAsync(queue, nextIndex)))
                return;
        }
        await EndCurrentTurnLockedAsync();
    }

    // ==================== 11. 游商格 (LandType.Vendor -> 5323/5324) ====================

    private async Task TriggerVendorLandLockedAsync(Player player, MapNodeData node)
    {
        var lp = _configs.GetLandParams(LandType.Vendor);
        int price = HasRelic(player, 50064) ? 3 : (lp.Count > 0 ? lp[0] : 5);
        _pendingVendorPrice = price;

        if (!player.IsBot)
        {
            long sn = NextSn();
            _pending = new PendingAction { Sn = sn, CmdId = CmdIds.VendorBuyCardC2S, PlayerId = player.Id, Context = new MapShopOffer(Room.Round,node.Id,_currentMoveRemaining,price) };
            await PushPredictActionLockedAsync(CmdIds.VendorBuyCardC2S, player.Id, sn, new VendorBuyCardC2S { Gold = price });
            return;
        }

        bool botBuy = player.Hero.Gold >= price;
        await ExecuteVendorBuyLockedAsync(player, botBuy, upSn: 0);
    }

    public async Task HandleVendorBuyCardAsync(long upSn, VendorBuyCardC2S req, long playerId)
    {
        await _gate.WaitAsync();
        try
        {
            var player = GetPlayer(playerId);
            var shop = CheckMapShop(player, CmdIds.VendorBuyCardC2S, req.Info?.Sn is > 0 ? req.Info.Sn : _pending?.Sn ?? -1);
            if (shop == null || req.IsBuy && player.Hero.Gold < shop.Price)
            {
                if (upSn != 0) await _sink.RetryActionAsync(CmdIds.VendorBuyCardS2C, upSn,
                    new VendorBuyCardS2C { PlayerId = playerId }, ShopRetry(player, CmdIds.VendorBuyCardC2S));
                return;
            }
            _pending = null;
            _pendingVendorPrice = shop.Price;
            await ExecuteVendorBuyLockedAsync(player, req.IsBuy, upSn);
        }
        finally { _gate.Release(); }
    }

    private async Task ExecuteVendorBuyLockedAsync(Player player, bool isBuy, long upSn)
    {
        int price = _pendingVendorPrice;
        bool bought = isBuy && player.Hero.Gold >= price;
        var s2c = new VendorBuyCardS2C { PlayerId = player.Id, IsBuy = bought };
        if (upSn != 0) await _sink.SendAckAsync(CmdIds.VendorBuyCardS2C, upSn, s2c);
        else await _sink.SendPushAsync(CmdIds.VendorBuyCardS2C, s2c);

        if (bought)
        {
            var lp = _configs.GetLandParams(LandType.Vendor);
            int roll = Random.Shared.Next(100);
            int cardId = roll < 40 ? (lp.Count > 1 ? lp[1] : 21014)
                       : roll < 70 ? (lp.Count > 3 ? lp[3] : 21015)
                       : (lp.Count > 5 ? lp[5] : 21016);

            int ori = player.Hero.Gold;
            player.Hero.Gold -= price;
            player.Hero.Cards.Add(CreateCardInfo(cardId));
            await PushHeroAttrsLockedAsync(player.Id, CauseOrigin.Types.source.ShopBuy, cardId, new[]
            {
                new HeroAttrEffect { PlayerId = player.Id, Gold = new HeroGoldChangeS2C { PlayerId = player.Id, ChangeGold = -price, OriGold = ori, CurrGold = player.Hero.Gold } },
                BuildCardChangeEffect(player.Id, player.Hero)
            });
            Console.WriteLine($"[Land/Vendor] {player.Nick} 花费 {price} 星币从游商购得卡牌 {cardId}");
            if (await TryPromptAbandonCardIfOverflowLockedAsync(player)) return;
        }
        if (IsPveRoom && _currentMoveRemaining > 0)
            await AdvanceMovementAfterDiceLockedAsync(player);
        else await EndCurrentTurnLockedAsync();
    }

    // ==================== 12. 机关格 (LandType.Gimmick -> 5259/5260) & 心智训练格 ====================

    private async Task TriggerGimmickLandLockedAsync(Player player, MapNodeData node)
    {
        if (!player.IsBot)
        {
            long sn = NextSn();
            _pending = new PendingAction { Sn = sn, CmdId = CmdIds.SelectMechanismC2S, PlayerId = player.Id, Context = node };
            await PushPredictActionLockedAsync(CmdIds.SelectMechanismC2S, player.Id, sn, new SelectMechanismC2S());
            return;
        }
        await ExecuteSelectMechanismLockedAsync(player, select: true, node, upSn: 0);
    }

    public async Task HandleSelectMechanismAsync(long upSn, SelectMechanismC2S req, long playerId)
    {
        await _gate.WaitAsync();
        try
        {
            var player = GetPlayer(playerId);
            var node = _pending?.Context as MapNodeData ?? _board.GetNode(player?.Hero?.NodeId ?? 0);
            if (Room == null || Room.State != Room.Types.State.Running || player?.Hero == null || node == null)
            {
                await _sink.SendAckAsync(CmdIds.SelectMechanismS2C, upSn, new SelectMechanismS2C { PlayerId = playerId, Select = false });
                return;
            }
            await ExecuteSelectMechanismLockedAsync(player, req.Select, node, upSn);
        }
        finally { _gate.Release(); }
    }

    private async Task ExecuteSelectMechanismLockedAsync(Player player, bool select, MapNodeData node, long upSn)
    {
        var s2c = new SelectMechanismS2C { PlayerId = player.Id, Select = select };
        if (upSn != 0) await _sink.SendAckAsync(CmdIds.SelectMechanismS2C, upSn, s2c);
        else await _sink.SendPushAsync(CmdIds.SelectMechanismS2C, s2c);

        if (select)
        {
            // 启动地图机关：传送至远处有利格（优先筹码/商店/随机非出生点）并推进 1 点进度
            var destCandidates = _board.Nodes.Values.Where(n => n.Id != node.Id && n.LandType != (int)LandType.BloodLoss).ToList();
            if (destCandidates.Count > 0)
            {
                var dest = destCandidates[Random.Shared.Next(destCandidates.Count)];
                var (fronts, back) = _board.GetInitialDirection(dest);
                player.Hero.NodeId = dest.Id;
                player.Hero.BackNodeId = back;
                player.Hero.FrontNodeIds.Clear();
                player.Hero.FrontNodeIds.AddRange(fronts);
                await PushHeroAttrsLockedAsync(player.Id, CauseOrigin.Types.source.Land, node.Id, new[]
                {
                    new HeroAttrEffect { PlayerId = player.Id, Place = new HeroPlaceChangeS2C { PlayerId = player.Id, Place = BuildHeroPlace(player.Hero) } }
                });
            }
            if (IsPveRoom) await AdvancePveProgressLockedAsync(1);
        }
        await EndCurrentTurnLockedAsync();
    }

    private async Task TriggerMindTrainingLandLockedAsync(Player player, MapNodeData node)
    {
        // 思维强化格（Land 27，Params=[-2, 1]）：主动技能冷却 -2，获得 1 层【心智】
        var lp = _configs.GetLandParams(LandType.MindTraining);
        int cdReduce = lp.Count > 0 ? Math.Abs(lp[0]) : 2;
        int mindGain = lp.Count > 1 ? Math.Max(1, lp[1]) : 1;
        var effects = new List<HeroAttrEffect>();

        ReduceHeroSkillCdLocked(player, cdReduce, effects);
        if (Room.MapId == 83003 || HasStatus(player, 10012))
        {
            ChangeMindStacksLocked(player, mindGain, effects);
        }

        if (effects.Count > 0)
        {
            await PushHeroAttrsLockedAsync(player.Id, CauseOrigin.Types.source.Land, node.Id, effects);
        }
        await EndCurrentTurnLockedAsync();
    }

    // ==================== 13. PVE 路过倒地队友施救 (5233/5234 AskReviveTeammate) ====================

    private async Task TriggerAskReviveTeammateLockedAsync(Player rescuer, Player downedAlly)
    {
        _pendingReviveTeammateId = downedAlly.Id;
        if (!rescuer.IsBot)
        {
            long sn = NextSn();
            _pending = new PendingAction { Sn = sn, CmdId = CmdIds.AskReviveTeammateC2S, PlayerId = rescuer.Id, Context = downedAlly };
            await PushPredictActionLockedAsync(CmdIds.AskReviveTeammateC2S, rescuer.Id, sn, new AskReviveTeammateC2S
            {
                AskPlayerId = downedAlly.Id,
                Gold = 0
            });
            return;
        }
        // Bot 100% 救助倒地队友
        await ExecuteReviveTeammateLockedAsync(rescuer, downedAlly, isRevive: true, upSn: 0);
    }

    public async Task HandleAskReviveTeammateAsync(long upSn, AskReviveTeammateC2S req, long playerId)
    {
        await _gate.WaitAsync();
        try
        {
            var rescuer = GetPlayer(playerId);
            var ally = (_pending?.Context as Player) ?? GetPlayer(_pendingReviveTeammateId);
            if (Room == null || Room.State != Room.Types.State.Running || rescuer == null || ally == null)
            {
                await _sink.SendAckAsync(CmdIds.AskReviveTeammateS2C, upSn, new AskReviveTeammateS2C { PlayerId = playerId, IsRevive = false });
                return;
            }
            await ExecuteReviveTeammateLockedAsync(rescuer, ally, req.IsRevive, upSn);
        }
        finally { _gate.Release(); }
    }

    private async Task ExecuteReviveTeammateLockedAsync(Player rescuer, Player ally, bool isRevive, long upSn)
    {
        var s2c = new AskReviveTeammateS2C
        {
            PlayerId = rescuer.Id,
            AskPlayerId = ally.Id,
            IsRevive = isRevive
        };
        if (upSn != 0) await _sink.SendAckAsync(CmdIds.AskReviveTeammateS2C, upSn, s2c);
        else await _sink.SendPushAsync(CmdIds.AskReviveTeammateS2C, s2c);

        _pendingReviveTeammateId = 0;

        if (isRevive && ally.Hero != null && ally.Hero.Hp <= 0)
        {
            ally.Hero.ReviveRoundNum = 0;
            int reviveHp = Math.Max(1, ally.Hero.MaxHp);
            ally.Hero.Hp = reviveHp;
            await PushHeroAttrsLockedAsync(rescuer.Id, CauseOrigin.Types.source.Unknown, 0, new[]
            {
                new HeroAttrEffect
                {
                    PlayerId = ally.Id,
                    Hp = new HeroHpChangeS2C
                    {
                        PlayerId = ally.Id,
                        ChangeHp = reviveHp,
                        OriHp = 0,
                        CurrHp = reviveHp,
                        RealChangeHp = reviveHp,
                        RealHp = reviveHp,
                        MaxHp = ally.Hero.MaxHp
                    }
                }
            });
            Console.WriteLine($"[PVE/Revive] {rescuer.Nick} 成功拉起倒地队友 {ally.Nick} (HP={reviveHp}/{ally.Hero.MaxHp})");
            _currentMoveRemaining = 0;
            await EndCurrentTurnLockedAsync();
            return;
        }

        // 放弃救助则继续走完剩余步数
        await ResumeMovementOrLandLockedAsync(rescuer);
    }

    // ==================== 14. 多选事件协议 (5317/5318 SelectEvent) ====================

    private async Task BeginFannyEventLockedAsync(Player caster)
    {
        int first = PickRandomEventId(), second = PickRandomEventId(first);
        if (caster.IsBot || second == 0)
        {
            int chosen = second != 0 && Random.Shared.Next(2) == 1 ? second : first;
            await StartSelectedEventLockedAsync(caster.Id, chosen, 0);
            return;
        }

        long sn = NextSn();
        _pending = new PendingAction
        {
            Sn = sn, CmdId = CmdIds.SelectEventC2S, PlayerId = caster.Id, Context = new[] { first, second }
        };
        await PushPredictActionLockedAsync(CmdIds.SelectEventC2S, caster.Id, sn,
            new SelectEventC2S { Events = { first, second } });
    }

    public async Task HandleSelectEventAsync(long upSn, SelectEventC2S req, long playerId)
    {
        await _gate.WaitAsync();
        try
        {
            if (Room?.State != Room.Types.State.Running || _pending?.CmdId != CmdIds.SelectEventC2S
                || _pending.PlayerId != playerId || req.Info?.Sn != _pending.Sn
                || _pending.Context is not int[] offered || req.Idx < 0 || req.Idx >= offered.Length
                || (req.Events.Count != 0 && !req.Events.SequenceEqual(offered)))
            {
                await _sink.RetryActionAsync(CmdIds.SelectEventS2C, upSn, new SelectEventS2C { PlayerId = playerId });
                return;
            }
            _pending = null;
            await StartSelectedEventLockedAsync(playerId, offered[req.Idx], upSn);
        }
        finally { _gate.Release(); }
    }

    private async Task StartSelectedEventLockedAsync(long playerId, int eventId, long upSn)
    {
        var result = new SelectEventS2C { PlayerId = playerId, EventId = eventId };
        if (upSn == 0) await _sink.SendPushAsync(CmdIds.SelectEventS2C, result);
        else await _sink.SendAckAsync(CmdIds.SelectEventS2C, upSn, result);
        await _sink.SendPushAsync(CmdIds.TriggerEventS2C, BuildEventNoticeLocked(playerId, eventId));
        _ = RunDelayedAsync(2200, () => ResolveEventAsync(playerId, eventId, resumeSkill: true));
    }

    // ==================== 辅助：统一伤害免疫 / 命运增减 / 鼠鼠护盾过滤 ====================

    private int ApplyDirectDamageModsLocked(Player target, int rawDamage, List<HeroAttrEffect> effects = null)
        => ApplyIncomingDamageLocked(target, rawDamage, effects, false);

    private int ApplyIncomingDamageLocked(Player target, int rawDamage, List<HeroAttrEffect> effects, bool battle)
    {
        if (rawDamage <= 0 || target?.Hero == null) return 0;

        // 1. 阿兰娜(103) 铁处女全免伤：免疫一切来源的伤害（不消耗命运卡/护盾）
        if (IsAlanaDamageImmuneLocked(target))
        {
            Console.WriteLine($"[Skill/103] {target.Nick} 铁处女免伤生效，免疫 {rawDamage} 点伤害");
            return 0;
        }

        // 1.5 医院住院免伤：住院期间免疫一切来源的伤害
        if (!IsMonsterActor(target) && _hospitalSkipTurns.GetValueOrDefault(target.Id) > 0)
        {
            Console.WriteLine($"[Land/Hospital] {target.Nick} 住院免伤生效，免疫 {rawDamage} 点伤害");
            return 0;
        }

        // 标记层数参与筹码与技能计算，PVP/PVE 通用易伤固定为 1（CORE-30）。
        int dmg = rawDamage + (target.Hero.MarkNum > 0 ? 1 : 0);
        if (!IsPveRoom && target.Hero.HeroId == 110) dmg++;
        if (!IsPveRoom && target.Hero.HeroId == 126) dmg = Math.Max(0, dmg - Layers(target, 1261101));
        if (_vulnerableTargets.GetValueOrDefault(target.Id) > 0) dmg++;
        dmg += target.Hero.Buffs.Values.Count(b => b.BuffId == 2000801);
        if (_vulnerableCaster.ContainsKey(target.Id)) dmg++;
        // 2. 命运格下次受伤增减
        if (_destinyNextDmgMod.Remove(target.Id, out int mod))
        {
            dmg = Math.Max(0, dmg + mod);
            RemoveBuffByIdLocked(target, mod < 0 ? 4000301 : 4000401, effects ?? new());
        }
        // 2.5 事件 30020 人人平等：下次受到伤害 -10（一次性消耗）
        if (dmg > 0 && RemoveBuffByIdLocked(target, 3002001, effects ?? new()))
        {
            dmg = Math.Max(0, dmg - 10);
        }

        if (dmg > 0 && RemoveBuffByIdLocked(target, 6020102, effects ?? new())) dmg = Math.Max(0, dmg - 3);
        if (HasStatus(target, 8000001)) dmg = Math.Max(0, dmg - 2);
        dmg = Math.Max(0, dmg - GetTerm60114BossDamageReductionLocked(target) - GetTerm60005DamageReductionLocked(target) - GetLuckyStarDamageReductionLocked(target));
        dmg = ApplySherryFriendGuardLocked(target, dmg);
        dmg = ApplyLibrary82016TrueCulpritDamageModLocked(target, dmg);

        // 鼠鼠护盾只抵挡下一次伤害。
        if (dmg > 0 && _turnDamageShield.TryGetValue(target.Id, out int shield) && shield > 0)
        {
            int blocked = Math.Min(dmg, shield);
            dmg = Math.Max(0, dmg - blocked);
            _turnDamageShield.Remove(target.Id);
            if (effects != null)
            {
                RemoveBuffByIdLocked(target, IsPveRoom ? 1071101 : 1071102, effects);
            }
            else
            {
                var shieldBuff = target.Hero.Buffs.Values.FirstOrDefault(b => b.BuffId is 1071101 or 1071102);
                if (shieldBuff != null) target.Hero.Buffs.Remove(shieldBuff.UniqueId);
            }
            Console.WriteLine($"[Skill/107] {target.Nick} 鼠鼠护盾抵挡 {blocked} 点伤害 (剩余={dmg})");
        }

        if (!battle && HasMonsterPassive(target,107812)) dmg = Math.Max(0,dmg-3);
        return LimitBranchDamage(target, ApplyRelicDefenderDamageModLocked(target, dmg, effects ?? new List<HeroAttrEffect>()));
    }
}
