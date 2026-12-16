using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

// Network-only sidecar. No access to the game RPC listener, catalog, or account store.
sealed class Bridge
{
    const int Port = 38842;
    static readonly byte[] Magic = "APL-LAN/1.1.16"u8.ToArray();
    readonly IPAddress address, broadcast;
    readonly int prefix, index, parentPort;
    readonly System.Net.IPNetwork network;
    readonly List<IPAddress> targets = new();
    readonly X509Certificate2 cert;
    readonly SemaphoreSlim slots = new(16);
    readonly TcpListener control = new(IPAddress.Loopback, 0);
    readonly TcpListener incoming;
    readonly Socket responder = new(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);

    public static async Task Main(string[] args)
    {
        using var parent = Process.GetProcessById(int.Parse(args[0]));
        var server = new Bridge(int.Parse(args[1]), IPAddress.Parse(args[2]));
        var running = server.Run();
        if (await Task.WhenAny(parent.WaitForExitAsync(), running) == running) await running;
    }

    Bridge(int port, IPAddress ip)
    {
        parentPort = port;
        address = ip;
        var nic = NetworkInterface.GetAllNetworkInterfaces().First(n => n.OperationalStatus == OperationalStatus.Up &&
            n.GetIPProperties().UnicastAddresses.Any(u => u.Address.Equals(IPAddress.IsLoopback(ip) ? IPAddress.Loopback : ip)));
        index = nic.GetIPProperties().GetIPv4Properties().Index;
        prefix = IPAddress.IsLoopback(ip) ? 8 : nic.GetIPProperties().UnicastAddresses.First(u => u.Address.Equals(ip)).PrefixLength;
        if (ip.AddressFamily != AddressFamily.InterNetwork || prefix < 8) throw new ArgumentException("Invalid LAN interface");
        var bits = ip.GetAddressBytes();
        var high = ip.GetAddressBytes();
        for (int b = prefix; b < 32; b++)
        {
            bits[b/8] &= (byte)~(128 >> (b%8));
            high[b/8] |= (byte)(128 >> (b%8));
        }
        network = new System.Net.IPNetwork(new IPAddress(bits), prefix);
        broadcast = new IPAddress(high);
        if (!IPAddress.IsLoopback(ip) && prefix < 31) targets.Add(broadcast);
        incoming = new TcpListener(ip, Port);
        foreach (var item in (Environment.GetEnvironmentVariable("AP_LAN_PEERS") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries))
            if (IPAddress.TryParse(item.Trim(), out var peer) && Allowed(peer) && targets.Count < 12) targets.Add(peer);
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=AstralParty-LAN", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var generated = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddDays(7));
        cert = X509CertificateLoader.LoadPkcs12(generated.Export(X509ContentType.Pfx), null, X509KeyStorageFlags.UserKeySet);
    }

    bool Allowed(IPAddress ip) => ip.AddressFamily == AddressFamily.InterNetwork && !ip.Equals(address)
        && network.Contains(ip) && !ip.Equals(broadcast);

    async Task<TcpClient> Parent(byte operation, byte[] data, CancellationToken ct)
    {
        var c = new TcpClient { NoDelay = true };
        try
        {
            await c.ConnectAsync(IPAddress.Loopback, parentPort, ct);
            await c.GetStream().WriteAsync(new byte[] { operation }.Concat(data).ToArray(), ct);
            return c;
        }
        catch { c.Dispose(); throw; }
    }

