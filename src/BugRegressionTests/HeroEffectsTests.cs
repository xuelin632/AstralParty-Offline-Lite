using OfflineServer.Game;
using OfflineServer.Protocol;
using party.model;
using party.protocol;

internal static partial class Program
{
    static Fixture F(int id, int talent = 0)
    {
        var f = new Fixture(14);
        var h = f.Player.Hero;
        h.HeroId = id;
        h.PlayerId = 1;
        h.UseCardMaxNum = 10;
        h.PveHeroStrengthen = new PveHeroStrengthen();
        if (talent != 0)
            h.PveHeroStrengthen.Talent.Add(talent);
        return f;
    }

    static Player Add(Fixture f, int id, int node, int cards = 0)
    {
        var p = Actor(f.Game.Room.Players.Count + 1, id, node, false);
        p.Hero.PlayerId = p.Id;
        f.Game.Room.Players.Add(p);
        for (int i = 0; i < cards; i++)
            Card(f, p, 10001);
        return p;
    }

    static void Card(Fixture f, Player p, int id) => p.Hero.Cards.Add((CardInfo)Invoke(f.Game, "CreateCardInfo", id));
    static int[] Cards(Player p) => p.Hero.Cards.Select(x => x.CardId).ToArray();
    static int Buff(Player p, int id) => p.Hero.Buffs.Values.FirstOrDefault(b => b.BuffId == id)?.Progress ?? 0;
    static int[] B(Player p) => p.Hero.Buffs.Values.Select(b => b.BuffId).ToArray();
    static int Move(Fixture f) => (int)Invoke(f.Game, "GetEffectiveMoveBonusLocked", f.Player);
    static int[] Stats(Fixture f) => new[] { f.Player.Hero.Attack, f.Player.Hero.Defense, Move(f) };
    static void Hit(Fixture f) => Invoke(f.Game, "TryTriggerDamagedPassiveLocked", f.Player, new List<HeroAttrEffect>());
    static Task Begin(Fixture f) => Call(f.Game, "ProcessTurnStartBuffsLockedAsync", f.Player);
    static Task End(Fixture f) => Call(f.Game, "ClearTurnTempBonusesLockedAsync", f.Player.Id);
    static async Task Cast(Fixture f, int node = 0, long target = 0, int dice = 0)
    {
        var p = f.Player;
        var g = f.Game;
        int id = (int)Invoke(g, "GetPlayerActiveSkillId", p);
        var req = new UseEffectCardC2S { UseSkill = true, SkillId = id, DicePoint = dice };
        if (node > 0)
            req.TargetNodeIds.Add(node);
        if (target > 0)
            req.TargetIds.Add(target);
        int prev = p.Hero.UseSkillNum;
        await g.HandleUseEffectCardAsync(100, req, p.Id);
        Require(p.Hero.UseSkillNum == prev + 1 && p.Hero.SkillCds[id] == _configs.Skill.InfoDict[id].Round && f.Sink.Frames.Any(x => x.Message is UseEffectCardS2C u && u.UseSkill && u.SkillId == id), "No CD or ack " + id);
    }

    static async Task Init(Fixture f)
    {
        var r = f.Game.Room;
        r.MapId = 82016;
        r.Box = new HeroBarBox();
        r.Monsters.Clear();
        int i = 1;
        foreach (var p in r.Players)
        {
            p.Slot = i++;
            r.Box.Box[p.Id] = new HeroBar { PlayerId = p.Id, HeroId = p.Hero.HeroId, PveLevel = 1 };
        }
        await Call(f.Game, "EnterReadyLoadingStateLockedAsync");
        r.State = Room.Types.State.Running;
    }

    static void Seed(Fixture f, int id, int count)
    {
        var b = (Buff)Invoke(f.Game, "CreateBuff", id, 0, count, buff_source.Types.source.Skill, id / 100);
        f.Player.Hero.Buffs[b.UniqueId] = b;
    }

