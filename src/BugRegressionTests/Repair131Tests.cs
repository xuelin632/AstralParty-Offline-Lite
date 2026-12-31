using OfflineServer.Data;
using OfflineServer.Game;
using OfflineServer.Protocol;
using party.model;
using party.protocol;

internal static partial class Program
{
    private static IEnumerable<(string Name, Func<Task> Run)> Repair131Cases()
    {
        foreach (int key in new[] { 8201201, 8201202 })
        {
            yield return ($"Academy {key} select and open", () => Selection131(key));
            foreach (bool shield in new[] { true, false })
            {
                yield return ($"Academy {key} election sword={shield}", () => Election131(key, shield));
                foreach (bool natural in new[] { false, true })
                    yield return ($"Academy {key} deputy sword={shield} natural={natural}", () => Deputy131(key, shield, natural));
            }
        }
        yield return ("Academy no extra units and one-time term effects", Opening131);
        yield return ("Academy deputy challenge resume", Challenge131);
        yield return ("Academy safety officer repeated curfew duels", CurfewFights131);
        yield return ("Academy officer reverse on new roll", Reverse131);
        yield return ("Academy normal event order and term summons", Regular131);
        yield return ("Academy preserve unresolved mage cases", Mage131);
        yield return ("Academy reward 60252 before payout", Reward131);
        yield return ("Academy effect and curse payment", Cards131);
        yield return ("Academy pursuit trap preservation", Gate131);
        yield return ("Academy armor and delayed attack", Armor131);
        yield return ("Academy empty casts and cooldown", Cooldown131);
        yield return ("Academy curfew and healing", Curfew131);
        yield return ("Academy action order, barrel and newcomers", Queue131);
        yield return ("Academy 60010 agility counter and fightback", Agility60010_131);
        yield return ("Academy missing term statuses 60004/60010/60015/60157", TermStatuses131);
        yield return ("Academy tentacle restore allows born tiles", TentacleBornTile131);
    }

    private static Player Spawn131(GameRoom g, int id, int tile)
    {
        var m = (Player)Invoke(g, "CreateMonsterActor", id, tile);
        g.Room.Monsters.Add(m);
        return m;
    }

    private static void Team131(Fixture f)
    {
        var r = f.Game.Room;
        for (int i = 1; i <= 3; i++)
            r.Players.Add(Actor(i + 1, 102 + i, 100 + i, false));
        for (int i = 0; i < 4; i++)
        {
            var p = r.Players[i];
            p.Slot = i;
            p.Hero.PlayerId = p.Id;
            p.Hero.NodeId = p.Hero.BeBornNodeId = 100 + i;
        }
    }

    private static bool Buff131(Player p, int id) => p.Hero.Buffs.Values.Any(b => b.BuffId == id);

    private static async Task Selection131(int key)
    {
        foreach (bool fixedTerms in new[] { false, true })
        {
            using var f = OrderRoom(82012);
            var g = f.Game;
            var r = g.Room;
            r.Difficulty = 4;
            r.MapDifficultyId = key;
            Team131(f);
            var first = g.StartGame(new StartGameC2S()).Clone();
            Require(first.State == Room.Types.State.ChoiceHero && first.RoomTerms.Count > 0, "no terms during selection");
            Require(g.StartGame(new StartGameC2S()).RoomTerms.SequenceEqual(first.RoomTerms), "repeated selection rerolled");
            if (fixedTerms)
            {
                r.RoomTerms.Clear();
                r.RoomTerms.AddRange(new[] { 60201, 60008, 60014, 60155, 60007, 60009, 60253 });
            }
            var terms = r.RoomTerms.ToArray();
            foreach (var p in r.Players)
            {
                var bar = r.Box.Box[p.Id];
                bar.HeroId = p.Hero.HeroId;
                bar.Affirm = bar.AffirmedSkin = true;
            }
            await Call(g, "EnterReadyLoadingStateLockedAsync");
            Require(r.RoomTerms.SequenceEqual(terms) && f.Sink.Pushes.OfType<RoomNotifyS2C>().Last().Room.RoomTerms.SequenceEqual(terms),
                "loading rerolled terms");
            if (!fixedTerms) continue;
            Require(r.Monsters.Select(m => m.Hero.HeroId).SequenceEqual(new[] { 1021, 1059 }), "opening terms duplicated or too late");
            foreach (var p in r.Players)
                foreach (int id in new[] { 60007, 60009, 60014, 60155, 60253 })
                    Require(p.Hero.Buffs.Values.Count(b => b.BuffId == id * 100 + 1 && b.Source?.Id == id &&
                        b.Source.S == buff_source.Types.source.Terms) == 1, "missing / repeated player term " + id);
            var guard = r.Monsters.First();
            r.State = Room.Types.State.Running;
            r.Round = 1;
            await Call(g, "StartRoundAsync");
            Require(r.Monsters.Count == 7 && Buff131(guard, 6020102) &&
                r.Monsters.Count(m => Buff131(m, 6020102)) == 1, "initial shield on wrong guard");
            Require(r.Monsters.Skip(2).Select(m => (m.Hero.HeroId, m.Hero.NodeId))
                .SequenceEqual(new[] { (1021,34), (1022,3), (1023,22), (1023,24), (1023,29) }), "opening wave");
            Require(f.Sink.Pushes.OfType<MapEventS2C>().Count(x => x.EventId == 32141) == 1, "opening event count");
        }
    }

