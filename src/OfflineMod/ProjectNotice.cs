namespace OfflineMod;

internal static class ProjectNotice
{
    internal const string Url = "https://github.com/xuelin632/AstralParty-Offline-Lite";
    internal const string Title = "Astral Party Offline Lite";
    private const string Intro = "欢迎使用离线轻量版 1.1.18\n\n本项目由玩家独立维护，与游戏官方无关。\n\n项目主页与版本更新\n";
    internal const string PlainBody = Intro + Url;
    internal const string RichBody = Intro + "<a href=" + Url + ">" + Url + "</a>";
}
