namespace OfflineServer.Game;

public sealed partial class GameRoom
{
    internal async Task CloseSharedAsync()
    {
        await _gate.WaitAsync();
        try { DisposeRoom(); }
        finally { _gate.Release(); }
    }
}
