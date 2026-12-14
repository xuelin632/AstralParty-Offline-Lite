using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Google.Protobuf;
using OfflineServer.Data;
using OfflineServer.Protocol;
using party.model;
using party.protocol;

namespace OfflineServer.Game;

/// <summary>
/// 新版【异变图书馆】（MapId = 82016 / Map_023）专属玩法、线索系统、地图进度事件、
/// 地图任务、新怪物（1067/1068/1069/1070/1076 及同图怪物）与新卡牌（10014/21032/21033/21034）独立模块。
/// <para>
/// 所有数据与协议时序严格对齐 2026-12-08 官服 5 场 82016 实战录像及 12.08 新版配置表：
/// 1) 线索系统（1001~1005）：开局 5 条同时 Accept，回合末统一 Complete 结算并推送 ClueNotifyS2C，
///    按 1/2/3/4 条线索里程碑依次发放 50097、停止看守复活、触发 5413 全员竞争 4 选 1 进化（50098~50101）、
///    并在满足 4 条线索或轮次达到 8 时的轮次开始触发【真凶揭露】（揭露后新增线索于下轮开始按差额继续削弱典狱长）。
/// 2) 地图进度事件（32121~32124）：刻度 1/4/7/10 依次触发 MapEventS2C -> 定点刷怪(+全局攻防) -> DelayProgressMapEventS2C；
///    玩家阵亡进度 +1；任务 321130 完成进度 -1；到达 ProgressLimit（难度 0/1 为 18，难度 2/3 为 17）判负。
/// 3) 地图任务（321100~321130）：开局 4 条全部同时接取，击杀实时刷新计数，回合末统一 Complete 并全队选对应档位筹码。
/// 4) 新怪物与同图怪物：1067 典狱长、1068 看守（含 Summon 2501 / Buff 250101 墓碑 2 轮复活）、
///    1069 罪恶茶壶、1070 大盗（含 HeroSkillMoveEffectS2C 路过偷币）、1076 潮流巫师、1022/1023/1024/1001。
/// 5) 新卡牌：10014 闪避反击、21032 鼓舞、21033 甜甜圈、21034 突击挑战（全局模式通用）。
/// </para>
/// </summary>
public sealed partial class GameRoom
{
    // ==================== 常量定义 ====================

    private const int Lib82016MapId = 82016;

    // 地图进度事件 ID（刻度 1 / 4 / 7 / 10）
    private const int Lib82016EventWardenArrival = 32121;
    private const int Lib82016EventMutantTeapot = 32122;
    private const int Lib82016EventTerrorWatch = 32123;
    private const int Lib82016EventMutantWizard = 32124;

    // 地图任务 ID（4 条开局全部接取）
    private const int Lib82016MissionMagicTeapot = 321100; // 击倒 3 个 1023 魔法茶壶 -> Lv1 筹码
    private const int Lib82016MissionSinTeapot = 321110;   // 击倒 2 个 1069 罪恶茶壶 -> Lv2 筹码
    private const int Lib82016MissionBandit = 321120;      // 击倒 2 个 1070 大盗     -> Lv2 筹码
    private const int Lib82016MissionGuard = 321130;       // 击倒 3 个 1068 看守     -> Lv3 筹码 + 进度 -1

    // 线索 ID（5 条开局全部 Accept）
    private const int Lib82016ClueKillWarden = 1001;       // 击倒 3 次 1067 典狱长
    private const int Lib82016ClueKillGuard = 1002;        // 击倒 1 次 1068 看守
    private const int Lib82016ClueCompleteMissions = 1003; // 累计完成 3 个地图任务
    private const int Lib82016ClueTeamStars = 1004;        // 全队累计达到 7 星
    private const int Lib82016ClueCrimeFour = 1005;        // 任意角色罪证达到 4 层

    // 怪物配置 ID
    private const int Lib82016MonsterThief = 1001;
    private const int Lib82016MonsterJellyWizard = 1022;
    private const int Lib82016MonsterMagicTeapot = 1023;
    private const int Lib82016MonsterMutantTeapot = 1024;
    private const int Lib82016MonsterWarden = 1067;
    private const int Lib82016MonsterGuard = 1068;
    private const int Lib82016MonsterSinTeapot = 1069;
    private const int Lib82016MonsterBandit = 1070;
    private const int Lib82016MonsterTrendyWizard = 1076;

    // 怪物技能与 Buff ID
    private const int Lib82016SkillWardenDoubt = 106701;      // 罪证质疑（CD=2，塞 21025）
    private const int Lib82016SkillWardenAllGuilty = 106702;  // 全员有罪（CD=3，全员罪证+1）
    private const int Lib82016SkillWardenRevive = 106711;
    private const int Lib82016SkillWardenJudge = 106712;
    private const int Lib82016SkillWardenRevealLow = 106713;  // 难度 0/1：MaxHp +220
    private const int Lib82016SkillWardenRevealHigh = 106714; // 难度 2/3：MaxHp +256
    private const int Lib82016SkillGuardUndying = 106811;
    private const int Lib82016SkillGuardSearch = 106812;
    private const int Lib82016SkillSinTeapotThirst = 106911;
    private const int Lib82016SkillSinTeapotTransfer = 106912;
    private const int Lib82016SkillBanditSteal = 107001;      // 探囊妙手（CD=3，6格内最高星币偷4）
    private const int Lib82016SkillBanditPassive = 107011;
    private const int Lib82016SkillTrendyMissile = 107601;    // 暗影飞弹（CD=1，6格外最高血 6-罪证 伤）
    private const int Lib82016SkillJellyMissile = 102201;     // 果冻飞弹（CD=1，5格外最高血 3 伤）

    private const int Lib82016BuffWardenRevive = 10671101;
    private const int Lib82016BuffWardenJudge = 10671201;
    private const int Lib82016BuffWardenReveal = 10671301;
    private const int Lib82016BuffTrueCulprit = 10671302;     // 真凶：ATK+2, Move+2, UseCardMax+1, 受伤+2
    private const int Lib82016BuffWardenAwakened = 10671303;
    private const int Lib82016BuffGuardUndying = 10681101;
    private const int Lib82016BuffGuardSearch = 10681201;
    private const int Lib82016BuffGuardUnrestricted = 10681202;
    private const int Lib82016BuffSinTeapotThirst = 10691101;
    private const int Lib82016BuffSinTeapotTransfer = 10691201;
    private const int Lib82016BuffBanditPassive = 10701101;
    private const int Lib82016BuffBanditLoot = 10701102;      // 意外之财：Progress=累计偷币数
    private const int Lib82016SummonGuardGravestone = 2501;
    private const int Lib82016BuffGuardGravestone = 250101;

    // 线索专属筹码 ID
    private const int Lib82016RelicUnsolvedForm = 50097;
    private const int Lib82016BuffUnsolvedForm = 5009701;
    private static readonly int[] Lib82016EvolvedRelicIds = { 50098, 50099, 50100, 50101 };

    // 新版卡牌 ID
    private const int Lib82016CardDodgeCounter = 10014;       // 闪避反击
    private const int Lib82016BuffDodgeCounter = 2000001;
    private const int Lib82016CardCrimeSuspect = 21025;       // 罪证嫌疑
    private const int Lib82016CardInspire = 21032;            // 鼓舞
    private const int Lib82016BuffInspire = 2103201;
    private const int Lib82016CardDonut = 21033;              // 甜甜圈
    private const int Lib82016CardAssaultChallenge = 21034;   // 突击挑战

    // ==================== 内部数据结构与状态 ====================

    private sealed class Lib82016GravestoneEntry
    {
        public long BuffUid;
        public int NodeId;
        public int RemainRounds;
        public int ReviveCount;
        public int NextMaxHpPreview;
    }

    private sealed class Lib82016InspireEntry
    {
        public long BuffUid;
        public int GrantedAtk;
        public int RemainingRounds;
    }

    /// <summary>当前房间是否为新版异变图书馆（MapId = 82016）。</summary>
    private bool IsLibrary82016Room => Room != null && Room.MapId == Lib82016MapId;

    // 线索与里程碑状态
    private bool _libMilestone1Granted;
    private bool _libMilestone2StopGuardRevive;
    private bool _libMilestone3EvolveTriggered;
    private bool _libMilestone3EvolvePending;
    private bool _libCulpritRevealed;
    private int _libBossAppliedClueWeakens;
    private int _libWardenReviveCount;
    private int _libWardenRevealMoveBonus;
    private int _libPendingDeathProgressDelta;
    private bool _libRoundEndCluesProcessed;
    private readonly Queue<long> _libraryRecipients = new();
    private readonly HashSet<long> _evolutionReady = new();
    private bool _libWaitingMissionRelicChoice;
    private int _libCurrentMissionRelicTier;
    private bool _libAssaultChallengeReturnToTurnPrompt;
    private readonly Queue<(int MissionId, int RelicTier)> _libPendingMissionRelicQueue = new();
    private readonly HashSet<long> _libTrueCulpritPlayerIds = new();
    private readonly Dictionary<long, int> _libContendSelections = new(); // 5415 筹码竞争预选记录 PlayerId -> RelicId

    // 怪物独立机制状态
    private readonly Dictionary<long, int> _libGuardDamageTaken = new();
    private readonly Dictionary<long, int> _libGuardReviveCounts = new();
    private readonly List<Lib82016GravestoneEntry> _libGuardGravestones = new();
    private readonly Dictionary<long, int> _libBanditStolenGold = new();
    private readonly Dictionary<long, int> _libBanditMoveBonus = new();
    private readonly Dictionary<long, int> _libSinTeapotCrimeBonus = new();

    // 战斗与新卡牌状态（全模式通用）
    private int _libBattleDodgePointBonus;
    private int _libBattle10014UsedCount;
    private readonly Dictionary<long, List<Lib82016InspireEntry>> _libInspireGrants = new();

    /// <summary>
    /// 彻底重置 82016 异变图书馆及新卡牌相关的全部运行时状态。
    /// 需在 DisposeRoom / ResetPveAndSkillStateLocked 时调用。
    /// </summary>
    private void ResetLibrary82016StateLocked()
    {
        _libMilestone1Granted = false;
        _libMilestone2StopGuardRevive = false;
        _libMilestone3EvolveTriggered = false;
        _libMilestone3EvolvePending = false;
        _libCulpritRevealed = false;
        _libBossAppliedClueWeakens = 0;
        _libWardenReviveCount = 0;
        _libWardenRevealMoveBonus = 0;
        _libPendingDeathProgressDelta = 0;
        _libRoundEndCluesProcessed = false;
        _libWaitingMissionRelicChoice = false;
        _libCurrentMissionRelicTier = 1;
        _libAssaultChallengeReturnToTurnPrompt = false;
        _libPendingMissionRelicQueue.Clear();
        _libraryRecipients.Clear();
        _libTrueCulpritPlayerIds.Clear();
        _libContendSelections.Clear();

        _libGuardDamageTaken.Clear();
        _libGuardReviveCounts.Clear();
        _libGuardGravestones.Clear();
        _libBanditStolenGold.Clear();
        _libBanditMoveBonus.Clear();
        _libSinTeapotCrimeBonus.Clear();

        _libBattleDodgePointBonus = 0;
        _libBattle10014UsedCount = 0;
        _libInspireGrants.Clear();
    }

    // ==================== 1. 开局初始化（RunningGameS2C 之前） ====================

    /// <summary>
    /// 在 InitPveMissionsAndMonstersLocked 入口处调用。
    /// 若当前为 82016 异变图书馆，完整接管开局进度、5 条线索、4 条同时接取任务与 32121 首波定点刷怪并返回 true。
    /// </summary>
    private bool TryInitLibrary82016OnMatchStartLocked()
    {
        if (!IsLibrary82016Room) return false;

        ResetLibrary82016StateLocked();

        int diff = Math.Clamp(Room.Difficulty, 0, 3);
        _pveProgressLimit = diff >= 2 ? 17 : 18;
        Room.GameProgress = 1;
        Room.GameMaxProgress = 1;
        Room.ClueNum = 0;
        Room.MonsterAtkAdd = 0;
        Room.MonsterDefAdd = 0;
        Room.PveBossActive = true;
        Room.MapEventIds.Clear();
        Room.MapEventIds.Add(Lib82016EventWardenArrival);
        Room.MapEventIds.Add(Lib82016EventMutantTeapot);
        Room.MapEventIds.Add(Lib82016EventTerrorWatch);
        Room.MapEventIds.Add(Lib82016EventMutantWizard);

        // 1. 初始化 5 条官方线索（全部 Accept）
        Room.MapClue.Clear();
        Room.MapClue.Add(BuildLibraryClue(Lib82016ClueKillWarden, MapMissionTarget.Types.Type.KillMonster, 3, Lib82016MonsterWarden));
        Room.MapClue.Add(BuildLibraryClue(Lib82016ClueKillGuard, MapMissionTarget.Types.Type.KillMonster, 1, Lib82016MonsterGuard));
        Room.MapClue.Add(BuildLibraryClue(Lib82016ClueCompleteMissions, MapMissionTarget.Types.Type.None, 3));
        Room.MapClue.Add(BuildLibraryClue(Lib82016ClueTeamStars, MapMissionTarget.Types.Type.None, 7));
        Room.MapClue.Add(BuildLibraryClue(Lib82016ClueCrimeFour, MapMissionTarget.Types.Type.None, 1));

        // 2. 初始化 4 条地图任务（82016 特性：4 条开局全部同时 Accept）
        Room.MapMissions.Clear();
        _pendingMissionIds.Clear();
        Room.MapMissions.Add(BuildLibraryMission(Lib82016MissionMagicTeapot, 3, Lib82016MonsterMagicTeapot));
        Room.MapMissions.Add(BuildLibraryMission(Lib82016MissionSinTeapot, 2, Lib82016MonsterSinTeapot));
        Room.MapMissions.Add(BuildLibraryMission(Lib82016MissionBandit, 2, Lib82016MonsterBandit));
        Room.MapMissions.Add(BuildLibraryMission(Lib82016MissionGuard, 3, Lib82016MonsterGuard));

        // 3. 标记进度 1 事件 32121 并直接按官服定点部署首波怪物（不发送推送，随 RunningGameS2C 下发）
        Room.Monsters.Clear();
        _triggeredProgressEvents.Clear();
        _triggeredProgressEvents.Add(Lib82016EventWardenArrival);
        _bossSpawned = true;
        _bossAwakened = true; // 典狱长第 1 回合即开始行动（仅追击有罪证角色）
        _bossDefeated = false;

        foreach (var (monId, preferredNode) in GetLibraryEventFixedSpawns(Lib82016EventWardenArrival))
        {
            int nodeId = ResolveLibrarySpawnNodeLocked(preferredNode);
            var mon = CreateMonsterActor(monId, nodeId);
            if (mon != null)
            {
                InitLibrary82016MonsterSpawnStateLocked(mon, applyGlobalBonus: false);
                Room.Monsters.Add(mon);
            }
        }

        Console.WriteLine($"[Lib82016] 开局初始化完成: Diff={diff}, ProgressLimit={_pveProgressLimit}, 线索={Room.MapClue.Count}, 任务={Room.MapMissions.Count}, 首波怪={Room.Monsters.Count}");
        return true;
    }

    private static Clue BuildLibraryClue(int clueId, MapMissionTarget.Types.Type targetType, int targetNum, params int[] targetIds)
    {
        var target = new MapMissionTarget
        {
            TargetType = targetType,
            TargetNum = targetNum
        };
        if (targetIds != null && targetIds.Length > 0)
        {
            target.TargetId.AddRange(targetIds);
        }
        var clue = new Clue
        {
            ClueId = clueId,
            State = Clue.Types.State.Accept
        };
        clue.Targets.Add(target);
        return clue;
    }

    private static MapMission BuildLibraryMission(int missionId, int targetNum, params int[] monsterIds)
    {
        var target = new MapMissionTarget
        {
            TargetType = MapMissionTarget.Types.Type.KillMonster,
            TargetNum = targetNum
        };
        if (monsterIds != null && monsterIds.Length > 0)
        {
            target.TargetId.AddRange(monsterIds);
        }
        var mission = new MapMission
        {
            MissionId = missionId,
            MissionState = MapMission.Types.State.Accept
        };
        mission.Targets.Add(target);
        return mission;
    }

