using OfflineServer.Game;
using OfflineServer.Data;
using OfflineServer.Protocol;
using party.model;
using party.protocol;

internal static partial class Program
{
    private static IEnumerable<(string Name, Func<Task> Run)> Repair125Cases()
    {
        yield return ("Repair125 exclusive themes, opening and late marks", Repair125Themes);
        yield return ("Repair125 event deaths and card gains", Repair125Missions);
        yield return ("Repair125 gift hit, KO, reverse transfer", Repair125Gifts);
        yield return ("Repair125 movement, targeting, overload and clouds", Repair125Terms);
        yield return ("Repair125 movement packet on KO", Repair125Path);
        yield return ("Repair125 bite and uncontested book choices", Repair125Battle);
        yield return ("Repair125 round rewards and stalled input", Repair125Rewards);
        yield return ("Repair125 card copies capped and counted once", Repair125Copies);
        yield return ("Repair125 player mark decay on action end and KO", Repair125PlayerMarkDecay);
    }

    private static async Task Repair125Themes()
    {
        for (int difficulty = 1; difficulty <= 4; difficulty++)
        for (int i = 0; i < 40; i++)
        {
            using var q = new Fixture();
            var room = q.Game.Room;
            room.MapType = 12;
            room.MapId = 83003;
            room.Difficulty = difficulty;
            Invoke(q.Game, "InitSpecialModeRulesOnMatchStartLocked");
            Require(room.RoomTerms.Count(id => id >= 60111 && id <= 60114) == 1, "conflicting mind themes");
            if (room.RoomTerms.Contains(60159))
                Require(q.Player.Hero.MarkNum == 3 && room.Monsters.All(x => x.Hero.MarkNum == 3), "opening marks");
        }
        using var f = new Fixture();
        var r = f.Game.Room;
        r.MapId = 83003;
        r.MapType = 12;
        r.RoomTerms.Add(60159);
        var m = await (Task<Player>)Invoke(f.Game, "SpawnAtAsync", 1001, 4);
        Require(m.Hero.MarkNum == 3, "late spawn marks");
    }

    private static async Task Repair125PlayerMarkDecay()
    {
        using var f = new Fixture();
        var r = f.Game.Room;
        r.MapId = 83003;
        r.MapType = 12;
        r.RoomTerms.Add(60159);
        Invoke(f.Game, "ApplyTerm60159OnActorSpawnLocked", f.Player, null);
        Require(f.Player.Hero.MarkNum == 3, "expected 3 opening marks on player");

        for (int expected = 2; expected >= 0; expected--)
        {
            int before = f.Sink.Pushes.Count();
            Set(f.Game, "_currentTurnIndex", 0);
            await Call(f.Game, "EndCurrentTurnLockedAsync");
            Require(f.Player.Hero.MarkNum == expected, $"player mark should decay to {expected}, got {f.Player.Hero.MarkNum}");
            var markFx = f.Sink.Pushes.Skip(before).OfType<UpdateHeroAttrS2C>()
                .SelectMany(p => p.EffectDatas)
                .Where(e => e.PlayerId == f.Player.Id && e.MarkNum != null)
                .ToList();
            Require(markFx.Count == 1 && markFx[0].MarkNum.ChangeNum == -1 && markFx[0].MarkNum.CurrNum == expected,
                $"expected MarkNum -1 sync to {expected}");
        }

        int zeroBefore = f.Sink.Pushes.Count();
        Set(f.Game, "_currentTurnIndex", 0);
        await Call(f.Game, "EndCurrentTurnLockedAsync");
        Require(f.Player.Hero.MarkNum == 0 && !f.Sink.Pushes.Skip(zeroBefore).OfType<UpdateHeroAttrS2C>().SelectMany(p => p.EffectDatas).Any(e => e.PlayerId == f.Player.Id && e.MarkNum != null),
            "zero marks should not decay negative or emit extra push");

        using var pvp = new Fixture();
        var pr = pvp.Game.Room;
        pr.MapType = 1;
        pr.MapId = 81003;
        pr.Monsters.Clear();
        var bonnie = pvp.Player;
        bonnie.Hero.HeroId = 127;
        int bonnieCardsBefore = bonnie.Hero.Cards.Count;
        var victim = Actor(2, 103, 4, false);
        victim.Hero.MarkNum = 3;
        pr.Players.Add(victim);
        var koFx = new List<HeroAttrEffect>();
        Invoke(pvp.Game, "HandleHeroKilledLocked", bonnie, victim, koFx);
        Require(bonnie.Hero.Cards.Count == bonnieCardsBefore + 1, "Bonnie PvP kill on marked player must still draw before clearing marks");
        Require(victim.Hero.MarkNum == 0 && koFx.Any(e => e.PlayerId == victim.Id && e.MarkNum?.ChangeNum == -3 && e.MarkNum.CurrNum == 0),
            "KO must clear remaining player marks");
    }