    private static async Task Election131(int key, bool shield)
    {
        using var f = OrderRoom(82012);
        var g = f.Game;
        var r = g.Room;
        Team131(f);
        InitMap(f, key, 4);
        r.RoomTerms.Clear();
        if (!shield) r.RoomTerms.Add(60203);
        int start = shield ? 3 : 6;
        await Call(g, "AdvancePveProgressLockedAsync", start - r.GameProgress);
        Require(r.Monsters.Skip(5).Take(2).Select(x => (x.Hero.HeroId, x.Hero.NodeId))
            .SequenceEqual(new[] { (1022,19), (1021,26) }), "32142");
        if (shield) r.Monsters.First(m => m.Hero.HeroId == 1022).Hero.Hp = 0;
        var barrel = Spawn131(g, 1059, 4);
        barrel.Hero.Hp = 3;
        var prior = r.Monsters.Where(m => m.Hero.Hp > 0).Select(m => (actor:m, hp:m.Hero.Hp,
            atk:m.Hero.Attack, def:m.Hero.Defense, buffs:m.Hero.Buffs.Keys.ToArray())).ToArray();
        foreach (int node in new[] { 30, 31, 102 }) await Call(g, "PlaceLandTrapLockedAsync", node, 12912, 3L);
        await Call(g, "PlaceLandTrapLockedAsync", 7, 2005, 1L);
        await Call(g, "PlaceLandTrapLockedAsync", 8, 11211, 2L);
        var oldGround = r.LandBuffs.Values.SelectMany(a => a.Buffs.Keys).ToHashSet();
        r.Round = 3;
        var money = r.Players.Select(p => p.Hero.Gold).ToArray();
        int mark = f.Sink.Pushes.Length;
        await Call(g, "BeginNextRoundLockedAsync");
        int basis = shield ? 32151 : 32161;
        Require(r.Round == 4 && r.GameProgress == start && r.MapIndex == (shield ? 1 : 2), "election after next round");
        var boss = r.Monsters.Single(m => m.Hero.HeroId == (shield ? 1018 : 1019));
        var board = Get<BoardMap>(g, "_board");
        var moves = f.Sink.Pushes.Skip(mark).OfType<UpdateHeroAttrS2C>().SelectMany(x => x.EffectDatas)
            .Where(x => x.Place != null).Select(x => x.PlayerId).ToHashSet();
        foreach (var (m, hp, atk, def, buffs) in prior)
        {
            var h = m.Hero;
            Require(r.Monsters.Any(x => ReferenceEquals(m, x)) && h.Hp == hp && moves.Contains(m.Id) &&
                buffs.All(h.Buffs.ContainsKey) && h.Attack == atk + 1 && h.Defense == def + 1, "survivor " + h.HeroId);
            var n = board.GetNode(h.NodeId);
            Require(n != null && n.LandType != (int)LandType.Born && h.BackNodeId == -1 && h.FrontNodeIds.Count == 1 &&
                n.NeighborLandIds.Contains(h.FrontNodeIds.Single()), "survivor heading");
        }
        var ground = r.LandBuffs.Values.SelectMany(a => a.Buffs.Values).ToList();
        Require(ground.Count == 3 && ground.All(b => b.BuffId == 1291203 && b.Params[31] == 3 &&
            !oldGround.Contains(b.UniqueId) && board.GetNode(b.NodeId) != null), "persistent land ownership");
        Require(r.Players.Select((p, i) => p.Hero.Gold - money[i]).All(x => x == (shield ? 0 : 10)), "vote payout");
        Require(boss.Hero.NodeId == 16 && boss.Hero.Attack == (shield ? 5 : 7) &&
            boss.Hero.Defense == (shield ? 4 : 5) && (int)Invoke(g, "MonsterSpeed", boss) == (shield ? 0 : 2), "election boss stats");
        var after = f.Sink.Pushes.Skip(mark).ToList();
        int schedule = after.FindIndex(x => x is DelayProgressMapEventS2C);
        int task = after.FindIndex(x => x is MapMissionNotifyS2C notice && notice.Mission.MissionId == (shield ? 321430 : 321530));
        Require(schedule >= 0 && task > schedule, "branch objectives must follow the new map and forecast");
        Require(r.DelayProgressMapEvent.Count == 3 &&
            new[] { 3, 5, 8 }.Select((delta, i) => r.DelayProgressMapEvent[basis + i + 1] == start + delta).All(x => x), "forecast");
        await Call(g, "StartRoundAsync");
        Require(r.GameProgress == start + 1 && f.Sink.Pushes.Skip(mark).OfType<S4ElectionResultS2C>().Count() == 1, "double election");
        var waves = shield ? new[] { new[] { (1021,9), (1021,28) }, new[] { (1020,0), (1022,12) }, new[] { (1020,31), (1021,25) } }
            : new[] { new[] { (1022,12), (1021,31) }, new[] { (1022,6), (1023,25), (1022,46), (1023,34) } };
        for (int i = 0; i < waves.Length; i++)
        {
            int pos = f.Sink.Pushes.Length;
            int step = start + new[] { 3, 5, 8 }[i];
            await Call(g, "AdvancePveProgressLockedAsync", step - r.GameProgress);
            var adds = f.Sink.Pushes.Skip(pos).OfType<MonsterRefreshS2C>().Select(m => m.Monster.Hero);
            Require(adds.Select(h => (h.HeroId, h.NodeId)).SequenceEqual(waves[i]), "positions " + (basis + 1 + i));
        }
    }


