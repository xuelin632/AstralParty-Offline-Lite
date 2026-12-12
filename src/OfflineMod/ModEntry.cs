using CesiumLoader.SDK.Mods;

namespace OfflineMod;

public static class ModEntry
{
    public static void Main()
    {
        // 零延迟启动，确保在 Login 场景初始化阶段尽早锁定本机离线服务器地址
        ModBase.Run(new OfflineController(), 0, "OfflineMod");
    }
}