    private static List<(int MonsterId, int PreferredNodeId)> GetLibraryEventFixedSpawns(int mapEventId)
    {
        return mapEventId switch
        {
            // 32121 狱长降临（进度 1）：典狱长@29、看守@26、魔法茶壶@32/8/15
            Lib82016EventWardenArrival => new List<(int, int)>
            {
                (Lib82016MonsterWarden, 29),
                (Lib82016MonsterGuard, 26),
                (Lib82016MonsterMagicTeapot, 32),
                (Lib82016MonsterMagicTeapot, 8),
                (Lib82016MonsterMagicTeapot, 15)
            },
            // 32122 异变茶壶（进度 4）：大盗@17、罪恶茶壶@39/37/1
            Lib82016EventMutantTeapot => new List<(int, int)>
            {
                (Lib82016MonsterBandit, 17),
                (Lib82016MonsterSinTeapot, 39),
                (Lib82016MonsterSinTeapot, 37),
                (Lib82016MonsterSinTeapot, 1)
            },
            // 32123 恐怖监视（进度 7）：看守@9、潮流巫师@14、大盗@25、果冻巫师@33
            Lib82016EventTerrorWatch => new List<(int, int)>
            {
                (Lib82016MonsterGuard, 9),
                (Lib82016MonsterTrendyWizard, 14),
                (Lib82016MonsterBandit, 25),
                (Lib82016MonsterJellyWizard, 33)
            },
            // 32124 异变巫师（进度 10）：看守@29、潮流巫师@7/16
            Lib82016EventMutantWizard => new List<(int, int)>
            {
                (Lib82016MonsterGuard, 29),
                (Lib82016MonsterTrendyWizard, 7),
                (Lib82016MonsterTrendyWizard, 16)
            },
            _ => new List<(int, int)>()
        };
    }

    private int ResolveLibrarySpawnNodeLocked(int preferredNodeId)
    {
        if (_board == null) return preferredNodeId;
        // Scripted wave slots are independent of moving units on the same tile.
        if (_board.GetNode(preferredNodeId) != null) return preferredNodeId;
        var occupied = Room.Players.Concat(Room.Monsters).Where(p => p.Hero?.Hp > 0)
            .Select(p => p.Hero.NodeId).ToHashSet();
        // 若定点格子被占，按距该定点最近的原则寻找空闲非出生格
        var nearest = _board.Nodes.Values
            .Where(n => n.LandType != (int)LandType.Born && !occupied.Contains(n.Id))
            .OrderBy(n => _board.GetDistance(preferredNodeId, n.Id))
            .FirstOrDefault();
        if (nearest != null) return nearest.Id;

        var fallback = PickFreeMonsterSpawnNodes(1);
        return fallback.Count > 0 ? fallback[0] : preferredNodeId;
    }

    /// <summary>
    /// 为 82016 异变图书馆刷出的怪物装配官方初始 Buff、行动权重、初始罪证及已累积的全局攻防强化。
    /// </summary>
    private void InitLibrary82016MonsterSpawnStateLocked(Player monster, bool applyGlobalBonus = true)
    {
        if (monster?.Hero == null) return;
        var h = monster.Hero;
        int cfgId = h.HeroId;
        int diff = Math.Clamp(Room?.Difficulty ?? 0, 0, 3);

        switch (cfgId)
        {
            case Lib82016MonsterWarden:
                h.ActionWeight = 60;
                AttachInitialMonsterBuffLocked(h, Lib82016BuffWardenRevive, Lib82016SkillWardenRevive);
                AttachInitialMonsterBuffLocked(h, Lib82016BuffWardenJudge, Lib82016SkillWardenJudge);
                AttachInitialMonsterBuffLocked(h, Lib82016BuffWardenReveal, diff >= 2 ? Lib82016SkillWardenRevealHigh : Lib82016SkillWardenRevealLow);
                _monsterSkillCd[monster.Id] = 1; // R1 不放 106701，从 R2 开始释放罪证质疑
                break;

            case Lib82016MonsterGuard:
                h.ActionWeight = 30;
                AttachInitialMonsterBuffLocked(h, Lib82016BuffGuardUndying, Lib82016SkillGuardUndying);
                AttachInitialMonsterBuffLocked(h, Lib82016BuffGuardSearch, Lib82016SkillGuardSearch);
                _libGuardDamageTaken[monster.Id] = 0;
                if (!_libGuardReviveCounts.ContainsKey(monster.Id))
                {
                    _libGuardReviveCounts[monster.Id] = 0;
                }
                break;

            case Lib82016MonsterSinTeapot:
                h.ActionWeight = 40;
                AttachInitialMonsterBuffLocked(h, Lib82016BuffSinTeapotThirst, Lib82016SkillSinTeapotThirst);
                AttachInitialMonsterBuffLocked(h, Lib82016BuffSinTeapotTransfer, Lib82016SkillSinTeapotTransfer);
                // 罪恶茶壶出生自带 1 层【罪证】，且自身每有 1 层【罪证】ATK+1, DEF+1
                _actorCrimeStacks[monster.Id] = 1;
                h.CrimeNum = 1;
                h.Attack += 1;
                h.Defense += 1;
                _libSinTeapotCrimeBonus[monster.Id] = 1;
                break;

            case Lib82016MonsterBandit:
                h.ActionWeight = 10;
                AttachInitialMonsterBuffLocked(h, Lib82016BuffBanditPassive, Lib82016SkillBanditPassive);
                AttachInitialMonsterBuffLocked(h, Lib82016BuffBanditLoot, Lib82016SkillBanditPassive, progress: 0);
                _libBanditStolenGold[monster.Id] = 0;
                _libBanditMoveBonus[monster.Id] = 0;
                _monsterSkillCd[monster.Id] = 0; // 出场首回合即可发动探囊妙手
                break;

            case Lib82016MonsterTrendyWizard:
                h.ActionWeight = 20;
                _monsterSkillCd[monster.Id] = 0; // CD=1，出场即可放暗影飞弹
                break;

            case Lib82016MonsterJellyWizard:
                h.ActionWeight = 20;
                _monsterSkillCd[monster.Id] = 0;
                break;

            default:
                h.ActionWeight = SpawnActionWeight(cfgId, false);
                break;
        }

        if (applyGlobalBonus && Room != null)
        {
            if (Room.MonsterAtkAdd > 0) h.Attack += Room.MonsterAtkAdd;
            if (Room.MonsterDefAdd > 0) h.Defense += Room.MonsterDefAdd;
        }
    }

    private void AttachInitialMonsterBuffLocked(Hero hero, int buffId, int skillId, int progress = 0)
    {
        var buff = CreateBuff(buffId, 0, progress, buff_source.Types.source.Skill, skillId);
        buff.Priority = 100;
        buff.Chain.Add(new buff_source { S = buff_source.Types.source.Skill, Id = skillId });
        hero.Buffs[buff.UniqueId] = buff;
    }

    // ==================== 2. 轮次开始、进度事件与真凶揭露 ====================

    /// <summary>
    /// 在 MaintainPveMonstersOnRoundStartLockedAsync 顶部调用。
    /// 若当前为 82016 异变图书馆，完整接管轮次开始时的事件同步、真凶揭露、增量削弱与进度推进并返回 true。
    /// </summary>
    private async Task<bool> TryMaintainLibrary82016OnRoundStartLockedAsync()
    {
        if (!IsLibrary82016Room) return false;

        // 第 1 轮：补推进度、开局 32121 事件通知、4 条任务与 5 条线索，保证客户端 HUD 立即就绪
        if (Room.Round == 1)
        {
            await _sink.SendPushAsync(CmdIds.GameProgressChangeS2C, new GameProgressChangeS2C
            {
                Progress = Room.GameProgress,
                MaxProgress = Room.GameMaxProgress
            });
            await _sink.SendPushAsync(CmdIds.MapEventS2C, new MapEventS2C { EventId = Lib82016EventWardenArrival });
            await _sink.SendPushAsync(CmdIds.DelayProgressMapEventS2C, new DelayProgressMapEventS2C());
            foreach (var mm in Room.MapMissions)
            {
                await _sink.SendPushAsync(CmdIds.MapMissionNotifyS2C, new MapMissionNotifyS2C { Mission = mm });
            }
            foreach (var clue in Room.MapClue)
            {
                await _sink.SendPushAsync(CmdIds.ClueNotifyS2C, new ClueNotifyS2C { Clue = clue });
            }
            return true;
        }

        // 第 2 轮起：先判定【真凶揭露】（收集 >= 4 条线索，或轮次达到 8）
        int completedClues = GetLibrary82016CompletedClueCountLocked();
        if (!_libCulpritRevealed && (Room.Round >= 8 || completedClues >= 4))
        {
            await TriggerLibrary82016TrueCulpritRevealLockedAsync(completedClues);
            if (await CheckVictoryLockedAsync()) return true;
        }
        else if (_libCulpritRevealed && completedClues > _libBossAppliedClueWeakens)
        {
            // 官服实锤：真凶揭露后若后续回合继续完成新线索，在下个轮次开始时按差额追加削弱典狱长
            await ApplyLibrary82016IncrementalBossClueWeakenLockedAsync(completedClues);
            if (await CheckVictoryLockedAsync()) return true;
        }

        // 每轮推进地图进度 +1（并按 4/7/10 刻度触发 32122/32123/32124，满进度判负）
        await AdvanceLibrary82016ProgressLockedAsync(1, "轮次推进");
        return true;
    }

    /// <summary>
    /// 推进 82016 地图进度条，触发区间内地图事件（32122/32123/32124），达到 ProgressLimit 时判负。
    /// 返回本次推进触发的刷怪事件新增怪物总数（未触发刷怪事件时返回 0）。
    /// </summary>
    private async Task<int> AdvanceLibrary82016ProgressLockedAsync(int delta, string reason)
    {
        if (!IsLibrary82016Room || delta <= 0 || Room.State != Room.Types.State.Running) return 0;

        int prev = Room.GameProgress;
        int limit = _pveProgressLimit > 0 ? _pveProgressLimit : 18;
        Room.GameProgress = Math.Min(limit, prev + delta);
        if (Room.GameProgress > Room.GameMaxProgress)
        {
            Room.GameMaxProgress = Room.GameProgress;
        }

        await _sink.SendPushAsync(CmdIds.GameProgressChangeS2C, new GameProgressChangeS2C
        {
            Progress = Room.GameProgress,
            MaxProgress = Room.GameMaxProgress
        });
        Console.WriteLine($"[Lib82016/进度] {reason}: {prev} -> {Room.GameProgress}/{limit} (Max={Room.GameMaxProgress})");

        // 触发区间 (prev, GameProgress] 内的进度事件
        (int EventId, int TriggerAt, bool GlobalBuff)[] schedule =
        {
            (Lib82016EventMutantTeapot, 4, true),
            (Lib82016EventTerrorWatch, 7, false),
            (Lib82016EventMutantWizard, 10, true)
        };

        int spawnedTotal = 0;
        foreach (var (evtId, triggerAt, globalBuff) in schedule)
        {
            if (_triggeredProgressEvents.Contains(evtId)) continue;
            if (triggerAt <= prev || triggerAt > Room.GameProgress) continue;

            _triggeredProgressEvents.Add(evtId);
            spawnedTotal += await ExecuteLibrary82016ProgressEventLockedAsync(evtId, globalBuff);
        }

        // 达到上限立即判负
        if (Room.GameProgress >= limit && !_bossDefeated)
        {
            Console.WriteLine($"[Lib82016/进度] 地图进度已达上限 {Room.GameProgress}/{limit}，挑战失败！");
            await FinishGameLockedAsync(0);
        }

        return spawnedTotal;
    }

    /// <summary>
    /// 回退 82016 地图进度条（例如任务 321130 击倒 3 个看守完成时进度 -1，GameMaxProgress 保持不变）。
    /// </summary>
    private async Task RegressLibrary82016ProgressLockedAsync(int delta, string reason)
    {
        if (!IsLibrary82016Room || delta <= 0 || Room.State != Room.Types.State.Running) return;
        int prev = Room.GameProgress;
        Room.GameProgress = Math.Max(0, prev - delta);
        await _sink.SendPushAsync(CmdIds.GameProgressChangeS2C, new GameProgressChangeS2C
        {
            Progress = Room.GameProgress,
            MaxProgress = Room.GameMaxProgress
        });
        Console.WriteLine($"[Lib82016/进度] {reason}: {prev} -> {Room.GameProgress} (Max={Room.GameMaxProgress})");
    }

    private async Task<int> ExecuteLibrary82016ProgressEventLockedAsync(int eventId, bool applyGlobalMonsterBuff)
    {
        Console.WriteLine($"[Lib82016/事件] 触发进度事件 MapEvent={eventId} (GlobalBuff={applyGlobalMonsterBuff})");
        await _sink.SendPushAsync(CmdIds.MapEventS2C, new MapEventS2C { EventId = eventId });

        // 先按官服定点刷出本波怪物（先应用已有的全局攻防，再统一叠加本次全局攻防，避免新怪重复加两次）
        var spawnedNow = new List<Player>();
        foreach (var (monId, preferredNode) in GetLibraryEventFixedSpawns(eventId))
        {
            int nodeId = ResolveLibrarySpawnNodeLocked(preferredNode);
            var mon = CreateMonsterActor(monId, nodeId);
            if (mon == null) continue;

            InitLibrary82016MonsterSpawnStateLocked(mon, applyGlobalBonus: true);
            Room.Monsters.Add(mon);
            spawnedNow.Add(mon);
            await _sink.SendPushAsync(CmdIds.MonsterRefreshS2C, new MonsterRefreshS2C { Monster = mon });
            Console.WriteLine($"[Lib82016/事件{eventId}] 刷怪 {mon.Nick}(Cfg={mon.Hero.HeroId}, HP={mon.Hero.Hp}, ATK={mon.Hero.Attack}, DEF={mon.Hero.Defense}) @ 格子 {nodeId}");
        }

        // 若为 32122 / 32124，全局所有存活怪物 ATK+1, DEF+1 并更新 Room.MonsterAtkAdd / MonsterDefAdd
        if (applyGlobalMonsterBuff)
        {
            Room.MonsterAtkAdd += 1;
            Room.MonsterDefAdd += 1;
            var buffEffects = new List<HeroAttrEffect>();
            foreach (var m in Room.Monsters.Where(x => x.Hero != null && x.Hero.Hp > 0))
            {
                m.Hero.Attack += 1;
                m.Hero.Defense += 1;
                buffEffects.Add(new HeroAttrEffect { PlayerId = m.Id, Atk = new HeroAtkChangeS2C { PlayerId = m.Id, CurrAtk = m.Hero.Attack } });
                buffEffects.Add(new HeroAttrEffect { PlayerId = m.Id, Def = new HeroDefChangeS2C { PlayerId = m.Id, CurrDef = m.Hero.Defense } });
            }
            if (buffEffects.Count > 0)
            {
                await PushHeroAttrsLockedAsync(0, CauseOrigin.Types.source.MapEvent, eventId, buffEffects);
            }
            Console.WriteLine($"[Lib82016/事件{eventId}] 全场怪物强化 ATK+1, DEF+1 (累计 +{Room.MonsterAtkAdd}/+{Room.MonsterDefAdd})");
        }

        await _sink.SendPushAsync(CmdIds.DelayProgressMapEventS2C, new DelayProgressMapEventS2C());
        return spawnedNow.Count;
    }