    static async Task HeroPromptTests()
    {
        foreach (int id in new[] { 103, 105, 110, 111, 116, 126, 128, 301, 302, 304 })
        {
            using var f = F(id);
            Add(f, 102, 3);
            Add(f, 104, 5);
            Add(f, 107, 7);
            await Init(f);
            await Call(f.Game, "StartCurrentPlayerTurnAsync");
            var q = f.Sink.Pushes.OfType<PredictActionS2C>().SelectMany(x => x.Actions).Where(x => x.Id == CmdIds.UseEffectCardC2S).Select(x => UseEffectCardC2S.Parser.ParseFrom(x.Data)).LastOrDefault();
            Require(q != null && !q.NotUseSkill, "Missing active prompt " + id);
            await Cast(f, target: id == 304 ? 2 : 0, node: id == 111 ? f.Player.Hero.NodeId : 0, dice: id == 128 ? 7 : 0);
            Require(!(bool)Invoke(f.Game, "CanUseActiveSkill", f.Player), "No cooldown " + id);
        }
    }

    static async Task RejectDuplicate()
    {
        using var f = F(110);
        Set(f.Game, "_inMonsterPhase", true);
        await f.Game.HandleUseEffectCardAsync(101, new UseEffectCardC2S { UseSkill = true, SkillId = 11002 }, 1);
        Require(f.Player.Hero.UseSkillNum == 0, "Cast during monster turn");
        Set(f.Game, "_inMonsterPhase", false);
        await Cast(f);
        await f.Game.HandleUseEffectCardAsync(102, new UseEffectCardC2S { UseSkill = true, SkillId = 11002 }, 1);
        await f.Game.HandleUseEffectCardAsync(103, new UseEffectCardC2S { UseSkill = true, SkillId = 11001 }, 1);
        Require(Cards(f.Player).Length == 1 && f.Player.Hero.UseSkillNum == 1, "Double cast");
        foreach (int id in new[] { 111, 128, 304 })
        {
            using var x = F(id);
            await x.Game.HandleUseEffectCardAsync(105, new UseEffectCardC2S { UseSkill = true, DicePoint = 8, TargetNodeIds = { 9 }, TargetIds = { 1 } }, 1);
            Require(x.Player.Hero.UseSkillNum == 0 && x.Player.Hero.SkillCds.Count == 0, "Illegal target consumed CD " + id);
        }
    }

    static async Task IronGuardTests()
    {
        foreach (int t in new[] { 0, 10301 })
        {
            using var f = F(103, t);
            f.Game.Room.Round = 2;
            await Begin(f);
            await Cast(f);
            Require(f.Player.Hero.Attack == 5, "Stacked courage");
            int damage = (int)Invoke(f.Game, "ApplyDirectDamageModsLocked", f.Player, 3, new List<HeroAttrEffect>());
            await Call(f.Game, "StartFightLockedAsync", f.Player, f.First, false, true, 0);
            Require(damage == (t == 0 ? 3 : 0) && Get<bool>(Value(f.Game, "_battle"), "AllowCounter") == (t == 0), "Breakthrough gating");
            await End(f);
            Require((bool)Invoke(f.Game, "IsAlanaDamageImmuneLocked", f.Player) == (t == 10301) && (bool)Invoke(f.Game, "IsAlanaIronMaidenActiveLocked", f.Player), "Turn vs round");
            await Begin(f);
            Require(!(bool)Invoke(f.Game, "IsAlanaIronMaidenActiveLocked", f.Player), "Expired guard");
            Hit(f);
            Require(f.Player.Hero.Attack == 2, "Courage damage");
        }
    }

    static async Task PadmanTests()
    {
        using var f = F(105);
        f.Player.Hero.Defense = 2;
        var values = new HashSet<string>();
        for (int i = 0; i < 32; i++)
        {
            await Begin(f);
            var v = Stats(f);
            Require(v[0] is >= 0 and <= 4 && v[1] is >= 0 and <= 4 && v[2] is >= -2 and <= 2, "Stat drift");
            values.Add(string.Join(",", v));
            await Cast(f);
            Require(Stats(f).SequenceEqual(new[] { 4, 4, 2 }), "Maximum did not replace roll");
            await End(f);
            Require(Stats(f).SequenceEqual(new[] { 4, 4, 2 }), "Buff ended before monster turn");
            f.Player.Hero.SkillCds.Clear();
        }
        Require(values.Count > 1, "No passive reroll");
    }