    private static async Task Deputy131(int key, bool shield, bool natural)
    {
        using var f = OrderRoom(82012);
        var g = f.Game;
        var r = g.Room;
        InitMap(f, key, 4);
        r.RoomTerms.Clear();
        await Call(g, "AdvancePveProgressLockedAsync", 2);
        if (shield) r.Monsters.First(m => m.Hero.HeroId == 1022).Hero.Hp = 0;
        r.Round = 3;
        await Call(g, "FinishAcademyElectionAsync");
        var boss = r.Monsters.Single(x => x.Hero.HeroId is 1018 or 1019);
        var h = boss.Hero;
        int skill = h.HeroId * 100 + 13;
        Require(Enumerable.Range(skill - 2, 3).All(s => Buff131(boss, s * 100 + 1)), "boss passive missing");
        var passive = h.Buffs.Values.Single(x => x.BuffId == skill * 100 + 1);
        int floor = shield ? 140 : 156;
        int mark = f.Sink.Pushes.Length;
        r.Round = natural ? 7 : 5;
        if (!natural)
        {
            var damage = (int)Invoke(g, "LimitBranchDamage", boss, 999);
            Require(h.Hp - damage == floor && !h.IsLockHp, "preview changed state");
            var fx = new List<HeroAttrEffect>();
            Invoke(g, "ChangeMonsterHp", boss, floor, fx);
            await Call(g, "SendHeroAttrsAsync", f.Player.Id, CauseOrigin.Types.source.Skill, 1L, fx);
            Require(h.IsLockHp && (int)Invoke(g, "LimitBranchDamage", boss, 999) == 0, "no lock at floor");
        }
        await Call(g, "OfferRoundMissionRewardsLockedAsync");
        var mission = r.MapMissions.Single(m => m.MissionId == (shield ? 321430 : 321530));
        if (natural)
            Require(mission.MissionState == MapMission.Types.State.Accept && mission.Targets.All(x => x.TargetNum == 1),
                "deadline not shown at round 7 end");
        else Require(mission.Targets.All(x => x.TargetNum == 0), "deadline lost at floor");
        r.Round++;
        int deputyId = shield ? 1077 : 1078;
        var older = Spawn131(g, 1022, 4);
        await Call(g, "BranchRoundStartAsync");
        await Call(g, "BranchRoundStartAsync");
        var deputy = r.Monsters.Single(x => x.Hero.HeroId == deputyId);
        var younger = Spawn131(g, 1022, 12);
        Require(!h.IsLockHp && !Buff131(boss, skill * 100 + 1) && (int)Invoke(g, "LimitBranchDamage", boss, 1) == 1, "deputy unlock");
        var frames = f.Sink.Pushes.Skip(mark).ToList();
        var skills = frames.OfType<UpdateHeroAttrS2C>().Where(x => x.Cause?.Id == skill).ToArray();
        Require(skills.Count(x => x.EffectDatas.Any(y => y.LockHp?.IsLockHp == true)) == (natural ? 0 : 1), "lock message count");
        var summon = skills.Single(x => x.EffectDatas.Any(y => y.SummonMonster?.MonsterPlayerIds.Single() == deputy.Id));
        Require(summon.EffectDatas.Last().LockHp?.IsLockHp == false && summon.PlayerId == boss.Id, "summon source");
        var refresh = frames.FindIndex(x => x is MonsterRefreshS2C msg && msg.Monster.Id == deputy.Id);
        var remove = frames.FindIndex(x => x is UpdateHeroAttrS2C msg && msg.Cause?.Id == passive.UniqueId &&
            msg.EffectDatas.Any(e => e.Buff?.Buff?.BuffId == passive.BuffId && e.Buff.Op.ToString() == "Delete"));
        Require(frames.IndexOf(summon) < refresh && refresh < remove, "deputy / unlock / delete order");
        if (natural)
        {
            h.Hp = floor;
            await Call(g, "ObserveBossDeadlinesAsync", f.Player.Id, null);
            Require(mission.Targets.All(x => x.TargetNum == 1), "late completion");
        }
        var damageAfter = new List<HeroAttrEffect>();
        Invoke(g, "ChangeMonsterHp", boss, floor - 1, damageAfter);
        await Call(g, "PushHeroAttrsLockedAsync", f.Player.Id, CauseOrigin.Types.source.Battle, 0L, damageAfter);
        Require(!h.IsLockHp && f.Sink.Pushes.Skip(mark).OfType<UpdateHeroAttrS2C>()
            .SelectMany(m => m.EffectDatas).Count(e => e.LockHp?.IsLockHp == true) == (natural ? 0 : 1),
            "post-deputy damage relocked boss");
        await Call(g, "StartMonsterPhaseLockedAsync");
        var queue = Get<Queue<long>>(g, "_monsterTurnQueue").ToList();
        Require(queue.Contains(older.Id) && queue.IndexOf(older.Id) < queue.IndexOf(deputy.Id) &&
            queue.IndexOf(deputy.Id) < queue.IndexOf(younger.Id) && queue.IndexOf(younger.Id) < queue.IndexOf(boss.Id),
            "round-start deputy not in normal order");
    }

    private static async Task Opening131()
    {
        using var f = OrderRoom(82012);
        var g = f.Game;
        var r = g.Room;
        Team131(f);
        r.Difficulty = 4;
        r.MapDifficultyId = 8201201;
        g.StartGame(new StartGameC2S());
        r.RoomTerms.Clear();
        r.RoomTerms.AddRange(new[] { 60203, 60006, 60154, 60158, 60159 });
        foreach (var p in r.Players)
        {
            var bar = r.Box.Box[p.Id];
            bar.HeroId = p.Hero.HeroId;
            bar.Affirm = bar.AffirmedSkin = true;
        }
        await Call(g, "EnterReadyLoadingStateLockedAsync");
        Require(r.Monsters.Count == 0, "regular wave too early");
        r.State = Room.Types.State.Running;
        r.Round = 1;
        await Call(g, "StartRoundAsync");
        Require(r.Monsters.Count == 5, "missing ordinary first wave");
        Require(r.Players.All(p => Buff131(p, 6015401) && Buff131(p, 6015801)), "player-only terms");
        Require(r.Players.Concat(r.Monsters).All(p => p.Hero.MarkNum == 3 && Buff131(p, 6000601) && Buff131(p, 6015901)),
            "opening effect duplicated or missing");
        Require(r.Monsters.All(p => !Buff131(p, 6015401) && !Buff131(p, 6015801)), "player-only terms on monsters");
        foreach (var m in r.Monsters) m.Hero.Hp = 0;
        int money = f.Player.Hero.Gold;
        await Call(g, "FinishAcademyElectionAsync");
        var boss = r.Monsters.Single(m => m.Hero.HeroId == 1019);
        // 狂风本身提供 2 移速，零票时不应另加募款强化。
        Require(f.Player.Hero.Gold == money && (int)Invoke(g, "MonsterSpeed", boss) == 2 &&
            boss.Hero.Attack == 5 && boss.Hero.Defense == 3, "no votes must mean no bonus");
    }