    /// <summary>
    /// 触发【真凶揭露】（收集 >= 4 条线索或轮次达到 8 时的轮次开始）：
    /// 1) 场上存活角色中【罪证】层数最高者（并列全获）获得 Buff 10671302【真凶】：ATK+2, Move+2, UseCardMax+1, 受伤+2；
    /// 2) 典狱长永久 MaxHp +220(d0/1)/+256(d2/3) 且等量回血、ATK+3、DEF+(10 - 2*线索数)、AddMove+(5 - 线索数)，
    ///    并按当前已完成线索数逐条受到 20 点伤害(DamageType=8)；
    /// 3) 更新 10671301 Progress=1，挂载 10671303，典狱长切换主动技为 106702【全员有罪】且此后可被真正击倒判胜。
    /// </summary>
    private async Task TriggerLibrary82016TrueCulpritRevealLockedAsync(int completedClues)
    {
        _libCulpritRevealed = true;
        int diff = Math.Clamp(Room.Difficulty, 0, 3);
        int revealSkillId = diff >= 2 ? Lib82016SkillWardenRevealHigh : Lib82016SkillWardenRevealLow;
        int hpGain = diff >= 2 ? 256 : 220;

        var warden = Room.Monsters.FirstOrDefault(m => m.Hero != null && m.Hero.HeroId == Lib82016MonsterWarden && m.Hero.Hp > 0);
        var revealBuff = warden?.Hero.Buffs.Values.FirstOrDefault(b => b.BuffId == Lib82016BuffWardenReveal);
        long causeId = revealBuff?.UniqueId ?? revealSkillId;

        // 1. 选出存活玩家中拥有【罪证】且层数最高者（并列全部获得【真凶】10671302；无人有罪证时不挂）
        var alivePlayers = Room.Players.Where(p => p.Hero != null && p.Hero.Hp > 0).ToList();
        if (alivePlayers.Count > 0)
        {
            int maxCrime = alivePlayers.Max(GetActorCrimeStacksLocked);
            var culprits = maxCrime > 0
                ? alivePlayers.Where(p => GetActorCrimeStacksLocked(p) == maxCrime).ToList()
                : new List<Player>();
            foreach (var p in culprits)
            {
                if (!_libTrueCulpritPlayerIds.Add(p.Id)) continue;
                var h = p.Hero;
                h.Attack += 2;
                h.UseCardMaxNum = GetPlayerUseCardMaxNum(p);
                var cBuff = CreateBuff(Lib82016BuffTrueCulprit, 0, 0, buff_source.Types.source.Skill, revealSkillId);
                cBuff.Priority = 100;
                cBuff.Chain.Add(new buff_source { S = buff_source.Types.source.Skill, Id = revealSkillId });
                h.Buffs[cBuff.UniqueId] = cBuff;

                int moveNow = GetEffectiveMoveBonusLocked(p);
                var pEffects = new List<HeroAttrEffect>
                {
                    new()
                    {
                        PlayerId = p.Id,
                        Buff = new HeroBuffChangeS2C { PlayerId = p.Id, Buff = cBuff.Clone(), Op = HeroBuffChangeS2C.Types.Oper.Insert }
                    },
                    new() { PlayerId = p.Id, Atk = new HeroAtkChangeS2C { PlayerId = p.Id, CurrAtk = h.Attack } },
                    new()
                    {
                        PlayerId = p.Id,
                        AddMove = new HeroAddMoveChangeS2C
                        {
                            PlayerId = p.Id,
                            CurrAddMove = Math.Max(0, moveNow),
                            CurrDecMove = Math.Max(0, -moveNow)
                        }
                    },
                    new()
                    {
                        PlayerId = p.Id,
                        UseCardNum = new HeroUseCardNumChangeS2C
                        {
                            PlayerId = p.Id,
                            UseCardNum = _turnCardUsedCount.GetValueOrDefault(p.Id),
                            UseCardMaxNum = h.UseCardMaxNum
                        }
                    }
                };
                await PushHeroAttrsLockedAsync(p.Id, CauseOrigin.Types.source.HeroBuff, causeId, pEffects);
                Console.WriteLine($"[Lib82016/真凶揭露] {p.Nick} (罪证={maxCrime}) 成为【真凶】(10671302): ATK+2, Move+2, UseCardMax+1, 受伤+2");
            }
        }

        // 2. 典狱长本体觉醒变身 + 按已完成线索数结算削弱
        if (warden?.Hero != null)
        {
            var wh = warden.Hero;
            var wEffects = new List<HeroAttrEffect>();

            if (revealBuff != null)
            {
                revealBuff.Progress = 1;
                wEffects.Add(new HeroAttrEffect
                {
                    PlayerId = warden.Id,
                    Buff = new HeroBuffChangeS2C { PlayerId = warden.Id, Buff = revealBuff.Clone(), Op = HeroBuffChangeS2C.Types.Oper.Update }
                });
            }

            var awakenBuff = CreateBuff(Lib82016BuffWardenAwakened, 0, 0, buff_source.Types.source.Skill, revealSkillId);
            awakenBuff.Priority = 100;
            awakenBuff.Chain.Add(new buff_source { S = buff_source.Types.source.Skill, Id = revealSkillId });
            wh.Buffs[awakenBuff.UniqueId] = awakenBuff;
            wEffects.Add(new HeroAttrEffect
            {
                PlayerId = warden.Id,
                Buff = new HeroBuffChangeS2C { PlayerId = warden.Id, Buff = awakenBuff.Clone(), Op = HeroBuffChangeS2C.Types.Oper.Insert }
            });

            // 永久生命上限提升与等量回复
            int oriHp = wh.Hp;
            wh.MaxHp += hpGain;
            wh.Hp += hpGain;
            wEffects.Add(new HeroAttrEffect
            {
                PlayerId = warden.Id,
                Hp = new HeroHpChangeS2C
                {
                    PlayerId = warden.Id,
                    ChangeHp = hpGain,
                    OriHp = oriHp,
                    CurrHp = wh.Hp,
                    RealChangeHp = hpGain,
                    RealHp = wh.Hp,
                    MaxHp = wh.MaxHp,
                    DamageType = 0
                }
            });

            // 攻防移速加成（扣除已完成线索对应的削弱）
            int appliedClues = Math.Clamp(completedClues, 0, 5);
            _libBossAppliedClueWeakens = appliedClues;
            int netDefGain = 10 - (2 * appliedClues);
            _libWardenRevealMoveBonus = Math.Max(0, 5 - appliedClues);

            wh.Attack += 3;
            wh.Defense = Math.Max(0, wh.Defense + netDefGain);

            // 每收集 1 条线索立即对典狱长造成 20 点伤害（DamageType = 8），逐条推 Hp 效果对齐官服演出
            for (int c = 0; c < appliedClues && wh.Hp > 0; c++)
            {
                int before = wh.Hp;
                wh.Hp = Math.Max(0, before - 20);
                int realLoss = before - wh.Hp;
                wEffects.Add(new HeroAttrEffect
                {
                    PlayerId = warden.Id,
                    Hp = new HeroHpChangeS2C
                    {
                        PlayerId = warden.Id,
                        ChangeHp = -20,
                        OriHp = before,
                        CurrHp = wh.Hp,
                        RealChangeHp = -realLoss,
                        RealHp = 0,
                        MaxHp = wh.MaxHp,
                        DamageType = 8
                    }
                });
            }

            wEffects.Add(new HeroAttrEffect { PlayerId = warden.Id, Atk = new HeroAtkChangeS2C { PlayerId = warden.Id, CurrAtk = wh.Attack } });
            wEffects.Add(new HeroAttrEffect { PlayerId = warden.Id, Def = new HeroDefChangeS2C { PlayerId = warden.Id, CurrDef = wh.Defense } });
            wEffects.Add(new HeroAttrEffect
            {
                PlayerId = warden.Id,
                AddMove = new HeroAddMoveChangeS2C
                {
                    PlayerId = warden.Id,
                    CurrAddMove = _libWardenRevealMoveBonus,
                    CurrDecMove = 0
                }
            });

            // 重置典狱长主动技冷却，下回合立即可施放 106702【全员有罪】
            _monsterSkillCd[warden.Id] = 0;

            await PushHeroAttrsLockedAsync(warden.Id, CauseOrigin.Types.source.HeroBuff, causeId, wEffects);
            Console.WriteLine($"[Lib82016/真凶揭露] 典狱长觉醒！线索={appliedClues}, HP={wh.Hp}/{wh.MaxHp}, ATK={wh.Attack}, DEF={wh.Defense}, MoveBonus=+{_libWardenRevealMoveBonus}");

            if (wh.Hp <= 0)
            {
                _bossDefeated = true;
            }
        }
    }

    /// <summary>
    /// 真凶揭露后的后续轮次开始时，若新完成了线索，按差额增量削弱典狱长（每条：20伤 DamageType=8、DEF-2、AddMove-1）。
    /// </summary>
    private async Task ApplyLibrary82016IncrementalBossClueWeakenLockedAsync(int completedClues)
    {
        int delta = completedClues - _libBossAppliedClueWeakens;
        if (delta <= 0) return;
        _libBossAppliedClueWeakens = completedClues;

        var warden = Room.Monsters.FirstOrDefault(m => m.Hero != null && m.Hero.HeroId == Lib82016MonsterWarden && m.Hero.Hp > 0);
        if (warden?.Hero == null) return;

        var wh = warden.Hero;
        var revealBuff = wh.Buffs.Values.FirstOrDefault(b => b.BuffId == Lib82016BuffWardenReveal);
        long causeId = revealBuff?.UniqueId ?? Lib82016SkillWardenRevealLow;
        var effects = new List<HeroAttrEffect>();

        for (int i = 0; i < delta && wh.Hp > 0; i++)
        {
            int before = wh.Hp;
            wh.Hp = Math.Max(0, before - 20);
            int realLoss = before - wh.Hp;
            effects.Add(new HeroAttrEffect
            {
                PlayerId = warden.Id,
                Hp = new HeroHpChangeS2C
                {
                    PlayerId = warden.Id,
                    ChangeHp = -20,
                    OriHp = before,
                    CurrHp = wh.Hp,
                    RealChangeHp = -realLoss,
                    RealHp = 0,
                    MaxHp = wh.MaxHp,
                    DamageType = 8
                }
            });
        }

        wh.Defense = Math.Max(0, wh.Defense - 2 * delta);
        _libWardenRevealMoveBonus = Math.Max(0, _libWardenRevealMoveBonus - delta);

        effects.Add(new HeroAttrEffect { PlayerId = warden.Id, Atk = new HeroAtkChangeS2C { PlayerId = warden.Id, CurrAtk = wh.Attack } });
        effects.Add(new HeroAttrEffect { PlayerId = warden.Id, Def = new HeroDefChangeS2C { PlayerId = warden.Id, CurrDef = wh.Defense } });
        effects.Add(new HeroAttrEffect
        {
            PlayerId = warden.Id,
            AddMove = new HeroAddMoveChangeS2C
            {
                PlayerId = warden.Id,
                CurrAddMove = _libWardenRevealMoveBonus,
                CurrDecMove = 0
            }
        });

        await PushHeroAttrsLockedAsync(warden.Id, CauseOrigin.Types.source.HeroBuff, causeId, effects);
        Console.WriteLine($"[Lib82016/线索削弱] 揭露后新增 {delta} 条线索，典狱长 HP={wh.Hp}/{wh.MaxHp}, DEF={wh.Defense}, MoveBonus=+{_libWardenRevealMoveBonus}");

        if (wh.Hp <= 0)
        {
            _bossDefeated = true;
        }
    }

    // ==================== 3. 线索系统、任务推进与回合末总控 ====================

    private int GetLibrary82016CompletedClueCountLocked()
    {
        if (Room == null) return 0;
        return Room.MapClue.Count(c => c.State == Clue.Types.State.Complete);
    }

    private int GetActorCrimeStacksLocked(Player p)
    {
        if (p?.Hero == null) return 0;
        int mapVal = _actorCrimeStacks.GetValueOrDefault(p.Id, 0);
        return Math.Max(mapVal, p.Hero.CrimeNum);
    }

    /// <summary>
    /// 统一增减角色或怪物的【罪证】层数，同步 _actorCrimeStacks 与 Hero.CrimeNum 字段并推 CrimeNum 变更。
    /// </summary>
    private int ChangeLibraryCrimeStacksLocked(Player p, int delta, List<HeroAttrEffect> effects)
    {
        if (p?.Hero == null || delta == 0) return GetActorCrimeStacksLocked(p);
        // 先确保 _actorCrimeStacks 与 Hero.CrimeNum 对齐，再通过官方 AddCrimeStacksLocked 统一推送
        int current = GetActorCrimeStacksLocked(p);
        _actorCrimeStacks[p.Id] = current;
        int next = AddCrimeStacksLocked(p, delta, effects);
        p.Hero.CrimeNum = next;
        return next;
    }

    private async Task DecrementLibraryClueTargetRealtimeLockedAsync(int clueId, int delta)
    {
        if (!IsLibrary82016Room || delta <= 0) return;
        var clue = Room.MapClue.FirstOrDefault(c => c.ClueId == clueId);
        if (clue == null || clue.State == Clue.Types.State.Complete || clue.Targets.Count == 0) return;

        var t = clue.Targets[0];
        t.TargetNum = Math.Max(0, t.TargetNum - delta);
        // 官服规则：击杀/任务达成时实时推送计数变化（保持 Accept），大回合末统一置 Complete
        await _sink.SendPushAsync(CmdIds.ClueNotifyS2C, new ClueNotifyS2C { Clue = clue });
        Console.WriteLine($"[Lib82016/线索] Clue={clueId} 剩余目标更新 -> {t.TargetNum} (State={clue.State})");
    }

    private async Task DecrementLibraryMissionTargetRealtimeLockedAsync(int monsterCfgId)
    {
        if (!IsLibrary82016Room) return;
        foreach (var mm in Room.MapMissions)
        {
            if (mm.MissionState != MapMission.Types.State.Accept || mm.Targets.Count == 0) continue;
            var t = mm.Targets[0];
            if (t.TargetType == MapMissionTarget.Types.Type.KillMonster && t.TargetId.Contains(monsterCfgId))
            {
                t.TargetNum = Math.Max(0, t.TargetNum - 1);
                await _sink.SendPushAsync(CmdIds.MapMissionNotifyS2C, new MapMissionNotifyS2C { Mission = mm });
                Console.WriteLine($"[Lib82016/任务] Mission={mm.MissionId} 击杀 {monsterCfgId}，剩余={t.TargetNum} (待回合末结算)");
            }
        }
    }

    /// <summary>
    /// 在玩家升星（hero.Lv++）时调用，实时同步 82016 线索 1004（全队累计星级 7）的剩余计数。
    /// </summary>
    private async Task OnLibrary82016PlayerStarUpgradedLockedAsync()
    {
        if (!IsLibrary82016Room) return;
        var clue1004 = Room.MapClue.FirstOrDefault(c => c.ClueId == Lib82016ClueTeamStars);
        if (clue1004 == null || clue1004.State == Clue.Types.State.Complete || clue1004.Targets.Count == 0) return;

        int totalStars = Room.Players.Where(p => p.Hero != null).Sum(p => Math.Max(0, p.Hero.Lv));
        int remain = Math.Max(0, 7 - totalStars);
        if (remain != clue1004.Targets[0].TargetNum)
        {
            clue1004.Targets[0].TargetNum = remain;
            await _sink.SendPushAsync(CmdIds.ClueNotifyS2C, new ClueNotifyS2C { Clue = clue1004 });
            Console.WriteLine($"[Lib82016/线索] 全队累计星级={totalStars}/7，Clue 1004 剩余={remain}");
        }
    }

    /// <summary>
    /// 在全部怪物行动完毕后、进入 BeginNextRoundLockedAsync 之前调用。
    /// 返回 true 表示本回合末有需要人类交互的弹窗（任务筹码 5211 或 3 档线索进化 5413）正在挂起，
    /// 调用方应直接 return，待玩家选择完毕后由本模块自动续接进入下一轮。
    /// </summary>
    private async Task<bool> TryRunLibrary82016RoundEndBeforeNextRoundLockedAsync()
    {
        if (!IsLibrary82016Room || Room.State != Room.Types.State.Running) return false;

        _libRoundEndCluesProcessed = false;
        _libPendingMissionRelicQueue.Clear();
        _libraryRecipients.Clear();

        // 1. 结算所有已达标的地图任务（TargetNum <= 0 -> Complete）
        var completedMissions = new List<(MapMission Mission, int RelicTier)>();
        foreach (var mm in Room.MapMissions)
        {
            if (mm.MissionState != MapMission.Types.State.Accept) continue;
            if (mm.Targets.Count > 0 && mm.Targets.All(t => t.TargetNum <= 0))
            {
                mm.MissionState = MapMission.Types.State.Complete;
                int tier = mm.MissionId switch
                {
                    Lib82016MissionMagicTeapot => 1,
                    Lib82016MissionSinTeapot => 2,
                    Lib82016MissionBandit => 2,
                    Lib82016MissionGuard => 3,
                    _ => 1
                };
                completedMissions.Add((mm, tier));
            }
        }

        foreach (var (mm, tier) in completedMissions)
        {
            await _sink.SendPushAsync(CmdIds.MapMissionNotifyS2C, new MapMissionNotifyS2C { Mission = mm });
            Console.WriteLine($"[Lib82016/任务完成] Mission={mm.MissionId} 完成，奖励全队 Lv{tier} 强化筹码");

            // 推进线索 1003（累计完成 3 个地图任务）
            await DecrementLibraryClueTargetRealtimeLockedAsync(Lib82016ClueCompleteMissions, 1);

            // 任务 321130（击倒 3 个看守）完成时额外将地图进度 -1
            if (mm.MissionId == Lib82016MissionGuard)
            {
                await RegressLibrary82016ProgressLockedAsync(1, "任务321130完成回退进度");
            }

            // Bot 队友立即按对应档位选筹码并应用
            foreach (var bot in Room.Players.Where(p => p.IsBot && p.Hero != null))
            {
                int botPick = PickLibraryMissionRelicForTierLocked(bot, tier);
                if (botPick > 0)
                {
                    await _sink.SendPushAsync(CmdIds.SelectRelicS2C, new SelectRelicS2C
                    {
                        PlayerId = bot.Id,
                        RelicId = botPick,
                        IsReroll = false
                    });
                    await GrantAndApplyRelicLockedAsync(bot, botPick);
                }
            }

            // 人类玩家排入待选任务筹码队列
            if (Room.Players.Any(p => !p.IsBot && p.Hero != null))
            {
                _libPendingMissionRelicQueue.Enqueue((mm.MissionId, tier));
            }
        }

        return await ContinueLibrary82016RoundEndPipelineLockedAsync();
    }

