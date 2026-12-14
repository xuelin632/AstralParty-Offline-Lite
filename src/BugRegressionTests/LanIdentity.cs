using Google.Protobuf;
using OfflineServer.Protocol;
using party.model;
using party.protocol;

internal static partial class Program
{
    private static async Task CheckLanIdentity(string test)
    {
        using var f = new Fixture();
        var g = f.Game;
        var room = g.Room;
        room.MapId = 82012;
        room.Difficulty = 4;
        var host = f.Player;
        host.Id = host.Hero.PlayerId = 1_000_000;
        host.Hero.HeroId = 308;
        var guest = Actor(1_999_999_999, 307, 1, false);
        guest.Hero.PlayerId = guest.Id;
        var bot = Actor(90002, 103, 1, false);
        bot.IsBot = true;
        bot.Hero.Attack = 6;
        room.Players.Add(guest);
        room.Players.Add(bot);
        f.First.Hero.HeroId = 1021;
        f.First.IsBot = true;
        Get<CancellationTokenSource>(g, "_roomCts").Cancel();
        if (test == "roster")
        {
            foreach (var player in room.Players)
                Require(!(bool)Invoke(g, "IsMonsterActor", player.Clone()), "A player was classified as a monster");
            Require((bool)Invoke(g, "IsMonsterActor", f.First.Clone()), "Monster clone not recognized");
            return;
        }
        if (test == "pvp")
        {
            room.MapType = 1;
            room.Monsters.Clear();
            Require(!(bool)Invoke(g, "IsMonsterActor", guest), "PvP player classified as monster");
            return;
        }
        await Call(g, "InitHero307And308PassivesOnMatchStartLocked");
        if (test == "bond")
        {
            Require(room.Players.All(x => x.Hero.Buffs.Values.Any(z => z.BuffId == 3071401)), "Justice missing on teammate");
            Require(guest.Hero.Buffs.Values.Any(z => z.BuffId == 3071301 && z.Progress == 1), "Missing Hiro revive stack");
            return;
        }
        if (test == "give")
        {
            await Call(g, "ResolveActiveSkillLockedAsync", host, new UseEffectCardC2S { UseSkill = true, SkillId = 30802, TargetIds = { guest.Id } }, 600L);
            var ctx = Get<object>(Get<object>(g, "_pending"), "Context");
            var offer = (List<int>)ctx.GetType().GetProperty("CandidateCardIds").GetValue(ctx);
            offer.Clear(); offer.AddRange(new[] { 21008, 10004, 10001 });
            await g.HandleHero308DiscoverCardRawAsync(601, new SelectCardC2S { Idx = 2 }.ToByteArray(), host.Id);
            Require(guest.Hero.Cards.Any(c => c.CardId == 10001) && bot.Hero.Cards.Count == 0 && guest.Hero.Buffs.Values.Any(z => z.BuffId == 3080101), "Wrong recipient of Emma's card or bonus");
            Require(host.Hero.Cards.Any(c => c.CardId == 10001), "Missing Growth copy");
            return;
        }
        if (test == "death-odd")
        {
            host.Hero.Hp = 0;
            host.Hero.Gold = 7;
            int lost = (int)Invoke(g, "HandleHeroKilledLocked", f.First, host, new List<HeroAttrEffect>());
            Require(lost == 0 && host.Hero.Gold == 7 && f.First.Hero.Gold == 0 && host.Hero.ReviveRoundNum == 2, "Wrong drop or revive timer for host");
            return;
        }
        if (test == "death" || test == "death-bond")
        {
            guest.Hero.Hp = 0;
            guest.Hero.Gold = 11;
            var effects = new List<HeroAttrEffect>();
            int lost = (int)Invoke(g, "HandleHeroKilledLocked", f.First, guest, effects);
            if (test == "death") Require(lost == 0 && guest.Hero.Gold == 11 && f.First.Hero.Gold == 0 && guest.Hero.ReviveRoundNum == 2, "Wrong gold drop or revive timer");
            else Require(guest.Hero.Cards.Count == 1 && host.Hero.Cards.Count == 1 && guest.Hero.Cards[0].CardId == host.Hero.Cards[0].CardId, "Missing 30715 or Growth");
            return;
        }
        bool attack = test == "attack";
        var user = attack ? host : guest;
        await Call(g, "StartFightLockedAsync", attack ? user : f.First, attack ? f.First : user, false, false, 0);
        var state = Get<object>(g, "_battle");
        var battle = Get<Battle>(state, "Proto");
        await Call(g, "StartBattleUseCardPhaseAsync", battle.BattleId);
        Require(f.Sink.Pushes.OfType<PredictActionS2C>().SelectMany(x => x.Actions).Any(a => a.Id == 5035 && a.PlayerId == user.Id), "Human skipped card confirmation");
        Require(!battle.CardUseState.GetValueOrDefault(user.Id) && battle.CardUseState.GetValueOrDefault(f.First.Id), "Wrong actor ready");
    }
}