    private static void Mark131(GameRoom g, Player p)
    {
        var b = (Buff)Invoke(g, "CreateBuff", 2101001, 0, 1, buff_source.Types.source.Skill, 101802);
        p.Hero.Buffs[b.UniqueId] = b;
    }

    private static async Task FinishDuel131(Fixture f, Player attacker, Player defender)
    {
        var g = f.Game;
        var state = Value(g, "_battle");
        Require(state != null && Get<Player>(state, "AttackerPlayer").Id == attacker.Id &&
            Get<Player>(state, "DefenderPlayer").Id == defender.Id, "wrong challenge target");
        var atk = Get<Battle>(state, "Proto").Attacker;
        atk.Point = 1;
        atk.Atk = 1;
        await g.HandleBattleChoiceAsync(2, new BattleChoiceC2S { Dodge = true, DevPoint = 6 }, defender.Id);
        await Call(g, "FinalizeSingleStrikeAndNextAsync");
        Require(Value(g, "_battle") == null, "challenge did not return to movement");
    }

    private static async Task Challenge131()
    {
        using var f = OrderRoom(82012);
        var g = f.Game;
        g.Room.Difficulty = 4;
        f.Player.Hero.NodeId = 3;
        var m = Spawn131(g, 1077, 4);
        Mark131(g, f.Player);
        await RunRepairTurn(f, m);
        Require(Get<bool>(g, "_resumeMonsterMove") && !f.Sink.Pushes.OfType<ThrowDiceS2C>().Any(), "rolled before skill battle");
        await FinishDuel131(f, m, f.Player);
        await Call(g, "ExecuteNextMonsterTurnAsync");
        var rows = f.Sink.Pushes.ToList();
        Require(rows.OfType<ActionStartNotifyS2C>().Count(x => x.PlayerId == m.Id) == 1 &&
            rows.OfType<UseEffectCardS2C>().Count(x => x.SkillId == 107701) == 1 &&
            rows.OfType<ThrowDiceS2C>().Count(x => x.PlayerId == m.Id) == 1 && !Get<bool>(g, "_resumeMonsterMove"),
            "interrupt replayed action/skill or lost roll");
    }

    private static async Task CurfewFights131()
    {
        using var f = OrderRoom(82012);
        var g = f.Game;
        g.Room.Difficulty = 4;
        Team131(f);
        var officer = Spawn131(g, 1018, 16);
        var targets = g.Room.Players.Take(3).ToArray();
        foreach (var p in targets) Mark131(g, p);
        Set(g, "_inMonsterPhase", true);
        Set(g, "_actingMonsterId", officer.Id);
        int[] Stages() => f.Sink.Pushes.OfType<UpdateHeroAttrS2C>().Where(x => x.Cause?.Id == 101812)
            .SelectMany(x => x.EffectDatas).Select(e => e.SkillEffect).ToArray();
        foreach (var p in targets)
        {
            await Call(g, "ExecuteNextMonsterTurnAsync");
            Require(Stages().SequenceEqual(new[] { 1 }), "early curfew end");
            await FinishDuel131(f, officer, p);
        }
        await Call(g, "ExecuteNextMonsterTurnAsync");
        Require(Stages().SequenceEqual(new[] { 1, 2 }) && g.Room.Round == 2, "curfew did not complete once");
    }

    private static async Task Reverse131()
    {
        using var f = OrderRoom(82012);
        var g = f.Game;
        g.Room.Difficulty = 4;
        g.Room.MapIndex = 1;
        var board = new BoardMap(_configs.GetMapTopology(82012, 1));
        Set(g, "_board", board);
        var n = board.Nodes.Values.First(n => n.NeighborLandIds.Count == 2 && n.LandType != (int)LandType.Born);
        var m = Spawn131(g, 1018, n.Id);
        m.Hero.BackNodeId = f.Player.Hero.NodeId = n.NeighborLandIds.First();
        m.Hero.FrontNodeIds.Clear();
        m.Hero.FrontNodeIds.Add(n.NeighborLandIds.Last());
        var sameRoll = (int)Invoke(g, "ChooseMonsterStep", m, new List<Player> { f.Player }, false);
        Require(sameRoll != f.Player.Hero.NodeId, "continued roll lost heading");
        await RunRepairTurn(f, m);
        Require(f.Sink.Pushes.OfType<MoveS2C>().Single(x => x.PlayerId == m.Id).NodeIds.First() == f.Player.Hero.NodeId,
            "safety officer cannot reverse on a fresh roll");
    }

    private static async Task Regular131()
    {
        using var f = OrderRoom(82012);
        var g = f.Game;
        g.Room.Difficulty = 4;
        g.Room.RoomTerms.Add(60008);
        Invoke(g, "InitTermStartRoundTrackingLocked");
        g.Room.Round = 6;
        Spawn131(g, 1018, 16);
        Spawn131(g, 1021, 22);
        await Call(g, "MapRoundAsync");
        await Call(g, "SpawnMonstersBatchLockedAsync", new List<(int, int)> { (1001, 2) }, "事件30203");
        await Call(g, "StartMonsterPhaseLockedAsync");
        Require(OrderKinds(g).SequenceEqual(new[] { 1001, 1001, 1018, 1059, 1021 }), "thieves / barrel in late batch");
    }