    /// <summary>
    /// 82016 回合末链式状态机：任务筹码逐个选择 -> 线索统一 Complete & 里程碑 -> 5413 进化四选一 -> 看守墓碑复活 -> 下一轮。
    /// 返回 true 表示当前正在等待人类玩家操作；返回 false 表示已完整收尾并准备好进入下一轮。
    /// </summary>
    private async Task<bool> ContinueLibrary82016RoundEndPipelineLockedAsync()
    {
        if (!IsLibrary82016Room || Room.State != Room.Types.State.Running) return false;

        var human = Room.Players.FirstOrDefault(p => !p.IsBot && p.Hero != null);

        // 阶段 1：若有待人类选择的任务筹码奖励，弹出 5211 SelectRelicC2S
        while (_libPendingMissionRelicQueue.Count > 0 && human != null)
        {
            var (missionId, tier) = _libPendingMissionRelicQueue.Peek();
            if (_libraryRecipients.Count == 0)
                foreach (var p in Room.Players.Where(p => !p.IsBot && p.Hero != null)) _libraryRecipients.Enqueue(p.Id);
            var recipient = GetPlayer(_libraryRecipients.Dequeue());
            if (_libraryRecipients.Count == 0) _libPendingMissionRelicQueue.Dequeue();
            if (recipient?.Hero == null) continue;
            var offers = PickLibraryRelicOffersForTierLocked(recipient, 3, tier, excludeIds: null);
            if (offers.Count == 0) continue;
            _libWaitingMissionRelicChoice = true;
            _libCurrentMissionRelicTier = tier;
            _currentRelicOffers = offers;
            await PushLibraryMissionRelicSelectionLockedAsync(recipient, missionId, tier);
            return true;
        }

        // 阶段 2：线索统一 Complete 结算与里程碑奖励（每回合末只执行一次）
        if (!_libRoundEndCluesProcessed)
        {
            _libRoundEndCluesProcessed = true;
            await SettleLibrary82016CluesAtRoundEndLockedAsync();
        }

        // 阶段 3：若触发 3 档线索（50097 -> 50098~50101 进化四选一），挂起等待人类选定
        if (_libMilestone3EvolvePending)
        {
            if (human != null)
            {
                await PromptLibrary82016ClueRelicEvolveLockedAsync(human);
                return true;
            }
            // 纯 Bot 兜底
            await ResolveLibrary82016ClueRelicEvolveForAllLockedAsync(0, Lib82016EvolvedRelicIds[0]);
            _libMilestone3EvolvePending = false;
        }

        // 阶段 4：结算看守 1068 墓碑（Summon 2501 / Buff 250101）倒计时与到期复活
        await TickLibrary82016GuardGravestonesLockedAsync();

        if (await CheckVictoryLockedAsync()) return true;
        return false;
    }

    private async Task SettleLibrary82016CluesAtRoundEndLockedAsync()
    {
        // 先刷新状态型线索 1004（累计 7 星）与 1005（任意角色罪证 >= 4）
        int totalStars = Room.Players.Where(p => p.Hero != null).Sum(p => Math.Max(0, p.Hero.Lv));
        var clue1004 = Room.MapClue.FirstOrDefault(c => c.ClueId == Lib82016ClueTeamStars);
        if (clue1004 != null && clue1004.State == Clue.Types.State.Accept && clue1004.Targets.Count > 0)
        {
            clue1004.Targets[0].TargetNum = Math.Max(0, 7 - totalStars);
        }

        bool anyFourCrime = Room.Players.Any(p => p.Hero != null && GetActorCrimeStacksLocked(p) >= 4);
        var clue1005 = Room.MapClue.FirstOrDefault(c => c.ClueId == Lib82016ClueCrimeFour);
        if (clue1005 != null && clue1005.State == Clue.Types.State.Accept && clue1005.Targets.Count > 0 && anyFourCrime)
        {
            clue1005.Targets[0].TargetNum = 0;
        }

        // 统一将所有 TargetNum <= 0 的线索置为 Complete 并推送 ClueNotifyS2C
        foreach (var clue in Room.MapClue)
        {
            if (clue.State != Clue.Types.State.Accept) continue;
            if (clue.Targets.Count > 0 && clue.Targets.All(t => t.TargetNum <= 0))
            {
                clue.State = Clue.Types.State.Complete;
                Room.ClueNum = GetLibrary82016CompletedClueCountLocked();
                await _sink.SendPushAsync(CmdIds.ClueNotifyS2C, new ClueNotifyS2C { Clue = clue });
                Console.WriteLine($"[Lib82016/线索完成] Clue={clue.ClueId} 达成 Complete！(总已完成={Room.ClueNum}/5)");
            }
        }

        int totalCompleted = GetLibrary82016CompletedClueCountLocked();
        Room.ClueNum = totalCompleted;

        // 里程碑 1：收集 >= 1 条线索 -> 全员自动获得 50097【未解的形态】
        if (totalCompleted >= 1 && !_libMilestone1Granted)
        {
            _libMilestone1Granted = true;
            await GrantLibraryUnsolvedFormToAllLockedAsync();
        }

        // 里程碑 2：收集 >= 2 条线索 -> 看守（1068）不再复活（后续死亡不再埋新墓碑）
        if (totalCompleted >= 2 && !_libMilestone2StopGuardRevive)
        {
            _libMilestone2StopGuardRevive = true;
            Console.WriteLine("[Lib82016/里程碑2] 已收集 >= 2 条线索，看守(1068)今后被击倒将不再复活！");
        }

        // 里程碑 3：收集 >= 3 条线索 -> 触发全员 4 选 1 将 50097 进化为 50098/50099/50100/50101
        if (totalCompleted >= 3 && !_libMilestone3EvolveTriggered)
        {
            _libMilestone3EvolveTriggered = true;
            _libMilestone3EvolvePending = true;
            Console.WriteLine("[Lib82016/里程碑3] 已收集 >= 3 条线索，准备触发 50097 全员 4 选 1 进化！");
        }
    }

    private async Task GrantLibraryUnsolvedFormToAllLockedAsync()
    {
        Console.WriteLine("[Lib82016/里程碑1] 全员自动获得筹码 50097【未解的形态】(移速+1)");
        foreach (var p in Room.Players.Where(x => x.Hero != null))
        {
            var h = p.Hero;
            h.SelectRelics[Lib82016RelicUnsolvedForm] = true;

            await _sink.SendPushAsync(CmdIds.SelectRelicS2C, new SelectRelicS2C
            {
                PlayerId = p.Id,
                RelicId = Lib82016RelicUnsolvedForm,
                IsReroll = false
            });

            var effects = new List<HeroAttrEffect>();
            // 统一交由筹码获取钩子挂载 5009701 并同步移速加成，避免重复 AddMove
            ApplyFullRelicAcquireLocked(p, Lib82016RelicUnsolvedForm, effects);

            await PushHeroAttrsLockedAsync(p.Id, CauseOrigin.Types.source.SelectRelic, Lib82016RelicUnsolvedForm, effects);

            var sync = new SyncRelicsS2C { PlayerId = p.Id };
            foreach (var kv in h.SelectRelics) sync.SelectRelics[kv.Key] = kv.Value;
            await _sink.SendPushAsync(CmdIds.SyncRelicsS2C, sync);
        }
    }

    private async Task PushLibraryMissionRelicSelectionLockedAsync(Player human, int missionId, int tier)
    {
        long sn = NextSn();
        var data = new SelectRelicC2S { Lv = tier, SupLv = 0 };
        data.Relics.AddRange(_currentRelicOffers);
        _pending = new PendingAction { Sn = sn, CmdId = CmdIds.SelectRelicC2S, PlayerId = human.Id, Context = $"Lib82016Mission:{missionId}" };
        Console.WriteLine($"[Lib82016/任务筹码] 为 {human.Nick} 弹出任务 {missionId} Lv{tier} 筹码三选一: [{string.Join(", ", _currentRelicOffers)}]");
        await PushPredictActionLockedAsync(CmdIds.SelectRelicC2S, human.Id, sn, data);
    }

    private int PickLibraryMissionRelicForTierLocked(Player player, int tier)
    {
        var offers = PickLibraryRelicOffersForTierLocked(player, 3, tier, excludeIds: null);
        return ChooseBotRelic(player, offers);
    }

    /// <summary>
    /// 在 HandleSelectRelicAsync 处理完毕（且已完成 GrantAndApplyRelicLockedAsync）后调用。
    /// 若当前处于 82016 回合末任务筹码选择队列（或 5211 回退进化选择），接管后续流程并返回 true，
    /// 避免 HandleSelectRelicAsync 误调用 EndCurrentTurnLockedAsync 破坏怪物回合末衔接！
    /// </summary>
    private async Task<bool> TryHandleLibrary82016PostSelectRelicLockedAsync(Player player, int pickedRelicId)
    {
        if (!IsLibrary82016Room) return false;

        // 兼容回退：如果通过 5211 SelectRelicC2S 完成了 50097 进化选择
        if (_libMilestone3EvolvePending && Lib82016EvolvedRelicIds.Contains(pickedRelicId))
        {
            _libMilestone3EvolvePending = false;
            await ResolveLibrary82016ClueRelicEvolveForAllLockedAsync(player.Id, pickedRelicId);
            bool stillWaiting = await ContinueLibrary82016RoundEndPipelineLockedAsync();
            if (!stillWaiting)
            {
                await BeginNextRoundLockedAsync();
            }
            return true;
        }

        if (!_libWaitingMissionRelicChoice) return false;
        _libWaitingMissionRelicChoice = false;

        bool waitingMore = await ContinueLibrary82016RoundEndPipelineLockedAsync();
        if (!waitingMore)
        {
            await BeginNextRoundLockedAsync();
        }
        return true;
    }

    /// <summary>
    /// 82016 任务筹码三选一重随（IsReroll=true）时保持当前任务筹码档位。
    /// </summary>
    private async Task<bool> TryHandleLibrary82016MissionRelicRerollLockedAsync(Player player, HashSet<int> prevOffers)
    {
        if (!IsLibrary82016Room || !_libWaitingMissionRelicChoice) return false;
        _currentRelicOffers = PickLibraryRelicOffersForTierLocked(player, 3, _libCurrentMissionRelicTier, prevOffers);
        long sn = NextSn();
        var data = new SelectRelicC2S { Lv = _libCurrentMissionRelicTier, SupLv = 0 };
        data.Relics.AddRange(_currentRelicOffers);
        _pending = new PendingAction { Sn = sn, CmdId = CmdIds.SelectRelicC2S, PlayerId = player.Id, Context = "Lib82016MissionReroll" };
        await PushPredictActionLockedAsync(CmdIds.SelectRelicC2S, player.Id, sn, data);
        return true;
    }

    // ==================== 4. 线索 3 档：RelicContend* (5413~5418 / 1124~1125) 全员竞争 4 选 1 进化 ====================

    private async Task PromptLibrary82016ClueRelicEvolveLockedAsync(Player human)
    {
        _libContendSelections.Clear();
        long sn = NextSn();
        var data = new RelicContendC2S();
        data.RelicIds.AddRange(Lib82016EvolvedRelicIds);

        _pending = new PendingAction
        {
            Sn = sn,
            CmdId = CmdIds.RelicContendC2S,
            PlayerId = human.Id,
            Context = "Lib82016ClueEvolve"
        };

        _evolutionReady.Clear();
        foreach (var p in Room.Players.Where(p => !p.IsBot && p.Hero != null))
            await PushPredictActionLockedAsync(CmdIds.RelicContendC2S, p.Id, p == human ? sn : NextSn(), data);
        Console.WriteLine($"[Lib82016/5413] 向 {human.Nick} 推送 RelicContendC2S 进化 4 选 1 (50098/50099/50100/50101), Sn={sn}");

        // 延迟 300ms 让 3 名 Bot 依次预选不同筹码并广播 RelicContendSelectS2C(5416)，让界面实时展示队友意向
        _ = RunDelayedAsync(300, async () =>
        {
            await _gate.WaitAsync();
            try
            {
                if (Room == null || Room.State != Room.Types.State.Running || !_libMilestone3EvolvePending) return;
                var taken = new HashSet<int>(_libContendSelections.Values);
                foreach (var bot in Room.Players.Where(p => p.IsBot && p.Hero != null))
                {
                    if (_libContendSelections.ContainsKey(bot.Id)) continue;
                    int pick = Lib82016EvolvedRelicIds.FirstOrDefault(id => !taken.Contains(id));
                    if (pick == 0) pick = Lib82016EvolvedRelicIds[0];
                    _libContendSelections[bot.Id] = pick;
                    taken.Add(pick);
                    await _sink.SendPushAsync(CmdIds.RelicContendSelectS2C, new RelicContendSelectS2C
                    {
                        PlayerId = bot.Id,
                        RelicId = pick
                    });
                }
            }
            finally { _gate.Release(); }
        });
    }

    /// <summary>
    /// 处理客户端上行 CmdIds.RelicContendSelectC2S (5415)：玩家在竞争面板点选/切换目标进化筹码。
    /// </summary>
    public async Task HandleRelicContendSelectAsync(long upSn, RelicContendSelectC2S req, long playerId)
    {
        await _gate.WaitAsync();
        try
        {
            int relicId = req != null && Lib82016EvolvedRelicIds.Contains(req.RelicId)
                ? req.RelicId
                : Lib82016EvolvedRelicIds[0];

            _libContendSelections[playerId] = relicId;
            await _sink.SendAckAsync(CmdIds.RelicContendSelectS2C, upSn, new RelicContendSelectS2C
            {
                PlayerId = playerId,
                RelicId = relicId
            });

            // 若有 Bot 之前预选了同款筹码，离线单人房自动让该 Bot 礼让换到空位，提升玩家体验
            if (Room != null && _libMilestone3EvolvePending)
            {
                var conflictingBot = Room.Players.FirstOrDefault(p => p.IsBot && p.Id != playerId
                    && _libContendSelections.TryGetValue(p.Id, out int bPick) && bPick == relicId);
                if (conflictingBot != null)
                {
                    var used = new HashSet<int>(_libContendSelections.Values);
                    int alt = Lib82016EvolvedRelicIds.FirstOrDefault(id => !used.Contains(id));
                    if (alt > 0)
                    {
                        _libContendSelections[conflictingBot.Id] = alt;
                        await _sink.SendPushAsync(CmdIds.RelicContendSelectS2C, new RelicContendSelectS2C
                        {
                            PlayerId = conflictingBot.Id,
                            RelicId = alt
                        });
                    }
                }
            }
        }
        finally { _gate.Release(); }
    }

