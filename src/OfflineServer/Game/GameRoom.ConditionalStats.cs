using party.model;
using party.protocol;

namespace OfflineServer.Game;

public sealed partial class GameRoom
{
    // 仅追踪本系统持有的条件筹码面板差值，不覆盖角色永久加成与其他临时攻防
    private readonly Dictionary<long, (int Attack, int Defense)> _relicPanel = new();

    private void SyncPanelStatus(Player p, int id, int relic, int value, List<HeroAttrEffect> fx)
    {
        var b = p.Hero.Buffs.Values.FirstOrDefault(x => x.BuffId == id);
        if (value > 0)
        {
            if (b == null || b.Progress != value)
                PutHeroStatus(p, id, relic, value, 0, fx, buff_source.Types.source.Relic);
        }
        else if (b != null) RemoveBuffByIdLocked(p, id, fx);
    }

    private void SyncRelicPanel(Player p, List<HeroAttrEffect> fx)
    {
        if (p?.Hero == null || !IsPveRoom || IsMonsterActor(p)) return;
        var h = p.Hero;
        if (h.SelectRelics.Count == 0 && !_relicPanel.ContainsKey(p.Id)) return;
        bool Has(int id) => HasRelic(p, id);
        bool full = h.MaxHp > 0 && h.Hp >= h.MaxHp;
        bool half = CountsAsHalfHealth(p);
        int atk = 0, def = 0;
        if (Has(50009)) atk += Math.Max(0, h.MaxHp - _baseMaxHpSnapshot.GetValueOrDefault(p.Id, h.MaxHp)) / 2;
        if (full && Has(50010)) atk += 2;
        if (full && Has(50011)) atk += 4;
        if (half && Has(50024)) atk += 8;
        if (Has(50038))
        {
            if (h.Buffs.Values.Any(b => b.BuffId == 10091202)) atk += 5;
            if (h.Buffs.Values.Any(b => b.BuffId == 10081102)) def += 5;
        }
        if (Has(50051) && h.Buffs.Values.Any(b => b.BuffId == 2101001)) def += 4;
        if (Has(50062)) atk += (Layers(p, 10009) + Layers(p, 102001)) / 2;
        int mind = _actorMindStacks.GetValueOrDefault(p.Id, 3);
        if (Has(50072) && mind >= 3) { atk += 2; def += 2; }
        if (Has(50075) && mind >= 3) atk += 2;
        if (Has(50082) && half) atk += 4;
        if (Has(50085) && _actorEnergyStacks.GetValueOrDefault(p.Id) > 7) atk += 2;
        if (Has(50092))
        {
            int crime = Math.Clamp(GetActorCrimeStacksLocked(p), 0, 4);
            atk += crime;
            def += crime;
        }
        int stacks = Has(50096) ? _actorSuperEnergyStacks.GetValueOrDefault(p.Id) : 0;
        atk += stacks * 2;

        var before = _relicPanel.GetValueOrDefault(p.Id);
        if (before != (atk, def))
        {
            AdjustHeroStats(p, atk - before.Attack, def - before.Defense, fx);
            _relicPanel[p.Id] = (atk, def);
        }
        // CORE-28: 若先被挂青之诅咒因低防未扣满 2 点、随后因 50038 等条件加防抬高防御，在此补扣剩余欠债并记入 _blueCurseDefPenalty 以便精准回退。
        if (h.Buffs.Values.Any(b => b.BuffId == 10091202) &&
            _blueCurseDefPenalty.TryGetValue(p.Id, out int appliedBlueDrop) &&
            appliedBlueDrop < 2 && h.Defense > 0)
        {
            int extraDrop = Math.Min(2 - appliedBlueDrop, h.Defense);
            _blueCurseDefPenalty[p.Id] = appliedBlueDrop + extraDrop;
            AdjustHeroStats(p, 0, -extraDrop, fx);
        }
        // 仅同步客户端配置表中存在对应条目的筹码状态图标
        if (Has(50082) || h.Buffs.Values.Any(b => b.BuffId is 5008201 or 5008202))
        {
            // The relic tracker keeps its UID across HP transitions. The client
            // draws the separate skill status only while the bonus is active.
            var tracker = h.Buffs.Values.FirstOrDefault(b => b.BuffId == 5008201);
            bool active = half && Has(50082);
            if (!Has(50082)) RemoveBuffByIdLocked(p, 5008201, fx);
            else if (tracker == null)
                tracker = PutHeroStatus(p, 5008201, 50082, 0, 0, fx, buff_source.Types.source.Relic);
            if (active != HasStatus(p,5008202))
            {
                if (active) PutHeroStatus(p,5008202,50082,0,0,fx);
                else RemoveBuffByIdLocked(p,5008202,fx);
                if (Has(50082))
                {
                    tracker.UseTime = Math.Max(1,tracker.UseTime) + 1;
                    PublishStatus(p,tracker,false,fx);
                }
            }
        }
        if (Has(50075) || h.Buffs.Values.Any(b => b.BuffId is 5007501 or 5007502 or 5007503))
        {
            SyncPanelStatus(p, 5007501, 50075, Has(50075) && mind <= 3 ? 1 : 0, fx);
            SyncPanelStatus(p, 5007502, 50075, Has(50075) && mind <= 3 ? 1 : 0, fx);
            SyncPanelStatus(p, 5007503, 50075, Has(50075) && mind >= 3 ? 1 : 0, fx);
        }
        if (Has(50096) || h.Buffs.Values.Any(b => b.BuffId == 5009602))
            SyncPanelStatus(p, 5009602, 50096, stacks, fx);
    }

    private void SyncRelicChanges(List<HeroAttrEffect> effects)
    {
        if (!IsPveRoom || Room == null) return;
        foreach (var p in Room.Players)
        {
            SyncRelicPanel(p, effects);
            if (p.Hero == null) continue;
            if (effects.Any(e => e?.PlayerId == p.Id && (e.Buff?.Buff?.BuffId == 5007102 ||
                (e.Buff?.Buff?.BuffId == 10470101 && HasRelic(p, 50068)))))
                AppendAddMoveSyncEffectLocked(p, effects);
            foreach (var e in effects)
            {
                if (e?.PlayerId != p.Id || e.AddMove == null) continue;
                int move = GetEffectiveMoveBonusLocked(p);
                e.AddMove.CurrAddMove = Math.Max(0, move);
                e.AddMove.CurrDecMove = Math.Max(0, -move);
            }
        }
    }
}