    private static async Task Mage131()
    {
        foreach (var (layers, pot) in new[] { (2,false), (2,true), (5,false), (5,true) })
        {
            using var f = OrderRoom(82012);
            var g = f.Game;
            g.Room.Difficulty = 4;
            var mage = Spawn131(g, 1078, 4);
            f.Player.Hero.NodeId = 3;
            if (pot) Spawn131(g, 1023, 15);
            var b = (Buff)Invoke(g, "CreateBuff", 10781102, 0, layers, buff_source.Types.source.Skill, 107811);
            mage.Hero.Buffs[b.UniqueId] = b;
            bool cast = await (Task<bool>)Invoke(g, "TryCastMonsterActiveSkillLockedAsync", mage);
            Require(cast == (layers == 2 && !pot) && f.Player.Hero.Hp == 10 && f.Player.Hero.NodeId == 3 &&
                b.Progress == layers && g.Room.Monsters.Count == (pot ? 2 : 1), "unverified mage behavior changed");
        }
    }

    private static async Task Reward131()
    {
        using var f = OrderRoom(82012);
        var g = f.Game;
        var r = g.Room;
        Team131(f);
        InitMap(f, 8201202, 4);
        r.Round = 2;
        r.RoomTerms.Add(60252);
        await Call(g, "BeginNextRoundLockedAsync");
        var prompts = LastRelicPrompt(f);
        Require(r.Round == 2 && prompts.Length == 4 && Get<int>(g, "_rewardMissionId") == 60252, "early payout");
        foreach (var ticket in prompts.Reverse())
        {
            Require(r.Round == 2, "resumed without all selections");
            await g.HandleSelectRelicAsync(12, new SelectRelicC2S { Info = new ActionInfo { Sn = ticket.Sn } }, ticket.PlayerId);
        }
        Require(r.Round == 3 && r.Players.All(p => p.Hero.SelectRelics.Count == 1), "reward not granted once");
        await Call(g, "StartRoundAsync");
        Require(Get<int>(g, "_rewardMissionId") != 60252 &&
            f.Sink.Pushes.OfType<UpdateHeroAttrS2C>().Any(x => x.Cause?.S == CauseOrigin.Types.source.RoundAward), "payout / repeated offer");
    }

    private static async Task Cards131()
    {
        foreach (var (term, card, count) in new[] { (60007,20002,5), (60155,21006,3), (60155,21006,6),
            (60155,21010,3), (60155,21010,6), (60007,21010,5) })
        {
            using var f = OrderRoom(82012);
            var g = f.Game;
            var r = g.Room;
            var p = f.Player;
            var h = p.Hero;
            Team131(f);
            InitMap(f, 8201202, 4);
            r.Monsters.Clear();
            r.MapIndex = 1;
            Set(g, "_board", new BoardMap(_configs.GetMapTopology(82012, 1)));
            var ally = r.Players[1];
            h.NodeId = 19;
            ally.Hero.NodeId = 21;
            ally.Hero.Hp = 6;
            h.UseCardMaxNum = 4;
            h.Hp = term == 60007 ? h.MaxHp : 6;
            r.RoomTerms.Add(term);
            Invoke(g, "AttachAcademyPlayerTerms");
            var cause = h.Buffs.Values.Single(b => b.BuffId == term * 100 + 1);
            for (int i = 1; i < count; i++) Card(f, p, 20002);
            Spawn131(g, 1018, 16);
            await PlayChipCard(f, card, card == 21010 ? ally : p);
            var updates = f.Sink.Pushes.OfType<UpdateHeroAttrS2C>().ToList();
            var paid = updates.FindIndex(x => x.EffectDatas.Any(e => e.UseCardNum != null));
            var applied = updates.FindIndex(x => x.Cause?.Id == cause.UniqueId && x.Cause.S == CauseOrigin.Types.source.HeroBuff);
            if (card == 21010)
            {
                Require(applied < 0 && paid >= 0 && h.Cards.Count == count - 1 && ally.Hero.Hp == 5 && Buff131(ally, 2101001),
                    "curse wrongly triggered a term or did not resolve");
                continue;
            }
            int healed = updates.FindIndex(x => x.EffectDatas.Any(e => e.Hp?.ChangeHp > 0));
            Require(paid >= 0 && applied > paid && healed > applied, $"term {term}: payment={paid} term={applied} heal={healed}");
            if (term == 60007) Require(h.Hp == h.MaxHp, "rain must precede healing");
            else Require(h.Cards.Count == (count == 3 ? 3 : 4), "wrong copy or discard count");
        }
    }

    private static async Task Gate131()
    {
        foreach(bool already in new[]{true,false}){
            using var f=OrderRoom(82012);
            var g=f.Game;var r=g.Room;var p=f.Player;
            var board=InitMap(f,8201202,4);
            r.RoomTerms.Clear(); r.RoomTerms.AddRange(new[]{60201,60014,60253,60009,60252});
            r.Round=2;
            p.Hero.PlayerId=p.Id;p.Hero.HeroId=307;p.Hero.NodeId=6;
            var dest=r.Monsters.First(m=>m.Hero.HeroId==1022);
            foreach(var m in r.Monsters.Where(m=>m.Id!=dest.Id && m.Hero.NodeId==8)) m.Hero.NodeId=34;
            dest.Hero.NodeId=8;dest.Hero.FrontNodeIds.Clear();dest.Hero.FrontNodeIds.Add(100);dest.Hero.Hp=5;
            p.Hero.Attack=12; p.Hero.Hp=p.Hero.MaxHp=10;
            if(already)await Call(g,"PlaceLandTrapLockedAsync",8,2005,7L);
            Get<Dictionary<long,int>>(g,"_lastMovePointByPlayer")[p.Id]=15;
            Set(g,"_currentMoveRemaining",0);
            await Call(g,"TriggerMonsterPursuitLandLockedAsync",p,board.GetNode(6));
            Require(PendingCommand(g)==CmdIds.MonsterPursuitC2S,"pursuit");
            await g.HandleMonsterPursuitAsync(11,new MonsterPursuitC2S{SelectId=dest.Id},p.Id);
            Require(p.Hero.NodeId==8&&Get<bool>(g,"_skipLandingAfterBattle"),"movement");
            await Call(g,"TriggerEncounterLockedAsync",p,dest);
            await f.Accept();
            Battle firstBattle=Get<Battle>(Get<object>(g,"_battle"),"Proto");
            await Call(g,"StartBattleUseCardPhaseAsync",firstBattle.BattleId);
            long sn=Get<long>(Get<object>(g,"_pending"),"Sn");
            await g.HandleBattleUseCardAsync(30,new BattleUseCardC2S{Info=new ActionInfo{Sn=sn},CardUid=0},p.Id);
            await g.HandleBattleThrowDiceAsync(31,new BattleThrowDiceC2S{DevPoint=6},p.Id);
            await g.HandleBattleChoiceAsync(32,new BattleChoiceC2S{DevPoint=1,Dodge=false},dest.Id);
            await Call(g,"SendBattleStrikeResultAsync");
            await Call(g,"FinalizeSingleStrikeAndNextAsync");
            var owners=r.LandBuffs.TryGetValue(8,out var tray)?tray.Buffs.Values.Where(x=>x.BuffId==200501).Select(x=>x.Params[31]).ToArray():Array.Empty<long>();
            Require(dest.Hero.Hp == 0 && owners.Length == 1 && owners[0] == (already ? 7L : p.Id), "wrong pursuit trap or owner");
        }
    }