    static async Task PandaTests()
    {
        using var f = F(110, 11001);
        var g = f.Game;
        var p = f.Player;
        var m = f.First;
        var a = Add(f, 102, 6);
        var b = Add(f, 102, 7);
        m.Hero.NodeId = 6;
        f.Second.Hero.NodeId = 7;
        p.Hero.Hp = a.Hero.Hp = b.Hero.Hp = 4;
        await Cast(f);
        var candidates = new List<Player> { a, b, p };
        Invoke(g, "FilterTauntedTargetsLocked", m, candidates);
        Require(candidates.SequenceEqual(new[] { p }) && Buff(m, 10011) == 1 && Buff(f.Second, 10011) == 0, "Taunt radius");
        Card(f, p, 20014);
        await g.HandleUseEffectCardAsync(5, new UseEffectCardC2S { CardId = 20014, TargetIds = { 1 } }, 1);
        Require(p.Hero.CounterNum == 1 && p.Hero.MaxHp == 12 && a.Hero.Hp == 6 && b.Hero.Hp == 4, "Food effects");
        await Call(g, "StartFightLockedAsync", m, p, false, false, 0);
        await g.HandleBattleThrowDiceAsync(31, new BattleThrowDiceC2S { DevPoint = 4 }, m.Id);
        await g.HandleBattleChoiceAsync(32, new BattleChoiceC2S { DevPoint = 1 }, p.Id);
        await Until(() => f.Sink.Pushes.OfType<BattleS2C>().Any(x => x.Battle.Attacker.PlayerId == p.Id), "No counter");
        Require(f.Sink.Pushes.OfType<BattleS2C>().Last().Battle.Attacker.InitAtk == 6 && p.Hero.Attack == 2 && p.Hero.CounterNum == 0, "Retaliation damage");
        Invoke(g, "ExpireMonsterStatusesLocked", new List<HeroAttrEffect>());
        Require(Buff(m, 10011) == 0, "Permanent taunt");
    }

    static async Task ShadowTests()
    {
        using var f = F(111);
        var g = f.Game;
        var p = f.Player;
        await Begin(f);
        Require((bool)Invoke(g, "HasShadow", p, 1), "Missing first shadow");
        f.First.Hero.NodeId = 1;
        await Call(g, "ResolveShadowStopLockedAsync", f.First);
        Require(f.First.Hero.Hp == 9, "Shadow damage");
        p.Hero.NodeId = 2;
        await Call(g, "StartFightLockedAsync", p, f.Second, false, true, 0);
        await g.HandleBattleThrowDiceAsync(31, new BattleThrowDiceC2S { DevPoint = 4 }, p.Id);
        await g.HandleBattleChoiceAsync(32, new BattleChoiceC2S { DevPoint = 1 }, f.Second.Id);
        await Until(() => (bool)Invoke(g, "HasShadow", p, 2), "Missing hit shadow");
        Set(g, "_battle", null);
        await Cast(f, node: 1);
        Require(p.Hero.NodeId == 1 && p.Hero.Attack == 4 && new[] { 1, 2 }.All(n => !(bool)Invoke(g, "HasShadow", p, n)), "Shadow fusion");
        await End(f);
        Require(p.Hero.Attack == 2, "Attack carried over");
        await Begin(f);
        await Call(g, "UpdateShadowsLockedAsync", 0L, false);
        Require((bool)Invoke(g, "HasShadow", p, 1), "Early expiry");
        await Call(g, "UpdateShadowsLockedAsync", 0L, false);
        Require(!(bool)Invoke(g, "HasShadow", p, 1), "Shadow did not expire");
    }

    static async Task QueenTests()
    {
        using var f = F(116);
        Card(f, f.Player, 10001);
        var uid = f.Player.Hero.Cards[0].UniqueId;
        await Cast(f);
        Require(Cards(f.Player).Length == 4, "No temporary cards");
        await Call(f.Game, "StartFightLockedAsync", f.Player, f.First, false, true, 0);
        Require(f.Sink.Pushes.OfType<BattleS2C>().Last().Battle.Attacker.InitAtk == 5, "Hand difference");
        await End(f);
        Require(f.Player.Hero.Cards.Single().UniqueId == uid, "Wrong cards removed");
    }

