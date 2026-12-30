using OfflineServer.Protocol;
using party.model;
using party.protocol;

namespace OfflineServer.Game;

public sealed partial class GameRoom
{
    // PVP 邦妮(127) 调查目标倒地后待派发的 12701 事件队列（供同步击倒清理与异步事件结算解耦）。
    private readonly Queue<(long BonnieId, long VictimId)> _pendingBonniePvpInvestigations = new();

    private void ResetPendingBonniePvpInvestigationsLocked() => _pendingBonniePvpInvestigations.Clear();

    private bool TryDequeuePendingBonniePvpInvestigationLocked(out long bonnieId, out long victimId)
    {
        if (_pendingBonniePvpInvestigations.TryDequeue(out var item))
        {
            bonnieId = item.BonnieId;
            victimId = item.VictimId;
            return true;
        }
        bonnieId = 0;
        victimId = 0;
        return false;
    }

    // 这些状态由受益者的行动结束结算，与施法者的回合和全局轮次无关。
    private void FinishHeroAction(Player actor, List<HeroAttrEffect> effects)
    {
        FinishVisitLocked(actor, effects);
        RevertBiteAttackBuffLocked(actor, effects);
        // CORE-03: 1030201 全免伤保持至下回合开始自然到期，不在本人行动末降级为 1030101。
        foreach (int id in new[] { 1110101, 1110201, 1230101, 1230201, 3020101, 3030101 })
            RemoveBuffByIdLocked(actor, id, effects);
        if (RemoveBuffByIdLocked(actor, 3031102, effects))
            AppendAddMoveSyncEffectLocked(actor, effects);
        if (RemoveBuffByIdLocked(actor, IsPveRoom ? 1240202 : 1240102, effects))
            foreach (var owner in _descentTargets.Where(x => x.Value == actor.Id).Select(x => x.Key).ToArray())
                _descentTargets.Remove(owner);

        var slow = actor.Hero.Buffs.Values.FirstOrDefault(b => b.BuffId == 1120101);
        if (slow != null)
        {
            if (slow.KeepRound > 1)
                PutHeroStatus(actor, 1120101, 11201, 1, slow.KeepRound - 1, effects);
            else if (RemoveBuffByIdLocked(actor, 1120101, effects))
                AppendAddMoveSyncEffectLocked(actor, effects);
        }
        if (IsPveRoom) return;
        // 湖沼之王可能在别人的回合触发。
        foreach (var p in Room.Players.Where(x => x.Hero?.HeroId == 126))
        {
            int layers = Layers(p, 1261101);
            if (RemoveBuffByIdLocked(p, 1261101, effects)) AdjustHeroStats(p, -layers, 0, effects);
        }
    }

    private void ClearDefeatedSkillEffects(Player killer, Player victim, List<HeroAttrEffect> effects)
    {
        if (!IsPveRoom)
        {
            if (killer?.Hero?.HeroId == 127 && victim.Hero.MarkNum > 0)
                DealCombatCard(killer, effects);
            if (_investigationOwners.Remove(victim.Id, out long owner) &&
                RemoveBuffByIdLocked(victim, 1270101, effects))
            {
                if (GetPlayer(owner) is { } bonnie)
                    AddEdgeGold(bonnie, 5, effects);
                _pendingBonniePvpInvestigations.Enqueue((owner, victim.Id));
            }
        }

        foreach (int id in new[] { 1280101, 1280201, 1280202, 1261203 })
        {
            if (!_roundStats.Remove((victim.Id, id), out var stat)) continue;
            AdjustHeroStats(victim, -stat.Atk, -stat.Def, effects);
            RemoveBuffByIdLocked(victim, id, effects);
        }
        if (IsMonsterActor(victim)) return;

        // 统一回滚多回合攻防状态（狂暴 2000801、王之力 2100401、岿然不动 2100501、茉莉过载负防），避免逐项扣减导致负值误差。
        if (_timedStatBuffs.Remove(victim.Id, out var statList) && statList.Count > 0)
        {
            int atkRevert = 0;
            int defRevert = 0;
            foreach (var entry in statList)
            {
                atkRevert += entry.DeltaAtk;
                defRevert += entry.DeltaDef;
            }
            AdjustHeroStats(victim, -atkRevert, -defRevert, effects);
        }
        _poisonHealHot.RemoveAll(x => x.Target == victim.Id);
        RevertBiteAttackBuffLocked(victim, effects);
        ClearKingPowerOnDeathLocked(victim, effects);
        ClearNadisCoercionLocked(victim, effects);
        _mollyOverloadDefDebt.Remove(victim.Id);
        _mollyTurnDefDebtOffset.Remove(victim.Id);

        // 清理作为降神目标的关系与对应状态（施法者侧关系由 ClearDescentLocked 负责）。
        foreach (var owner in _descentTargets.Where(x => x.Value == victim.Id).Select(x => x.Key).ToArray())
            _descentTargets.Remove(owner);
        while (RemoveBuffByIdLocked(victim, IsPveRoom ? 1240202 : 1240102, effects)) { }

        if (victim.Hero.HeroId != 118) ClearActionStats(victim, effects);
        _turnDamageShield.Remove(victim.Id);
        _charges.Remove(victim.Id);
        _ironGuard.Remove(victim.Id);
        _mollyBreakPendingNextMove.Remove(victim.Id);
        FinishVisitLocked(victim, effects);

        // 清理普通倒地必须移除的状态实例（严禁触碰 10008 反击数与 50037 诅咒之剑的永久 10091202；10250101 已在 OnTridentDeathCleanupLocked 处理）。
        foreach (int id in new[]
        {
            1030101, 1030201, 1071101, 1071102, 1170101, 1170102,
            1230101, 1230201, 1251102, 1270202, 1280102, 1280203,
            2000601, 2000801, 2100401, 2100501, 3000601, 3030101
        })
        {
            while (RemoveBuffByIdLocked(victim, id, effects)) { }
        }

        bool refresh = false;
        if (_mollyOverloadActive.Remove(victim.Id)) refresh = true;
        if (HasStatus(victim, 10711103) || _timedStats.ContainsKey((victim.Id, 10711103)))
        {
            ConsumeTag(victim, effects);
            refresh = false;
        }
        foreach (int id in new[] { 1090101, 1120101, 1281102, 1290101, 3031102, 3050101, 3051203, 3051302 })
        {
            while (RemoveBuffByIdLocked(victim, id, effects)) refresh = true;
        }
        if (refresh) AppendAddMoveSyncEffectLocked(victim, effects);
    }

