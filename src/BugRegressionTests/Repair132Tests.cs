using OfflineServer.Data;
using OfflineServer.Game;
using party.model;
using party.protocol;

internal static partial class Program
{
    private static IEnumerable<(string Name, Func<Task> Run)> Repair132Cases()
    {
        yield return ("132 page before mark", Page132);
        yield return ("132 locked health and tea", Tea132);
        yield return ("132 relay and skipped seats", Relay132);
        yield return ("132 opening and late robbery", Robbery132);
        yield return ("132 copies while down", Copies132);
        yield return ("132 restricted birth tiles", Tiles132);
        yield return ("132 star movement", Star132);
    }

    private static async Task Page132()
    {
        foreach (int marks in new[] { 2, 3 })
        {
            using var f = new Fixture(14);
            f.Player.Hero.HeroId = 121;
            f.First.Hero.Hp = f.First.Hero.MaxHp = 80;
            f.First.Hero.MarkNum = marks;
            f.Player.Hero.UseCardMaxNum = 2;
            await PlayChipCard(f, 20031, f.First);
            Require(f.First.Hero.MarkNum == marks + 1 && f.Player.Hero.UseCardMaxNum == (marks == 2 ? 2 : 3), "page threshold " + marks);
        }
    }

    private static async Task Tea132()
    {
        using var f = OrderRoom(82012);
        var g = f.Game;
        var r = g.Room;
        r.Difficulty = 4;
        r.MapIndex = 2;
        r.Round = 7;
        Set(g, "_board", new BoardMap(_configs.GetMapTopology(82012, 2)));
        r.RoomTerms.Add(60015);
        var boss = Spawn131(g, 1019, 16);
        var shield = Spawn131(g, 1018, 18);
        var helper = Spawn131(g, 1022, 19);
        boss.Hero.IsLockHp = shield.Hero.IsLockHp = true;
        boss.Hero.MaxHp = 260;
        boss.Hero.Hp = 156;
        shield.Hero.MaxHp = 200;
        shield.Hero.Hp = 140;
        helper.Hero.Hp = 1;
        var fx = new List<HeroAttrEffect>();
        Invoke(g, "OnTerm60015BossCastSkillLocked", fx);
        Require(fx.Count(e => e.Hp?.ChangeHp == 0) == 2 && helper.Hero.Hp == 4 && boss.Hero.Hp == 156 && shield.Hero.Hp == 140, "lock bypass");
        Spawn131(g, 1023, 16);
        await Call(g, "TeaTimeAsync", boss, 101902, fx);
        Require(boss.Hero.Hp == 156 && boss.Hero.IsLockHp, "tea heal bypass");
        boss.Hero.IsLockHp = false;
        boss.Hero.Hp = 100;
        int first = f.Sink.Pushes.Length;
        Require(await (Task<bool>)Invoke(g, "TryCastMonsterActiveSkillLockedAsync", boss), "tea cast");
        var events = f.Sink.Pushes.Skip(first).ToList();
        int cast = events.FindIndex(x => x is UseEffectCardS2C s && s.SkillId == 101902);
        var summons = events.OfType<MonsterRefreshS2C>().Select(x => x.Monster.Hero).ToArray();
        Require(cast >= 0 && cast < events.FindIndex(x => x is MonsterRefreshS2C) && events.OfType<UseEffectCardS2C>().Count(x => x.SkillId == 101902) == 1, "cast order");
        Require(summons.Length == 2 && summons[0].HeroId == 1023 && summons[0].NodeId == 16 &&
            summons[1].HeroId == 1024 && summons[1].NodeId is not (16 or 18 or 19) && boss.Hero.Hp == 116, "pots or unlocked healing");
    }

    private static async Task Relay132()
    {
        using var f = OrderRoom(82012);
        Team131(f);
        var g = f.Game;
        var r = g.Room;
        var p = r.Players;
        int atk = p[0].Hero.Attack;
        r.RoomTerms.Add(60157);
        r.Round = 1;
        var fx = new List<HeroAttrEffect>();
        Invoke(g, "ApplyOpeningTermEffectsLocked", fx);
        Invoke(g, "ApplyOpeningTermEffectsLocked", fx);
        Require(p[0].Hero.Attack == atk + 2 && Buff131(p[0], 6015701), "relay opening");
        p[1].Hero.Hp = 0;
        await Call(g, "BeginNextRoundLockedAsync");
        Require(r.Round == 2 && Buff131(p[2], 6015702) && p[0].Hero.Attack == atk, "skip down seat");
        await Call(g, "ProcessTermRoundAsync", true, fx);
        Require(Buff131(p[2], 6015702), "duplicate at round start");
        p[2].Hero.Hp = 0;
        await Call(g, "TransferRelayAtRoundEndAsync");
        await Call(g, "TransferRelayAtRoundEndAsync");
        Require(Buff131(p[3], 6015702) && !Buff131(p[2], 6015701), "holder down or repeated transfer");
        p[0].Hero.Hp = 0;
        int before = f.Sink.Pushes.Length;
        r.Round++;
        await Call(g, "TransferRelayAtRoundEndAsync");
        Require(Buff131(p[3], 6015702) && f.Sink.Pushes.Length == before, "single survivor drift");
        p[3].Hero.Hp = 0;
        r.Round++;
        await Call(g, "TransferRelayAtRoundEndAsync");
        Require(!p.Any(x => Buff131(x, 6015702)), "relay to down player");
    }

