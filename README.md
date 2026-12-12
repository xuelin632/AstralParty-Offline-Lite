# Astral Party Offline Lite

Windows 国服本地离线模组源码。项目不附带游戏客户端、模型、贴图、音乐、地图包、热更新包、运行库、第三方加载器或玩家数据。需要在本机拥有并安装相应的游戏和依赖。当前适配的资源目录版本为 3.3.0。

## 准备

1. 在 Steam 里安装国服并完成资源更新，然后退出游戏。请保留本机的热更新缓存。客户端所在目录包含 AstralParty_CN.exe，一般为 Steam 游戏目录下的 8vJXn6CN。
2. 安装 .NET 10 SDK x64，使用 Windows PowerShell 5.1。首次还原 NuGet 依赖可能需要联网。离线启动不调用 Steam 更新或远程资源下载。
3. 准备支持独立 profile 的 CesiumLoader。可使用已经安装在国服目录的副本，也可以设置 AP_LITE_LOADER 指向独立的加载器根目录，其中应有 version.dll 和 AstralParty_ModLoader。请自行确认加载器来源和版本。构建验证使用了 4.2.0 的 SDK。
4. 从可信的本地安装中取得匹配的 AssetsTools.NET.dll、AddressablesTools.dll，例如本机 AstralParty.Toys 程序目录。可设置 AP_LITE_TOOLS 指向该目录，或者将两个依赖放在本项目下的 .tools 目录中。不要提交这些文件。
5. 将源码放在与国服相同的 NTFS 盘，建议使用较短的路径。默认在源码目录旁单独创建同名加 .local 后缀的运行目录。也可以设置 AP_LITE_HOME 为国服所在分区的新目录。目录不能位于游戏、源码或原用户缓存内。不要用管理员权限运行构建或游戏。

## 构建

准备完成后双击 Setup.cmd。也可在本项目目录打开 Windows PowerShell，按本机实际路径运行以下命令。自动找不到 Steam 时可指定 -GameRoot。

~~~powershell
.\Setup.ps1 -GameRoot 'D:\SteamLibrary\steamapps\common\Astral Party' -ToolsRoot 'D:\Tools\AstralParty.Toys' -Check
~~~

-Check 会单独创建带有 .check- 后缀的验证目录，检查本机资源，编译并运行内存测试。它不会安装、建立硬链接、启动游戏或修改防火墙。去掉 -Check 即可安装。安装完成后保留源码目录和运行目录。遇到脚本来源警告时先审查代码及依赖，不要全局关闭执行策略。

若出现 Missing bundles，请先确认 Steam 文件和热更缓存来自同一版本。若自己保留了同版本备份，可加参数 -ExtraCache 'D:\Backup\Client\AstralParty_CN_Data\com.unity.addressables\AssetBundles'。只会按缺失的包标识查找。备份也需放在运行目录所在盘。不会用名称相近的包替代，不会从网络补包。

配置也可用环境变量 AP_LITE_GAME、AP_LITE_TOOLS、AP_LITE_LOADER、AP_LITE_CACHE、AP_LITE_HOME。若指定 AP_LITE_HOME，后续步骤也须在相同设置下运行。构建不会覆盖已有目录。失败后先检查错误，再为重试选择新的空路径。

## 首次启动

仅设置防火墙时需要管理员权限。在同一用户的管理员 Windows PowerShell 中进入项目目录，检查 Firewall.ps1 后运行以下命令。

~~~powershell
.\Firewall.ps1
~~~

脚本仅对这个副本的客户端、目录服务和游戏服务添加出站限制。它不会修改 Steam 客户端规则。随后用普通用户双击 Start.cmd。启动器检查防火墙与独立配置，使用回环端口 18842、8800 和 8801。若规则未生效、端口被占用或资源不可用，请查看运行目录的 ServerData\launch.log。游戏运行时请保持启动窗口打开，勿同时运行或更新官服。

## 资源和存档

- 安装时复制少量必要客户端文件，单独生成本地目录快照，并从本机读取所需的地图拓扑、配置表和托管程序集。官服目录及用户缓存只用作输入。不会复制原账号、存档、日志、其他模组或录制文件。
- 大文件通过 NTFS 硬链接共享。每个文件在资源管理器中仍显示原大小。只有共享数据不重复占用磁盘，硬链接、程序、缓存索引和存档仍占空间。链接会保留已有文件，清理 Steam 时不一定能立即释放这些空间。
- 硬链接指向同一个文件。启动窗口运行期间以只读共享方式保持文件打开。不要手工编辑、替换链接内容或把运行目录交给会改写游戏资源的工具。关闭后官服原地改写文件仍可能影响轻量版。升级前保留独立备份，尤其是旧活动和极限地图。轻量版不能恢复安装时已经不存在的内容。
- 角色存档位于运行目录 ServerData\player_save.json。首次创建昵称会使用本机用户名或计算机名。Unity 用户目录位于 %USERPROFILE%\AppData\LocalLow\feimo\AstralParty_CN_profiles 下，以运行目录中的 profile.id 标记。请勿公开这些内容。
- 卸载前关闭游戏，用同一管理员 PowerShell 运行 .\Firewall.ps1 -Remove，备份存档，再移除该副本的运行目录及对应的独立用户目录。不要删除 Steam 安装或原用户目录。

## 验证范围

在一套 3.3.0 本地安装中，使用同版本备份补齐一个缺包后，读取 33 张地图、39 张配置表和 18 个程序集，编译通过，51 项内存回归测试通过。另对临时样本验证了硬链接写保护和独立缓存索引。预检只匹配资源标识并读取必要数据，不是所有文件的完整性校验。尚未进行服务联机自检、完整客户端启动或实战验证，其他版本与不同加载器组合可能需要适配。

## 发布

只提交本源码目录中的 README、脚本、项目文件、模组描述和 C# 源码。不要把 .local、验证目录、Steam 安装目录、.tools 或个人缓存压缩进发布包。提交前请审查 git status 和 git diff --cached。此项目不附带任何第三方资产的再分发授权。

