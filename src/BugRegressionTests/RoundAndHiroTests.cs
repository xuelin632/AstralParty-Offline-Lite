using OfflineServer.Protocol;
using party.model;
using party.protocol;

internal static partial class Program
{
    private static async Task PassDownedAlly(bool bot)
    {
        using var f = new Fixture();
        var g = f.Game;
        g.Room.Monsters.Clear();
        var down = Actor(77, 307, 2, false);
        down.Hero.Hp = 0;
        down.Hero.ReviveRoundNum = 2;
        g.Room.Players.Add(down);
        f.Player.IsBot = bot;
        Set(g, "_currentMoveRemaining", 2);
        await Call(g, "ExecuteMoveStepsLockedAsync", f.Player, 2);
        var move = f.Sink.Pushes.OfType<MoveS2C>().Single(x => x.PlayerId == f.Player.Id);
        Require(move.End && move.NodeIds.SequenceEqual(new[] { 2, 3 }) && f.Player.Hero.NodeId == 3 &&
            Get<int>(g, "_currentMoveRemaining") == 0, "Movement split at the downed teammate.");
        // The former bot rescue ran after 250 ms, the human prompt after 80 ms.
        await Task.Delay(350);
        Require(down.Hero.Hp == 0 && down.Hero.ReviveRoundNum == 2 &&
            !f.Sink.Pushes.OfType<AskReviveTeammateS2C>().Any() &&
            !f.Sink.Pushes.OfType<PredictActionS2C>().SelectMany(x => x.Actions)
                .Any(x => x.Id == CmdIds.AskReviveTeammateC2S), "Unexpected revival or rescue prompt.");
    }

    private static async Task LibraryEndWithNoChase(bool freeze)
    {
        using var f = new Fixture();
        var g = f.Game;
        var room = g.Room;
        InitMap(f, 82016, 3);
        var mission = room.MapMissions.First(x => x.MissionState == MapMission.Types.State.Accept && x.Targets.Count > 0);
        foreach (var target in mission.Targets) target.TargetNum = 0;
        if (freeze)
        {
            Set(g, "_timeWatchFreezeMonstersThisRound", true);
            await Call(g, "StartMonsterPhaseLockedAsync");
        }
        else
        {
            f.Player.Hero.Hp = 0;
            Get<Queue<long>>(g, "_monsterTurnQueue").Enqueue(room.Monsters.First(m => m.Hero.Hp > 0).Id);
            Set(g, "_inMonsterPhase", true);
            await Call(g, "ExecuteNextMonsterTurnAsync");
            await WaitForPatrol(() => PendingCommand(g) == CmdIds.SelectRelicC2S);
        }
        Require(room.Round == 1 && !Get<bool>(g, "_inMonsterPhase") && Get<long>(g, "_actingMonsterId") == 0 &&
            mission.MissionState == MapMission.Types.State.Complete && PendingCommand(g) == CmdIds.SelectRelicC2S,
            "Library skipped a completed mission or advanced before the reward.");
        await g.HandleSelectRelicAsync(42, new SelectRelicC2S { Idx = 0 }, f.Player.Id);
        Require(room.Round == 2 && f.Sink.Pushes.OfType<MapMissionNotifyS2C>()
            .Count(x => x.Mission.MissionId == mission.MissionId && x.Mission.MissionState == MapMission.Types.State.Complete) == 1,
            "Reward should complete once and advance one round.");
    }

    private static async Task AllDownThroughMonsterPhase()
    {
        using var f = new Fixture();
        var g = f.Game;
        var room = g.Room;
        InitMap(f, 8201202, 3);
        var h = f.Player.Hero;
        h.HeroId = 307;
        room.Players.Add(Actor(77, 308, h.NodeId, false));
        await Call(g, "InitHero307And308PassivesOnMatchStartLocked");
        foreach (var x in room.Players) { x.Hero.Hp = 0; x.Hero.ReviveRoundNum = 2; }
        int hp = h.MaxHp, atk = h.Attack, node = h.NodeId;
        room.GameProgress = 4;
        room.Monsters.Clear();
        var queue = Get<Queue<long>>(g, "_monsterTurnQueue");
        foreach (int id in new[] { 1020, 1019 })
        {
            var m = (Player)Invoke(g, "CreateMonsterActor", id, node);
            room.Monsters.Add(m);
            queue.Enqueue(m.Id);
        }
        var dean = room.Monsters.Last().Hero;
        int before = dean.Hp;
        Set(g, "_inMonsterPhase", true);
        await Call(g, "ExecuteNextMonsterTurnAsync");
        await WaitForPatrol(() => room.Round == 2);
        Require(room.Round == 2 && queue.Count == 0 && !Get<bool>(g, "_inMonsterPhase") &&
            Get<long>(g, "_actingMonsterId") == 0 && dean.Hp == before - dean.MaxHp / 10 &&
            f.Sink.Pushes.OfType<MoveS2C>().Any() && !f.Sink.Pushes.OfType<AskBattleS2C>().Any(),
            "Skipped or duplicated end effects, patrol or invalid challenge against a downed player.");
        // Observe the scheduled turn. Do not invoke the revive handler directly.
        await Until(() => f.Sink.Pushes.OfType<ActionStartNotifyS2C>().Any(x => x.PlayerId == f.Player.Id && !x.IsDie),
            "Hiro never received a live turn after the wipe.");
        Require(room.State == Room.Types.State.Running && h.Hp == hp + 1 && h.Hp == h.MaxHp && h.Attack == atk + 1 &&
            h.ReviveRoundNum == 0 && h.NodeId == node && !h.Buffs.Values.Any(b => b.BuffId == 3071301 && b.Progress > 0) &&
            Get<long>(g, "_actingMonsterId") == 0, "Hiro did not revive in place exactly once.");
    }