    static async Task DragonTests()
    {
        using var f = F(126);
        var p = f.Player;
        var a = Add(f, 130, 6, 3);
        var b = Add(f, 102, 3, 4);
        var c = Add(f, 102, 8);
        await Cast(f);
        Require(a.Hero.CounterNum == 1 && Cards(a).Length == 5 && Cards(b).Length == 5 && Cards(c).Length == 0 && Buff(p, 1261201) == 3, "Grant triggers");
        Invoke(f.Game, "AwakenDragonLocked", p, 4, new List<HeroAttrEffect>());
        Card(f, p, 10012);
        await Call(f.Game, "StartFightLockedAsync", p, f.First, false, true, 0);
        var bc = f.Sink.Pushes.OfType<BattleS2C>().Last().Battle;
        var card = p.Hero.Cards.First(x => x.CardId == 10012);
        Invoke(f.Game, "ApplyBattleCardEffectLocked", p, f.First, bc.Attacker, bc.Defender, true, card, _configs.Card.InfoDict[10012], 1, new List<HeroAttrEffect>());
        Require(Status(p, 1261201)?.Progress == 0 && Status(p, 1261204)?.Progress == 0 && Status(p, 1261202) != null && p.Hero.Attack == 10 && Cards(p).Contains(10013) && !Cards(p).Contains(10012), "Dragon transform");
        var roar = p.Hero.Cards.First(x => x.CardId == 10013);
        Require(roar.BattleCost == 3, "Roar cost");
        f.First.Hero.Defense = 5;
        Invoke(f.Game, "ApplyBattleCardEffectLocked", p, f.First, bc.Attacker, bc.Defender, true, roar, _configs.Card.InfoDict[10013], 3, new List<HeroAttrEffect>());
        Require(f.First.Hero.Defense == 2 && (int)Invoke(f.Game, "RoarPenalty", f.First) == 9, "Roar effects");
        f.Game.Room.Round++;
        Invoke(f.Game, "ExpireMonsterStatusesLocked", new List<HeroAttrEffect>());
        Require(f.First.Hero.Defense == 5 && (int)Invoke(f.Game, "RoarPenalty", f.First) == 0, "Roar cleanup");
        await Call(f.Game, "FinishChallengeAsync", p, f.First);
        Set(f.Game, "_battle", null);
        p.Hero.SkillCds.Clear();
        await Cast(f);
        Require(Cards(c).Length == 2 && Cards(p).Count(x => x == 10013) >= 1 && p.Hero.Attack == 6, "Post-transform grants");
    }

    static async Task ChargeTests()
    {
        foreach (bool power in new[] { false, true })
        {
            using var f = F(128);
            var g = f.Game;
            var p = f.Player;
            f.First.Hero.NodeId = 1;
            f.Second.Hero.NodeId = 3;
            f.Second.Hero.Defense = 4;
            await Call(g, "PlaceLandTrapLockedAsync", 2, power ? 2101 : 2100, 1L);
            Get<Dictionary<long, int>>(g, "_turnMoveBonus")[1] = 2;
            await Cast(f, dice: 7);
            Require(p.Hero.Attack == 2, "Early power bonus");
            await g.HandleThrowDiceAsync(10, new ThrowDiceC2S(), 1);
            await ConfirmSingleExitMoveAsync(f);
            var d = f.Sink.Frames.Select(x => x.Message).OfType<ThrowDiceS2C>().Single();
            Require(d.MovePoint == 7 && d.Vals.Single() == 7 && p.Hero.NodeId == 8, "Charge distance");
            Require(f.First.Hero.NodeId == 8 && f.Second.Hero.NodeId == 8, "Missing captured monsters");
            Require(p.Hero.Attack == (power ? 4 : 2) && f.Second.Hero.Defense == (power ? 2 : 4), "Power bonus");
            if (!power)
                Require(Cards(p).Contains(20033), "Missing block card");
            await Until(() => f.Sink.BattlePrompts().Length > 0, "No charge prompt");
            f.RequireTarget(f.First.Id);
            await f.Decline();
            f.RequireTarget(f.Second.Id);
            g.Room.Round = 2;
            Invoke(g, "ExpireMonsterStatusesLocked", new List<HeroAttrEffect>());
            await Begin(f);
            Require(p.Hero.Attack == (power ? 4 : 2), "Power expired too soon");
            g.Room.Round = 3;
            Invoke(g, "ExpireMonsterStatusesLocked", new List<HeroAttrEffect>());
            Require(p.Hero.Attack == 2 && f.Second.Hero.Defense == 4 && f.First.Hero.Defense == 1, "Stat cleanup");
        }
    }

