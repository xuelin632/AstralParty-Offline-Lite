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
            Check(joined.Players.Count == 2 && joined.Pwd == "" && joined.Players[1].Id == guest.Id, "password join, private credentials");
            await host.Read(CmdIds.JoinRoomS2C);
            await guest.Call(CmdIds.StartGameC2S, new StartGameC2S(), true);
            await host.Call(CmdIds.StartGameC2S, new StartGameC2S(), true);
            await guest.Call(CmdIds.ChangeRoomC2S, new ChangeRoomC2S(), true);
            await host.Call(CmdIds.ChangeRoomC2S, new ChangeRoomC2S { MapId = 81003, Mode = 1, Difficulty = 1, Pwd = "" });
            await guest.Read(CmdIds.ChangeRoomS2C);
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
                await p.Read(CmdIds.PredictActionS2C);
            }
            await guest.Call(CmdIds.ThrowDiceC2S, new ThrowDiceC2S(), true);
            await host.Call(CmdIds.UseEffectCardC2S, new UseEffectCardC2S());
            var dice = await host.Call(CmdIds.ThrowDiceC2S, new ThrowDiceC2S());
            foreach (var p in active.Skip(1))
                Check((await p.Read(CmdIds.ThrowDiceS2C)).Body.SequenceEqual(dice.Body), "same dice and correct sequence");
            await host.Call(CmdIds.ThrowDiceC2S, new ThrowDiceC2S(), true);
            await host.Call(CmdIds.ExitRoomC2S, new ExitRoomC2S());
            foreach (var p in active.Skip(1)) Check((await p.Read(CmdIds.ExitRoomS2C)).Parse(ExitRoomS2C.Parser).Dissolve, "host closure");
            await guest.Call(CmdIds.SearchRoomC2S, new SearchRoomC2S { RoomId = room.Id }, true);
            create.Mode = 4;
            create.MapId = 82008;
            create.Difficulty = 4;
            create.Pwd = "";
            var second = (await host.Call(CmdIds.CreateRoomC2S, create)).Parse(CreateRoomS2C.Parser).Room;
            await guest.Call(CmdIds.SearchRoomC2S, new SearchRoomC2S { RoomId = second.Id });
            await guest.Call(CmdIds.JoinRoomC2S, new JoinRoomC2S { RoomId = second.Id });
            await guest.Call(CmdIds.RoomReadyC2S, new RoomReadyC2S { IsReady = true });
            var mix = (await host.Call(CmdIds.StartGameC2S, new StartGameC2S())).Parse(StartGameS2C.Parser).Room;
            Check(mix.Players.Count(x => x.IsBot) == 2, "two humans + two bots");
            await guest.Read(CmdIds.StartGameS2C);
            await guest.Call(CmdIds.ApplyChangeSlotC2S, new ApplyChangeSlotC2S { TargetId = host.Id });
            await host.Call(CmdIds.OpsChangeSlotC2S, new OpsChangeSlotC2S { ApplyId = guest.Id, IsAgree = true });
            await guest.Call(CmdIds.ChoiceHeroC2S2, new ChoiceHeroC2S2 { HeroId = 101 });
            await host.Call(CmdIds.ChoiceHeroC2S2, new ChoiceHeroC2S2 { HeroId = 102 });
            await host.Call(CmdIds.AffirmHeroC2S, new AffirmHeroC2S());
            await guest.Call(CmdIds.AffirmHeroC2S, new AffirmHeroC2S());
            await guest.Call(CmdIds.ChooseSkinC2S, new ChooseSkinC2S { Affirmed = true });
            var phase = (await guest.Call(CmdIds.SyncRoomC2S, new SyncRoomC2S())).Parse(SyncRoomS2C.Parser).Room;
            Check(phase.State == Room.Types.State.ChoiceSkin, "skin barrier");
            await host.Call(CmdIds.ChooseSkinC2S, new ChooseSkinC2S { Affirmed = true });
            await host.Read(CmdIds.RoomNotifyS2C);
            await guest.Read(CmdIds.RoomNotifyS2C);
            await host.Call(CmdIds.RefreshRoomStateC2S, new RefreshRoomStateC2S { Progress = 100 });
            phase = (await host.Call(CmdIds.SyncRoomC2S, new SyncRoomC2S())).Parse(SyncRoomS2C.Parser).Room;
            Check(phase.State == Room.Types.State.Ready1 && phase.Players[0].Id == guest.Id, "loading barrier + seat exchange");
            // Seed a deterministic test hand before the final loading acknowledgement.
            const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
            var hosted = typeof(LanNode).GetField("Current", flags).GetValue(host.node);
            var game = (OfflineServer.Game.GameRoom)hosted.GetType().GetField("Game",flags).GetValue(hosted);
            var hand = game.Room.Players.First(p => p.Id == guest.Id).Hero.Cards;
            hand.Clear();
            hand.Add(new CardInfo { CardId = 21001, UniqueId = 898989 });
            await guest.Call(CmdIds.RefreshRoomStateC2S, new RefreshRoomStateC2S { Progress = 100 });
            await guest.Read(CmdIds.RunningGameS2C);
            await host.Read(CmdIds.RunningGameS2C);
            var prompt = (await guest.Read(CmdIds.PredictActionS2C)).Parse(PredictActionS2C.Parser).Actions[0];
            Check(prompt.PlayerId == guest.Id, "guest first action");
            await host.Read(CmdIds.PredictActionS2C);
            var victim = game.Room.Monsters.First(m => m.Hero.Hp > 6);
            int before = victim.Hero.Hp;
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
            guest.client.Close();
            Check((await host.Read(CmdIds.ExitRoomS2C)).Parse(ExitRoomS2C.Parser).GameFinish, "disconnected peer resolves match");
            await host.Call(CmdIds.CreateRoomC2S, create);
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
