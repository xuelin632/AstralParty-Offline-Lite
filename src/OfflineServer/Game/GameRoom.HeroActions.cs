using OfflineServer.Protocol;
using party.model;
using party.protocol;

namespace OfflineServer.Game;

public sealed partial class GameRoom
{
    // 这些状态由受益者的行动结束结算，与施法者的回合和全局轮次无关。
    private void FinishHeroAction(Player actor, List<HeroAttrEffect> effects)
    {
        FinishVisitLocked(actor, effects);
        if (RemoveBuffByIdLocked(actor, 1030201, effects) && actor.Hero.Hp > 0)
            PutHeroStatus(actor, 1030101, 10301, 0, 1, effects);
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
                RemoveBuffByIdLocked(victim, 1270101, effects) && GetPlayer(owner) is { } bonnie)
                AddEdgeGold(bonnie, 5, effects);
        }

        foreach (int id in new[] { 1280101, 1280201, 1280202, 1261203 })
        {
            if (!_roundStats.Remove((victim.Id, id), out var stat)) continue;
            AdjustHeroStats(victim, -stat.Atk, -stat.Def, effects);
            RemoveBuffByIdLocked(victim, id, effects);
        }
        if (IsMonsterActor(victim)) return;
        if (victim.Hero.HeroId != 118) ClearActionStats(victim, effects);
        _turnDamageShield.Remove(victim.Id);
        _charges.Remove(victim.Id);
        _ironGuard.Remove(victim.Id);
        FinishVisitLocked(victim, effects);
        foreach (int id in new[] { 1030201, 1071101, 1071102, 1251102, 1270202, 1280102, 1280203 })
            RemoveBuffByIdLocked(victim, id, effects);
        bool refresh = false;
        foreach (int id in new[] { 1090101, 1120101, 1281102, 1290101, 3050101, 3051203, 3051302 })
            refresh |= RemoveBuffByIdLocked(victim, id, effects);
        if (refresh) AppendAddMoveSyncEffectLocked(victim, effects);
    }

    // 反击阶段双方已经互换。只有最初的发起者结算主动挑战被动。
    private async Task FinishChallengeAsync(Player attacker, Player defender)
    {
        var effects = new List<HeroAttrEffect>();
        int skill;
        switch (attacker.Hero.HeroId)
        {
            // Once per whole challenge, including any reply. A defeated player has
            // already lost a crime stack. A defeated pot has no post-fight effect.
            case Lib82016MonsterSinTeapot:
                if (!IsLibrary82016Room || attacker.Hero.Hp <= 0 || !IsMonsterActor(attacker)
                    || defender?.Hero == null || IsMonsterActor(defender)
                    || GetActorCrimeStacksLocked(defender) <= 0) return;
                ChangeLibraryCrimeStacksLocked(defender, -1, effects);
                ChangeLibraryCrimeStacksLocked(attacker, 1, effects);
                SyncSinTeapotCrimeStatBonusLocked(attacker, effects);
                skill = Lib82016SkillSinTeapotThirst;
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
            default:
                return;
        }
        if (effects.Count > 0)
            await PushHeroAttrsLockedAsync(attacker.Id, CauseOrigin.Types.source.Skill, skill, effects);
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