    private static async Task Armor131()
    {
        foreach (int id in new[] { 1020, 1021 })
        for (int floor = 0; floor <= 3; floor++)
        {
            using var f = OrderRoom(82012);
            var g = f.Game;
            g.Room.Difficulty = 4;
            g.Room.MonsterDefAdd = floor;
            var m = Spawn131(g, id, 3);
            int prior = m.Hero.Attack;
            await Call(g, "StartMapMonsterAsync", m);
            Require(m.Hero.Attack == prior, "attack gained before combat");
            Invoke(g, "EndMapMonster", m, new List<HeroAttrEffect>());
            Require(m.Hero.Attack == prior + (id == 1020 ? 1 : 0), "missing end attack");
            int current = m.Hero.Attack;
            for (int n = 0; n < 8; n++)
            {
                var fx = new List<HeroAttrEffect>();
                Invoke(g, "ChangeMonsterHp", m, m.Hero.Hp - 1, fx);
                Invoke(g, "OnMapMonsterHit", m, fx);
            }
            Invoke(g, "EndMapMonster", m, new List<HeroAttrEffect>());
            Require(m.Hero.Defense == floor && m.Hero.Attack == current, $"armor floor {id} {floor}");
        }
    }

    private static async Task Cooldown131()
    {
        foreach (int id in new[] { 1077, 1078, 1022 })
        {
            using var f = OrderRoom(82012);
            var g = f.Game;
            var r = g.Room;
            r.Difficulty = 4;
            r.Round = 10;
            r.MapIndex = id == 1078 ? 2 : 1;
            var board = new BoardMap(_configs.GetMapTopology(82012, r.MapIndex));
            Set(g, "_board", board);
            var monster = Spawn131(g, id, 101);
            f.Player.Hero.NodeId = board.Nodes.Keys.First(t => board.GetDistance(101, t) == (id == 1077 ? 7 : id == 1078 ? 5 : 0));
            int skill = id * 100 + 1;
            Require(await (Task<bool>)Invoke(g, "TryCastMonsterActiveSkillLockedAsync", monster), "no empty cast " + id);
            var cast = f.Sink.Pushes.OfType<UseEffectCardS2C>().Single(x => x.SkillId == skill);
            Require(cast.SkillCds[skill] == (id == 1077 ? 2 : 1), "empty cooldown " + id);
            var updates = f.Sink.Pushes.OfType<UpdateHeroAttrS2C>().Where(x => x.Cause?.Id == skill).ToList();
            Require(updates.Count == (id == 1022 ? 0 : 1) && updates.All(x => x.EffectDatas.Count == 0), "empty effects " + id);
            if (id != 1077) continue;
            r.Round++;
            f.Player.Hero.NodeId = board.Nodes.Keys.First(t => board.GetDistance(101, t) == 6);
            Require(!await (Task<bool>)Invoke(g, "TryCastMonsterActiveSkillLockedAsync", monster) && f.Player.Hero.Hp == 10,
                "cast during cooldown");
            r.Round++;
            Require(await (Task<bool>)Invoke(g, "TryCastMonsterActiveSkillLockedAsync", monster) && f.Player.Hero.Hp == 8,
                "cooldown did not expire");
        }
    }

    private static async Task Curfew131()
    {
        using var f = OrderRoom(82012);
        var g = f.Game;
        g.Room.Difficulty = 4;
        Team131(f);
        var boss = Spawn131(g, 1018, 16);
        var deputy = Spawn131(g, 1077, 12);
        async Task End(Player m)
        {
            Set(g, "_actingMonsterId", m.Id);
            await Call(g, "FinishMonsterStatusesLockedAsync");
        }
        foreach (var p in g.Room.Players.Take(3))
        {
            if (p.Slot == 2)
            {
                await End(boss);
                boss.Hero.Hp = 194;
                await End(deputy);
                var hp = f.Sink.Pushes.OfType<UpdateHeroAttrS2C>().Single(x => x.Cause?.Id == 107711).EffectDatas.Single().Hp;
                Require(hp.OriHp == 194 && hp.ChangeHp == 10 && hp.CurrHp == 200 && boss.Hero.Hp == 200, "deputy healing");
            }
            var b = (Buff)Invoke(g, "CreateBuff", 2101001, 0, 1, buff_source.Types.source.Skill, 101802);
            p.Hero.Buffs[b.UniqueId] = b;
        }
        await End(boss);
        Require(Get<Queue<(long,long)>>(g, "_monsterChallenges").Count == 3, "curfew queue");
        foreach (var p in g.Room.Players) p.Hero.Buffs.Clear();
        await Call(g, "TryMonsterChallengeAsync");
        await Call(g, "TryMonsterChallengeAsync");
        var stages = f.Sink.Pushes.OfType<UpdateHeroAttrS2C>().Where(x => x.Cause?.Id == 101812)
            .SelectMany(x => x.EffectDatas).Select(e => e.SkillEffect);
        Require(stages.SequenceEqual(new[] { 3, 1, 2 }), "curfew start/end or invalid target");
    }