    /// <summary>
    /// 处理客户端上行 CmdIds.RelicContendC2S (5413)：玩家锁定竞争筹码选择，触发全员最终分配与 50097 进化结算。
    /// </summary>
    public async Task HandleRelicContendAsync(long upSn, RelicContendC2S req, long playerId)
    {
        await _gate.WaitAsync();
        try
        {
            await _sink.SendAckAsync(CmdIds.RelicContendS2C, upSn, new RelicContendS2C { PlayerId = playerId });

            if (Room == null || Room.State != Room.Types.State.Running || !_libMilestone3EvolvePending)
            {
                return;
            }

            int chosenRelicId = _libContendSelections.TryGetValue(playerId, out int pre) && Lib82016EvolvedRelicIds.Contains(pre)
                ? pre
                : (req?.RelicIds.FirstOrDefault(id => Lib82016EvolvedRelicIds.Contains(id)) ?? Lib82016EvolvedRelicIds[0]);
            if (!Lib82016EvolvedRelicIds.Contains(chosenRelicId))
            {
                chosenRelicId = Lib82016EvolvedRelicIds[0];
            }

            _libContendSelections[playerId] = chosenRelicId;
            _evolutionReady.Add(playerId);
            var humans = Room.Players.Where(p => !p.IsBot && p.Hero != null).ToArray();
            if (humans.Any(p => !_evolutionReady.Contains(p.Id))) return;
            _libMilestone3EvolvePending = false;
            _pending = null;
            var first = humans.FirstOrDefault()?.Id ?? playerId;
            await ResolveLibrary82016ClueRelicEvolveForAllLockedAsync(first, _libContendSelections[first]);

            bool stillWaiting = await ContinueLibrary82016RoundEndPipelineLockedAsync();
            if (!stillWaiting)
            {
                await BeginNextRoundLockedAsync();
            }
        }
        finally { _gate.Release(); }
    }

    /// <summary>
    /// 处理客户端上行 CmdIds.RelicContendPkEndC2S (5417)：幂等回包 RelicContendPkEndS2C (5418) 结束竞争演出。
    /// </summary>
    public async Task HandleRelicContendPkEndAsync(long upSn, RelicContendPkEndC2S req, long playerId)
    {
        await _gate.WaitAsync();
        try
        {
            await _sink.SendAckAsync(CmdIds.RelicContendPkEndS2C, upSn, new RelicContendPkEndS2C());
        }
        finally { _gate.Release(); }
    }

    /// <summary>
    /// 为全队 4 名玩家互斥分配 50098/50099/50100/50101，并严格按 12.08 官服顺序推送：
    /// 0) RelicContendResultS2C(1125) 公布全员分配结果；
    /// 1) UpdateHeroAttrS2C(Cause: SelectRelic 50097): Delete 5009701 + 刷新 AddMove/Atk/Def；
    /// 2) SelectRelicS2C(PlayerId, newRelicId)；
    /// 3) UpdateHeroAttrS2C(Cause: SelectRelic newRelicId): Insert newBuff + 新筹码即时属性；
    /// 4) SyncRelicsS2C(50097: false, newRelicId: true)。
    /// </summary>
    private async Task ResolveLibrary82016ClueRelicEvolveForAllLockedAsync(long humanPlayerId, int humanRelicId)
    {
        var remaining = new List<int>(Lib82016EvolvedRelicIds);
        var assignments = new Dictionary<long, int>();

        if (humanPlayerId != 0 && remaining.Remove(humanRelicId))
        {
            assignments[humanPlayerId] = humanRelicId;
        }

        // 其余 Bot 优先保留其预选且未冲突的项，否则按顺序分配剩余的进化筹码
        int idx = 0;
        foreach (var p in Room.Players.Where(x => x.Hero != null && !assignments.ContainsKey(x.Id)).OrderBy(x => x.IsBot))
        {
            int pick = 0;
            if (_libContendSelections.TryGetValue(p.Id, out int botPref) && remaining.Remove(botPref))
            {
                pick = botPref;
            }
            else if (remaining.Count > 0)
            {
                pick = remaining[0];
                remaining.RemoveAt(0);
            }
            else
            {
                pick = Lib82016EvolvedRelicIds[idx % Lib82016EvolvedRelicIds.Length];
            }
            assignments[p.Id] = pick;
            idx++;
        }

        // 0. 广播 RelicContendResultS2C (1125) 通知客户端最终分配映射
        var resultMsg = new RelicContendResultS2C();
        foreach (var kv in assignments)
        {
            resultMsg.Assign[kv.Key] = kv.Value;
        }
        await _sink.SendPushAsync(CmdIds.RelicContendResultS2C, resultMsg);

        foreach (var p in Room.Players.Where(x => x.Hero != null && assignments.ContainsKey(x.Id)))
        {
            int newRelicId = assignments[p.Id];
            // 统一交由 NewRelics 进化流程完成：删 5009701 + 置 50097:false + 回退移速 + SelectRelicS2C + 新筹码初始化 + SyncRelicsS2C
            await EvolveUnresolvedFormRelicLockedAsync(p, newRelicId);
        }
    }

    // ==================== 5. 新怪物主动技能、目标筛选、移动与死亡结算 ====================

    /// <summary>
    /// 82016 按行动权重从低到高结算，同权重保留出生顺序。
    /// 供 StartMonsterPhaseLockedAsync 优先调用。
    /// </summary>
    private List<Player> GetLibrary82016MonsterTurnOrderLocked()
    {
        return Room.Monsters
            .Where(m => m.Hero != null && m.Hero.Hp > 0)
            .OrderBy(m => m.Hero.ActionWeight)
            .ThenBy(m => m.Hero.MonsterIndex)
            .ToList();
    }

    /// <summary>
    /// 获取 82016 怪物在移动阶段的额外移速修正（典狱长真凶揭露加速、大盗盗亦有道加速、小偷 6 格无人 +3）。
    /// </summary>
    private int GetLibrary82016MonsterMoveBonusLocked(Player monster, List<Player> alivePlayers)
    {
        if (monster?.Hero == null) return 0;
        return monster.Hero.HeroId switch
        {
            Lib82016MonsterWarden => _libCulpritRevealed ? _libWardenRevealMoveBonus : 0,
            Lib82016MonsterBandit => _libBanditMoveBonus.GetValueOrDefault(monster.Id, 0),
            Lib82016MonsterThief => alivePlayers.All(p => _board.GetDistance(monster.Hero.NodeId, p.Hero.NodeId) > 6) ? 3 : 0,
            _ => 0
        };
    }

    /// <summary>
    /// 在 TryCastMonsterActiveSkillLockedAsync 顶部调用。
    /// 若该怪物属于 82016 新怪物/同图怪物，完整接管其主动技能结算并返回 true。
    /// </summary>
    private async Task<bool> TryCastLibrary82016MonsterActiveSkillLockedAsync(Player monster)
    {
        if (!IsLibrary82016Room || monster?.Hero == null || monster.Hero.Hp <= 0) return false;

        int cfgId = monster.Hero.HeroId;
        var alivePlayers = Room.Players.Where(p => p.Hero != null && p.Hero.Hp > 0).ToList();
        if (alivePlayers.Count == 0) return true;

        switch (cfgId)
        {
            case Lib82016MonsterWarden:
            {
                int cd = _monsterSkillCd.GetValueOrDefault(monster.Id, 0);
                if (cd > 0)
                {
                    _monsterSkillCd[monster.Id] = cd - 1;
                    return true;
                }

                if (!_libCulpritRevealed)
                {
                    // 106701【罪证质疑】（CD=2，第 2 轮起）：给最近存活角色塞 1 张 21025【罪证嫌疑】
                    if (Room.Round < 2) return true;
                    _monsterSkillCd[monster.Id] = Math.Max(0, _configs.Skill.InfoDict[106701].Round - 1);
                    var target = alivePlayers
                        .OrderBy(p => _board.GetDistance(monster.Hero.NodeId, p.Hero.NodeId))
                        .First();
                    target.Hero.Cards.Add(CreateCardInfo(Lib82016CardCrimeSuspect));
                    await PushHeroAttrsLockedAsync(monster.Id, CauseOrigin.Types.source.Skill, Lib82016SkillWardenDoubt, new[]
                    {
                        BuildCardChangeEffect(target.Id, target.Hero)
                    });
                    Console.WriteLine($"[Lib82016/106701] 典狱长对 {target.Nick} 施放【罪证质疑】，塞入 1 张 21025【罪证嫌疑】");
                }
                else
                {
                    // 106702【全员有罪】（CD=3，真凶揭露后）：全员存活角色获得 +1 层【罪证】
                    _monsterSkillCd[monster.Id] = Math.Max(0, _configs.Skill.InfoDict[106702].Round - 1);
                    var effects = new List<HeroAttrEffect>();
                    foreach (var p in alivePlayers)
                    {
                        ChangeLibraryCrimeStacksLocked(p, 1, effects);
                    }
                    if (effects.Count > 0)
                    {
                        await PushHeroAttrsLockedAsync(monster.Id, CauseOrigin.Types.source.Skill, Lib82016SkillWardenAllGuilty, effects);
                    }
                    Console.WriteLine($"[Lib82016/106702] 典狱长施放【全员有罪】，全体 {alivePlayers.Count} 名存活角色罪证 +1");
                }
                return true;
            }

            case Lib82016MonsterBandit:
            {
                // 107001【探囊妙手】（CD=3）：6 格内星币最高存活角色夺取 4 星币
                int cd = _monsterSkillCd.GetValueOrDefault(monster.Id, 0);
                if (cd > 0)
                {
                    _monsterSkillCd[monster.Id] = cd - 1;
                    return true;
                }
                var target = alivePlayers
                    .Where(p => _board.GetDistance(monster.Hero.NodeId, p.Hero.NodeId) <= 6 && p.Hero.Gold > 0)
                    .OrderByDescending(p => p.Hero.Gold)
                    .FirstOrDefault();
                if (target == null) return true;

                _monsterSkillCd[monster.Id] = Math.Max(0, _configs.Skill.InfoDict[107001].Round - 1);
                var effects = new List<HeroAttrEffect>();
                ApplyBanditStealGoldLocked(monster, target, 4, effects);
                if (effects.Count > 0)
                {
                    await PushHeroAttrsLockedAsync(monster.Id, CauseOrigin.Types.source.Skill, Lib82016SkillBanditSteal, effects);
                }
                Console.WriteLine($"[Lib82016/107001] 大盗施放【探囊妙手】向 {target.Nick} 夺取星币 (累计赃款={_libBanditStolenGold.GetValueOrDefault(monster.Id)})");
                return true;
            }

            case Lib82016MonsterTrendyWizard:
            {
                // 107601【暗影飞弹】（CD=1）：6 格外生命值最高的存活角色受到 max(1, 6 - 罪证) 伤害
                int cd = _monsterSkillCd.GetValueOrDefault(monster.Id, 0);
                if (cd > 0)
                {
                    _monsterSkillCd[monster.Id] = cd - 1;
                    return true;
                }
                var target = alivePlayers
                    .Where(p => _board.GetDistance(monster.Hero.NodeId, p.Hero.NodeId) > 6)
                    .OrderByDescending(p => p.Hero.Hp)
                    .FirstOrDefault();
                if (target == null) return true;

                _monsterSkillCd[monster.Id] = Math.Max(0, _configs.Skill.InfoDict[107601].Round - 1);
                int crime = GetActorCrimeStacksLocked(target);
                int rawDmg = Math.Max(1, 6 - crime);
                await ApplyLibraryMonsterSkillDamageLockedAsync(monster, target, rawDmg, Lib82016SkillTrendyMissile, damageType: 1);
                Console.WriteLine($"[Lib82016/107601] 潮流巫师施放【暗影飞弹】攻击 6 格外 {target.Nick} (罪证={crime}, 原始伤害={rawDmg})");
                return true;
            }

            case Lib82016MonsterJellyWizard:
            {
                // 102201【果冻飞弹】（CD=1）：5 格外生命值最高的存活角色受到 3 点伤害
                int cd = _monsterSkillCd.GetValueOrDefault(monster.Id, 0);
                if (cd > 0)
                {
                    _monsterSkillCd[monster.Id] = cd - 1;
                    return true;
                }
                var target = alivePlayers
                    .Where(p => _board.GetDistance(monster.Hero.NodeId, p.Hero.NodeId) > 5)
                    .OrderByDescending(p => p.Hero.Hp)
                    .FirstOrDefault();
                if (target == null) return true;

                _monsterSkillCd[monster.Id] = Math.Max(0, _configs.Skill.InfoDict[102201].Round - 1);
                await ApplyLibraryMonsterSkillDamageLockedAsync(monster, target, 3, Lib82016SkillJellyMissile, damageType: 1);
                Console.WriteLine($"[Lib82016/102201] 果冻巫师施放【果冻飞弹】攻击 5 格外 {target.Nick} (原始伤害=3)");
                return true;
            }

            case Lib82016MonsterGuard:
            case Lib82016MonsterSinTeapot:
            case Lib82016MonsterMagicTeapot:
            case Lib82016MonsterMutantTeapot:
            case Lib82016MonsterThief:
                // 这些怪物无主动技能，拦截避免落入旧版通用兜底
                return true;

            default:
                return false;
        }
    }

    private async Task ApplyLibraryMonsterSkillDamageLockedAsync(Player monster, Player victim, int rawDmg, int skillId, int damageType)
    {
        if (victim?.Hero == null || victim.Hero.Hp <= 0 || rawDmg <= 0) return;
        var effects = new List<HeroAttrEffect>();
        int d = ApplyDirectDamageModsLocked(victim, rawDmg, effects);
        if (d <= 0)
        {
            if (effects.Count > 0)
            {
                await PushHeroAttrsLockedAsync(monster.Id, CauseOrigin.Types.source.Skill, skillId, effects);
            }
            return;
        }

        int ori = victim.Hero.Hp;
        victim.Hero.Hp = Math.Max(0, ori - d);
        int realDmg = ori - victim.Hero.Hp;
        effects.Add(new HeroAttrEffect
        {
            PlayerId = victim.Id,
            Hp = new HeroHpChangeS2C
            {
                PlayerId = victim.Id,
                ChangeHp = -realDmg,
                OriHp = ori,
                CurrHp = victim.Hero.Hp,
                RealChangeHp = -realDmg,
                RealHp = victim.Hero.Hp,
                MaxHp = victim.Hero.MaxHp,
                DamageType = damageType,
                Killer = victim.Hero.Hp == 0 ? monster.Id : 0
            }
        });

        if (realDmg > 0)
        {
            OnMonsterDamagedPlayerForHero307Locked(monster, victim, realDmg, effects);
        }

        if (victim.Hero.Hp == 0)
        {
            HandleHeroKilledLocked(monster, victim, effects);
        }
        else if (realDmg > 0)
        {
            TryTriggerDamagedPassiveLocked(victim, effects);
        }

        await PushHeroAttrsLockedAsync(monster.Id, CauseOrigin.Types.source.Skill, skillId, effects);
        await FlushLibrary82016PendingDeathProgressLockedAsync();
        if (Room == null || Room.State != Room.Types.State.Running) return;
    }