    static async Task BlockTests()
    {
        using var f = F(128);
        await Init(f);
        Require(Cards(f.Player).Count(x => x == 20033) >= 2 && Cards(f.Player).Length == 6, "No starting cards");
        Card(f, f.Player, 20010);
        Invoke(f.Game, "BuildCardChangeEffect", 1L, f.Player.Hero);
        Require(!Cards(f.Player).Contains(20010), "No conversion");
    }

    static async Task AngelTests()
    {
        using var f = F(301, 30101);
        var g = f.Game;
        var p = f.Player;
        var ally = Add(f, 302, 3);
        p.Hero.Hp = 1;
        for (int i = 3; i <= 9; i++)
            g.Room.Monsters.Add(Actor(200000 + i, 1001, 2, true));
        await Cast(f);
        Require(p.Hero.Hp == 1 && p.Hero.Gold == 1, "Unmarked monsters counted");
        foreach (var m in g.Room.Monsters)
            await Call(g, "StartFightLockedAsync", p, m, false, true, 0);
        await Call(g, "StartFightLockedAsync", f.First, p, false, true, 0);
        Require(f.Sink.Pushes.OfType<BattleS2C>().Last().Battle.Attacker.InitAtk == 1, "No fan penalty");
        Set(g, "_battle", null);
        p.Hero.SkillCds.Clear();
        await Cast(f);
        Require(p.Hero.Hp == 4 && p.Hero.Gold == 11 && ally.Hero.Gold == 3 && g.Room.Monsters.All(x => x.Hero.Attack == 1), "Nine-fan reward");
        p.Hero.SkillCds.Clear();
        await Cast(f);
        Require(f.First.Hero.Attack == 1, "Permanent penalty stacked");
    }

    static async Task StreamerTests()
    {
        using var f = F(302, 30201);
        var p = f.Player;
        p.Hero.Defense = 4;
        p.Hero.Hp = 1;
        for (int i = 0; i < 5; i++)
            Hit(f);
        Require(Buff(p, 3021101) == 4 && p.Hero.Attack == 6 && p.Hero.Defense == 0, "Love stats");
        await Cast(f);
        Require(p.Hero.MaxHp == 11 && p.Hero.Hp == 5 && Move(f) == 4, "Love skill");
        Hit(f);
        await End(f);
        Require(Buff(p, 3021101) == 1 && p.Hero.Attack == 3 && p.Hero.Defense == 3 && Move(f) == 0, "Love carryover");
        using var x = F(302);
        await Init(x);
        Require(Buff(x.Player, 3021101) == 2 && x.Player.Hero.Attack == 3 && x.Player.Hero.Defense == 2, "Initial love stats");
    }

    static async Task DorothyHealing()
    {
        using var f = F(304);
        await Init(f);
        var p = f.Player;
        var h = p.Hero;
        Require(B(p).Contains(3041201) && Buff(p, 3041201) == 0, "Passive at start");
        var initial = h.Defense;
        h.Hp = h.MaxHp;
        await GiveChips(f, 50009);
        Require(Buff(p, 3041201) == 0, "Capacity gain counted as healing");
        h.Gold = 0;
        await Call(f.Game, "ResolveBornUpgradeLockedAsync", p, new OfflineServer.Data.MapNodeData { Id = 0 });
        Require(Buff(p, 3041201) == 1 && h.Defense == initial + 1, "Full HP station");
        await Call(f.Game, "ResolveRandomEventAndEndTurnAsync", p.Id, 30008);
        Require(Buff(p, 3041201) == 2 && h.Defense == initial + 2 && h.Hp == h.MaxHp, "Full HP event");
    }

