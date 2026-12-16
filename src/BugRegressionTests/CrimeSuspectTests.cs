using OfflineServer.Protocol;
using party.model;
using party.protocol;

internal static partial class Program
{
    private static async Task LibraryCrimeSuspect(string scenario)
    {
        using var f = new Fixture(18);
        var game = f.Game;
        game.Room.MapId = 82016;
        var actors = new[] { f.Player, Actor(2, 112, 5, false), Actor(3, 121, 9, false), Actor(4, 127, 15, false) };
        game.Room.Players.Add(actors.Skip(1));
        foreach (var a in actors)
        {
            a.Hero.PlayerId = a.Id;
            a.Hero.UseCardMaxNum = 2;
        }
        const int id = 21025;
        var p = actors[0];
        var ally = actors[1];
        int Held(Player x) => x.Hero.Cards.Count(c => c.CardId == id);
        int Used(Player x) => Get<Dictionary<long, int>>(game, "_turnCardUsedCount").GetValueOrDefault(x.Id);
        void Give(Player x, int code) => x.Hero.Cards.Add((CardInfo)Invoke(game, "CreateCardInfo", code));
        List<int> Menu(Player x) => (List<int>)Invoke(game, "GetUsableEffectCardIds", x.Hero);
        async Task Pass(int seat, int to)
        {
            Set(game, "_currentTurnIndex", seat);
            await game.HandleUseEffectCardAsync(500 + seat,
                new UseEffectCardC2S { CardId = id, TargetIds = { actors[to].Id } }, actors[seat].Id);
        }
        Give(p, id);
        if (scenario == "menu")
        {
            Give(p, id);
            Give(p, 21022);
            Require(Menu(p).Count(c => c == id) == 1 && !Menu(p).Contains(21022), "Library curse exception missing or too broad");
            foreach (var a in actors.Skip(1)) a.Hero.Hp = 0;
            Require(!Menu(p).Contains(id), "No legal teammate");
            ally.Hero.Hp = 10;
            game.Room.MapId = 82014;
            Require(!Menu(p).Contains(id), "Only Library should offer this curse");
        }
        else if (scenario == "handoff")
        {
            Give(p, id);
            await Pass(0, 1);
            Require(Used(p) == 1 && Held(p) == 1 && Held(ally) == 1, "Pay exactly one use and transfer one copy");
            Require(p.Hero.CrimeNum == 0 && ally.Hero.CrimeNum == 0, "No immediate crime");
            var choices = f.Sink.Pushes.OfType<PredictActionS2C>().SelectMany(x => x.Actions)
                .Where(x => x.Id == CmdIds.UseEffectCardC2S && x.PlayerId == p.Id)
                .Select(x => UseEffectCardC2S.Parser.ParseFrom(x.Data)).LastOrDefault();
            Require(choices != null && choices.CanUseCardIds.Contains(id), "The remaining copy must be offered again");
            await Call(game, "ResolveEndOfTurnCurseCardsLockedAsync", p);
            Require(Held(p) == 0 && p.Hero.CrimeNum == 1 && Held(ally) == 1, "Settle only the acting player's card");
        }
        else if (scenario == "relay")
        {
            for (int i = 0; i < 4; i++)
            {
                await Pass(i, (i + 1) % 4);
                await Call(game, "ResolveEndOfTurnCurseCardsLockedAsync", actors[i]);
                Require(Held(actors[(i + 1) % 4]) == 1 && actors.Sum(Held) == 1 && Used(actors[i]) == 1, "Relay at seat " + (i + 1));
                Require(actors.All(a => a.Hero.CrimeNum == 0), "A passed copy must not settle");
            }
            game.Room.Round++;
            Set(game, "_currentTurnIndex", 0);
            Give(p, id);
            await Call(game, "ResolveEndOfTurnCurseCardsLockedAsync", p);
            await Call(game, "ResolveEndOfTurnCurseCardsLockedAsync", p);
            Require(p.Hero.CrimeNum == 2 && actors.Sum(Held) == 0, "Two held copies should settle exactly once each");
        }
        else if (scenario == "targets")
        {
            foreach (var ids in new long[][] { [], [p.Id], [99999], [f.First.Id], [ally.Id, actors[2].Id] })
            {
                var req = new UseEffectCardC2S { CardId = id };
                req.TargetIds.Add(ids);
                Require(!(bool)Invoke(game, "ValidateSpecialCardTarget", p, req), "Bad target accepted");
                await game.HandleUseEffectCardAsync(400, req, p.Id);
                Require(Held(p) == 1 && Used(p) == 0, "Illegal selection consumed resources");
            }
            ally.Hero.Hp = 0;
            await Pass(0, 1);
            Require(Held(p) == 1 && Used(p) == 0, "Downed teammate");
            ally.Hero.Hp = 10;
            ally.Hero.TeamId++;
            await Pass(0, 1);
            Require(Held(p) == 1 && Used(p) == 0, "Opponent");
            await Call(game, "ResolveEffectCardLockedAsync", p, new UseEffectCardC2S { CardId = id, TargetIds = { f.First.Id } }, false, false);
            Require(Held(p) == 1 && Held(f.First) == 0, "Internal resolution accepted an enemy");
        }
        else throw new ArgumentException(scenario);
    }
}