    private static async Task RoundLimitOutcome()
    {
        foreach (var mode in new[] { "down", "alive", "boss", "pvp" })
        {
            using var f = new Fixture();
            var g = f.Game;
            if (mode == "pvp")
            {
                g.Room.MapType = 1;
                var rival = Actor(2, 101, 2, false);
                rival.Hero.Lv = f.Player.Hero.Lv + 1;
                g.Room.Players.Add(rival);
            }
            else InitMap(f, 82010, 3);
            if (mode == "down") f.Player.Hero.Hp = 0;
            if (mode == "boss") Set(g, "_bossDefeated", true);
            g.Room.Round = 50;
            await Call(g, "BeginNextRoundLockedAsync");
            long expected = mode == "pvp" ? 2 : mode == "boss" ? f.Player.Id : 0;
            Require(g.Room.Round == 50 && g.Room.State == Room.Types.State.Finish &&
                f.Sink.Pushes.OfType<GameFinishS2C>().Single().Winer == expected, $"Round limit result for {mode}");
        }
    }

    private static async Task HiroMapTarget(int id)
    {
        using var f = new Fixture();
        var g = f.Game;
        var p = f.Player;
        p.Hero.HeroId = 307;
        InitMap(f, id == 1033 ? 82014 : id == 1014 ? 82010 : 82013, 3);
        if (id == 1014) await Call(g, "AdvancePveProgressLockedAsync", 2);
        if (id is 2026 or 2027) await Call(g, "ResolveBranchVoteAsync", id);
        var m = g.Room.Monsters.First(x => x.Hero.HeroId == id);
        p.Hero.NodeId = m.Hero.NodeId;
        var request = new UseEffectCardC2S { UseSkill = true, SkillId = 30702, TargetIds = { m.Id } };
        if (id == 1014)
        {
            Require((bool)Invoke(g, "AcceptActiveRequest", p, request), "The platform is a legal damage target.");
            return;
        }
        await Call(g, "InitHero307And308PassivesOnMatchStartLocked");
        Invoke(g, "PutHeroStatus", p, 3071301, 30713, 1, 0, new List<HeroAttrEffect>(), buff_source.Types.source.Skill);
        p.Hero.Hp = 0;
        await Call(g, "TryReviveHero307OnTurnStartLockedAsync", p);
        Require(!m.Hero.Buffs.Values.Any(b => b.BuffId == 3071402), "Marked an invalid target.");
        int hp = m.Hero.Hp;
        int uses = p.Hero.UseSkillNum;
        int Stacks() => p.Hero.Buffs.Values.FirstOrDefault(b => b.BuffId == 3071301)?.Progress ?? 0;
        int stacks = Stacks();
        Require(!(bool)Invoke(g, "AcceptActiveRequest", p, request), "Accepted an invalid target.");
        await g.HandleUseEffectCardAsync(100, request, p.Id);
        foreach (var other in g.Room.Monsters.Where(x => x.Id != m.Id)) other.Hero.NotSelect = true;
        p.IsBot = true;
        await Call(g, "ResolveActiveSkillLockedAsync", p, new UseEffectCardC2S { UseSkill = true, SkillId = 30702 }, 0L);
        Require(m.Hero.Hp == hp && p.Hero.UseSkillNum == uses && p.Hero.SkillCds.GetValueOrDefault(30702) == 0 &&
            Stacks() == stacks && PendingCommand(g) != CmdIds.AskBattleC2S && Get<object>(g, "_battle") == null,
            "Rejected target consumed a skill, granted a stack or triggered combat.");
        if (id == 1033)
        {
            Invoke(g, "RemoveBuffByIdLocked", m, 10331101, new List<HeroAttrEffect>());
            Require((bool)Invoke(g, "ValidSkillSelection", p, request), "Scientist still blocked after shield removal.");
        }
    }
}