    /// <summary>
    /// 在 ExecuteNextMonsterTurnAsync 选定追击目标与逐格移动时调用。
    /// 完整接管 82016 怪物 AI：
    /// - 典狱长未揭露前仅追击且仅主动挑战有【罪证】的角色；
    /// - 看守未挂 10681202 前仅追击且仅主动挑战有【罪证】的角色；
    /// - 大盗(1070) 移动经过角色时触发偷 4 星币并推 HeroSkillMoveEffectS2C（更新 10701102 与移速），不主动发起战斗（仅被动反击）；
    /// - 小偷(1001) 移动经过角色时偷 4 星币但不发起战斗。
    /// 返回 true 表示本模块已完成该怪物的本次移动/偷窃/战斗分发（调用方直接 return）。
    /// </summary>
    private async Task<bool> TryExecuteLibrary82016MonsterMoveLockedAsync(Player monster, List<Player> alivePlayers)
    {
        if (!IsLibrary82016Room || monster?.Hero == null || monster.Hero.Hp <= 0) return false;

        int cfgId = monster.Hero.HeroId;
        var mh = monster.Hero;

        // 1. 决定可被该怪物主动挑战的合法目标集
        bool crimeOnly = (cfgId == Lib82016MonsterWarden && !_libCulpritRevealed)
            || (cfgId == Lib82016MonsterGuard && !mh.Buffs.Values.Any(b => b.BuffId == Lib82016BuffGuardUnrestricted));
        bool neverFight = cfgId == Lib82016MonsterThief || cfgId == Lib82016MonsterBandit;

        List<Player> challengeTargets;
        if (neverFight)
        {
            challengeTargets = new List<Player>();
        }
        else if (crimeOnly)
        {
            challengeTargets = alivePlayers.Where(p => GetActorCrimeStacksLocked(p) > 0).ToList();
        }
        else
        {
            challengeTargets = alivePlayers;
        }

        // 追击方向目标：若有可挑战目标则朝最近可挑战目标前进；否则朝最近存活玩家巡逻（不会触发主动战斗）
        var chasePool = challengeTargets.Count > 0 ? challengeTargets : alivePlayers;
        var targetPlayer = chasePool
            .OrderBy(p => _board.GetDistance(mh.NodeId, p.Hero.NodeId))
            .First();

        // 2. 投掷 10 面移动骰 + 移速修正（含典狱长揭露加速 / 大盗赃款加速 / 小偷 6 格无人加速 / 临时修正）
        int baseSteps = Random.Shared.Next(1, 11);
        await ConsumeAbyssSlowAsync(monster);
        int turnMod = _turnMoveBonus.Remove(monster.Id, out int tv) ? tv : 0;
        int passiveMod = GetLibrary82016MonsterMoveBonusLocked(monster, alivePlayers);
        int steps = Math.Max(0, baseSteps + turnMod + passiveMod - RoarPenalty(monster));
        mh.MovePoint = steps;

        var path = new List<int>();
        var moveEffectsByNode = new Dictionary<int, HeroSkillMoveEffect>();
        Player collidedPlayer = null;
        var banditStolenThisMove = new HashSet<long>();

        for (int s = 0; s < steps; s++)
        {
            int nextNode = _board.PickStepToward(mh.NodeId, mh.BackNodeId, targetPlayer.Hero.NodeId);
            if (nextNode == mh.NodeId) break;

            mh.BackNodeId = mh.NodeId;
            mh.NodeId = nextNode;
            await EnterAbyssAsync(monster);
            path.Add(nextNode);

            var cands = _board.GetForwardCandidates(mh.NodeId, mh.BackNodeId);
            mh.FrontNodeIds.Clear();
            mh.FrontNodeIds.AddRange(cands);

            // 大盗(1070) / 小偷(1001) 移动经过角色时触发偷 4 星币（每个角色本轮移动最多偷一次）
            if (cfgId == Lib82016MonsterBandit || cfgId == Lib82016MonsterThief)
            {
                var passedPlayers = alivePlayers.Where(p => p.Hero.NodeId == mh.NodeId && banditStolenThisMove.Add(p.Id)).ToList();
                foreach (var pp in passedPlayers)
                {
                    if (pp.Hero.Gold <= 0) continue;
                    var stealEffects = new List<HeroAttrEffect>();
                    if (cfgId == Lib82016MonsterBandit)
                    {
                        ApplyBanditStealGoldLocked(monster, pp, 4, stealEffects);
                    }
                    else
                    {
                        int stolen = Math.Min(4, pp.Hero.Gold);
                        int pOri = pp.Hero.Gold;
                        int mOri = mh.Gold;
                        pp.Hero.Gold -= stolen;
                        mh.Gold += stolen;
                        stealEffects.Add(new HeroAttrEffect { PlayerId = pp.Id, Gold = new HeroGoldChangeS2C { PlayerId = pp.Id, ChangeGold = -stolen, OriGold = pOri, CurrGold = pp.Hero.Gold } });
                        stealEffects.Add(new HeroAttrEffect { PlayerId = monster.Id, Gold = new HeroGoldChangeS2C { PlayerId = monster.Id, ChangeGold = stolen, OriGold = mOri, CurrGold = mh.Gold } });
                    }

                    if (stealEffects.Count > 0)
                    {
                        var passiveBuff = mh.Buffs.Values.FirstOrDefault(b => b.BuffId == Lib82016BuffBanditPassive);
                        var uMsg = new UpdateHeroAttrS2C
                        {
                            PlayerId = monster.Id,
                            Cause = new CauseOrigin
                            {
                                S = passiveBuff != null ? CauseOrigin.Types.source.HeroBuff : CauseOrigin.Types.source.Skill,
                                Id = passiveBuff != null ? passiveBuff.UniqueId : (cfgId == Lib82016MonsterBandit ? Lib82016SkillBanditPassive : 100111)
                            }
                        };
                        uMsg.EffectDatas.AddRange(stealEffects);

                        if (!moveEffectsByNode.TryGetValue(mh.NodeId, out var wrap))
                        {
                            wrap = new HeroSkillMoveEffect();
                            moveEffectsByNode[mh.NodeId] = wrap;
                        }
                        wrap.Effects.Add(uMsg);
                    }
                }
            }

            // 若遇到可挑战目标，停下并准备发起战斗
            if (challengeTargets.Count > 0)
            {
                var hit = challengeTargets.FirstOrDefault(p => p.Hero.NodeId == mh.NodeId && !IsFloating(p));
                if (hit != null)
                {
                    collidedPlayer = hit;
                    break;
                }
            }
        }

        // 3. 按官方协议顺序推送：ActionStart -> ThrowDice -> HeroSkillMoveEffect(如有) -> MoveS2C
        await _sink.SendPushAsync(CmdIds.ActionStartNotifyS2C, new ActionStartNotifyS2C
        {
            PlayerId = monster.Id,
            IsDie = false,
            IsHospital = false,
            IsStopRound = false
        });

        var dicePush = new ThrowDiceS2C { PlayerId = monster.Id, MovePoint = steps };
        dicePush.Vals.Add(baseSteps);
        await _sink.SendPushAsync(CmdIds.ThrowDiceS2C, dicePush);

        if (moveEffectsByNode.Count > 0)
        {
            var moveEffMsg = new HeroSkillMoveEffectS2C { PlayerId = monster.Id };
            foreach (var kv in moveEffectsByNode)
            {
                moveEffMsg.EffectData[kv.Key] = kv.Value;
            }
            await _sink.SendPushAsync(CmdIds.HeroSkillMoveEffectS2C, moveEffMsg);
        }

        if (path.Count > 0)
        {
            var moveBroadcast = new MoveS2C { PlayerId = monster.Id, End = true };
            moveBroadcast.NodeIds.AddRange(path);
            await _sink.SendPushAsync(CmdIds.MoveS2C, moveBroadcast);
        }

        Console.WriteLine($"[Lib82016/怪物移动] {monster.Nick}(Cfg={cfgId}) 骰={baseSteps}+加成({turnMod + passiveMod})={steps} 步, 仅罪证={crimeOnly}, 遭遇={collidedPlayer?.Nick ?? "无"}");

        if (await ResolveShadowStopLockedAsync(monster)) return true;
        int waitMs = Math.Max(600, path.Count * 360 + 350);
        if (collidedPlayer != null)
        {
            var monRef = monster;
            var plyRef = collidedPlayer;
            _ = RunDelayedAsync(waitMs, async () =>
            {
                await _gate.WaitAsync();
                try
                {
                    if (Room == null || Room.State != Room.Types.State.Running) return;
                    // 怪物主动攻击时默认玩家不可反击（若玩家打出 10014 闪避反击并闪避成功，将在战后靠反击层数触发反击）
                    await StartFightLockedAsync(monRef, plyRef, allowCounter: HasMosesWeakness(monRef, plyRef));
                }
                finally { _gate.Release(); }
            });
        }
        else
        {
            _ = RunDelayedAsync(waitMs, ExecuteNextMonsterTurnAsync);
        }
        return true;
    }

    private void ApplyBanditStealGoldLocked(Player bandit, Player victim, int maxSteal, List<HeroAttrEffect> effects)
    {
        if (bandit?.Hero == null || victim?.Hero == null || victim.Hero.Gold <= 0) return;
        int stolen = Math.Min(maxSteal, victim.Hero.Gold);
        if (stolen <= 0) return;

        int vOri = victim.Hero.Gold;
        int bOri = bandit.Hero.Gold;
        victim.Hero.Gold -= stolen;
        bandit.Hero.Gold += stolen;

        int totalStolen = _libBanditStolenGold.GetValueOrDefault(bandit.Id, 0) + stolen;
        _libBanditStolenGold[bandit.Id] = totalStolen;

        effects.Add(new HeroAttrEffect
        {
            PlayerId = victim.Id,
            Gold = new HeroGoldChangeS2C { PlayerId = victim.Id, ChangeGold = -stolen, OriGold = vOri, CurrGold = victim.Hero.Gold }
        });
        effects.Add(new HeroAttrEffect
        {
            PlayerId = bandit.Id,
            Gold = new HeroGoldChangeS2C { PlayerId = bandit.Id, ChangeGold = stolen, OriGold = bOri, CurrGold = bandit.Hero.Gold }
        });

        var lootBuff = bandit.Hero.Buffs.Values.FirstOrDefault(b => b.BuffId == Lib82016BuffBanditLoot);
        if (lootBuff != null)
        {
            lootBuff.Progress = totalStolen;
            effects.Add(new HeroAttrEffect
            {
                PlayerId = bandit.Id,
                Buff = new HeroBuffChangeS2C { PlayerId = bandit.Id, Buff = lootBuff.Clone(), Op = HeroBuffChangeS2C.Types.Oper.Update }
            });
        }

        int newMoveBonus = totalStolen / 4;
        int oldMoveBonus = _libBanditMoveBonus.GetValueOrDefault(bandit.Id, 0);
        if (newMoveBonus != oldMoveBonus)
        {
            _libBanditMoveBonus[bandit.Id] = newMoveBonus;
            effects.Add(new HeroAttrEffect
            {
                PlayerId = bandit.Id,
                AddMove = new HeroAddMoveChangeS2C
                {
                    PlayerId = bandit.Id,
                    CurrAddMove = newMoveBonus,
                    CurrDecMove = 0
                }
            });
        }
    }

    // ==================== 6. 战斗前/受伤/死亡/击杀联动钩子 ====================

    /// <summary>
    /// 战斗开始前调用（StartFightLockedAsync）：
    /// 1) 重置本场战斗 10014 闪避反击追踪状态；
    /// 2) 罪恶茶壶(1069) 主动挑战角色时吸取目标 1 层【罪证】并实时更新自身攻防；
    /// 3) 返回典狱长(1067) / 看守(1068) 攻击带【罪证】目标时的临时攻击力加成（每层罪证 +1）。
    /// </summary>
    private int OnLibrary82016BattleStartLocked(Player attacker, Player defender, bool isFightBack, List<HeroAttrEffect> preEffects)
    {
        _libBattleDodgePointBonus = 0;
        _libBattle10014UsedCount = 0;

        if (!IsLibrary82016Room || attacker?.Hero == null || defender?.Hero == null) return 0;

        // 罪恶茶壶(1069) 主动挑战时吸取目标 1 层罪证
        if (!isFightBack && IsMonsterActor(attacker) && attacker.Hero.HeroId == Lib82016MonsterSinTeapot && !IsMonsterActor(defender))
        {
            int defCrime = GetActorCrimeStacksLocked(defender);
            if (defCrime > 0)
            {
                ChangeLibraryCrimeStacksLocked(defender, -1, preEffects);
                ChangeLibraryCrimeStacksLocked(attacker, 1, preEffects);
                SyncSinTeapotCrimeStatBonusLocked(attacker, preEffects);
                Console.WriteLine($"[Lib82016/106911] 罪恶茶壶主动挑战吸取 {defender.Nick} 1 层罪证，茶壶当前罪证={GetActorCrimeStacksLocked(attacker)}");
            }
        }

        // 典狱长(1067) / 看守(1068) 攻击时：目标每有 1 层【罪证】，本次攻击力 +1
        if (IsMonsterActor(attacker) && !IsMonsterActor(defender)
            && (attacker.Hero.HeroId == Lib82016MonsterWarden || attacker.Hero.HeroId == Lib82016MonsterGuard))
        {
            int targetCrime = GetActorCrimeStacksLocked(defender);
            if (targetCrime > 0)
            {
                Console.WriteLine($"[Lib82016/罪人审判] {attacker.Nick} 攻击 {defender.Nick}(罪证={targetCrime})，本次攻击力 +{targetCrime}");
                return targetCrime;
            }
        }

        return 0;
    }

    private void SyncSinTeapotCrimeStatBonusLocked(Player sinTeapot, List<HeroAttrEffect> effects)
    {
        if (sinTeapot?.Hero == null || sinTeapot.Hero.HeroId != Lib82016MonsterSinTeapot) return;
        int curCrime = GetActorCrimeStacksLocked(sinTeapot);
        int applied = _libSinTeapotCrimeBonus.GetValueOrDefault(sinTeapot.Id, 0);
        int delta = curCrime - applied;
        if (delta == 0) return;

        _libSinTeapotCrimeBonus[sinTeapot.Id] = curCrime;
        sinTeapot.Hero.Attack = Math.Max(0, sinTeapot.Hero.Attack + delta);
        sinTeapot.Hero.Defense = Math.Max(0, sinTeapot.Hero.Defense + delta);
        effects.Add(new HeroAttrEffect { PlayerId = sinTeapot.Id, Atk = new HeroAtkChangeS2C { PlayerId = sinTeapot.Id, CurrAtk = sinTeapot.Hero.Attack } });
        effects.Add(new HeroAttrEffect { PlayerId = sinTeapot.Id, Def = new HeroDefChangeS2C { PlayerId = sinTeapot.Id, CurrDef = sinTeapot.Hero.Defense } });
    }

    /// <summary>
    /// 在 ApplyDirectDamageModsLocked 伤害计算中调用：
    /// 若目标持有【真凶】Buff(10671302)，所有来源伤害 +2。
    /// </summary>
    private int ApplyLibrary82016TrueCulpritDamageModLocked(Player target, int damage)
    {
        if (damage <= 0 || target?.Hero == null) return damage;
        if (IsLibrary82016Room && (_libTrueCulpritPlayerIds.Contains(target.Id) || target.Hero.Buffs.Values.Any(b => b.BuffId == Lib82016BuffTrueCulprit)))
        {
            return damage + 2;
        }
        return damage;
    }

    /// <summary>
    /// 在任意角色/怪物受到实际伤害（realDmg > 0 且未死亡）时调用：
    /// 看守(1068) 累计受到 >= 5 点伤害后获得 Buff 10681202，解除罪证限制改为追击并挑战所有角色。
    /// </summary>
    private void OnLibrary82016ActorDamagedLocked(Player victim, int realDmg, List<HeroAttrEffect> effects)
    {
        if (!IsLibrary82016Room || victim?.Hero == null || realDmg <= 0 || victim.Hero.Hp <= 0) return;
        if (!IsMonsterActor(victim) || victim.Hero.HeroId != Lib82016MonsterGuard) return;

        if (victim.Hero.Buffs.Values.Any(b => b.BuffId == Lib82016BuffGuardUnrestricted)) return;

        int total = _libGuardDamageTaken.GetValueOrDefault(victim.Id, 0) + realDmg;
        _libGuardDamageTaken[victim.Id] = total;
        if (total >= 5)
        {
            var buff = CreateBuff(Lib82016BuffGuardUnrestricted, 0, 0, buff_source.Types.source.Skill, Lib82016SkillGuardSearch);
            buff.Priority = 100;
            buff.Chain.Add(new buff_source { S = buff_source.Types.source.Skill, Id = Lib82016SkillGuardSearch });
            victim.Hero.Buffs[buff.UniqueId] = buff;
            effects.Add(new HeroAttrEffect
            {
                PlayerId = victim.Id,
                Buff = new HeroBuffChangeS2C { PlayerId = victim.Id, Buff = buff.Clone(), Op = HeroBuffChangeS2C.Types.Oper.Insert }
            });
            Console.WriteLine($"[Lib82016/106812] 看守 {victim.Nick} 累计受伤 {total} (>=5)，挂载 10681202 改为挑战所有角色！");
        }
    }

    /// <summary>
    /// 在 HandleHeroKilledLocked 中玩家角色倒地时调用（同步）：
    /// 1) 失去 1 层【罪证】；
    /// 2) 清除并平账 2103201【鼓舞】临时攻击力（全模式通用）；
    /// 3) 82016 模式下记录待推送的玩家阵亡地图进度 +1（随后由 FlushLibrary82016PendingDeathProgressLockedAsync 异步推送）。
    /// </summary>
    private void OnLibrary82016PlayerKilledLocked(Player victim, List<HeroAttrEffect> effects)
    {
        if (victim?.Hero == null || IsMonsterActor(victim)) return;

        // 全模式通用：倒地清除 2103201【鼓舞】(IsDeathClear = true) 并平账归还攻击力
        ClearInspireBuffsOnDeathLocked(victim, effects);

        if (IsPveRoom && HasProgressClock && !HasRelic(victim, 50063))
            _libPendingDeathProgressDelta++;
        if (!IsLibrary82016Room) return;

        // 82016 通用规则：角色被击倒后失去 1 层【罪证】
        int curCrime = GetActorCrimeStacksLocked(victim);
        if (curCrime > 0)
        {
            ChangeLibraryCrimeStacksLocked(victim, -1, effects);
            Console.WriteLine($"[Lib82016/罪证] {victim.Nick} 被击倒，失去 1 层罪证 ({curCrime} -> {curCrime - 1})");
        }

        // 82016 地图规则：每有角色阵亡，地图进度 +1
        if (!HasRelic(victim, 50063)) _libPendingDeathProgressDelta++;
    }