    // 反击阶段双方已经互换。只有最初的发起者结算主动挑战被动；同时在此统一结算整场挑战后的筹码（电磁炮/完美的树枝）。
    private async Task FinishChallengeAsync(Player attacker, Player defender)
    {
        var effects = new List<HeroAttrEffect>();
        int skill = 0;
        switch (attacker.Hero.HeroId)
        {
            // Once per whole challenge, including any reply. A defeated player has
            // already lost a crime stack. A defeated pot has no post-fight effect.
            case Lib82016MonsterSinTeapot:
                if (IsLibrary82016Room && attacker.Hero.Hp > 0 && IsMonsterActor(attacker)
                    && defender?.Hero != null && !IsMonsterActor(defender)
                    && GetActorCrimeStacksLocked(defender) > 0)
                {
                    ChangeLibraryCrimeStacksLocked(defender, -1, effects);
                    ChangeLibraryCrimeStacksLocked(attacker, 1, effects);
                    SyncSinTeapotCrimeStatBonusLocked(attacker, effects);
                    skill = Lib82016SkillSinTeapotThirst;
                }
                break;
            case 113:
                ChangeFocus(attacker, -1, effects);
                skill = 11312;
                break;
            case 120 when !_returnToPreMovePhaseAfterRemoteBattle:
                if (!IsPveRoom)
                {
                    foreach (var card in attacker.Hero.Cards.Where(IsCombatCard).ToArray())
                        attacker.Hero.Cards.Remove(card);
                    effects.Add(BuildCardChangeEffect(attacker.Id, attacker.Hero));
                }
                else if (!HasHeroBreak(attacker, 12001) || attacker.Hero.Cards.Count > 5)
                    DiscardFirewallCard(attacker, effects);
                skill = IsPveRoom ? (HasHeroBreak(attacker, 12001) ? 12013 : 12012) : 12011;
                break;
            case 306:
                OnSherryChallengeEndedLocked(attacker, defender, effects);
                skill = IsPveRoom ? 30612 : 30611;
                break;
        }
        if (effects.Count > 0 && skill > 0)
            await PushHeroAttrsLockedAsync(attacker.Id, CauseOrigin.Types.source.Skill, skill, effects);

        // 126 真梦梓：整场挑战结束时精确回退撕咬(10012)写入面板的临时增攻与 1261202 状态。
        foreach (var participant in new[] { attacker, defender })
        {
            if (participant?.Hero?.HeroId != 126) continue;
            var biteEffects = new List<HeroAttrEffect>();
            RevertBiteAttackBuffLocked(participant, biteEffects);
            if (biteEffects.Count > 0)
                await PushHeroAttrsLockedAsync(participant.Id, CauseOrigin.Types.source.Unknown, 0, biteEffects);
        }

        // 整场挑战（含反击）彻底结束后结算 50091 电磁炮与 50096 完美的树枝
        var postRelicEffects = new List<HeroAttrEffect>();
        var extraKilled = new List<Player>();
        TryTriggerRailgunAfterChallengeLocked(attacker, defender, postRelicEffects, extraKilled);
        TryConsumePerfectBranchAfterChallengedLocked(defender, isFightBack: false, postRelicEffects);
        if (postRelicEffects.Count > 0)
            await PushHeroAttrsLockedAsync(attacker.Id, CauseOrigin.Types.source.Battle, 0, postRelicEffects);
        foreach (var km in extraKilled)
            await OnMonsterKilledInPveLockedAsync(attacker, km);
    }

    private async Task SpawnMiniSlimesAsync(Player owner, int lost)
    {
        int count = Math.Min(2, lost / 2);
        if (count == 0 || owner.Hero.Hp <= 0) return;
        var nodes = _board.Nodes.Keys.Where(node => _board.GetDistance(owner.Hero.NodeId, node) <= 3)
            .OrderBy(_ => Random.Shared.Next()).Take(count);
        foreach (int node in nodes)
            await PlaceLandTrapLockedAsync(node, 11211, owner.Id);
    }

    private async Task CollectMiniSlimesAsync(Player p)
    {
        int node = p.Hero.NodeId;
        if (!_landTraps.TryGetValue(node, out var traps) || p.Hero.Hp <= 0) return;
        var effects = new List<HeroAttrEffect>();
        foreach (var slime in traps.Where(t => t.SummonId == 11211).ToArray())
        {
            traps.Remove(slime);
            if (Room.LandBuffs.TryGetValue(node, out var buffs)) buffs.Buffs.Remove(slime.BuffUid);
            HealWithOverflowLocked(p, 1, effects);
            AddCureStacksLocked(p, 1, effects);
        }
        if (effects.Count == 0) return;
        await BroadcastLandBuffNodeLockedAsync(node);
        await PushHeroAttrsLockedAsync(p.Id, CauseOrigin.Types.source.Skill, 11213, effects);
    }
}