    private static Task Publish125(Fixture f, List<HeroAttrEffect> fx) =>
        Call(f.Game, "PushHeroAttrsLockedAsync", f.Player.Id, CauseOrigin.Types.source.RoundAward, 0L, fx);

    private static HeroAttrEffect Hand125(Fixture f) =>
        (HeroAttrEffect)Invoke(f.Game, "BuildCardChangeEffect", f.Player.Id, f.Player.Hero);

    private static async Task Repair125Missions()
    {
        using var f = new Fixture();
        var r = f.Game.Room;
        r.MapType = 11;
        r.Monsters.Clear();
        r.Players.Add(Actor(2, 103, 2, false));
        Invoke(f.Game, "InitSpecialModeRulesOnMatchStartLocked");
        var missions = r.LuckyStarMissionInfo[f.Player.Hero.TeamId].LuckyStarMission;
        foreach (var id in new[] { 41007, 41004 })
            missions[id] = new LuckyStarMission { DefId = id, LuckyStarMissionState = LuckyStarMission.Types.State.Accept, Targets = { 0 } };
        Invoke(f.Game, "DrawCardsAllowOverflowLocked", f.Player, 2, null);
        await Publish125(f, new() { Hand125(f) });
        int progress = missions[41007].Targets[0];
        await Publish125(f, new() { Hand125(f) });
        Require(progress == 2 && missions[41007].Targets[0] == progress, "duplicate card mission");
        var fx = new List<HeroAttrEffect>();
        f.Player.Hero.Hp = 1;
        Invoke(f.Game, "DealEventDamageLocked", f.Player, 4, fx);
        await Publish125(f, fx);
        Require(missions[41004].Targets[0] == 1, "event KO mission");
    }

    private static async Task Repair125Gifts()
    {
        foreach (bool reverse in new[] { false, true })
        foreach (int damage in new[] { 0, 1, 10 })
        {
            using var f = new Fixture();
            var r = f.Game.Room;
            r.MapType = 7;
            r.Monsters.Clear();
            var p = Actor(2, 103, 2, false);
            r.Players.Add(p);
            Invoke(f.Game, "InitSpecialModeRulesOnMatchStartLocked");
            f.Player.Hero.TeamId = reverse ? 10 : 20;
            p.Hero.TeamId = reverse ? 20 : 10;
            p.Hero.SpecialScore = 4;
            p.Hero.Hp = 5;
            f.Player.Hero.SpecialScore = 0;
            await Call(f.Game, "StartFightLockedAsync", f.Player, p, false, true, 0);
            await SettleTestStrike(f, damage);
            int stolen = Math.Min(4, damage);
            Require(f.Player.Hero.SpecialScore == stolen && p.Hero.SpecialScore == 4 - stolen, $"gifts {reverse}/{damage}");
        }
    }

    private static async Task Repair125Terms()
    {
        using var f = new Fixture();
        var r = f.Game.Room;
        var fx = new List<HeroAttrEffect>();
        r.MapId = 82012;
        r.RoomTerms.AddRange(new[] { 60102, 60103, 60001 });
        await Call(f.Game, "RecordRoomSpeechAsync", f.Player.Id);
        Require(Get<HashSet<long>>(f.Game, "_term60001SpokeThisRound").Contains(f.Player.Id), "speech missed");
        int initial = Move(f);
        Invoke(f.Game, "PutHeroStatus", f.Player, 2101001, 21010, 1, 0, fx, buff_source.Types.source.Card);
        Require(Move(f) == initial + 2 && (int)Invoke(f.Game, "GetFixedBossIdForRoomTerms") == 3001, "student move or boss");
        r.Players.Add(Actor(2, 103, 2, false));
        var m = f.First;
        m.Hero.HeroId = 3002;
        Require(((List<Player>)Invoke(f.Game, "MonsterTargets", m)).SequenceEqual(new[] { f.Player }), "student target");
        f.Player.Hero.Hp = 1;
        Invoke(f.Game, "OnTerm60103DeanAttackedProblemStudentLocked", m, f.Player, fx);
        Require(f.Player.Hero.Hp == 4, "student heal");
        r.RoomTerms.AddRange(new[] { 60006, 60005, 60011, 60013 });
        Require((int)Invoke(f.Game, "MonsterSpeed", m) == 2, "monster speed");
        m.Hero.MonsterType = Hero.Types.MonsterType.PveEliteMonster;
        int atk = m.Hero.Attack;
        Invoke(f.Game, "DealEventDamageLocked", m, 2, fx);
        Invoke(f.Game, "DealEventDamageLocked", m, 2, fx);
        Require(m.Hero.Attack == atk + 1 && m.Hero.Hp == 7, "elite damage reduction/attack");
        int def = m.Hero.Defense;
        await Call(f.Game, "ResolveSpecialMonsterCastTermsAsync", m);
        await Call(f.Game, "ResolveSpecialMonsterCastTermsAsync", m);
        Require(m.Hero.Defense == def - 1, "overload once");
        m.Hero.HeroId = 1056;
        Get<HashSet<int>>(f.Game, "_term60013Nodes").Add(m.Hero.NodeId);
        await Call(f.Game, "ResolveMonsterCloudStopAsync", m);
        Require(m.Hero.Hp == 10, "cloud heal");
    }

