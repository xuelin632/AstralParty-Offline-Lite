using OfflineServer.Protocol;
using party.model;
using party.protocol;

internal static partial class Program
{
    private static async Task CheckSkillMenuAndSkip(Fixture f, params int[] cards)
    {
        var player = f.Player;
        await Until(() => PendingCommand(f.Game) == CmdIds.UseEffectCardC2S &&
            Get<object>(f.Game, "_battle") == null, "Skill did not return to card selection");
        var action = f.Sink.Pushes.OfType<PredictActionS2C>().Last().Actions.Single();
        var menu = UseEffectCardC2S.Parser.ParseFrom(action.Data);
        Require(action.Id == CmdIds.UseEffectCardC2S && action.PlayerId == player.Id &&
            Get<int>(f.Game, "_currentTurnIndex") == 0 && menu.NotUseSkill &&
            menu.CanUseCardIds.SequenceEqual(cards), "Wrong seat, legal cards or skill cooldown");
        await f.Game.HandleUseEffectCardAsync(713, new UseEffectCardC2S { Info = new ActionInfo { Sn = action.Sn } }, player.Id);
        var roll = f.Sink.Pushes.OfType<PredictActionS2C>().Last().Actions.Single();
        Require(roll.Id == CmdIds.ThrowDiceC2S && roll.PlayerId == player.Id && roll.Sn != action.Sn &&
            ThrowDiceC2S.Parser.ParseFrom(roll.Data).IsMoveNow, "Only the current skip should trigger immediate movement");
    }

    private static async Task SkillFollowUp(string scenario)
    {
        int role = scenario switch { "shop" => 101, "extra" => 104, "pvp" or "gift" or "card" => 103, _ => 114 };
        using var f = F(role, role == 114 ? 11401 : 0);
        var g = f.Game;
        var p = f.Player;
        var h = p.Hero;
        h.UseCardMaxNum = 1;
        h.Gold = 18;
        var ally = Add(f, 112, 3);
        f.First.Hero.PlayerId = f.First.Id;
        f.First.Hero.NodeId = 3;
        g.Room.MapId = 82012;
        var used = Get<Dictionary<long, int>>(g, "_turnCardUsedCount");
        Card(f, p, 10001);
        Card(f, p, 10007);
        if (scenario is "pvp" or "gift")
        {
            bool gift = scenario == "gift";
            g.Room.MapId = gift ? 82009 : 81003;
            g.Room.MapType = gift ? 7 : 1;
            g.Room.Monsters.Clear();
            if (gift) h.TeamId = 20;
            ally.Hero.TeamId = gift ? 10 : 11;
            await Cast(f);
            if (gift) await CheckSkillMenuAndSkip(f);
            else Require(PendingCommand(g) == CmdIds.ThrowDiceC2S, "PvP flow changed");
            return;
        }
        if (scenario == "shop")
        {
            await Cast(f);
            party.model.Action Last() => f.Sink.Pushes.OfType<PredictActionS2C>().Last().Actions.Single();
            var first = Last();
            Require(first.Id == CmdIds.PVEShopBuyC2S && PVEShopBuyC2S.Parser.ParseFrom(first.Data).IsRemote, "Remote shop not offered");
            await g.HandlePveShopBuyAsync(709, new PVEShopBuyC2S { AssistPlayer = ally.Id, Info = new ActionInfo { Sn = first.Sn } }, p.Id);
            var current = Last();
            Require(current.Id == first.Id && current.Sn != first.Sn &&
                PVEShopBuyC2S.Parser.ParseFrom(current.Data).AssistPlayer == ally.Id, "Shop refresh lost the transfer");
            var snapshot = h.Clone();
            await g.HandlePveShopBuyAsync(710, new PVEShopBuyC2S { IsClose = true, Info = new ActionInfo { Sn = first.Sn } }, p.Id);
            Require(f.Sink.Frames.Single(x => x.UpSn == 710).Error != 0 && snapshot.Equals(h) &&
                Get<long>(Get<object>(g, "_pending"), "Sn") == current.Sn, "Stale close consumed the current shop");
            await g.HandlePveShopBuyAsync(711, new PVEShopBuyC2S { IsClose = true, Info = new ActionInfo { Sn = current.Sn } }, p.Id);
            await CheckSkillMenuAndSkip(f);
            return;
        }
        if (scenario == "card")
        {
            h.UseCardMaxNum = 2;
            h.SkillCds[(int)Invoke(g, "GetPlayerActiveSkillId", p)] = 3;
            Card(f, p, 20006);
            await g.HandleUseEffectCardAsync(709, new UseEffectCardC2S { CardId = 20006 }, p.Id);
            Require(used[p.Id] == 1 && PendingCommand(g) == CmdIds.ThrowDiceC2S, "Ordinary card flow changed");
            return;
        }
        if (scenario == "extra")
        {
            Card(f, p, 20006);
            await g.HandleUseEffectCardAsync(709, new UseEffectCardC2S { CardId = 20006 }, p.Id);
            Require(used[p.Id] == 1 && PendingCommand(g) == CmdIds.UseEffectCardC2S, "Skill must still be usable");
            await Cast(f);
            Require(h.UseCardMaxNum == 2 && used[p.Id] == 1, "Extra play not granted");
            await CheckSkillMenuAndSkip(f);
            return;
        }
        if (scenario is "spent" or "legal") Card(f, p, 20006);
        if (scenario == "spent") used[p.Id] = 1;
        await Cast(f, target: f.First.Id);
        if (scenario == "spent")
        {
            var roll = f.Sink.Pushes.OfType<PredictActionS2C>().Last().Actions.Single();
            Require(roll.Id == CmdIds.ThrowDiceC2S && roll.PlayerId == p.Id &&
                !ThrowDiceC2S.Parser.ParseFrom(roll.Data).IsMoveNow, "Spent quota must lead to a manual roll");
            return;
        }
        await CheckSkillMenuAndSkip(f, scenario == "legal" ? new[] { 20006 } : Array.Empty<int>());
    }
}
