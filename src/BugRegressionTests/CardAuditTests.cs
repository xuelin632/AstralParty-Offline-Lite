using OfflineServer.Data;
using OfflineServer.Game;
using party.model;
using party.protocol;

internal static partial class Program
{
    // Test only ordinary, non-boss targets, so the gold variant's boss scaling is irrelevant.
    private static async Task CardAuditSpare(int chip, bool bot)
    {
        // Observe a real decline. Discard any independent fixture where the bot chose to fight.
        // At 85% fight probability, 256 all-fight draws are less likely than 1 in 10^18.
        for (int i = 0; i < (bot ? 256 : 1); ++i)
        {
            using var f = new Fixture();
            var g = f.Game;
            var p = f.Player;
            g.Room.MapId = 82007;
            g.Room.Difficulty = 3;
            p.IsBot = bot;
            p.Hero.NodeId = f.First.Hero.NodeId;
            p.Hero.BackNodeId = 1;
            f.First.Hero.HeroId = 1002;
            p.Hero.SelectRelics[chip] = true;
            Set(g, "_currentMoveRemaining", 1);
            int prior = f.First.Hero.Hp;
            await Call(g, "TriggerEncounterLockedAsync", p, f.First);
            if (!bot)
            {
                await f.Decline();
                await ConfirmSingleExitMoveAsync(f);
            }
            if (Get<object>(g, "_battle") != null) continue;
            Require(p.Hero.NodeId == 3, "Encounter did not resume movement");
            string obs = $"chip={chip} bot={bot} damage={prior - f.First.Hero.Hp} starlight={p.Hero.SalaryNum}";
            Console.WriteLine("OBS " + obs);
            Require(prior - f.First.Hero.Hp == (chip == 50078 ? 1 : 2) && p.Hero.SalaryNum == 1, obs);
            return;
        }
        throw new InvalidOperationException("Inconclusive: the bot never declined");
    }

    private static Task CardAuditPeacock(bool spend)
    {
        using var f = new Fixture();
        var g = f.Game;
        var p = f.Player;
        g.Room.MapId = 82015;
        g.Room.Difficulty = 3;
        p.Hero.SelectRelics[50069] = true;
        p.Hero.Hp = 5;
        var fx = new List<HeroAttrEffect>();
        if (spend)
        {
            Invoke(g, "BurnFeathers", p, 3, fx);
            Require(Status(p, 10490101)?.Progress == 3, "Warmth setup failed");
            Invoke(g, "ComputeRelicBattleStartBonusesLocked", f.First, p, false, fx);
        }
        else
        {
            Invoke(g, "OnRelicBattleStrikeResolvedLocked", p, f.First, 1, false, false, fx, new List<Player>());
        }
        int layers = Status(p, 10490101)?.Progress ?? 0;
        string obs = $"chip=50069 spend={spend} warmth={layers} hp={p.Hero.Hp} counter={p.Hero.CounterNum}";
        Console.WriteLine("OBS " + obs);
        Require(spend ? layers == 0 && p.Hero.Hp == 8 && p.Hero.CounterNum == 1 : layers == 2, obs);
        return Task.CompletedTask;
    }

    private static async Task CardAuditAsh()
    {
        using var f = new Fixture();
        var g = f.Game;
        var p = f.Player;
        g.Room.MapId = 82015;
        g.Room.Difficulty = 3;
        p.Hero.Cards.Add((CardInfo)Invoke(g, "CreateCardInfo", 21022));
        await Call(g, "ProcessTurnStartBuffsLockedAsync", p);
        int layers = Status(p, 10490101)?.Progress ?? 0;
        string obs = $"card=21022 warmthAtStart={layers}";
        Console.WriteLine("OBS " + obs);
        Require(layers == 1, obs);
    }

    private static async Task CardAuditFusion()
    {
        using var f = new Fixture();
        var g = f.Game;
        g.Room.MapId = 83003;
        g.Room.Difficulty = 3;
        var ally = Actor(2, 102, 3, false);
        ally.Slot = 1;
        g.Room.Players.Add(ally);
        var fx = new List<HeroAttrEffect>();
        Invoke(g, "ChangeMindStacksLocked", ally, -2, fx);
        Require((int)Invoke(g, "Mind", ally) == 1, "Mind setup failed");
        ally.Hero.Hp = 5;
        int cap = f.Player.Hero.UseCardMaxNum;
        await PlayChipCard(f, 21024, ally);
        int mind = (int)Invoke(g, "Mind", ally);
        int extra = f.Player.Hero.UseCardMaxNum - cap;
        string obs = $"card=21024 mind={mind} hp={ally.Hero.Hp} extraPlays={extra}";
        Console.WriteLine("OBS " + obs);
        Require(mind == 2 && ally.Hero.Hp == 5 && extra == 1, obs);
    }
}