    static async Task DorothyTeleport()
    {
        using var f = F(304);
        var p = f.Player;
        var a = Add(f, 303, 4);
        var b = Add(f, 115, 4);
        a.Hero.BackNodeId = 3;
        a.Hero.FrontNodeIds.Add(5);
        var h = p.Hero;
        h.Hp = 9;
        a.Hero.Hp = 7;
        b.Hero.Hp = 6;
        Seed(f, 3041201, 2);
        h.Defense = 3;
        await GiveChips(f, 50041);
        await Cast(f, target: a.Id);
        Require(h.Hp == 10 && a.Hero.Hp == 8 && b.Hero.Hp == 7, "Two contacts");
        Require(h.CureNum == 4 && a.Hero.CureNum == 2 && b.Hero.CureNum == 2, "Two badge triggers");
        Require(Buff(p, 3041201) == 4 && h.Defense == 5, "Contact at full HP");
        Require(h.Attack == 3 && a.Hero.Attack == 3 && b.Hero.Attack == 3, "Team attack");
        var place = f.Sink.Pushes.OfType<UpdateHeroAttrS2C>().SelectMany(x => x.EffectDatas)
            .First(e => e.Place != null).Place.Place;
        Require(place.NodeId == 4 && place.BackNodeId == -1 && place.FrontNodeIds.SequenceEqual(new[] { 5 }), "Teleport route");
        Require(B(p).Contains(3040201) && B(a).Contains(3040202) && !B(p).Contains(3040203), "Skill states");
        await PlayChipCard(f, 21006, a);
        Require(Buff(p, 3041201) == 5 && h.Defense == 6 && h.CureNum == 8, "Full HP group card");
        await End(f);
        Require(h.Attack == 2 && a.Hero.Attack == 3 && b.Hero.Attack == 3, "Ally attack expired on Dorothy's turn");
        await Call(f.Game, "ClearTurnTempBonusesLockedAsync", a.Id);
        Require(a.Hero.Attack == 2 && b.Hero.Attack == 3, "Ally expiry must be independent");
        await Call(f.Game, "ClearTurnTempBonusesLockedAsync", b.Id);
        Require(h.Attack == 2 && a.Hero.Attack == 2 && b.Hero.Attack == 2 && !B(a).Contains(3040202), "Team cleanup");
    }

    static async Task DorothyMovement()
    {
        using var f = F(304);
        f.Game.Room.Monsters.Clear();
        var p = f.Player;
        var a = Add(f, 102, 2);
        var b = Add(f, 303, 2);
        Add(f, 115, 2).Hero.Hp = 0;
        p.Hero.Hp = 9;
        Seed(f, 3041201, 3);
        p.Hero.Defense = 4;
        await GiveChips(f, 50041);
        Set(f.Game, "_currentMoveRemaining", 1);
        await Call(f.Game, "ExecuteMoveStepsLockedAsync", p, 2);
        var pushes = f.Sink.Pushes;
        var move = pushes.OfType<HeroSkillMoveEffectS2C>().Single();
        Require(move.EffectData[2].Effects.Count == 2 && Array.IndexOf(pushes, move) < Array.FindIndex(pushes, x => x is MoveS2C), "Two on-tile effects before movement");
        Require(p.Hero.CureNum == 4 && a.Hero.CureNum == 2 && b.Hero.CureNum == 2, "Passing full allies");
        Require(Buff(p, 3041201) == 5 && p.Hero.Defense == 6 && p.Hero.Attack == 2, "Passive without active");
    }

    static async Task DorothyCharged()
    {
        using var f = F(304);
        var p = f.Player;
        var ally = Add(f, 303, 4);
        var h = p.Hero;
        h.Defense = 7;
        h.Attack = 5;
        h.Hp = 9;
        Seed(f, 3041201, 5);
        var uid = h.Buffs.Values.Single(x => x.BuffId == 3041201).UniqueId;
        await Cast(f, target: ally.Id);
        Require(h.Hp == 10 && h.Attack == 13 && h.Defense == 2 && h.Buffs[uid].Progress == 0, "Round 3 conversion");
        Require(B(p).Contains(3040203) && B(p).Contains(3040202), "Charged marker");
        await End(f);
        Require(h.Attack == 5 && h.Defense == 2 && B(p).All(x => x / 100 != 30402), "Charged cleanup");
    }



