using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using Google.Protobuf;
using OfflineServer.Protocol;
using party.protocol;

namespace OfflineServer.Net;

// The account/login socket remains loopback-only. The bridge has a distinct protocol
// with exactly two inbound operations: public room summary and authenticated seat.
public sealed class LanNode : IDisposable
{
    readonly TcpListener loop = new(IPAddress.Loopback, 0);
    readonly CancellationTokenSource stop = new();
    readonly Process bridge;
    readonly int control;
    readonly Dictionary<string, Queue<long>> attempts = new();
    internal volatile HostedRoom Current;
    internal record Listing(RoomShortInfo Info, byte[] Route);

    public LanNode(string ip, string peers = "")
    {
        loop.Start(12);
        var exe = Path.Combine(AppContext.BaseDirectory, "AstralParty.LanBridge.exe");
        var start = new ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true };
        start.ArgumentList.Add(Environment.ProcessId.ToString());
        start.ArgumentList.Add(((IPEndPoint)loop.LocalEndpoint).Port.ToString());
        start.ArgumentList.Add(IPAddress.Parse(ip).ToString());
        start.Environment["AP_LAN_PEERS"] = peers;
        try
        {
            bridge = Process.Start(start);
            using var limit = new CancellationTokenSource(8000);
            using var hello = loop.AcceptTcpClientAsync(limit.Token).AsTask().GetAwaiter().GetResult();
            byte[] ready = new byte[5];
            hello.GetStream().ReadExactlyAsync(ready, limit.Token).AsTask().GetAwaiter().GetResult();
            control = BitConverter.ToInt32(ready, 1);
            if (ready[0] != 0 || control is < 1 or > 65535) throw new InvalidDataException();
            _ = Listen(stop.Token);
            Console.WriteLine($"[LAN] {ip} UDP/TCP 38842");
        }
        catch { Dispose(); throw; }
    }

    public void Dispose()
    {
        stop.Cancel();
        loop.Stop();
        if (bridge is { HasExited: false }) bridge.Kill();
        bridge?.Dispose();
    }

    async Task Listen(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
                _ = Incoming(await loop.AcceptTcpClientAsync(ct), ct);
        }
        catch (Exception e) when (ct.IsCancellationRequested || e is SocketException) { }
    }

    bool Permit(string source)
    {
        lock (attempts)
        {
            if (attempts.Count >= 512) attempts.Clear();
            if (!attempts.TryGetValue(source, out var q)) attempts[source] = q = new();
            while (q.Count > 0 && Environment.TickCount64 - q.Peek() > 30000) q.Dequeue();
            if (q.Count >= 10) return false;
            q.Enqueue(Environment.TickCount64);
            return true;
        }
    }

    async Task Incoming(TcpClient c, CancellationToken ct)
    {
        using (c)
        using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct))
        try
        {
            timeout.CancelAfter(5500);
            NetworkStream stream = c.GetStream();
            byte[] op = new byte[1];
            await stream.ReadExactlyAsync(op, timeout.Token);
            var host = Current;
            if (host == null) return;
            if (op[0] == 1)
            {
                var info = host.Summary;
                if (info != null) await stream.WriteAsync(info, timeout.Token);
                return;
            }
            if (op[0] != 2) return;
            var source = new byte[4];
            await stream.ReadExactlyAsync(source, timeout.Token);
            if (!Permit(new IPAddress(source).ToString())) return;
            var first = await NetFrame.ReadFromStreamAsync(stream, timeout.Token, 32768);
            if (first?.CmdId is not (CmdIds.JoinRoomC2S or CmdIds.QuickJoinRoomC2S)) return;
            await host.Accept(c, first, ct);
        }
        catch (Exception ex) { Console.WriteLine("[LAN] incoming: " + ex.Message); }
    }

    internal async Task<List<Listing>> Find()
    {
        var results = new List<Listing>();
        try
        {
            using var limit = new CancellationTokenSource(2200);
            var ct = limit.Token;
            using var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, control, ct);
            var stream = client.GetStream();
            await stream.WriteAsync(new byte[] { 1 }, ct);
            var header = new byte[4];
            for (int i = 0; i < 64; i++)
            {
                await stream.ReadExactlyAsync(header, ct);
                int length = BitConverter.ToInt32(header);
                if (length is <= 36 or > 1400) break;
                var bytes = new byte[length];
                await stream.ReadExactlyAsync(bytes, ct);
                try
                {
                    var info = RoomShortInfo.Parser.ParseFrom(bytes, 36, length - 36);
                    if (info.Id is >= 100000 and <= 999999 && info.PlayerCount is >= 1 and <= 4 &&
                        info.Name.Length <= 64 && info.MapId > 0 && info.RoomServerId == 1)
                        results.Add(new(info, bytes[..36]));
                }
                catch (InvalidProtocolBufferException) { }
            }
        }
        catch (Exception e) { Console.WriteLine("[LAN] discovery: " + e.Message); }
        // Never silently pick the wrong host if two rooms happen to share a code.
        return results.GroupBy(x => x.Info.Id).Where(x => x.Count() == 1).Select(x => x.First()).ToList();
    }

    internal async Task<TcpClient> Dial(Listing target, CancellationToken ct)
    {
        var socket = new TcpClient { NoDelay = true };
        try
        {
            await socket.ConnectAsync(IPAddress.Loopback, control, ct);
            await socket.GetStream().WriteAsync(new byte[] { 2 }.Concat(target.Route).ToArray(), ct);
            return socket;
        }
        catch { socket.Dispose(); throw; }
    }
}
