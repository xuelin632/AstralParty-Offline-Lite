using OfflineServer.Game;
using party.model;
using party.protocol;

internal static partial class Program
{
    private static async Task RoleInvestigationRewards(bool byKill)
    {
        using var f = new Fixture(14);
        var g = f.Game;
        g.Room.MapId = 82007;
        g.Room.Difficulty = 3;
        var fenny = f.Player;
        var bonnie = Actor(2,127,2,false);
        var rin = Actor(3,121,3,false);
        g.Room.Players.Add(bonnie);
        g.Room.Players.Add(rin);
        int before = fenny.Hero.Gold;
        if (byKill)
        {
            await Call(g, "ResolveActiveSkillLockedAsync", bonnie,
                new UseEffectCardC2S { SkillId = 12702, UseSkill = true, TargetIds = {f.First.Id} }, 1L);
            f.First.Hero.Hp = 0;
            await Call(g, "OnMonsterKilledInPveLockedAsync", fenny, f.First);
            var notice = f.Sink.Pushes.OfType<TriggerEventS2C>().Last();
            Require(notice.EventId == 12702 && notice.PlayerId == fenny.Id, "Fenny is not the event trigger");
        }
        else await Call(g, "ResolveEventAsync", fenny.Id, 12702, true);
        Require(Status(fenny,1270202) != null && Status(bonnie,1270202) != null && f.Second.Hero.MarkNum == 1, "Investigation not resolved");
        int pages = rin.Hero.Cards.Count(x => x.CardId == 20031);
        int income = fenny.Hero.Gold - before;
        string result = $"byKill={byKill} pages={pages} fennyIncome={income}";
        Console.WriteLine("OBS Bonnie " + result);
        Require(pages == 1, result);
    }

    // The two raw die values in this test exclude permanent and temporary speed bonuses.
    private static async Task RoleLukaDice(bool bot)
    {
        const int repeats = 32;
        var samples = new List<int>();
        for (int i = 0; i < repeats; i++)
        {
            using var f = new Fixture(14);
            var p = f.Player;
            var g = f.Game;
            g.Room.MapId = 82007;
            g.Room.Difficulty = 3;
            p.Hero.HeroId = 119;
            int skill = (i % 2 == 0) ? 11902 : 11903;
            await Call(g, "ResolveActiveSkillLockedAsync", p,
                new UseEffectCardC2S { UseSkill = true, SkillId = skill }, 0L);
            Require(Get<HashSet<long>>(g, "_turnUnstoppable").Contains(p.Id), "Skill 119 was not activated");
            p.IsBot = bot;
            if (bot) _ = (Task)Invoke(g, "ExecuteBotTurnAsync", p.Id);
            else await g.HandleThrowDiceAsync(0, new ThrowDiceC2S(), p.Id);
            await Until(() => f.Sink.Pushes.OfType<ThrowDiceS2C>().Any(), "No 119 dice");
            var roll = f.Sink.Pushes.OfType<ThrowDiceS2C>().Single();
            Require(roll.Vals.Count == 2, "119 should roll two dice");
            samples.AddRange(roll.Vals);
        }
        string result = $"bot={bot} raw={samples.Count} max={samples.Max()} over6={samples.Count(x => x > 6)}";
        Console.WriteLine("OBS Luka " + result);
        Require(samples.All(x => x >= 1 && x <= 6), result);
    }
}
