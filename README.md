# Astral Party Offline Lite

[下载 Windows x64 免编译版](https://github.com/xuelin632/AstralParty-Offline-Lite/releases/latest/download/AstralParty-Offline-Lite-win-x64.zip) · [发布记录与校验值](https://github.com/xuelin632/AstralParty-Offline-Lite/releases/latest)

适用于 Windows 64 位、Steam 国服和 3.3.0 资源目录。免编译包自带 .NET 10 运行环境、资源读取工具、离线服务端、OfflineMod 和 CesiumLoader 4.2.0 所需组件。无需安装 SDK、开发工具或单独下载加载器。包内不提供游戏客户端、游戏美术、热更新资源、存档或玩家数据。

## 开始游戏

1. 先安装 Steam 国服，打开一次并完成资源更新，再退出游戏。请保留本机的热更新缓存。
2. 下载名称以 **win-x64.zip** 结尾的文件。代码页的 Download ZIP 和 Release 中的 Source code 都是源码。若 Windows 阻止运行脚本，请先核对发布页的 SHA-256 并检查来源，确认可信后在 ZIP 的属性里选择“解除锁定”，再重新解压。
3. 把整个压缩包解压到与国服相同的 NTFS 分区，建议使用较短路径，例如 D:\Games\APLite。请放在独立目录，不要覆盖 Steam 文件，也不要在压缩包里直接运行。
4. 双击 **Play.cmd**。首次准备游戏文件后会弹出 Windows 管理员权限确认，只用于给副本中的客户端、本地目录服务和游戏服务添加出站限制。游戏本身用普通用户权限运行。以后仍双击同一文件。

启动窗口需保持打开。请勿同时启动、更新或修复官服。模组会改变本地客户端行为，仅供个人离线环境使用，不要把加载器或模组装进联网客户端。本项目与官方无关。

## 1.0.6 外观调整

轻量版默认使用每名角色的初始皮肤，以及默认头像、名片背景、卡背、骰子外观、击杀特效和主页背景。角色、地图、难度和 PVE 养成保持原有设置。原存档的外观选择会保留。升级时请解压到新目录，避免沿用旧服务端。若设置过 AP_LITE_HOME，请将它指向新的运行目录。

## PVE 角色修复

本次调整了玲玲的冲锋和路障、墨影的影子、真梦梓的觉醒、多萝西的温暖、派德曼的属性浮动、阿兰娜的突破、潘大猛的嘲讽和反击，以及超天酱与主播女孩的被动。服务端会检查技能冷却和目标。娜蒂斯的临时手牌、威压也已纳入回归测试。

这些角色缺少官服对局样本。暂按每名实际获得卡牌的队友触发一次觉醒，派德曼的属性保留到下次自身行动。根据「一心同体」的技能参数，组队时超天酱受伤获得爱，主播女孩参战可标记粉丝。上述细节仍需实战对照。

## PVE 筹码修复

修正星光和轮次奖励、移动累计、充能上限、受伤与击倒、治疗与获得手牌的结算。循环往复到期后可以选择筹码，时间怀表在下一轮开始时复活并转换为破碎状态。新增了移动、群体目标、状态联动、糖果机、筹码刷新及补刀等回归测试。

节日红包的奖励组合及权重、改造的倒计时、鸳鸯连理的怪物施法时机和部分状态持续时间采用本地配置与推定规则，仍需官服对局对照。

## PVE 1.0.3

阻止手牌不存在或次数用完时重复结算效果牌。修复南希露远程挑战后跳过移动、手套补刀后继续战斗或没有操作提示的问题。调整希罗、梅加斯、赛克斯、远野汉娜和墨影的技能结算。修复筹码中途获得时的计数、倒地后的增益清理、能量棒持续时间、满手牌种植奖励和建筑同步。

回归测试覆盖服务端逻辑。墨影的影子继承增伤、人偶完成后与雪莉的加速叠加、魔渊区域与触须持续时间按描述和已有记录实现，组合效果与客户端显示仍需实战核对。

## PVE 1.0.4

修正怪物编号被当成数量、多首领漏刷、同名怪物误刷、怪物数量截断、行动队列不完整、行动权重倒序、首领初始星币和部分地图任务错误推进进度的问题。地图 82017 按已有记录分四波定点刷新，修复孩子王和海盗精锐的召唤时机。地图 82016 的额外进度改走图书馆专用事件。

实测对照记录覆盖 82007、82016 和 82017 的难度 3。海盗地图的普通怪随机位置与其他地图的部分出生位置仍为推定。投票与选举分支缺少完整记录，未验证客户端演出与整局通关。

## PVE 1.0.5

海盗图的海盗王按配置出现在筹码格。御魂庆典的开场顺序改为 8、32、48 格，进度 3 的蓝灵和红灵可以出现在普通格，进度 6 的双灵体仍在 55、60 格。修正御魂庆典按难度召唤灵体、随机波次优先挤在怪物格、新怪首步方向受限和种植地块影响下一局的问题。

固定点对照来自本地配置和 82007、82008、82016、82017 的难度 3 记录。没有确认落点的波次在空闲非出生格中随机选择。随机权重、场景分组、投票与选举分支仍有待核实。旧运行目录若沿用过期地图表，需在新解压目录用匹配的本地游戏资源重新准备。

## 常见问题

**找不到游戏**　打开解压目录的 Windows PowerShell，指定实际国服路径。

~~~powershell
.\Play.cmd -GameRoot 'D:\SteamLibrary\steamapps\common\Astral Party'
~~~

**出现 Missing bundles**　检查国服资源是否更新完整。若已有同版本备份，可指定备份中包含哈希子目录的 AssetBundles 文件夹。程序只按标识寻找缺包，不会向服务器下载或替换成其他版本。

~~~powershell
.\Play.cmd -ExtraCache 'D:\Backup\Client\AstralParty_CN_Data\com.unity.addressables\AssetBundles'
~~~

**只检查资源和运行环境**　在同一目录运行以下命令。预检会新建 .check- 验证目录，可在查看 tests.log 后自行移除。不会启动游戏、建立硬链接或配置防火墙。

~~~powershell
.\Play.cmd -Check
~~~

**目录或启动问题**　默认在解压目录旁创建同名加 .local 后缀的运行目录。AP_LITE_HOME 可指定国服所在盘的其他全新目录，AP_LITE_GAME 和 AP_LITE_CACHE 可指定游戏和备份。请保持设置一致。构建不会覆盖已有目录。若首次安装中断，请先检查并改名保留未完成的目录再重试。若防火墙规则缺失，在解压目录用管理员 Windows PowerShell 运行 .\Firewall.ps1。启动器使用本机端口 18842、8800 和 8801，详情见运行目录 ServerData\launch.log。

## 资源和存档

- 安装时复制少量必要客户端文件，单独生成本地目录快照，并从本机读取所需的地图拓扑、配置表和托管程序集。官服目录及用户缓存只用作输入。不会复制原账号、存档、日志、其他模组或录制文件。
- 大文件通过 NTFS 硬链接共享。每个文件在资源管理器中仍显示原大小。只有共享数据不重复占用磁盘，硬链接、程序、缓存索引和存档仍占空间。链接会保留已有文件，清理 Steam 时不一定能立即释放这些空间。
- 硬链接指向同一个文件。启动窗口运行期间以只读共享方式保持文件打开。不要手工编辑、替换链接内容或把运行目录交给会改写游戏资源的工具。关闭后官服原地改写文件仍可能影响轻量版。升级前保留独立备份，尤其是旧活动和极限地图。轻量版不能恢复安装时已经不存在的内容。
- 角色存档位于运行目录 ServerData\player_save.json。首次创建昵称会使用本机用户名或计算机名。Unity 用户目录位于 %USERPROFILE%\AppData\LocalLow\feimo\AstralParty_CN_profiles 下，以运行目录中的 profile.id 标记。请勿公开这些内容。
- 卸载前关闭游戏，用同一管理员 PowerShell 运行 .\Firewall.ps1 -Remove，备份存档，再移除该副本的运行目录及对应的独立用户目录。不要删除 Steam 安装或原用户目录。

## 验证范围

在一套 3.3.0 安装中，使用同版本备份补齐 1 个缺包，读取了 33 张地图、39 张配置表和 18 个程序集。免编译包在系统 dotnet 不可用的环境中通过了 132 项内存回归测试。另在隔离测试目录验证了安装、硬链接、私有索引和独立用户标记。预检按标识核对可用资源，不能证明每个文件内容完整。尚未验证真实客户端启动、管理员授权、服务通信及整局游玩。

## 从源码构建

开发者需要 .NET 10 SDK x64、Windows PowerShell 5.1 和支持独立 profile 的 CesiumLoader。将 AP_LITE_LOADER 设为可信加载器所在目录，其中应有 version.dll 和 AstralParty_ModLoader。默认检查本机国服目录。首次还原 NuGet 包可能需要联网。

先运行 .\Setup.ps1 -Check 验证。运行 Setup.cmd 构建本地副本，然后在同一用户的管理员 Windows PowerShell 中运行 .\Firewall.ps1，最后以普通用户运行 Start.cmd。源码目录内的 Play.cmd 只提供下载提示。

发布维护脚本 Publish.ps1 使用预检目录的 src\Protocol、上游原始 cesium-loader-4.2.0.zip、第三方声明目录和一个新工作目录。脚本只生成待测试的发行目录，不上传任何文件。请勿发布本地构建目录、开发用 Protocol、Steam 目录、.local 或玩家文件。

## 第三方组件

- [CesiumLoader 4.2.0 对应源码及构建文件](https://github.com/higashitaniyume/CesiumLoader/tree/79e9baa0edc903e8ef2eb5d51f2e131a607126f1) · [源码归档](https://github.com/higashitaniyume/CesiumLoader/archive/79e9baa0edc903e8ef2eb5d51f2e131a607126f1.zip) · [上游发布](https://github.com/higashitaniyume/CesiumLoader/releases/tag/modloader-4.2.0)。发行包只取原样的核心组件和 SDK。AGPL-3.0 许可证和声明见 Payload\Loader。SDK 使用 MIT 许可证。
- [.NET](https://github.com/dotnet/runtime)、[ASP.NET Core](https://github.com/dotnet/aspnetcore)、[AssetsTools.NET](https://github.com/nesrak1/AssetsTools.NET)、[Google.Protobuf](https://github.com/protocolbuffers/protobuf) 等组件的许可证及声明见 Payload\Notices。

请使用自己的合法游戏副本。项目不提供任何游戏资源的再分发授权。