    async Task Run()
    {
        responder.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.PacketInformation, true);
        if (OperatingSystem.IsWindows() && !IPAddress.IsLoopback(address))
            responder.SetSocketOption(SocketOptionLevel.IP, (SocketOptionName)31 /* Windows IP_UNICAST_IF */, IPAddress.HostToNetworkOrder(index));
        responder.Bind(new IPEndPoint(IPAddress.IsLoopback(address) ? address : IPAddress.Any, Port));
        incoming.Start(12);
        control.Start();
        using var ready = await Parent(0, BitConverter.GetBytes(((IPEndPoint)control.LocalEndpoint).Port), default);
        Task first = await Task.WhenAny(Respond(), Accept(incoming, true), Accept(control, false));
        await first;
    }

    // Only answer queries from the selected adapter and subnet. Never send passwords.
    async Task Respond()
    {
        byte[] buffer = new byte[2048];
        var fingerprint = cert.GetCertHash(HashAlgorithmName.SHA256);
        var recent = new Dictionary<IPAddress,long>();
        while (true)
        {
            try
            {
                var rx = await responder.ReceiveMessageFromAsync(buffer.AsMemory(), SocketFlags.None, new IPEndPoint(IPAddress.Any, 0));
                var ep = (IPEndPoint)rx.RemoteEndPoint;
                if (!Allowed(ep.Address) || (!IPAddress.IsLoopback(address) && rx.PacketInformation.Interface != index)
                    || rx.ReceivedBytes != Magic.Length + 16 || !buffer.AsSpan(0, Magic.Length).SequenceEqual(Magic)) continue;
                long now = Environment.TickCount64;
                if (recent.TryGetValue(ep.Address, out long last) && now - last < 80) continue;
                if (recent.Count >= 256) recent.Clear();
                recent[ep.Address] = now;
                using var limit = new CancellationTokenSource(800);
                using var local = await Parent(1, [], limit.Token);
                var body = new byte[1200];
                int count = 0, n;
                while (count < body.Length && (n = await local.GetStream().ReadAsync(body.AsMemory(count), limit.Token)) > 0) count += n;
                if (count == 0 || count == body.Length) continue;
                var reply = buffer.Take(rx.ReceivedBytes).Concat(fingerprint).Concat(body.Take(count)).ToArray();
                await responder.SendToAsync(reply.AsMemory(), SocketFlags.None, ep, limit.Token);
            }
            catch (Exception e) { Console.Error.WriteLine(e.Message); await Task.Delay(50); }
        }
    }

    async Task Discover(NetworkStream output, CancellationToken ct)
    {
        using var udp = new UdpClient(new IPEndPoint(address, 0)) { EnableBroadcast = true };
        var query = Magic.Concat(RandomNumberGenerator.GetBytes(16)).ToArray();
        var seen = new HashSet<IPAddress>();
        for (int i = 0; i < 2; i++)
        {
            foreach (var target in targets.Distinct())
                try { await udp.SendAsync(query, new IPEndPoint(target, Port), ct); } catch (SocketException) { }
            using var window = CancellationTokenSource.CreateLinkedTokenSource(ct);
            window.CancelAfter(310);
            try
            {
                while (seen.Count < 64)
                {
                    UdpReceiveResult r;
                    try { r = await udp.ReceiveAsync(window.Token); } catch (SocketException) { continue; }
                    if (r.RemoteEndPoint.Port != Port || !Allowed(r.RemoteEndPoint.Address) || r.Buffer.Length <= query.Length + 32 || r.Buffer.Length > 1300 ||
                        !r.Buffer.AsSpan(0, query.Length).SequenceEqual(query) || !seen.Add(r.RemoteEndPoint.Address)) continue;
                    var data = r.RemoteEndPoint.Address.GetAddressBytes().Concat(r.Buffer.Skip(query.Length)).ToArray();
                    await output.WriteAsync(BitConverter.GetBytes(data.Length), ct);
                    await output.WriteAsync(data, ct);
                }
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
        }
        await output.WriteAsync(BitConverter.GetBytes(0), ct);
    }

    async Task Accept(TcpListener listener, bool external)
    {
        while (true)
        {
            var c = await listener.AcceptTcpClientAsync();
            if (!slots.Wait(0)) { c.Dispose(); continue; }
            _ = Serve(c, external);
        }
    }

    async Task Serve(TcpClient c, bool external)
    {
        using (c)
        using (var timeout = new CancellationTokenSource(5000))
        try
        {
            var ct = timeout.Token;
            c.NoDelay = true;
            if (external)
            {
                var peer = ((IPEndPoint)c.Client.RemoteEndPoint).Address;
                if (!Allowed(peer)) return;
                using var tls = new SslStream(c.GetStream());
                await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = cert }, ct);
                using var local = await Parent(2, peer.GetAddressBytes(), ct);
                await Tunnel(local.GetStream(), tls, c);
                return;
            }
            var stream = c.GetStream();
            byte[] op = new byte[1];
            await stream.ReadExactlyAsync(op, ct);
            if (op[0] == 1) { await Discover(stream, ct); return; }
            if (op[0] != 2) return;
            var endpoint = new byte[36];
            await stream.ReadExactlyAsync(endpoint, ct);
            var target = new IPAddress(endpoint.AsSpan(0,4));
            if (!Allowed(target)) return;
            using var remote = new TcpClient(new IPEndPoint(address, 0)) { NoDelay = true };
            await remote.ConnectAsync(target, Port, ct);
            using var secure = new SslStream(remote.GetStream(), false, (_, presented, _, _) =>
                presented != null && CryptographicOperations.FixedTimeEquals(presented.GetCertHash(HashAlgorithmName.SHA256), endpoint.AsSpan(4)));
            await secure.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = "AstralParty-LAN" }, ct);
            await Tunnel(stream, secure, remote);
        }
        catch (Exception e) { Console.Error.WriteLine(e.Message); }
        finally { slots.Release(); }
    }

    static async Task Tunnel(Stream local, Stream remote, TcpClient peer)
    {
        peer.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
        peer.Client.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveTime, 10);
        peer.Client.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveInterval, 3);
        peer.Client.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveRetryCount, 4);
        using var stop = new CancellationTokenSource();
        var a = local.CopyToAsync(remote, stop.Token);
        var b = remote.CopyToAsync(local, stop.Token);
        await Task.WhenAny(a, b);
        stop.Cancel();
        try { await Task.WhenAll(a, b); } catch (OperationCanceledException) { }
    }
}