    private static async Task Repair125Path()
    {
        using var f = new Fixture();
        var r = f.Game.Room;
        r.MapType = 12;
        r.MapId = 83003;
        r.Monsters.Clear();
        r.RoomTerms.Add(60158);
        r.Players.Add(Actor(2, 103, 2, false));
        f.Player.Hero.Hp = 1;
        Set(f.Game, "_currentMoveRemaining", 3);
        await Call(f.Game, "ExecuteMoveStepsLockedAsync", f.Player, 2);
        var move = f.Sink.Pushes.OfType<MoveS2C>().Last();
        Require(f.Player.Hero.Hp == 0 && move.NodeIds.Last() == f.Player.Hero.NodeId, "missing final step");
    }

    private static async Task Repair125Battle()
    {
        var fx = new List<HeroAttrEffect>();
        foreach(bool counter in new[]{false,true}){
            using var f=F(126);var p=f.Player;int old=p.Hero.Attack;
            Card(f,p,10012);var card=p.Hero.Cards.First(x=>x.CardId==10012);
            await Call(f.Game,"StartFightLockedAsync",p,f.First,counter,!counter,0);
            var bc=f.Sink.Pushes.OfType<BattleS2C>().Last().Battle;
            var playable=(List<CardInfo>)Invoke(f.Game,"GetPlayableBattleCardsLocked",p,true,10);
            Invoke(f.Game,"ApplyBattleCardEffectLocked",p,f.First,bc.Attacker,bc.Defender,true,card,_configs.Card.InfoDict[10012],1,fx);
            int during=p.Hero.Attack;
            await SettleTestStrike(f);
            Require(during==old+1 && p.Hero.Attack==old && Status(p,1261202)==null,"bite");
        }
        using(var f=new Fixture()){
            var r=f.Game.Room;r.MapId=82016;
            for(int n=2;n<=4;n++)r.Players.Add(Actor(n,101+n,n,false));
            var choices=Get<Dictionary<long,int>>(f.Game,"_libContendSelections");
            choices[1]=50101;choices[2]=50101;choices[3]=50098;choices[4]=50099;
            await Call(f.Game,"ResolveLibrary82016ClueRelicEvolveForAllLockedAsync",1L,50101);
            var msg=f.Sink.Pushes.OfType<RelicContendResultS2C>().Single();
            Require(msg.Assign[3]==50098 && msg.Assign[4]==50099,"unique choices");
        }
    }

    private static async Task Repair125Rewards()
    {
        using var f = new Fixture();
        var r = f.Game.Room;
        r.MapId = 83003;
        r.MapType = 12;
        r.RoomTerms.Add(60153);
        var p = f.Player;
        p.Hero.Cards.Clear();
        var queue = Get<Queue<long>>(f.Game, "_roundRewards");
        queue.Enqueue(p.Id);
        queue.Enqueue(p.Id);
        await Call(f.Game, "OfferRoundRewardsLockedAsync");
        var action = f.Sink.Pushes.OfType<PredictActionS2C>().Last().Actions.Single();
        var prompt = SelectRewardCardC2S.Parser.ParseFrom(action.Data);
        Require(prompt.CardIds.Distinct().Count() == 4 && p.Hero.Cards.Count == 0, "preview granted a card");
        prompt.Info = new ActionInfo { Sn = action.Sn };
        prompt.Idx = 4;
        await Call(f.Game, "HandleSelectRewardCardAsync", 1L, prompt, p.Id);
        Require(p.Hero.Cards.Count == 0, "bad index");
        prompt.Idx = 2;
        await Call(f.Game, "HandleSelectRewardCardAsync", 2L, prompt, p.Id);
        await Call(f.Game, "HandleSelectRewardCardAsync", 3L, prompt, p.Id);
        Require(p.Hero.Cards.Single().CardId == prompt.CardIds[2], "replay or selection");
        var next = f.Sink.Pushes.OfType<PredictActionS2C>().Last().Actions.Single();
        Require(await (Task<bool>)Invoke(f.Game, "TryBotDecisionAsync", next) && p.Hero.Cards.Count == 2, "timeout");
        Require(!await (Task<bool>)Invoke(f.Game, "TryBotDecisionAsync", next), "stale timeout");
    }

    private static async Task Repair125Copies()
    {
        using var f = new Fixture();
        var h = f.Player.Hero;
        f.Game.Room.RoomTerms.Add(60009);
        for (int n = 0; n < 100; n++)
        {
            h.Cards.Clear();
            Card(f, f.Player, 10012);
            await Publish125(f, new() { Hand125(f) });
            Require(h.Cards.Count <= 2, "recursive copies");
        }
        Require(Get<Dictionary<long,int>>(f.Game, "_term60009CopiesThisRound")[f.Player.Id] == 3, "copy limit");
    }
}