    /// <summary>
    /// 将角色倒地累计的 82016 地图进度 +1 异步刷出并触发可能的进度事件/满进度判负。
    /// 返回本次触发刷怪事件新增的怪物数量。
    /// </summary>
    private async Task<int> FlushLibrary82016PendingDeathProgressLockedAsync()
    {
        if (_libPendingDeathProgressDelta <= 0) return 0;
        int delta = _libPendingDeathProgressDelta;
        _libPendingDeathProgressDelta = 0;
        if (!IsLibrary82016Room)
        {
            int before = Room.Monsters.Count;
            await AdvancePveProgressLockedAsync(delta);
            return Room.Monsters.Count - before;
        }
        return await AdvanceLibrary82016ProgressLockedAsync(delta, "玩家阵亡推进进度");
    }

    /// <summary>
    /// 在 OnMonsterKilledInPveLockedAsync 顶部调用。
    /// 若当前为 82016 异变图书馆，完整接管怪物击杀后的所有专属被动、线索推进、任务计数更新与复活处理，返回 true。
    /// </summary>
    private async Task<bool> TryHandleLibrary82016MonsterKilledLockedAsync(Player killer, Player monster)
    {
        if (!IsLibrary82016Room || monster?.Hero == null) return false;

        int cfgId = monster.Hero.HeroId;
        var mh = monster.Hero;
        bool killerIsPlayer = killer?.Hero != null && !IsMonsterActor(killer);
        var postEffects = new List<HeroAttrEffect>();

        // 同步更新击杀类地图任务计数（321100/321110/321120/321130），回合末统一 Complete
        await DecrementLibraryMissionTargetRealtimeLockedAsync(cfgId);

        switch (cfgId)
        {
            case Lib82016MonsterWarden:
            {
                // 击倒典狱长：击杀者 +1 罪证，实时推进线索 1001
                if (killerIsPlayer)
                {
                    ChangeLibraryCrimeStacksLocked(killer, 1, postEffects);
                }
                await DecrementLibraryClueTargetRealtimeLockedAsync(Lib82016ClueKillWarden, 1);

                if (!_libCulpritRevealed)
                {
                    // 106711【无限备用躯体】：未揭露真凶前立即原地满血复活，且 MaxHp/ATK/DEF 永久各 +1！
                    _libWardenReviveCount++;
                    int oriHp = mh.Hp;
                    mh.MaxHp += 1;
                    mh.Hp = mh.MaxHp;
                    mh.Attack += 1;
                    mh.Defense += 1;
                    mh.Gold = Math.Max(6, _configs.Monster?.InfoDict.GetValueOrDefault(cfgId)?.Gold ?? 6);

                    var reviveBuff = mh.Buffs.Values.FirstOrDefault(b => b.BuffId == Lib82016BuffWardenRevive);
                    postEffects.Add(new HeroAttrEffect
                    {
                        PlayerId = monster.Id,
                        Hp = new HeroHpChangeS2C
                        {
                            PlayerId = monster.Id,
                            ChangeHp = mh.Hp - oriHp,
                            OriHp = oriHp,
                            CurrHp = mh.Hp,
                            RealChangeHp = mh.Hp - oriHp,
                            RealHp = mh.Hp,
                            MaxHp = mh.MaxHp
                        }
                    });
                    postEffects.Add(new HeroAttrEffect { PlayerId = monster.Id, Atk = new HeroAtkChangeS2C { PlayerId = monster.Id, CurrAtk = mh.Attack } });
                    postEffects.Add(new HeroAttrEffect { PlayerId = monster.Id, Def = new HeroDefChangeS2C { PlayerId = monster.Id, CurrDef = mh.Defense } });

                    await PushHeroAttrsLockedAsync(monster.Id, CauseOrigin.Types.source.HeroBuff, reviveBuff?.UniqueId ?? Lib82016SkillWardenRevive, postEffects);
                    Console.WriteLine($"[Lib82016/106711] 典狱长一阶段无限复活(第{_libWardenReviveCount}次): HP={mh.Hp}/{mh.MaxHp}, ATK={mh.Attack}, DEF={mh.Defense} (不判胜)");
                    return true;
                }

                // 真凶已揭露：典狱长真正倒下，判胜！
                if (postEffects.Count > 0)
                {
                    await PushHeroAttrsLockedAsync(monster.Id, CauseOrigin.Types.source.Skill, Lib82016SkillWardenRevive, postEffects);
                }
                _bossDefeated = true;
                Console.WriteLine("[Lib82016/胜利] 真凶揭露后典狱长被击倒，本局挑战胜利！");
                return true;
            }

            case Lib82016MonsterGuard:
            {
                // 击倒看守：击杀者 +1 罪证，实时推进线索 1002
                if (killerIsPlayer)
                {
                    ChangeLibraryCrimeStacksLocked(killer, 1, postEffects);
                }
                if (postEffects.Count > 0)
                {
                    await PushHeroAttrsLockedAsync(monster.Id, CauseOrigin.Types.source.Skill, Lib82016SkillGuardUndying, postEffects);
                }
                await DecrementLibraryClueTargetRealtimeLockedAsync(Lib82016ClueKillGuard, 1);

                // 若当前已完成线索数 < 2，埋下 Summon 2501 / Buff 250101 复活墓碑（2 轮后原位复活）
                if (!_libMilestone2StopGuardRevive && GetLibrary82016CompletedClueCountLocked() < 2)
                {
                    int nextReviveCount = _libGuardReviveCounts.GetValueOrDefault(monster.Id, 0) + 1;
                    await PlaceLibraryGuardGravestoneLockedAsync(mh.NodeId, nextReviveCount, mh.MaxHp + 2);
                }
                else
                {
                    Console.WriteLine($"[Lib82016/106811] 已达线索>=2 里程碑，看守 {monster.Nick} 彻底倒下不再生成墓碑");
                }
                return true;
            }

            case Lib82016MonsterSinTeapot:
            {
                // 106912【原罪茶饮】：将自身全部【罪证】转移给击倒者
                int teaCrime = GetActorCrimeStacksLocked(monster);
                if (teaCrime > 0)
                {
                    ChangeLibraryCrimeStacksLocked(monster, -teaCrime, postEffects);
                    if (killerIsPlayer)
                    {
                        ChangeLibraryCrimeStacksLocked(killer, teaCrime, postEffects);
                    }
                    Console.WriteLine($"[Lib82016/106912] 罪恶茶壶倒地，将 {teaCrime} 层罪证全部转移给 {killer?.Nick ?? "无"}");
                }
                if (postEffects.Count > 0)
                {
                    await PushHeroAttrsLockedAsync(monster.Id, CauseOrigin.Types.source.Skill, Lib82016SkillSinTeapotTransfer, postEffects);
                }
                return true;
            }

            case Lib82016MonsterBandit:
            {
                // 107011【盗亦有道】：返还累计偷取的星币给击杀者，若未偷过(0)或 >= 12 额外奖励 6 星币
                int stolen = _libBanditStolenGold.GetValueOrDefault(monster.Id, 0);
                int bonus = (stolen == 0 || stolen >= 12) ? 6 : 0;
                int totalReturn = stolen + bonus;
                if (killerIsPlayer && totalReturn > 0)
                {
                    int kOri = killer.Hero.Gold;
                    killer.Hero.Gold += totalReturn;
                    postEffects.Add(new HeroAttrEffect
                    {
                        PlayerId = killer.Id,
                        Gold = new HeroGoldChangeS2C { PlayerId = killer.Id, ChangeGold = totalReturn, OriGold = kOri, CurrGold = killer.Hero.Gold }
                    });
                    await PushHeroAttrsLockedAsync(monster.Id, CauseOrigin.Types.source.Skill, Lib82016SkillBanditPassive, postEffects);
                    Console.WriteLine($"[Lib82016/107011] 大盗倒地，返还赃款 {stolen} + 赏金 {bonus} = {totalReturn} 星币给 {killer.Nick}");
                }
                return true;
            }

            case Lib82016MonsterMagicTeapot:
            {
                // 102311：击倒回复 2 点生命值
                if (killerIsPlayer && killer.Hero.Hp > 0 && killer.Hero.Hp < killer.Hero.MaxHp)
                {
                    int heal = !IsPveRoom && killer.Hero.HeroId == 110 ? 4 : 2;
                    int ori = killer.Hero.Hp;
                    killer.Hero.Hp = Math.Min(killer.Hero.MaxHp, ori + heal);
                    int real = killer.Hero.Hp - ori;
                    if (real > 0)
                    {
                        postEffects.Add(new HeroAttrEffect
                        {
                            PlayerId = killer.Id,
                            Hp = new HeroHpChangeS2C { PlayerId = killer.Id, ChangeHp = real, OriHp = ori, CurrHp = killer.Hero.Hp, RealChangeHp = real, RealHp = killer.Hero.Hp, MaxHp = killer.Hero.MaxHp }
                        });
                        await PushHeroAttrsLockedAsync(monster.Id, CauseOrigin.Types.source.Skill, 102311, postEffects);
                    }
                }
                return true;
            }

            case Lib82016MonsterMutantTeapot:
            {
                // 102411：击倒抽 1 张牌
                if (killerIsPlayer)
                {
                    int handLimit = _configs.GetHandCardLimit(Room.MapType);
                    if (killer.Hero.Cards.Count < handLimit)
                    {
                        DrawCardsIntoHero(killer.Hero, 1, null);
                        postEffects.Add(BuildCardChangeEffect(killer.Id, killer.Hero));
                        await PushHeroAttrsLockedAsync(monster.Id, CauseOrigin.Types.source.Skill, 102411, postEffects);
                    }
                }
                return true;
            }

            default:
                return true;
        }
    }

    // ==================== 7. 看守 1068 墓碑 Summon 2501 / Buff 250101 ====================

    private async Task PlaceLibraryGuardGravestoneLockedAsync(int nodeId, int reviveCount, int nextMaxHpPreview)
    {
        if (Room == null || _board.GetNode(nodeId) == null) return;
        long uid = Interlocked.Increment(ref _nextBuffUid);

        if (!Room.LandBuffs.TryGetValue(nodeId, out var buffArr))
        {
            buffArr = new BuffArray();
            Room.LandBuffs[nodeId] = buffArr;
        }

        // 严格对齐官服 165000 L2168 字段格式
        var graveBuff = new Buff
        {
            UniqueId = uid,
            BuffId = Lib82016BuffGuardGravestone,
            KeepRound = 2,
            DelayRound = 0,
            UseTime = 0,
            Priority = 300,
            NodeId = nodeId,
            Progress = 0,
            IsSakura = false,
            BuffIndex = ++_landBuffIndexCounter,
            CanRangeDamage = false,
            Source = new buff_source { S = buff_source.Types.source.Summon, Id = Lib82016SummonGuardGravestone }
        };
        graveBuff.Params[10] = reviveCount;
        graveBuff.Params[31] = Lib82016MonsterGuard;
        graveBuff.Params[33] = nextMaxHpPreview;
        graveBuff.Chain.Add(new buff_source { S = buff_source.Types.source.Summon, Id = Lib82016SummonGuardGravestone });
        graveBuff.Chain.Add(new buff_source { S = buff_source.Types.source.Skill, Id = Lib82016SkillGuardUndying });

        buffArr.Buffs[uid] = graveBuff;
        _libGuardGravestones.Add(new Lib82016GravestoneEntry
        {
            BuffUid = uid,
            NodeId = nodeId,
            RemainRounds = 2,
            ReviveCount = reviveCount,
            NextMaxHpPreview = nextMaxHpPreview
        });

        await BroadcastLandBuffNodeLockedAsync(nodeId);
        Console.WriteLine($"[Lib82016/墓碑] 在格子 {nodeId} 生成看守复活墓碑 (Uid={uid}, KeepRound=2, ReviveCount={reviveCount})");
    }

    private async Task TickLibrary82016GuardGravestonesLockedAsync()
    {
        if (_libGuardGravestones.Count == 0) return;

        var toRevive = new List<Lib82016GravestoneEntry>();
        foreach (var g in _libGuardGravestones)
        {
            g.RemainRounds--;
            if (g.RemainRounds <= 0)
            {
                toRevive.Add(g);
            }
            else if (Room.LandBuffs.TryGetValue(g.NodeId, out var arr) && arr.Buffs.TryGetValue(g.BuffUid, out var b))
            {
                b.KeepRound = g.RemainRounds;
                await BroadcastLandBuffNodeLockedAsync(g.NodeId);
            }
        }

        foreach (var g in toRevive)
        {
            _libGuardGravestones.Remove(g);

            // 1. 刷出新看守 1068（严格对齐 182757 L3403~3406 / 190459 L3055~3058 时序）
            var revived = CreateMonsterActor(Lib82016MonsterGuard, g.NodeId);
            if (revived != null)
            {
                _libGuardReviveCounts[revived.Id] = g.ReviveCount;
                InitLibrary82016MonsterSpawnStateLocked(revived, applyGlobalBonus: false);
                Room.Monsters.Add(revived);
                await _sink.SendPushAsync(CmdIds.MonsterRefreshS2C, new MonsterRefreshS2C { Monster = revived });

                // 2. 叠加全局 MonsterAtkAdd/MonsterDefAdd
                if (Room.MonsterAtkAdd > 0 || Room.MonsterDefAdd > 0)
                {
                    revived.Hero.Attack += Room.MonsterAtkAdd;
                    revived.Hero.Defense += Room.MonsterDefAdd;
                    await PushHeroAttrsLockedAsync(revived.Id, CauseOrigin.Types.source.Unknown, 0, new[]
                    {
                        new HeroAttrEffect { PlayerId = revived.Id, Atk = new HeroAtkChangeS2C { PlayerId = revived.Id, CurrAtk = revived.Hero.Attack } },
                        new HeroAttrEffect { PlayerId = revived.Id, Def = new HeroDefChangeS2C { PlayerId = revived.Id, CurrDef = revived.Hero.Defense } }
                    });
                }

                // 3. 墓碑生效：MaxHp 永久 +(2 * ReviveCount) 并挂载 10681202（无视罪证限制）
                int hpBonus = 2 * Math.Max(1, g.ReviveCount);
                int oriHp = revived.Hero.Hp;
                revived.Hero.MaxHp += hpBonus;
                revived.Hero.Hp += hpBonus;

                var unrestrictBuff = CreateBuff(Lib82016BuffGuardUnrestricted, 0, 0, buff_source.Types.source.Skill, Lib82016SkillGuardSearch);
                unrestrictBuff.Priority = 100;
                unrestrictBuff.Chain.Add(new buff_source { S = buff_source.Types.source.Skill, Id = Lib82016SkillGuardSearch });
                revived.Hero.Buffs[unrestrictBuff.UniqueId] = unrestrictBuff;

                await PushHeroAttrsLockedAsync(revived.Id, CauseOrigin.Types.source.LandBuff, g.BuffUid, new[]
                {
                    new HeroAttrEffect
                    {
                        PlayerId = revived.Id,
                        Hp = new HeroHpChangeS2C
                        {
                            PlayerId = revived.Id,
                            ChangeHp = hpBonus,
                            OriHp = oriHp,
                            CurrHp = revived.Hero.Hp,
                            RealChangeHp = hpBonus,
                            RealHp = revived.Hero.Hp,
                            MaxHp = revived.Hero.MaxHp
                        }
                    },
                    new HeroAttrEffect
                    {
                        PlayerId = revived.Id,
                        Buff = new HeroBuffChangeS2C { PlayerId = revived.Id, Buff = unrestrictBuff.Clone(), Op = HeroBuffChangeS2C.Types.Oper.Insert }
                    }
                });

                Console.WriteLine($"[Lib82016/墓碑复活] 看守在格子 {g.NodeId} 复活 (第{g.ReviveCount}次, HP={revived.Hero.Hp}/{revived.Hero.MaxHp}, 携带 10681202)");
            }

            // 4. 清除地块墓碑 Buff 并广播 LandBuffsS2C
            if (Room.LandBuffs.TryGetValue(g.NodeId, out var landArr))
            {
                landArr.Buffs.Remove(g.BuffUid);
            }
            await BroadcastLandBuffNodeLockedAsync(g.NodeId);
        }
    }

    // ==================== 8. 新版属性修正钩子（真凶移速/出牌上限 + 50097 移速） ====================

