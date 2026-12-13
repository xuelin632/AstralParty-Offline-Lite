using System;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using OfflineServer.Data;

namespace OfflineServer.Net;

/// <summary>
/// 本地离线 TCP 游戏服务器（默认监听 127.0.0.1:8800），同时提供 8801 空 HTTP 日志吞吐端口。
/// </summary>
public sealed class OfflineTcpServer
{
    private readonly IPAddress _bindAddress;
    private readonly int _gamePort;
    private readonly int _logPort;
    private readonly ConfigStore _configs;
    private readonly AccountStore _accounts;
    private readonly LanNode _lan;

    public OfflineTcpServer(string bindIp, int gamePort, int logPort, ConfigStore configs, AccountStore accounts, LanNode lan = null)
    {
        _bindAddress = IPAddress.Parse(bindIp);
        _gamePort = gamePort;
        _logPort = logPort;
        _configs = configs;
        _accounts = accounts;
        _lan = lan;
    }

    public async Task RunAsync(CancellationToken ct)
    {
        _ = Task.Run(() => RunDummyLogHttpAsync(ct), ct);

        var listener = new TcpListener(_bindAddress, _gamePort);
        listener.Start();
        Console.WriteLine($"========================================================");
        Console.WriteLine($"  星引擎Party 本地离线服务端已启动");
        Console.WriteLine($"  监听地址: {_bindAddress}:{_gamePort} (埋点拦截端口: {_logPort})");
        Console.WriteLine($"  已加载地图拓扑: {_configs.MapsByAsset.Count} 张");
        Console.WriteLine($"  已加载角色数:   {_configs.GetAllPlayableHeroIds().Count} 名");
        Console.WriteLine($"  已加载卡牌数:   {_configs.Card?.Infos.Count ?? 0} 张");
        Console.WriteLine($"========================================================");

        try
        {
            while (!ct.IsCancellationRequested)
            {
                TcpClient client = await listener.AcceptTcpClientAsync(ct);
                var session = new ClientSession(client, _configs, _accounts, _lan);
                _ = Task.Run(() => session.RunAsync(ct), ct);
            }
        }
        catch (OperationCanceledException) { }
        finally
        {
            listener.Stop();
        }
    }

    private async Task RunDummyLogHttpAsync(CancellationToken ct)
    {
        try
        {
            var logListener = new TcpListener(IPAddress.Loopback, _logPort);
            logListener.Start();
            byte[] okResp = Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: 2\r\nConnection: close\r\n\r\n{}");
            while (!ct.IsCancellationRequested)
            {
                using TcpClient c = await logListener.AcceptTcpClientAsync(ct);
                try
                {
                    using var s = c.GetStream();
                    byte[] buf = new byte[4096];
                    if (s.DataAvailable) _ = await s.ReadAsync(buf, ct);
                    await s.WriteAsync(okResp, ct);
                }
                catch { }
            }
        }
        catch
        {
            // 日志端口被占用时静默忽略，不影响游戏主端口
        }
    }
}
