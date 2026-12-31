using System.Net;
using System.Net.Sockets;
using Google.Protobuf;
using OfflineServer.Data;
using OfflineServer.Net;
using OfflineServer.Protocol;
using party.model;
using party.protocol;

// Uses distinct loopback addresses, real UDP/TLS sidecars and actual client framing.
// No real network, game window, account save, or installed firewall policy required.
internal sealed class Peer : IDisposable
{
    readonly LanNode node;
    readonly TcpClient client = new();
    long seq;
    public long Id;
    public Peer(int i, string serverData, string scratch)
    {
        node = new LanNode($"127.0.0.{i}", "127.0.0.2");
        var configs = new ConfigStore(serverData, Path.Combine(serverData, "configs"));
        var profile = new AccountStore(configs, Path.Combine(scratch, i.ToString()));
        profile.Profile.Nick = $"peer{i}";
        profile.Profile.AutoNick = false;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        client.Connect((IPEndPoint)listener.LocalEndpoint);
        var session = new ClientSession(listener.AcceptTcpClient(), configs, profile, node);
        _ = session.RunAsync(default);
    }
    public void Dispose() { client.Dispose(); node.Dispose(); }

    public async Task<NetFrame> Read(int cmd, long sn = 0)
    {
        using var timer = new CancellationTokenSource(13000);
        while (true)
        {
            var packet = await NetFrame.ReadFromStreamAsync(client.GetStream(), timer.Token) ?? throw new EndOfStreamException();
            if (packet.CmdId == cmd && packet.UpSn == sn) return packet;
            if (packet.UpSn != 0 || packet.CmdId == CmdIds.ExitRoomS2C || packet.CmdId == CmdIds.RunningGameS2C)
                throw new Exception($"expected {cmd}/{sn}, got {packet.CmdId}/{packet.UpSn}");
        }
    }
    public async Task<NetFrame> Call(int cmd, IMessage message, bool fail = false)
    {
        Console.WriteLine($"TEST {Id} => {cmd} [{seq+1}]");
        var packet = new NetFrame { CmdId = (short)cmd, UpSn = ++seq, Body = message.ToByteArray() };
        await client.GetStream().WriteAsync(packet.Encode());
        var response = await Read(cmd+1, seq);
        if ((response.Err != 0) != fail) throw new Exception($"cmd {cmd} err {response.Err}");
        return response;
    }

    static void Check(bool condition, string what)
    {
        if (!condition) throw new Exception(what);
        Console.WriteLine("PASS " + what);
    }

