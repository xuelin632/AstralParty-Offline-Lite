using OfflineServer.Protocol;
using party.model;
using party.protocol;

internal static partial class Program
{
    // Round-trip actual protobuf frames. The client's CardShowAction is selected
    // by Cause.S, and it takes animation targets from the cached EffectDatas.
    private static async Task CardPresentation(int id)
    {
        using var f = new Fixture();
        var actor = f.Player;
        var target = f.First;
        if (id == 20002) { target = actor; actor.Hero.Hp = 5; }
        if (id == 21003) { target = Actor(2, 101, 2, false); f.Game.Room.Players.Add(target); }
        if (id == 21002) { target = Actor(2, 103, 2, false); f.Game.Room.Players.Add(target); }
        if (id == 21001)
        {
            actor.Hero.HeroId = 122;
            actor.Hero.PveHeroStrengthen = new PveHeroStrengthen { Level = 6, Talent = { 12201 } };
        }
        await PlayChipCard(f, id, target);
        var frames = f.Sink.Frames;
        int ack = Array.FindIndex(frames, m => m.Message is UseEffectCardS2C a && a.CardId == id);
        var attrs = frames.Select(m => m.Message).OfType<UpdateHeroAttrS2C>().ToArray();
        var show = attrs.Where(m => m.Cause?.S == CauseOrigin.Types.source.Card && m.Cause.Id == id).ToArray();
        Require(ack >= 0 && show.Length == 1, $"Card {id} needs a single CardShowAction packet following the ack");
        var fx = show.Single();
        int consume = Array.FindIndex(frames, m => m.Message is UpdateHeroAttrS2C a &&
            a.Cause?.S == CauseOrigin.Types.source.Unknown && a.Cause.Id == 0 &&
            a.EffectDatas.Any(e => e.Card != null && e.PlayerId == actor.Id && e.Card.Cards.Count == 0) &&
            a.EffectDatas.Any(e => e.UseCardNum?.UseCardNum == 0 && e.UseCardNum.UseCardMaxNum == 1));
        Require(consume > ack && consume < Array.FindIndex(frames, m => ReferenceEquals(m.Message, fx)) &&
            fx.PlayerId == actor.Id, $"Card {id} mixed up hand cost, target, or actor");
        if (id == 21003)
        {
            Require(fx.EffectDatas.Count == 0 && attrs.SkipWhile(m => m != fx).Skip(1)
                .Any(m => m.EffectDatas.Any(e => e.PlayerId == target.Id && e.Buff != null)), "Double dice: expected visual then status");
            return;
        }
        if (id == 21002)
        {
            Require(fx.EffectDatas.Single().Card?.PlayerId == target.Id && actor.Hero.Cards.Count == 1 &&
                target.Hero.Cards.Count == 1, "Shared draw must target the ally and preserve the caster draw");
            return;
        }
        int delta = id switch { 21001 => -6, 21007 => -4, 21012 => -3, 21013 => -5, _ => 2 };
        var expected = id == 21007 ? new[] { f.First.Id, f.Second.Id } : new[] { target.Id };
        Require(expected.Order().SequenceEqual(fx.EffectDatas.Select(e => e.PlayerId).Order()) &&
            fx.EffectDatas.All(e => e.Hp?.DamageType == 2 && e.Hp.ChangeHp == delta),
            $"Card {id} incorrect target set or HP effect");
        if (id == 21001)
            Require(actor.Hero.Cards.Count == 1 && f.Second.Hero.Hp == 10 - actor.Hero.Cards[0].BattleCost,
                "Precision Strike must resolve outside the original hit");
        else Require(target.Hero.Hp == (id == 20002 ? 5 : 10) + delta, $"Card {id} applied twice");
    }

    private static async Task CounterPresentation(int reply)
    {
        using var f = new Fixture();
        var other = Actor(2, 101, 2, false);
        other.Hero.TeamId = 11;
        f.Game.Room.MapType = 1;
        f.Game.Room.Players.Add(other);
        other.Hero.Cards.Add((CardInfo)Invoke(f.Game, "CreateCardInfo", reply == 0 ? 20003 : reply));
        await PlayChipCard(f, 20001, other);
        UpdateHeroAttrS2C[] Shots() => f.Sink.Pushes.OfType<UpdateHeroAttrS2C>()
            .Where(m => m.Cause?.S == CauseOrigin.Types.source.Card && m.Cause.Id == 20001).ToArray();
        Require(PendingCommand(f.Game) == CmdIds.UseQuickCardC2S && Shots().Length == 0,
            "Pending counter must not play the laser");
        await f.Game.HandleUseQuickCardAsync(13, new UseQuickCardC2S { CardId = reply }, other.Id);
        Require(Shots().Length == (reply == 20003 ? 0 : 1), "Counter played the wrong number of laser effects");
        if (reply != 20003)
            Require(Shots()[0].EffectDatas.Single().Hp?.PlayerId == (reply == 20015 ? f.Player.Id : other.Id),
                "Laser played on the wrong target");
        Require(f.Player.Hero.Cards.Count == 0 && f.Player.Hero.Hp == (reply == 20015 ? 7 : 10) &&
            other.Hero.Hp == (reply == 0 ? 7 : 10), "Unexpected counter damage or repeated charge");
    }
}