    static async Task DorothyTests()
    {
        using var f = F(304);
        var p = f.Player;
        var a = Add(f, 102, 4);
        var b = Add(f, 102, 5);
        f.Game.Room.Monsters.Clear();
        p.Hero.Hp = a.Hero.Hp = b.Hero.Hp = 1;
        await Cast(f, target: a.Id);
        Require(p.Hero.NodeId == 4 && p.Hero.Hp == 2 && a.Hero.Hp == 2 && p.Hero.Attack == 3 && a.Hero.Attack == 3, "Teleport contact grants immediate attack");
        Set(f.Game, "_currentMoveRemaining", 2);
        await Call(f.Game, "ExecuteMoveStepsLockedAsync", p, 5);
        Require(p.Hero.Hp == 3 && b.Hero.Hp == 2 && p.Hero.Attack == 3 && b.Hero.Attack == 3 && Buff(p, 3041201) == 2, "Pass-through");
        p.Hero.NodeId = 5;
        for (int i = 0; i < 3; i++)
            Invoke(f.Game, "CollectDorothyVisits", p, new HeroSkillMoveEffectS2C(), new List<HeroAttrEffect>());
        Require(p.Hero.Attack == 3 && b.Hero.Attack == 3 && p.Hero.Defense == 6, "Visit stacking");
        await End(f);
        Require(p.Hero.Attack == 2 && b.Hero.Attack == 3, "Visit ended before ally turn");
        await Call(f.Game, "ClearTurnTempBonusesLockedAsync", b.Id);
        Require(p.Hero.Attack == 2 && b.Hero.Attack == 2, "Visit bonus leaked");
        p.Hero.SkillCds.Clear();
        p.Hero.Hp = 10;
        await Cast(f, target: a.Id);
        Require(Buff(p, 3041201) == 0 && p.Hero.Defense == 1 && p.Hero.Attack == 9, "Warmth conversion and contact");
        await End(f);
        Require(p.Hero.Attack == 2, "Warmth attack leaked");
    }

    static async Task PartnerTests()
    {
        using var f = F(301);
        Hit(f);
        Require(Buff(f.Player, 3021101) == 0, "Solo love");
        var a = Add(f, 302, 4);
        Hit(f);
        Require(Buff(f.Player, 3021101) == 1 && f.Player.Hero.Attack == 3, "Partner love");
        await Call(f.Game, "StartFightLockedAsync", f.First, a, false, true, 0);
        Require(Buff(f.First, 3011202) == 1 && f.Sink.Pushes.OfType<BattleS2C>().Last().Battle.Attacker.InitAtk == 1, "Partner fan");
    }

    static async Task SplitChargeTests()
    {
        using var f = F(128);
        var g = f.Game;
        f.First.Hero.NodeId = 1;
        f.Second.Hero.NodeId = 4;
        var n = Get<BoardMap>(g, "_board").GetNode(3);
        n.NeighborLandIds.Add(12);
        await Cast(f, dice: 5);
        await g.HandleThrowDiceAsync(10, new ThrowDiceC2S(), 1);
        await ConfirmSingleExitMoveAsync(f);
        Require(f.Player.Hero.NodeId == 3 && f.Sink.BattlePrompts().Length == 0, "Stopped before fork");
        await g.HandleMoveAsync(11, new MoveC2S { Direction = 4 }, 1);
        await Until(() => f.Sink.BattlePrompts().Length > 0, "Missing post-fork encounter");
        Require(f.First.Hero.NodeId == 6 && f.Second.Hero.NodeId == 6 && f.Player.Hero.NodeId == 6, "Lost charge at fork");
        using var x = F(102);
        x.Game.Room.Monsters.Clear();
        await Call(x.Game, "PlaceLandTrapLockedAsync", 2, 2101, 1L);
        Set(x.Game, "_currentMoveRemaining", 4);
        await Call(x.Game, "ExecuteMoveStepsLockedAsync", x.Player, 2);
        Require(x.Player.Hero.NodeId == 2, "Powered roadblock failed");
        await x.Game.HandleThrowDiceAsync(10, new ThrowDiceC2S { DevPoint = 2 }, 1);
        Require(x.Player.Hero.MovePoint == 4, "Powered roadblock bonus");
    }
}