    /// <summary>
    /// 供 GetEffectiveMoveBonusLocked 累加：
    /// - 持有【真凶】Buff(10671302) 永久移速 +2；
    /// - 持有【未解的形态】(50097) 移速 +1（若 RelicsAndBuffs 尚未包含 50097 时兜底生效）。
    /// </summary>
    private int GetLibrary82016ExtraMoveBonusLocked(Player player)
    {
        if (player?.Hero == null || IsMonsterActor(player)) return 0;
        int bonus = 0;
        if (IsLibrary82016Room && (_libTrueCulpritPlayerIds.Contains(player.Id) || player.Hero.Buffs.Values.Any(b => b.BuffId == Lib82016BuffTrueCulprit)))
        {
            bonus += 2;
        }
        return bonus;
    }

    /// <summary>
    /// 供 GetPlayerUseCardMaxNum 累加：持有【真凶】Buff(10671302) 每回合出牌上限 +1。
    /// </summary>
    private int GetLibrary82016ExtraUseCardMaxLocked(Player player)
    {
        if (player?.Hero == null || IsMonsterActor(player)) return 0;
        if (IsLibrary82016Room && (_libTrueCulpritPlayerIds.Contains(player.Id) || player.Hero.Buffs.Values.Any(b => b.BuffId == Lib82016BuffTrueCulprit)))
        {
            return 1;
        }
        return 0;
    }

    // ==================== 9. 新卡牌结算（10014 / 21032 / 21033 / 21034，全模式通用） ====================

    /// <summary>
    /// 在 ApplyBattleCardEffectLocked 顶部调用：
    /// 拦截并结算 10014【闪避反击】（防御方）：
    /// 不加 Def/MinDef/MaxDef，而是 DodgePoint +2、记录 CardCombatBonus(10014, 2)，并累加本场闪避加成与反击触发计数。
    /// 返回 true 表示已由本函数完成全部出牌扣除与属性更新（调用方直接 return）。
    /// </summary>
    private bool TryApplyLibraryBattleCardLocked(
        Player player,
        BattleRole role,
        bool isAttacker,
        CardInfo cardInfo,
        int cost,
        List<HeroAttrEffect> extraEffects)
    {
        if (cardInfo == null || cardInfo.CardId != Lib82016CardDodgeCounter || isAttacker) return false;

        role.Cost = Math.Max(0, role.Cost - cost);
        role.UseCards.Add(cardInfo.UniqueId);
        role.CardCombatBonus.Add(new cardCombat
        {
            CardId = Lib82016CardDodgeCounter,
            CardBonus = 2
        });

        _libBattleDodgePointBonus += 2;
        _libBattle10014UsedCount += 1;
        role.DodgePoint += 2;

        // 挂一个临时视觉标记 Buff 2000001（战后清理）
        var b = CreateBuff(Lib82016BuffDodgeCounter, 1, _libBattle10014UsedCount, buff_source.Types.source.Card, Lib82016CardDodgeCounter);
        b.Priority = 100;
        b.Chain.Add(new buff_source { S = buff_source.Types.source.Card, Id = Lib82016CardDodgeCounter });
        player.Hero.Buffs[b.UniqueId] = b;
        extraEffects.Add(new HeroAttrEffect
        {
            PlayerId = player.Id,
            Buff = new HeroBuffChangeS2C { PlayerId = player.Id, Buff = b.Clone(), Op = HeroBuffChangeS2C.Types.Oper.Insert }
        });

        player.Hero.Cards.Remove(cardInfo);
        Console.WriteLine($"[Card/10014] {player.Nick} 使用【闪避反击】(Cost={cost})，闪避点数 +2 (本场累计 +{_libBattleDodgePointBonus}, 张数={_libBattle10014UsedCount})");
        return true;
    }

    /// <summary>
    /// 在 ExecuteBattleDefendChoiceAsync 闪避判定处调用：
    /// 结合 10014【闪避反击】提供的 DodgePoint 加成计算是否闪避成功（对齐 12.08 官服录像 162307 L1800 / 190459 L3420/L4232）。
    /// </summary>
    private bool EvaluateLibraryDodgeSuccessLocked(int atkPoint, int defDice)
    {
        int effectiveDodge = defDice + _libBattleDodgePointBonus;
        return atkPoint == 6 ? (effectiveDodge >= 6) : (effectiveDodge > atkPoint);
    }

    /// <summary>
    /// 在 ExecuteBattleDefendChoiceAsync 计算完 needFightBack 后调用：
    /// 若守方使用 10014 且闪避成功（damage == 0），预览层即允许触发反击（让 BattleChoiceS2C.ExistFightBack 提前为 true）。
    /// </summary>
    private bool ShouldEnableCounterFrom10014PreviewLocked(bool dodge, int damage, bool defAlive)
    {
        return dodge && damage == 0 && defAlive && _libBattle10014UsedCount > 0 && _battle != null && !_battle.IsFightBackPhase;
    }

    /// <summary>
    /// 在 FinalizeSingleStrikeAndNextAsync 伤害结算后、判断是否进入反击前调用：
    /// 1) 清理本次战斗的 2000001 Buff；
    /// 2) 若守方使用 10014 且闪避成功，每张获得 +1 层【反击】(CounterNum)，并若需要触发反击则立即消耗 1 层反击置 needFightBack = true！
    /// </summary>
    private void OnLibraryBattleStrikeResolvedLocked(Player curAtk, Player curDef, bool dodgedSuccess, List<HeroAttrEffect> effects, ref bool needFightBack)
    {
        int used10014 = _libBattle10014UsedCount;
        _libBattleDodgePointBonus = 0;
        _libBattle10014UsedCount = 0;

        if (curDef?.Hero != null)
        {
            while (RemoveBuffByIdLocked(curDef, Lib82016BuffDodgeCounter, effects)) { }
        }

        if (used10014 <= 0 || !dodgedSuccess || curDef?.Hero == null || curDef.Hero.Hp <= 0) return;

        // 1. 闪避成功，每张 10014 获得 1 层【反击】
        int curCounters = AddCounterStacksLocked(curDef, used10014, effects);
        curDef.Hero.CounterNum = curCounters;
        Console.WriteLine($"[Card/10014] {curDef.Nick} 闪避成功，获得 {used10014} 层【反击】(当前={curCounters})");

        // 2. 若原本不可反击（如怪物主动攻击），消耗 1 层反击强行触发反击（对齐 162307 L1803~1805）
        if (_battle != null && !_battle.IsFightBackPhase && curAtk?.Hero != null && curAtk.Hero.Hp > 0 && curCounters > 0)
        {
            if (!needFightBack)
            {
                int afterConsume = AddCounterStacksLocked(curDef, -1, effects);
                curDef.Hero.CounterNum = afterConsume;
                needFightBack = true;
                Console.WriteLine($"[Card/10014] {curDef.Nick} 消耗 1 层【反击】发起反击！(剩余={afterConsume})");
            }
        }
    }

    /// <summary>
    /// 在 ResolveEffectCardLockedAsync 的 default / TryApplySpecialEffectCardLocked 之前调用：
    /// 完整结算 12.08 新增的 3 张效果牌：21032【鼓舞】、21033【甜甜圈】、21034【突击挑战】。
    /// 返回 true 表示已处理该卡牌。
    /// </summary>
    private bool TryApplyLibraryEffectCardLocked(
        Player caster,
        Player targetPlayer,
        UseEffectCardC2S req,
        List<HeroAttrEffect> effects,
        Action<Player, int> applyCardHeal,
        Action<Player, int> teleportActorToNode,
        ref bool startQuickFight,
        ref Player quickFightMonster)
    {
        if (caster?.Hero == null || req == null) return false;
        var hero = caster.Hero;

        switch (req.CardId)
        {
            case Lib82016CardInspire: // 21032 鼓舞：指定友方角色，使其 3 格内所有存活友方 ATK+2，挂 2103201 持续 2 回合（倒地清除）
            {
                var center = (targetPlayer?.Hero != null && targetPlayer.Hero.Hp > 0 && !IsMonsterActor(targetPlayer) && targetPlayer.Hero.TeamId == hero.TeamId)
                    ? targetPlayer
                    : caster;

                var allies = Room.Players
                    .Where(p => p.Hero != null && p.Hero.Hp > 0 && p.Hero.TeamId == hero.TeamId
                                && _board.GetDistance(center.Hero.NodeId, p.Hero.NodeId) <= 3)
                    .ToList();
                if (allies.Count == 0 && caster.Hero.Hp > 0) allies.Add(caster);

                foreach (var ally in allies)
                {
                    ally.Hero.Attack += 2;
                    var b = CreateBuff(Lib82016BuffInspire, 2, 0, buff_source.Types.source.Card, Lib82016CardInspire);
                    b.Priority = 100;
                    b.Chain.Add(new buff_source { S = buff_source.Types.source.Card, Id = Lib82016CardInspire });
                    ally.Hero.Buffs[b.UniqueId] = b;

                    if (!_libInspireGrants.TryGetValue(ally.Id, out var list))
                    {
                        list = new List<Lib82016InspireEntry>();
                        _libInspireGrants[ally.Id] = list;
                    }
                    list.Add(new Lib82016InspireEntry { BuffUid = b.UniqueId, GrantedAtk = 2, RemainingRounds = 2 });

                    effects.Add(new HeroAttrEffect { PlayerId = ally.Id, Atk = new HeroAtkChangeS2C { PlayerId = ally.Id, CurrAtk = ally.Hero.Attack } });
                    effects.Add(new HeroAttrEffect
                    {
                        PlayerId = ally.Id,
                        Buff = new HeroBuffChangeS2C { PlayerId = ally.Id, Buff = b.Clone(), Op = HeroBuffChangeS2C.Types.Oper.Insert }
                    });
                }
                Console.WriteLine($"[Card/21032] {caster.Nick} 对 {center.Nick} 使用【鼓舞】，3 格内 {allies.Count} 名友方 ATK+2 (2回合)");
                return true;
            }

            case Lib82016CardDonut: // 21033 甜甜圈：10 格内 1 名友方回复 3 HP，若当前 HP <= 50% MaxHp 则改为回复 5 HP
            {
                var ally = (targetPlayer?.Hero != null && targetPlayer.Hero.Hp > 0 && !IsMonsterActor(targetPlayer)
                            && targetPlayer.Hero.TeamId == hero.TeamId
                            && _board.GetDistance(hero.NodeId, targetPlayer.Hero.NodeId) <= 10)
                    ? targetPlayer
                    : Room.Players
                        .Where(p => p.Hero != null && p.Hero.Hp > 0 && p.Hero.TeamId == hero.TeamId
                                    && _board.GetDistance(hero.NodeId, p.Hero.NodeId) <= 10)
                        .OrderBy(p => (double)p.Hero.Hp / Math.Max(1, p.Hero.MaxHp))
                        .FirstOrDefault() ?? caster;

                int healVal = (ally.Hero.Hp * 2 <= ally.Hero.MaxHp) ? 5 : 3;
                applyCardHeal(ally, healVal);
                Console.WriteLine($"[Card/21033] {caster.Nick} 对 {ally.Nick} 使用【甜甜圈】，回复 {healVal} 点生命值");
                return true;
            }

            case Lib82016CardAssaultChallenge: // 21034 突击挑战：瞬移至 6 格内指定怪物所在格并发起突击战斗
            {
                Player mon = (targetPlayer?.Hero != null && IsMonsterActor(targetPlayer) && targetPlayer.Hero.Hp > 0
                              && _board.GetDistance(hero.NodeId, targetPlayer.Hero.NodeId) <= 6)
                    ? targetPlayer
                    : Room.Monsters
                        .Where(m => m.Hero != null && m.Hero.Hp > 0 && _board.GetDistance(hero.NodeId, m.Hero.NodeId) <= 6)
                        .OrderBy(m => _board.GetDistance(hero.NodeId, m.Hero.NodeId))
                        .FirstOrDefault();

                if (mon != null)
                {
                    teleportActorToNode(caster, mon.Hero.NodeId);
                    startQuickFight = true;
                    quickFightMonster = mon;
                    _libAssaultChallengeReturnToTurnPrompt = !caster.IsBot;
                    Console.WriteLine($"[Card/21034] {caster.Nick} 使用【突击挑战】瞬移至格子 {mon.Hero.NodeId} 突击 {mon.Nick}！");
                }
                else
                {
                    Console.WriteLine($"[Card/21034] {caster.Nick} 使用【突击挑战】，但 6 格内无存活怪物");
                }
                return true;
            }

            default:
                return false;
        }
    }

    /// <summary>
    /// 在 ProcessTurnStartBuffsLockedAsync 中调用（全模式通用）：
    /// 递减玩家身上 2103201【鼓舞】的剩余回合，到期时精准归还攻击力，保持面板完全平账。
    /// </summary>
    private void TickLibraryInspireBuffsOnTurnStartLocked(Player player, List<HeroAttrEffect> effects)
    {
        if (player?.Hero == null || !_libInspireGrants.TryGetValue(player.Id, out var list) || list.Count == 0)
            return;

        int atkRevert = 0;
        for (int i = list.Count - 1; i >= 0; i--)
        {
            var e = list[i];
            e.RemainingRounds--;
            if (e.RemainingRounds <= 0)
            {
                atkRevert += e.GrantedAtk;
                if (player.Hero.Buffs.Remove(e.BuffUid, out var removed))
                {
                    effects.Add(new HeroAttrEffect
                    {
                        PlayerId = player.Id,
                        Buff = new HeroBuffChangeS2C { PlayerId = player.Id, Buff = removed, Op = HeroBuffChangeS2C.Types.Oper.Delete }
                    });
                }
                list.RemoveAt(i);
            }
            else if (player.Hero.Buffs.TryGetValue(e.BuffUid, out var activeBuff))
            {
                activeBuff.KeepRound = e.RemainingRounds;
                effects.Add(new HeroAttrEffect
                {
                    PlayerId = player.Id,
                    Buff = new HeroBuffChangeS2C { PlayerId = player.Id, Buff = activeBuff.Clone(), Op = HeroBuffChangeS2C.Types.Oper.Update }
                });
            }
        }

        if (list.Count == 0) _libInspireGrants.Remove(player.Id);

        if (atkRevert > 0)
        {
            player.Hero.Attack = Math.Max(0, player.Hero.Attack - atkRevert);
            effects.Add(new HeroAttrEffect { PlayerId = player.Id, Atk = new HeroAtkChangeS2C { PlayerId = player.Id, CurrAtk = player.Hero.Attack } });
        }
    }

    private void ClearInspireBuffsOnDeathLocked(Player victim, List<HeroAttrEffect> effects)
    {
        if (victim?.Hero == null || !_libInspireGrants.Remove(victim.Id, out var list) || list.Count == 0)
            return;

        int atkRevert = 0;
        foreach (var e in list)
        {
            atkRevert += e.GrantedAtk;
            if (victim.Hero.Buffs.Remove(e.BuffUid, out var removed))
            {
                effects.Add(new HeroAttrEffect
                {
                    PlayerId = victim.Id,
                    Buff = new HeroBuffChangeS2C { PlayerId = victim.Id, Buff = removed, Op = HeroBuffChangeS2C.Types.Oper.Delete }
                });
            }
        }
        if (atkRevert > 0)
        {
            victim.Hero.Attack = Math.Max(0, victim.Hero.Attack - atkRevert);
            effects.Add(new HeroAttrEffect { PlayerId = victim.Id, Atk = new HeroAtkChangeS2C { PlayerId = victim.Id, CurrAtk = victim.Hero.Attack } });
        }
    }

    /// <summary>
    /// 在 FinalizeSingleStrikeAndNextAsync 战斗结束、准备调用 EndCurrentTurnLockedAsync 前调用：
    /// 若该次战斗是由玩家在出牌阶段使用 21034【突击挑战】触发且玩家仍存活，切回玩家出牌/掷骰阶段而非跳过本回合移动！
    /// 返回 true 表示已接管后续流程。
    /// </summary>
    private async Task<bool> TryResumeAfterAssaultChallengeBattleLockedAsync(Player turnOwner)
    {
        if (!_libAssaultChallengeReturnToTurnPrompt) return false;
        _libAssaultChallengeReturnToTurnPrompt = false;

        if (turnOwner?.Hero == null || turnOwner.Hero.Hp <= 0 || turnOwner.IsBot) return false;
        _skipLandingAfterBattle = false;
        await PromptPostEffectCardNextActionLockedAsync(turnOwner);
        return true;
    }
}
