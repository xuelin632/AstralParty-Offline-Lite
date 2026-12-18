using party.model;
using party.protocol;

namespace OfflineServer.Game;

public sealed partial class GameRoom
{
    private void ChipProgress(Player p, int relic, List<HeroAttrEffect> fx, int? value = null)
    {
        int id = relic * 100 + 1;
        PutHeroStatus(p, id, relic, value ?? (Layers(p, id) + 1), 0, fx, buff_source.Types.source.Relic);
    }

    private void SyncCardAttack(Player p, List<HeroAttrEffect> fx, bool bookmark = false)
    {
        int total = _komachiEffectDmgBonus.GetValueOrDefault(p.Id) + (bookmark || HasRelic(p, 50081) ? 2 : 0);
        if (p.Hero.CardAtk == total) return;
        p.Hero.CardAtk = total;
        fx.Add(new HeroAttrEffect { PlayerId = p.Id, CardAtk = new CardAtkChangeS2C { PlayerId = p.Id, Atk = total } });
    }

    private void SetDoubleDice(Player p, bool fromEvent, List<HeroAttrEffect> fx)
    {
        _turnDoubleDice[p.Id] = true;
        if (!p.Hero.Buffs.Values.Any(b => b.BuffId == 3000201))
            PutHeroStatus(p, 3000201, fromEvent ? 30002 : 21003, 0, 1, fx,
                fromEvent ? buff_source.Types.source.Event : buff_source.Types.source.Card);
    }

    private static void SyncModification(Player p, int value, List<HeroAttrEffect> fx, bool actionEnd = false)
    {
        int old = p.Hero.ModityNum;
        if (old == value) return;
        p.Hero.ModityNum = value;
        fx.Add(new HeroAttrEffect { PlayerId = p.Id, ModifyNum = new HeroModifyNumChangeS2C
        {
            PlayerId = p.Id, OriNum = old, CurrNum = value, ChangeNum = value - old, IsActionEnd = actionEnd
        } });
    }

    private int SingleMoveBonus(Player p) => (_nextBlockMove.Contains(p.Id) ? 2 : 0) + (HasStatus(p,201102) ? 2 : 0)
        + (HasStatus(p, 8000101) ? 3 : 0) - (Layers(p, 6015102) > 0 ? 2 : 0);

    private async Task<int> ConsumeMoveBonusAsync(Player p)
    {
        int bonus = GetEffectiveMoveBonusLocked(p);
        var fx = new List<HeroAttrEffect>();
        _nextBlockMove.Remove(p.Id);
        RemoveBuffByIdLocked(p, 210102, fx);
        RemoveBuffByIdLocked(p, 201102, fx);
        RemoveBuffByIdLocked(p, 8000101, fx);
        RemoveBuffByIdLocked(p, 6015102, fx);
        if (fx.Count > 0)
        {
            AppendAddMoveSyncEffectLocked(p, fx);
            await PushHeroAttrsLockedAsync(p.Id, CauseOrigin.Types.source.HeroBuff, 0, fx);
        }
        return bonus;
    }

    private Buff AddTimedCardStatus(Player p, int id, int card, int rounds, List<HeroAttrEffect> fx)
    {
        var buff = CreateBuff(id, rounds, 1, buff_source.Types.source.Card, card);
        PublishStatus(p, buff, true, fx);
        return buff;
    }

    private void TickLinkEnd(long playerId, Buff b, int remaining, List<HeroAttrEffect> fx)
    {
        var p = GetActor(playerId);
        if (p?.Hero == null || !p.Hero.Buffs.ContainsKey(b.UniqueId)) return;
        b.KeepRound = remaining;
        if (remaining > 0) PublishStatus(p, b, false, fx);
        else
        {
            p.Hero.Buffs.Remove(b.UniqueId);
            fx.Add(new HeroAttrEffect { PlayerId = p.Id, Buff = new HeroBuffChangeS2C
                { PlayerId = p.Id, Buff = b.Clone(), Op = HeroBuffChangeS2C.Types.Oper.Delete } });
        }
    }
}