    private static async Task Queue131()
    {
        using var f = OrderRoom(82012);
        var g = f.Game;
        var r = g.Room;
        r.Difficulty = 4;
        r.RoomTerms.Add(60008);
        var barrel = Spawn131(g, 1059, 34);
        Require(barrel.Hero.Buffs.Values.Select(x => x.BuffId).OrderBy(x => x).SequenceEqual(new[] { 20002, 6000802 }) &&
            barrel.Hero.Buffs.Values.All(b => b.Source.S == buff_source.Types.source.Terms && b.Source.Id == 60008) &&
            (int)Invoke(g, "PreviewMonsterDamage", barrel, 9) == 1, "barrel state or cap");
        var officer = Spawn131(g, 1018, 16);
        var guard = Spawn131(g, 1021, 26);
        await Call(g, "StartMonsterPhaseLockedAsync");
        var pot = Spawn131(g, 1023, 22);
        Invoke(g, "RegisterLateMonster", pot, 0, 0);
        Set(g, "_collectingKnockoutWave", true);
        Invoke(g, "RegisterKnockoutWave", new List<Player> { Spawn131(g, 1020, 31), Spawn131(g, 1022, 3) });
        Set(g, "_collectingKnockoutWave", false);
        Require(OrderKinds(g).SequenceEqual(new[] { 1059,1018,1021,1023,1020,1022 }), "late vs knockout summons");
        f.Player.Hero.NodeId = 100;
        await Call(g, "ExecuteNextMonsterTurnAsync");
        var messages = f.Sink.Pushes.ToList();
        var begin = messages.FindIndex(x => x is ActionStartNotifyS2C a && a.PlayerId == officer.Id);
        var skill = messages.FindIndex(x => x is UseEffectCardS2C a && a.PlayerId == officer.Id);
        Require(begin > 0 && skill > begin && messages.OfType<ActionStartNotifyS2C>().Count(a => a.PlayerId == barrel.Id) == 1 &&
            !messages.OfType<ThrowDiceS2C>().Any(x => x.PlayerId == barrel.Id) && barrel.Hero.NodeId == 34,
            "barrel must wait and action must precede skill");
    }

    private static async Task Agility60010_131()
    {
        // 1) 零层 CounterNum 被怪物主攻且闪避成功：走真实战斗链路，ExistFightBack=true，0->1->0 并自动进入反击，不重复扣层、不挂 10008
        {
            using var f = new Fixture(50);
            var g = f.Game;
            var r = g.Room;
            var p = f.Player;
            r.MapId = 82012;
            r.Difficulty = 4;
            r.Monsters.Clear();
            r.RoomTerms.Add(60010);
            Invoke(g, "AttachAcademyPlayerTerms");
            Require(Buff131(p, 6001001), "missing 6001001 status");
            var m = Spawn131(g, 1022, 3);
            p.Hero.NodeId = 3;
            p.Hero.CounterNum = 0;
            await Call(g, "StartFightLockedAsync", m, p, false, false, -1);
            var st = Value(g, "_battle");
            Get<Battle>(st, "Proto").Attacker.Atk = 4;
            Get<Battle>(st, "Proto").Attacker.Point = 1;
            int mark = f.Sink.Pushes.Length;
            await g.HandleBattleChoiceAsync(0, new BattleChoiceC2S { Dodge = true, DevPoint = 6 }, p.Id);
            var choice = f.Sink.Pushes.OfType<BattleChoiceS2C>().Last(x => x.PlayerId == p.Id);
            Require(choice.Dodge && choice.ExistFightBack, "zero-counter 60010 dodge did not preview fightback");
            await Until(() => Value(g, "_battle") is object b && Get<bool>(b, "IsFightBackPhase"), "did not enter fightback phase");
            var post = f.Sink.Pushes.Skip(mark).OfType<UpdateHeroAttrS2C>().ToList();
            var gain = post.Single(x => x.Cause?.S == CauseOrigin.Types.source.HeroBuff &&
                x.EffectDatas.Any(e => e.CounterNum?.ChangeNum == 1));
            var spend = post.Single(x => x.EffectDatas.Any(e => e.CounterNum?.ChangeNum == -1));
            Require(post.IndexOf(gain) < post.IndexOf(spend), "counter gain must precede counter spend");
            Require(p.Hero.CounterNum == 0 && !Buff131(p, 10008), "counter leaked or fake 10008 buff added");
            var nextBattle = Value(g, "_battle");
            Require(nextBattle != null && Get<Player>(nextBattle, "AttackerPlayer").Id == p.Id, "wrong fightback attacker");
        }

        // 2) 已有 2 层 CounterNum 被怪物主攻且闪避成功：2->3->2，不重复扣层
        {
            using var f = new Fixture(50);
            var g = f.Game;
            var r = g.Room;
            var p = f.Player;
            r.MapId = 82012;
            r.Difficulty = 4;
            r.Monsters.Clear();
            r.RoomTerms.Add(60010);
            Invoke(g, "AttachAcademyPlayerTerms");
            var m = Spawn131(g, 1022, 3);
            p.Hero.NodeId = 3;
            p.Hero.CounterNum = 2;
            await Call(g, "StartFightLockedAsync", m, p, false, false, -1);
            var st = Value(g, "_battle");
            Get<Battle>(st, "Proto").Attacker.Atk = 4;
            Get<Battle>(st, "Proto").Attacker.Point = 1;
            await g.HandleBattleChoiceAsync(0, new BattleChoiceC2S { Dodge = true, DevPoint = 6 }, p.Id);
            await Until(() => Value(g, "_battle") is object b && Get<bool>(b, "IsFightBackPhase"), "existing-counter did not enter fightback");
            Require(p.Hero.CounterNum == 2, "double counter deduction on existing stacks");
        }

        // 3) 反击阶段被怪物反击时闪避成功（对齐 H 局 seq=1283..1286）：ExistFightBack=false，2->3，不触发二段反击
        {
            using var f = OrderRoom(82012);
            var g = f.Game;
            var r = g.Room;
            var p = f.Player;
            r.Difficulty = 4;
            r.RoomTerms.Add(60010);
            Invoke(g, "AttachAcademyPlayerTerms");
            var m = Spawn131(g, 1021, 3);
            p.Hero.NodeId = 3;
            p.Hero.CounterNum = 2;
            await Call(g, "StartFightLockedAsync", m, p, true, false, -1);
            var st = Value(g, "_battle");
            Get<Battle>(st, "Proto").Attacker.Atk = 4;
            Get<Battle>(st, "Proto").Attacker.Point = 1;
            await g.HandleBattleChoiceAsync(0, new BattleChoiceC2S { Dodge = true, DevPoint = 6 }, p.Id);
            var choice = f.Sink.Pushes.OfType<BattleChoiceS2C>().Last(x => x.PlayerId == p.Id);
            Require(choice.Dodge && !choice.ExistFightBack, "fightback phase must not chain second fightback");
            await Call(g, "FinalizeSingleStrikeAndNextAsync");
            Require(p.Hero.CounterNum == 3 && Value(g, "_battle") == null, "fightback dodge did not keep +1 counter");
        }

        // 4) 怪物闪避成功不应获得 60010 反击层数
        {
            using var f = OrderRoom(82012);
            var g = f.Game;
            g.Room.Difficulty = 4;
            g.Room.RoomTerms.Add(60010);
            var m = Spawn131(g, 1022, 3);
            var fx = new List<HeroAttrEffect>();
            Invoke(g, "OnTerm60010DodgeSucceededLocked", m, fx);
            Require(m.Hero.CounterNum == 0 && fx.Count == 0, "monster gained 60010 counter");
        }
    }