    private static async Task Robbery132()
    {
        foreach (bool late in new[] { false, true })
        {
            using var f = OrderRoom(82012);
            var g = f.Game;
            var r = g.Room;
            if (!late) Set(g, "_academyOpeningPending", true);
            InitMap(f, 8201201, 4);
            r.RoomTerms.Clear();
            r.RoomTerms.Add(60012);
            r.Round = late ? 5 : 1;
            r.GameProgress = r.GameMaxProgress = late ? 2 : 1;
            int start = f.Sink.Pushes.Length;
            Invoke(g, "ApplyOpeningTermEffectsLocked", new List<HeroAttrEffect>());
            if (!late) await Call(g, "MaintainPveMonstersOnRoundStartLockedAsync");
            await Call(g, "FlushRobberyProgressAsync");
            await Call(g, "FlushRobberyProgressAsync");
            var parts = f.Sink.Pushes.Skip(start).ToList();
            var progress = parts.OfType<GameProgressChangeS2C>().Select(e => e.Progress);
            Require(progress.SequenceEqual(late ? new[] { 3 } : new[] { 1, 2 }), "robbery progress");
            int wave = parts.FindIndex(e => e is MapEventS2C m && m.EventId == (late ? 32142 : 32141));
            Require(wave > 0 && (late || wave < parts.FindLastIndex(e => e is GameProgressChangeS2C)), "robbery wave " + late);
        }
    }

    private static async Task Copies132()
    {
        using var f = new Fixture();
        var h = f.Player.Hero;
        h.Hp = 0;
        f.Game.Room.RoomTerms.Add(60009);
        for (int i = 0; i < 150; i++)
        {
            h.Cards.Clear();
            Card(f, f.Player, 10012);
            await Publish125(f, new() { Hand125(f) });
            Require(h.Cards.Count <= 2 && h.Hp == 0, "recursive copy");
        }
        Require(ChipCount(f, "_term60009CopiesThisRound") == 3, "downed copy limit");
    }

    private static Task Tiles132()
    {
        using var f = OrderRoom(82012);
        var g = f.Game;
        var board = InitMap(f, 8201201, 4);
        var all = (List<int>)Invoke(g, "PickMonsterTiles", 999, true);
        var normal = (List<int>)Invoke(g, "PickFreeMonsterSpawnNodes", 999);
        Require(!all.Contains(f.Player.Hero.NodeId) && board.BornNodes.Any(n => all.Contains(n.Id)) &&
            !board.BornNodes.Any(n => normal.Contains(n.Id)), "birth pool or occupancy");
        return Task.CompletedTask;
    }

    private static async Task Star132()
    {
        using var f = new Fixture();
        var p = f.Player;
        var g = f.Game;
        g.Room.MapType = 4;
        g.Room.UpgradePlan = _configs.GetDefaultUpgradePlanForRoom(4, 3);
        foreach (var id in _configs.PVENurturance.EnhancementDict.Keys)
        {
            var profile = _configs.GetHeroPveNurturanceProfile(id, 100);
            var star = profile.StarBonuses.FirstOrDefault(x => x.Value.MoveSpeed > 0);
            if (star.Key <= 0) continue;
            p.Hero.HeroId = id;
            p.Hero.PveHeroStrengthen = new PveHeroStrengthen { Level = 100 };
            p.Hero.Lv = star.Key - 1;
            p.Hero.Gold = 999;
            Set(g, "_currentWinStarTarget", 10);
            int old = (int)Invoke(g, "GetEffectiveMoveBonusLocked", p);
            await Call(g, "ResolveBornUpgradeLockedAsync", p, new MapNodeData { Id = 1 });
            Require(f.Sink.Pushes.OfType<UpdateHeroAttrS2C>().SelectMany(x => x.EffectDatas)
                .Any(e => e.AddMove?.CurrAddMove == old + star.Value.MoveSpeed), "star movement packet");
            return;
        }
        throw new Exception("no star movement profile");
    }
}

