using System;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using OfflineServer.Data;
using OfflineServer.Net;

namespace OfflineServer;

internal static class Program
{
    public static async Task Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;
        Console.Title = "AstralParty Offline Server (127.0.0.1:8800)";

        string bindIp = "127.0.0.1";
        int gamePort = args.Length > 1 && int.TryParse(args[1], out int p) ? p : 8800;

        string serverDataRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "ServerData"));
        string fallbackGameData = Path.Combine(serverDataRoot, "configs");
        Directory.CreateDirectory(serverDataRoot);

        // 同时将服务端控制台输出镜像写入 ServerData\server.log 便于排障
        string logPath = Path.Combine(serverDataRoot, "server.log");
        using var fileWriter = new StreamWriter(
            new FileStream(logPath, FileMode.Create, FileAccess.Write, FileShare.ReadWrite),
            new UTF8Encoding(false))
        { AutoFlush = true };
        Console.SetOut(new TeeTextWriter(Console.Out, fileWriter));

        var configs = new ConfigStore(serverDataRoot, fallbackGameData);
        var accounts = new AccountStore(configs, serverDataRoot, args.ElementAtOrDefault(2));

        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            cts.Cancel();
        };

        using var lan = args.Contains("--lan") ? new LanNode(
            Environment.GetEnvironmentVariable("AP_LAN_ADDRESS"),
            Environment.GetEnvironmentVariable("AP_LAN_PEERS")) : null;
        var server = new OfflineTcpServer(lan == null ? bindIp : "127.0.0.1", gamePort, 8801, configs, accounts, lan);
        await server.RunAsync(cts.Token);
    }

    private sealed class TeeTextWriter : TextWriter
    {
        private readonly TextWriter _primary;
        private readonly TextWriter _secondary;
        private readonly object _lock = new();

        public TeeTextWriter(TextWriter primary, TextWriter secondary)
        {
            _primary = primary;
            _secondary = secondary;
        }

        public override Encoding Encoding => _primary.Encoding;

        public override void Write(char value)
        {
            lock (_lock) { _primary.Write(value); _secondary.Write(value); }
        }

        public override void Write(string value)
        {
            lock (_lock) { _primary.Write(value); _secondary.Write(value); }
        }

        public override void WriteLine(string value)
        {
            string line = $"[{DateTime.Now:HH:mm:ss.fff}] {value}";
            lock (_lock) { _primary.WriteLine(value); _secondary.WriteLine(line); }
        }
    }
}