    static async Task Main(string[] args)
    {
        if (args.Length == 0)
        {
            for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
            {
                var data = Path.Combine(dir.FullName, "ServerData");
                if (!File.Exists(Path.Combine(data, "configs", "Character.bin"))) continue;
                args = new[] { data };
                break;
            }
        }
        if (args.Length == 0 || !File.Exists(Path.Combine(args[0], "configs", "Character.bin")))
            throw new ArgumentException("LanTests requires a prepared ServerData directory.");
        var scratch = Directory.CreateTempSubdirectory("PartyLAN-").FullName;
        var peers = new List<Peer>();
        try
        {
            for (int i = 2; i <= 6; i++)
            {
                var p = new Peer(i, args[0], scratch);
                peers.Add(p);
                p.Id = (await p.Call(CmdIds.ConnectC2S, new ConnectC2S())).Parse(ConnectS2C.Parser).Player.Id;
            }
            var host = peers[0];
            var guest = peers[1];
            Check(peers.Select(x => x.Id).Distinct().Count() == 5, "unique player identities");
            var career = (await host.Call(CmdIds.GetShowPlayerC2S, new GetShowPlayerC2S())).Parse(GetShowPlayerS2C.Parser).ShowData;
            Check(career?.PlayerId == host.Id && career.Statistics?.RoleCardCount > 0 && career.StandingPainting > 0,
                "lobby career before create contains player and stats");
            var create = new CreateRoomC2S { Mode = 1, MapId = 81003, Pwd = "3725", Difficulty = 1 };
            var room = (await host.Call(CmdIds.CreateRoomC2S, create)).Parse(CreateRoomS2C.Parser).Room;
            var list = (await guest.Call(CmdIds.QueryRoomC2S, new QueryRoomC2S { MapMod = 1 })).Parse(QueryRoomS2C.Parser);
            Check(list.Items.Count == 1 && list.Items[0].IsPwd && list.Items[0].Id == room.Id && room.Id is >= 100000 and < 1000000, "UDP discovery and six digits");
            var search = (await guest.Call(CmdIds.SearchRoomC2S, new SearchRoomC2S { RoomId = room.Id })).Parse(SearchRoomS2C.Parser);
            Check(search.IsPwd, "search returns password challenge");
            var join = new JoinRoomC2S { RoomId = room.Id, Pwd = "123" };
            await guest.Call(CmdIds.JoinRoomC2S, join, true);
            join.Pwd = create.Pwd;
            var joined = (await guest.Call(CmdIds.JoinRoomC2S, join)).Parse(JoinRoomS2C.Parser).Room;
            await guest.Call(CmdIds.RoomShortChatC2S, new RoomShortChatC2S { Index = 1 }, true);
            await guest.Call(CmdIds.SendChatC2S, new SendChatC2S { ExpressionId = 999999 }, true);
            var phrase = (await guest.Call(CmdIds.RoomShortChatC2S, new RoomShortChatC2S { Index = 10001 })).Parse(RoomShortChatS2C.Parser);
            var emote = (await guest.Call(CmdIds.SendChatC2S, new SendChatC2S { ExpressionId = 120101001 })).Parse(SendChatS2C.Parser);
            Check(phrase.Index == 10001 && emote.ExpressionId == 120101001 && phrase.PlayerId == guest.Id && emote.PlayerId == guest.Id, "configured chat ids");
            Check(joined.Players.Count == 2 && joined.Pwd == "" && joined.Players[1].Id == guest.Id, "password join, private credentials");
            await host.Read(CmdIds.JoinRoomS2C);
            await guest.Call(CmdIds.StartGameC2S, new StartGameC2S(), true);
            await host.Call(CmdIds.StartGameC2S, new StartGameC2S(), true);
            await guest.Call(CmdIds.ChangeRoomC2S, new ChangeRoomC2S(), true);
            await host.Call(CmdIds.ChangeRoomC2S, new ChangeRoomC2S { MapId = 81003, Mode = 1, Difficulty = 1, Pwd = "" });
            await guest.Read(CmdIds.ChangeRoomS2C);
            await guest.Call(CmdIds.RoomReadyC2S, new RoomReadyC2S { IsReady = true });
            var changed = (await host.Call(CmdIds.ChangeRoomC2S, new ChangeRoomC2S
                { MapId = 81003, Mode = 1, Difficulty = 2, Pwd = "" })).Parse(ChangeRoomS2C.Parser).Room;
            Check(!changed.Players.Single(x=>x.Id==guest.Id).RoomReady, "rules change clears guest readiness");
            await host.Call(CmdIds.StartGameC2S, new StartGameC2S(), true);
            await host.Call(CmdIds.ChangeRoomC2S, new ChangeRoomC2S { MapId = 81003, Mode = 1, Difficulty = 1, Pwd = "" });
            await guest.Call(CmdIds.ExitRoomC2S, new ExitRoomC2S());
            await host.Read(CmdIds.ExitRoomS2C);
            await guest.Call(CmdIds.QuickJoinRoomC2S, new QuickJoinRoomC2S { MapMod = 1 });
            await host.Call(CmdIds.RoomKickPlayerC2S, new RoomKickPlayerC2S { PlayerId = guest.Id });
            await guest.Read(CmdIds.ExitRoomS2C);
            join.Pwd = "";
            foreach (var p in peers.Skip(1).Take(3))
            {
                await p.Call(CmdIds.JoinRoomC2S, join);
                await p.Call(CmdIds.RoomReadyC2S, new RoomReadyC2S { IsReady = true });
            }
            await peers[4].Call(CmdIds.JoinRoomC2S, join, true);
            foreach (int mode in new[] { 4, 12, 0 })
                await host.Call(CmdIds.ChangeRoomC2S, new ChangeRoomC2S { MapId = 83001, Mode = mode }, true);
            var original = (await host.Call(CmdIds.SyncRoomC2S, new SyncRoomC2S())).Parse(SyncRoomS2C.Parser).Room;
            Check(original.MapId == 81003 && original.Players.All(p => p.RoomReady), "four-seat room preserved after sports rejection");
            var start = (await host.Call(CmdIds.StartGameC2S, new StartGameC2S())).Parse(StartGameS2C.Parser).Room;
            Check(start.Players.Count == 4 && start.Players.All(x => !x.IsBot), "four real seats and full-room rejection");
            var active = peers.Take(4).ToArray();
            foreach (var p in active.Skip(1)) await p.Read(CmdIds.StartGameS2C);
            for (int i = 0; i < 4; i++)
            {
                await active[i].Call(CmdIds.ChoiceHeroC2S2, new ChoiceHeroC2S2 { HeroId = 101+i });
                await active[i].Call(CmdIds.AffirmHeroC2S, new AffirmHeroC2S());
            }
            foreach (var p in active) await p.Call(CmdIds.ChooseSkinC2S, new ChooseSkinC2S { Affirmed = true });
            foreach (var p in active)
            {
                var map = (await p.Read(CmdIds.RoomNotifyS2C)).Parse(RoomNotifyS2C.Parser).Room;
                Check(map.Players.All(x => x.Hero != null), "all seats loaded " + p.Id);
                await p.Call(CmdIds.RefreshRoomStateC2S, new RefreshRoomStateC2S { Progress = 100 });
            }
            foreach (var p in active)
            {
                await p.Read(CmdIds.RunningGameS2C);
                var round = (await p.Read(CmdIds.RoundStartS2C)).Parse(RoundStartS2C.Parser);
                Check(round.PlayerId == p.Id, "per-player round " + p.Id);
                Check(round.PlayerSkillCds.Select(x => x.PlayerId).Order().SequenceEqual(active.Select(x => x.Id).Order()),
                    "round carries every seat's cooldowns " + p.Id);
                await p.Read(CmdIds.PredictActionS2C);
            }
            await guest.Call(CmdIds.ThrowDiceC2S, new ThrowDiceC2S(), true);
            await host.Call(CmdIds.UseEffectCardC2S, new UseEffectCardC2S { CardId = int.MaxValue }, true);
            var retry = (await host.Read(CmdIds.PredictActionS2C)).Parse(PredictActionS2C.Parser).Actions.Single();
            Check(retry.Id == CmdIds.UseEffectCardC2S && retry.PlayerId == host.Id, "invalid PvP card leaves the turn playable");
            await host.Call(CmdIds.UseEffectCardC2S, new UseEffectCardC2S());
            var dice = await host.Call(CmdIds.ThrowDiceC2S, new ThrowDiceC2S());
            foreach (var p in active.Skip(1))
                Check((await p.Read(CmdIds.ThrowDiceS2C)).Body.SequenceEqual(dice.Body), "same dice and correct sequence");
            await host.Call(CmdIds.ThrowDiceC2S, new ThrowDiceC2S(), true);
            await host.Call(CmdIds.ExitRoomC2S, new ExitRoomC2S());
            foreach (var p in active.Skip(1)) Check((await p.Read(CmdIds.ExitRoomS2C)).Parse(ExitRoomS2C.Parser).Dissolve, "host closure");
            await guest.Call(CmdIds.SearchRoomC2S, new SearchRoomC2S { RoomId = room.Id }, true);
            var sports = (await host.Call(CmdIds.CreateRoomC2S, new CreateRoomC2S
                { Mode = 4, MapId = 83002, Difficulty = 3 })).Parse(CreateRoomS2C.Parser).Room;
            var sportsList = (await guest.Call(CmdIds.QueryRoomC2S, new QueryRoomC2S { MapMod = 12 })).Parse(QueryRoomS2C.Parser);
            Check(sports.MapType == 12 && sportsList.Items.Any(r => r.Id == sports.Id && r.MapType == 12), "sports discovery");
            await guest.Call(CmdIds.QuickJoinRoomC2S, new QuickJoinRoomC2S { MapMod = 12 });
            await peers[2].Call(CmdIds.JoinRoomC2S, new JoinRoomC2S { RoomId = sports.Id });
            await peers[3].Call(CmdIds.QuickJoinRoomC2S, new QuickJoinRoomC2S { MapMod = 12 }, true);
            await peers[3].Call(CmdIds.JoinRoomC2S, new JoinRoomC2S { RoomId = sports.Id }, true);
            await host.Call(CmdIds.ChangeRoomC2S, new ChangeRoomC2S { MapId = 83003, Difficulty = 3 });
            foreach (var p in peers.Skip(1).Take(2)) await p.Call(CmdIds.RoomReadyC2S, new RoomReadyC2S { IsReady = true });
            var final = (await host.Call(CmdIds.StartGameC2S, new StartGameC2S())).Parse(StartGameS2C.Parser).Room;
            Check(final.MapId == 83003 && final.MapType == 12 && final.Players.Count == 3 && final.Players.All(p => !p.IsBot),
                "three real players in sports final");
            await host.Call(CmdIds.ExitRoomC2S, new ExitRoomC2S());
            foreach (var p in peers.Skip(1).Take(2)) await p.Read(CmdIds.ExitRoomS2C);
            create.Mode = 4;
            bool identityScenario = args.Contains("--identity");
            if (!identityScenario)
            {
                // Drive four network sessions; seed only the completed mission, not the responses.
                var coop = (await host.Call(CmdIds.CreateRoomC2S, new CreateRoomC2S
                    { Mode = 4, MapId = 82007, Difficulty = 3 })).Parse(CreateRoomS2C.Parser).Room;
                foreach (var peer in active.Skip(1))
                {
                    await peer.Call(CmdIds.SearchRoomC2S, new SearchRoomC2S { RoomId = coop.Id });
                    await peer.Call(CmdIds.JoinRoomC2S, new JoinRoomC2S { RoomId = coop.Id });
                    await peer.Call(CmdIds.RoomReadyC2S, new RoomReadyC2S { IsReady = true });
                }
                await host.Call(CmdIds.StartGameC2S, new StartGameC2S());
                foreach (var peer in active.Skip(1)) await peer.Read(CmdIds.StartGameS2C);
                for (int i=0; i<4; i++)
                {
                    await active[i].Call(CmdIds.ChoiceHeroC2S2, new ChoiceHeroC2S2 { HeroId = 101+i });
                    await active[i].Call(CmdIds.AffirmHeroC2S, new AffirmHeroC2S());
                }
                foreach (var peer in active)
                    await peer.Call(CmdIds.ChooseSkinC2S, new ChooseSkinC2S { Affirmed = true });
                foreach (var peer in active)
                {
                    await peer.Read(CmdIds.RoomNotifyS2C);
                    await peer.Call(CmdIds.RefreshRoomStateC2S, new RefreshRoomStateC2S { Progress=100 });
                }
                foreach (var peer in active)
                {
                    await peer.Read(CmdIds.RunningGameS2C);
                    await peer.Read(CmdIds.RoundStartS2C);
                    await peer.Read(CmdIds.PredictActionS2C);
                }
                const System.Reflection.BindingFlags hidden = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
                var session = typeof(LanNode).GetField("Current", hidden).GetValue(host.node);
                var match = (OfflineServer.Game.GameRoom)session.GetType().GetField("Game", hidden).GetValue(session);
                var reward = match.GetType().GetMethod("BeginMissionChoicesAsync",hidden);
                Check(await (Task<bool>)reward.Invoke(match,new object[]{320020,1}),"mission batch opened");
                var menus = new Dictionary<long,party.model.Action>();
                foreach (var peer in active)
                {
                    var batch = (await peer.Read(CmdIds.PredictActionS2C)).Parse(PredictActionS2C.Parser);
                    Check(batch.Actions.Count==4 && batch.Actions.Select(a=>a.Sn).Distinct().Count()==4,"four separate mission tickets");
                    menus[peer.Id] = batch.Actions.Single(a=>a.PlayerId==peer.Id);
                }
                foreach (int seat in new[]{3,0,2,1})
                {
                    var peer=active[seat];
                    var choice=SelectRelicC2S.Parser.ParseFrom(menus[peer.Id].Data);
                    choice.Info = new ActionInfo { Sn=menus[peer.Id].Sn };
                    choice.Idx=seat%choice.Relics.Count;
                    var result=(await peer.Call(CmdIds.SelectRelicC2S,choice)).Parse(SelectRelicS2C.Parser);
                    Check(result.PlayerId==peer.Id && result.RelicId==choice.Relics[choice.Idx], "mission seat " + (seat+1));
                }
                Check(match.Room.Players.All(p=>p.Hero.SelectRelics.Count>0),"four-seat mission 4-1-3-2");
                await host.Call(CmdIds.ExitRoomC2S,new ExitRoomC2S());
                foreach (var peer in active.Skip(1)) await peer.Read(CmdIds.ExitRoomS2C);
            }
            create.MapId = identityScenario ? 82012 : 82008;
            create.Difficulty = 4;
            create.Pwd = "";
            var second = (await host.Call(CmdIds.CreateRoomC2S, create)).Parse(CreateRoomS2C.Parser).Room;
            await guest.Call(CmdIds.SearchRoomC2S, new SearchRoomC2S { RoomId = second.Id });
            await guest.Call(CmdIds.JoinRoomC2S, new JoinRoomC2S { RoomId = second.Id });
            foreach (var pair in new[] { (host, guest), (guest, host) })
            {
                var info = (await pair.Item1.Call(CmdIds.GetShowPlayerC2S,
                    new GetShowPlayerC2S { PlayerId = pair.Item2.Id })).Parse(GetShowPlayerS2C.Parser).ShowData;
                Check(info.PlayerId == pair.Item2.Id && info.IsShowData && info.Statistics.RoleCardCount > 0,
                    "room career visible " + pair.Item2.Id);
            }
            await guest.Call(CmdIds.RoomReadyC2S, new RoomReadyC2S { IsReady = true });
            var mix = (await host.Call(CmdIds.StartGameC2S, new StartGameC2S())).Parse(StartGameS2C.Parser).Room;
            Check(mix.Players.Count(x => x.IsBot) == 2, "two humans + two bots");
            var guestSelect = (await guest.Read(CmdIds.StartGameS2C)).Parse(StartGameS2C.Parser).Room;
            if (identityScenario)
                Check(mix.State == Room.Types.State.ChoiceHero && mix.RoomTerms.Count > 0 &&
                    guestSelect.RoomTerms.SequenceEqual(mix.RoomTerms), "Academy terms visible to both seats at selection");
            await guest.Call(CmdIds.ApplyChangeSlotC2S, new ApplyChangeSlotC2S { TargetId = host.Id });
            await host.Call(CmdIds.OpsChangeSlotC2S, new OpsChangeSlotC2S { ApplyId = guest.Id, IsAgree = true });
            await guest.Call(CmdIds.ChoiceHeroC2S2, new ChoiceHeroC2S2 { HeroId = identityScenario ? 308 : 101 });
            await host.Call(CmdIds.ChoiceHeroC2S2, new ChoiceHeroC2S2 { HeroId = identityScenario ? 307 : 102 });
            await host.Call(CmdIds.AffirmHeroC2S, new AffirmHeroC2S());
            await guest.Call(CmdIds.AffirmHeroC2S, new AffirmHeroC2S());
            await guest.Call(CmdIds.ChooseSkinC2S, new ChooseSkinC2S { Affirmed = true });
            var phase = (await guest.Call(CmdIds.SyncRoomC2S, new SyncRoomC2S())).Parse(SyncRoomS2C.Parser).Room;
            Check(phase.State == Room.Types.State.ChoiceSkin, "skin barrier");
            if (identityScenario) Check(phase.RoomTerms.SequenceEqual(mix.RoomTerms), "Academy terms retained after hero lock");
            await host.Call(CmdIds.ChooseSkinC2S, new ChooseSkinC2S { Affirmed = true });
            await host.Read(CmdIds.RoomNotifyS2C);
            await guest.Read(CmdIds.RoomNotifyS2C);
            await host.Call(CmdIds.RefreshRoomStateC2S, new RefreshRoomStateC2S { Progress = 100 });
            phase = (await host.Call(CmdIds.SyncRoomC2S, new SyncRoomC2S())).Parse(SyncRoomS2C.Parser).Room;
            Check(phase.State == Room.Types.State.Ready1 && phase.Players[0].Id == guest.Id, "loading barrier + seat exchange");
            var initialIds = phase.Monsters.Select(m => m.Id).ToArray();
            // 极限学院的常规首波在第 1 轮授盾后刷新，加载快照只含词条额外怪物。
            bool validOpening = identityScenario
                ? initialIds.Length == mix.RoomTerms.Distinct().Count(t => t is 60201 or 60202 or 60008)
                : initialIds.Length > 0;
            Check(validOpening && initialIds.Distinct().Count() == initialIds.Length &&
                phase.Monsters.All(m => m.RoomId == phase.Id && m.Id == m.Hero.PlayerId && m.Id is >= 200000 and <= 724287) &&
                phase.Players.All(p => !initialIds.Contains(p.Id)), "opening monster identities");
            var guestPhase = (await guest.Call(CmdIds.SyncRoomC2S, new SyncRoomC2S())).Parse(SyncRoomS2C.Parser).Room;
            Check(guestPhase.Id == phase.Id && guestPhase.Monsters.Select(m => m.Id).SequenceEqual(initialIds) &&
                guestPhase.Monsters.All(m => m.RoomId == guestPhase.Id && m.Id == m.Hero.PlayerId),
                "both seats see the same monster identities");
            if (identityScenario)
                Check(phase.RoomTerms.SequenceEqual(mix.RoomTerms) && guestPhase.RoomTerms.SequenceEqual(mix.RoomTerms),
                    "Academy terms retained at loading and sync");
            var rollback = (await host.Call(CmdIds.RefreshRoomStateC2S,
                new RefreshRoomStateC2S { Progress = 65 })).Parse(RefreshRoomStateS2C.Parser);
            Check(rollback.Progress == 100 && (await guest.Call(CmdIds.SyncRoomC2S, new SyncRoomC2S()))
                .Parse(SyncRoomS2C.Parser).Room.Players.Single(p => p.Id == host.Id).Progress == 100, "load progress stays at 100");
            // Seed a deterministic test hand before the final loading acknowledgement.
            const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
            var hosted = typeof(LanNode).GetField("Current", flags).GetValue(host.node);
            var game = (OfflineServer.Game.GameRoom)hosted.GetType().GetField("Game",flags).GetValue(hosted);
            var hand = game.Room.Players.First(p => p.Id == guest.Id).Hero.Cards;
            hand.Clear();
            hand.Add(new CardInfo { CardId = 21001, UniqueId = 898989 });
            const int sharedSkill = 999999;
            for (int i = 0; i < game.Room.Players.Count; i++)
                game.Room.Players[i].Hero.SkillCds[sharedSkill] = 2 + i;
            await guest.Call(CmdIds.RefreshRoomStateC2S, new RefreshRoomStateC2S { Progress = 100 });
            await guest.Read(CmdIds.RunningGameS2C);
            var running = (await host.Read(CmdIds.RunningGameS2C)).Parse(RunningGameS2C.Parser).Room;
            if (identityScenario) Check(running.RoomTerms.SequenceEqual(mix.RoomTerms), "Academy terms retained at game start");
            foreach (var peer in new[] { host, guest })
            {
                var begin = (await peer.Read(CmdIds.RoundStartS2C)).Parse(RoundStartS2C.Parser);
                Check(begin.PlayerSkillCds.Count == 4 && game.Room.Players.Select((p,i) =>
                    begin.PlayerSkillCds.Single(x => x.PlayerId == p.Id).SkillCds[sharedSkill] == i + 1).All(v => v),
                    "same skill cooldowns remain independent for humans and bots " + peer.Id);
            }
            var prompt = (await guest.Read(CmdIds.PredictActionS2C)).Parse(PredictActionS2C.Parser).Actions[0];
            Check(prompt.PlayerId == guest.Id, "guest first action");
            await host.Read(CmdIds.PredictActionS2C);
            await host.Call(CmdIds.CreateRoomC2S, create, true);
            var preview = (await guest.Call(CmdIds.GetHeroRoundEffectC2S, new GetHeroRoundEffectC2S())).Parse(GetHeroRoundEffectS2C.Parser);
            Check(game.Room.Id == second.Id && game.Room.State == Room.Types.State.Running, "repeat create preserves live match");
            Check(preview.Gold == 5 && preview.CardNum == 1, "first round reward reflects mode");
            if (identityScenario)
            {
                var hostNow = (await host.Call(CmdIds.SyncRoomC2S, new SyncRoomC2S())).Parse(SyncRoomS2C.Parser).Room;
                var guestNow = (await guest.Call(CmdIds.SyncRoomC2S, new SyncRoomC2S())).Parse(SyncRoomS2C.Parser).Room;
                var ids = hostNow.Monsters.Select(m => m.Id).ToArray();
                Check(hostNow.RoomTerms.SequenceEqual(mix.RoomTerms) && guestNow.RoomTerms.SequenceEqual(mix.RoomTerms) &&
                    ids.Length == initialIds.Length + 5 && ids.Distinct().Count() == ids.Length &&
                    initialIds.All(ids.Contains) && guestNow.Monsters.Select(m => m.Id).SequenceEqual(ids) &&
                    hostNow.Monsters.Concat(guestNow.Monsters).All(m => m.Id == m.Hero.PlayerId && m.RoomId == mix.Id &&
                        m.Id is >= 200000 and <= 724287 && !mix.Players.Any(p => p.Id == m.Id)),
                    "Academy first wave and room terms match on both seats");
                // 身份测试要精确检查一次赠牌和一次成长。此时才排除灵光一闪的额外随机复制。
                game.Room.RoomTerms.Remove(60009);
                var emma = game.Room.Players.Single(p => p.Id == guest.Id);
                var hiro = game.Room.Players.Single(p => p.Id == host.Id);
                Check(hiro.Hero.Buffs.Values.Any(b => b.BuffId == 3071301 && b.Progress == 1), "Hiro revive ready with Emma");
                int oldH = hiro.Hero.Cards.Count, oldE = emma.Hero.Cards.Count;
                await guest.Call(CmdIds.UseEffectCardC2S, new UseEffectCardC2S { UseSkill = true, SkillId = 30802, TargetIds = { host.Id }, Info = new ActionInfo { Sn = prompt.Sn } });
                async Task<party.model.Action> FindAction(Peer peer, int id)
                {
                    var pa = (await peer.Read(CmdIds.PredictActionS2C)).Parse(PredictActionS2C.Parser).Actions.Single();
                    Check(pa.Id == id && pa.PlayerId == guest.Id,
                        $"peer {peer.Id} saw {pa.Id}@{pa.PlayerId} sn={pa.Sn}, expected {id}@{guest.Id}");
                    return pa;
                }
                var discovery = await FindAction(guest, CmdIds.SelectCardC2S);
                var menu = SelectCardC2S.Parser.ParseFrom(discovery.Data);
                Check(discovery.Equals(await FindAction(host, CmdIds.SelectCardC2S)) && menu.TargetPlayerId == host.Id &&
                    menu.SkillId == 30802 && menu.CardIds.Count == 3, "both seats see the same Emma offer for Hiro");
                int picked = menu.CardIds[1];
                var choice = new SelectCardC2S { Idx = 1, Info = new ActionInfo { Sn = discovery.Sn } };
                choice.CardIds.AddRange(menu.CardIds);
                var stale = choice.Clone();
                stale.Info.Sn = prompt.Sn;
                await guest.Call(CmdIds.SelectCardC2S, stale, true);
                Check(discovery.Equals(await FindAction(guest, CmdIds.SelectCardC2S)) &&
                    hiro.Hero.Cards.Count == oldH && emma.Hero.Cards.Count == oldE,
                    "stale choice preserves both hands and the current offer");
                var receipt = await guest.Call(CmdIds.SelectCardC2S, choice);
                var result = receipt.Parse(SelectCardS2C.Parser);
                Check(result.PlayerId == guest.Id && result.CardId == picked &&
                    (await host.Read(CmdIds.SelectCardS2C)).Body.SequenceEqual(receipt.Body), "both seats confirm the same selection");
                var follow = await FindAction(guest, CmdIds.UseEffectCardC2S);
                Check(follow.Equals(await FindAction(host, CmdIds.UseEffectCardC2S)) && follow.Sn != discovery.Sn &&
                    game.Room.Players[game.Room.PlayerIdx].Id == guest.Id && UseEffectCardC2S.Parser.ParseFrom(follow.Data).NotUseSkill,
                    "both seats retain Emma on cooldown with a fresh card prompt");
                Check(hiro.Hero.Cards.Count == oldH + 1 && emma.Hero.Cards.Count == oldE + 1 &&
                    hiro.Hero.Cards.Last().CardId == picked && emma.Hero.Cards.Last().CardId == picked &&
                    hiro.Hero.Cards.Last().UniqueId != emma.Hero.Cards.Last().UniqueId, "guest gives host card and gains a distinct copy");

                // 技能前的跳过指令和上一阶段的掷骰指令即使迟到，也不能替玩家操作。
                var afterGift = emma.Hero.Clone();
                await guest.Call(CmdIds.UseEffectCardC2S, new UseEffectCardC2S { Info = new ActionInfo { Sn = prompt.Sn } }, true);
                Check(follow.Equals(await FindAction(guest, CmdIds.UseEffectCardC2S)) && emma.Hero.Equals(afterGift),
                    "a delayed skip leaves the new card prompt and both cards intact");
                var skip = await guest.Call(CmdIds.UseEffectCardC2S, new UseEffectCardC2S { Info = new ActionInfo { Sn = follow.Sn } });
                Check((await host.Read(CmdIds.UseEffectCardS2C)).Body.SequenceEqual(skip.Body), "both peers see the current skip once");
                var movePrompt = await FindAction(guest, CmdIds.ThrowDiceC2S);
                Check(movePrompt.Equals(await FindAction(host, CmdIds.ThrowDiceC2S)) && movePrompt.Sn != follow.Sn &&
                    ThrowDiceC2S.Parser.ParseFrom(movePrompt.Data).IsMoveNow, "skip leads to the same immediate roll on both seats");
                await guest.Call(CmdIds.ThrowDiceC2S, new ThrowDiceC2S { Info = new ActionInfo { Sn = follow.Sn } }, true);
                Check(movePrompt.Equals(await FindAction(guest, CmdIds.ThrowDiceC2S)) && emma.Hero.Equals(afterGift),
                    "a delayed roll leaves the current roll available");

                var monster = game.Room.Monsters.First();
                // Force a deterministic fight after the normal LAN skill exchange.
                hand.Clear();
                hand.Add(new CardInfo { CardId = 10001, UniqueId = 554411, BattleCost = 1 });
                await (Task)game.GetType().GetMethod("StartFightLockedAsync", flags).Invoke(game, new object[] { emma, monster, false, false, 0 });
                var card = await FindAction(guest, 5035);
                await FindAction(host, 5035);
                await host.Call(CmdIds.BattleUseCardC2S, new BattleUseCardC2S(), true);
                var used = await guest.Call(CmdIds.BattleUseCardC2S, new BattleUseCardC2S { CardUid = 554411, Info = new ActionInfo { Sn = card.Sn } });
                Check((await host.Read(CmdIds.BattleUseCardS2C)).Body.SequenceEqual(used.Body) && hand.Count == 0, "same card spent once at both ends");
                // Spending the card must return to confirmation, not start the roll.
                var confirm = await FindAction(guest, 5035);
                await FindAction(host, 5035);
                await guest.Call(CmdIds.BattleUseCardC2S, new BattleUseCardC2S { Info = new ActionInfo { Sn = card.Sn } }, true);
                Check(card.Sn != confirm.Sn && (await FindAction(guest, 5035)).Equals(confirm), "stale confirm preserves fresh decision");
                await guest.Call(CmdIds.BattleUseCardC2S, new BattleUseCardC2S { CardUid = 0, Info = new ActionInfo { Sn = confirm.Sn } });
                var attack = await FindAction(guest, 5037);
                Check(attack.Equals(await FindAction(host, 5037)), "attack prompt at both seats");
                await guest.Call(CmdIds.BattleThrowDiceC2S, new BattleThrowDiceC2S { Info = new ActionInfo { Sn = confirm.Sn } }, true);
                Check(attack.Equals(await FindAction(guest, 5037)), "late attack preserves live dice prompt");
                var rolled = await guest.Call(CmdIds.BattleThrowDiceC2S, new BattleThrowDiceC2S { Info = new ActionInfo { Sn = attack.Sn } });
                Check((await host.Read(CmdIds.BattleThrowDiceS2C)).Body.SequenceEqual(rolled.Body), "current attack accepted at both seats");
                Console.WriteLine("LAN IDENTITY PASS");
                return;
            }
            var victim = game.Room.Monsters.First(m => m.Hero.Hp > 6);
            int before = victim.Hero.Hp;
            foreach (var bad in new[] { new UseEffectCardC2S { UseSkill = true, SkillId = int.MaxValue },
                new UseEffectCardC2S { CardId = 21012 } })
            {
                await guest.Call(CmdIds.UseEffectCardC2S, bad, true);
                var again = (await guest.Read(CmdIds.PredictActionS2C)).Parse(PredictActionS2C.Parser).Actions.Single();
                Check(again.Equals(prompt) && hand.Count == 1 && victim.Hero.Hp == before,
                    "rejected guest input keeps prompt and hand " + bad.UseSkill);
            }
            // Move a monster into range only after verifying the rejected prompt preserves the initial state.
            victim.Hero.NodeId = game.Room.Players.Single(p => p.Id == guest.Id).Hero.NodeId;
            await guest.Call(CmdIds.UseEffectCardC2S, new UseEffectCardC2S { CardId = 21001, TargetIds = { victim.Id } });
            await host.Read(CmdIds.UseEffectCardS2C);
            foreach (var peer in new[]{guest,host})
            {
                var cost = (await peer.Read(CmdIds.UpdateHeroAttrS2C)).Parse(UpdateHeroAttrS2C.Parser);
                var fx = (await peer.Read(CmdIds.UpdateHeroAttrS2C)).Parse(UpdateHeroAttrS2C.Parser);
                Check(cost.Cause.S == CauseOrigin.Types.source.Unknown && cost.EffectDatas.Any(e => e.Card != null) &&
                    fx.PlayerId == guest.Id && fx.Cause.S == CauseOrigin.Types.source.Card && fx.Cause.Id == 21001 &&
                    fx.EffectDatas.Single().Hp?.PlayerId == victim.Id && fx.EffectDatas.Single().Hp.CurrHp == before-6,
                    $"21001 correct visual target and damage on {peer.Id}");
            }
            Check(victim.Hero.Hp == before-6, "single server-side hit");
            prompt = (await guest.Read(CmdIds.PredictActionS2C)).Parse(PredictActionS2C.Parser).Actions[0];
            if (prompt.Id == CmdIds.UseEffectCardC2S)
                await guest.Call(CmdIds.UseEffectCardC2S, new UseEffectCardC2S());
            dice = await guest.Call(CmdIds.ThrowDiceC2S, new ThrowDiceC2S());
            Check((await host.Read(CmdIds.ThrowDiceS2C)).Body.SequenceEqual(dice.Body), "guest to host dice");
            // Open a real branch ballot in the isolated two-human room. Verify each
            // seat owns its serial even when an old confirmation arrives late.
            game.Room.MapId = 82013;
            game.Room.CampId = 0;
            game.Room.MapMissions.Add(new MapMission { MissionId = 320500, MissionState = MapMission.Types.State.Complete });
            var offer = typeof(OfflineServer.Game.GameRoom).GetMethod("OfferBranchVoteAsync", flags);
            Check(await (Task<bool>)offer.Invoke(game, null), "branch vote starts");
            async Task<party.model.Action> Ballot(Peer peer)
            {
                while (true)
                {
                    var next = (await peer.Read(CmdIds.PredictActionS2C)).Parse(PredictActionS2C.Parser);
                    var item = next.Actions.FirstOrDefault(x => x.Id == CmdIds.VoteC2S && x.PlayerId == peer.Id);
                    if (item != null) return item;
                }
            }
            var ballot = await Ballot(guest);
            var other = await Ballot(host);
            await guest.Call(CmdIds.VoteSelectC2S, new VoteSelectC2S { SelectId = 2027 });
            await guest.Call(CmdIds.VoteC2S, new VoteC2S { Info = new ActionInfo { Sn = other.Sn } }, true);
            Check(ballot.Equals(await Ballot(guest)), "stale confirmation replays current ballot");
            var accepted = (await guest.Call(CmdIds.VoteC2S, new VoteC2S { Info = new ActionInfo { Sn = ballot.Sn } })).Parse(VoteS2C.Parser);
            Check(accepted.SelectId == 2027, "vote choice survives a retry");
            await guest.Call(CmdIds.VoteC2S, new VoteC2S { Info = new ActionInfo { Sn = ballot.Sn } }, true);
            var open = (Dictionary<long,long>)typeof(OfflineServer.Game.GameRoom).GetField("_ballots", flags).GetValue(game);
            Check(open.Count == 1 && open[host.Id] == other.Sn, "accepted ballot consumed once, other seat still pending");
            guest.client.Close();
            Check((await host.Read(CmdIds.ExitRoomS2C)).Parse(ExitRoomS2C.Parser).GameFinish, "disconnected peer resolves match");
            await host.Call(CmdIds.CreateRoomC2S, create);
            await host.Call(CmdIds.StartGameC2S, new StartGameC2S());
            var waiting = typeof(LanNode).GetField("Current", flags).GetValue(host.node);
            var solo = (OfflineServer.Game.GameRoom)waiting.GetType().GetField("Game", flags).GetValue(waiting);
            var mutex = (SemaphoreSlim)waiting.GetType().GetField("serial", flags).GetValue(waiting);
            var tick = waiting.GetType().GetMethod("CheckTimeoutsLockedAsync", flags);
            async Task Advance(int seconds)
            {
                await mutex.WaitAsync();
                try { await (Task)tick.Invoke(waiting, new object[] { Environment.TickCount64 + 1000L * seconds }); }
                finally { mutex.Release(); }
            }
            await Advance(1);
            Check(solo.Room.State == Room.Types.State.ChoiceHero && !solo.Room.Box.Box[host.Id].Affirm, "no early autopick");
            await Advance(95);
            Check(solo.Room.State == Room.Types.State.ChoiceSkin && solo.Room.Box.Box[host.Id].Affirm &&
                solo.Room.Box.Box.Values.Select(b => b.HeroId).Distinct().Count() == 4, "idle seat gets a unique playable hero");
            await Advance(160);
            Check(solo.Room.State == Room.Types.State.Ready1 && !solo.Room.Players[0].IsBot, "idle skin confirmed without converting human to bot");
            await host.Read(CmdIds.RoomNotifyS2C);
            solo.Room.Players[0].Hero.Cards.Clear();
            solo.Room.Players[0].Hero.Cards.Add(new CardInfo { CardId = 21001, UniqueId = 898989 });
            await Advance(285);
            await host.Read(CmdIds.RoomNotifyS2C);
            Check(solo.Room.State == Room.Types.State.Ready1 && solo.Room.Players[0].Progress < 100, "loading retry never fakes completion");
            await host.Call(CmdIds.RefreshRoomStateC2S, new RefreshRoomStateC2S { Progress = 100 });
            await host.Read(CmdIds.RunningGameS2C);
            var initial = (await host.Read(CmdIds.PredictActionS2C)).Parse(PredictActionS2C.Parser).Actions.Single();
            Check(initial.Id == CmdIds.UseEffectCardC2S, "timeout fixture has a card prompt");
            await Advance(2);
            // Age the prompt and wait for the real background timer to handle it.
            await mutex.WaitAsync();
            try
            {
                var prompts = waiting.GetType().GetField("prompts", flags).GetValue(waiting);
                var pending = prompts.GetType().GetProperty("Item").GetValue(prompts, new object[] { host.Id });
                var action = (party.model.Action)pending.GetType().GetField("Action", flags).GetValue(pending);
                Check(action.Sn == initial.Sn && action.Id == initial.Id, "active prompt survives before deadline");
                pending.GetType().GetField("LastActivity", flags).SetValue(pending, Environment.TickCount64 - 95000L);
            }
            finally { mutex.Release(); }
            var next = (await host.Read(CmdIds.PredictActionS2C)).Parse(PredictActionS2C.Parser).Actions.Single();
            Check(next.Id == CmdIds.ThrowDiceC2S && !solo.Room.Players[0].IsBot, "one timeout advances one decision");
            await host.Call(CmdIds.ThrowDiceC2S, new ThrowDiceC2S());
            Check(solo.Room.Players[0].Id == host.Id, "control returns immediately after timeout");
            await host.Call(CmdIds.ExitRoomC2S, new ExitRoomC2S());
            Console.WriteLine("LAN PASS");
        }
        finally
        {
            foreach (var p in peers) p.Dispose();
            Directory.Delete(scratch, true);
        }
    }
}