    private static async Task TermStatuses131()
    {
        using var f = OrderRoom(82012);
        var g = f.Game;
        var r = g.Room;
        r.Difficulty = 4;
        Team131(f);
        r.RoomTerms.AddRange(new[] { 60004, 60010, 60015, 60157 });
        Invoke(g, "AttachAcademyPlayerTerms");
        foreach (var p in r.Players)
            Require(Buff131(p, 6000401) && Buff131(p, 6001001), "missing 6000401/6001001 on player");

        // 60015 仅挂在首领与非茶壶/桶的精英怪上（对齐 J 局实录）
        foreach (int id in new[] { 1019, 1078, 1021, 1022 })
            Require(Buff131(Spawn131(g, id, 3), 6001501), "missing 6001501 on " + id);
        foreach (int id in new[] { 1023, 1024, 1059 })
            Require(!Buff131(Spawn131(g, id, 4), 6001501), "unexpected 6001501 on " + id);

        // 60157 接力棒每轮同步增删 6015701 与 6015702
        var fx1 = new List<HeroAttrEffect>();
        r.Round = 1;
        await Call(g, "ProcessTermRoundAsync", true, fx1);
        Require(Buff131(r.Players[0], 6015701) && Buff131(r.Players[0], 6015702), "holder 0 missing 6015701/6015702");
        Require(r.Players.Skip(1).All(p => !Buff131(p, 6015701) && !Buff131(p, 6015702)), "non-holder has 60157");

        var fx2 = new List<HeroAttrEffect>();
        r.Round = 2;
        await Call(g, "ProcessTermRoundAsync", true, fx2);
        Require(!Buff131(r.Players[0], 6015701) && !Buff131(r.Players[0], 6015702), "previous holder kept 6015701/6015702");
        Require(Buff131(r.Players[1], 6015701) && Buff131(r.Players[1], 6015702), "next holder missing 6015701/6015702");
    }

    private static async Task TentacleBornTile131()
    {
        using var f = OrderRoom(82012);
        var g = f.Game;
        var r = g.Room;
        r.Difficulty = 4;
        r.MapIndex = 2;
        var board = new BoardMap(_configs.GetMapTopology(82012, 2));
        Set(g, "_board", board);
        var bornIds = board.Nodes.Values.Where(n => n.LandType == (int)LandType.Born).Select(n => n.Id).ToHashSet();
        Require(bornIds.Count > 0, "no born tiles on Map_014");

        // 放开触须落点池：重建足够多次（铺满全图节点数）必覆盖出生格
        var owners = Enumerable.Repeat(1L, board.Nodes.Count).ToArray();
        await Call(g, "RestoreAcademyTentaclesAsync", owners);
        var placedNodes = r.LandBuffs.Values.SelectMany(a => a.Buffs.Values)
            .Where(b => b.BuffId == 1291203).Select(b => b.NodeId).ToHashSet();
        Require(bornIds.All(placedNodes.Contains), "tentacle restore still excluded born tiles");

        // 普通怪物迁移仍必须排除出生格
        var survivors = Enumerable.Range(0, 20).Select(_ => Spawn131(g, 1021, 3)).ToList();
        var moves = new List<HeroAttrEffect>();
        Invoke(g, "MoveAcademySurvivors", survivors, moves);
        Require(survivors.All(m => !bornIds.Contains(m.Hero.NodeId)), "survivor monster migrated onto born tile");
    }
}
