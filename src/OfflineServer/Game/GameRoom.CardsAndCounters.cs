using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using OfflineServer.Data;
using OfflineServer.Protocol;
using party.model;
using party.protocol;

namespace OfflineServer.Game;

/// <summary>
/// GameRoom 反击牌拦截(5073)、手牌超上限弃牌(5075)、传递炸弹掷骰(5059)、
/// 全部专属/活动/建筑效果牌(20025~21031)与诅咒手牌回合末结算模块。
/// </summary>
public sealed partial class GameRoom
{
    private sealed class PendingQuickCardContext
    {
        public long OriginalCasterId;
        public long CurrentCasterId;
        public long CurrentTargetId;
        public int OriginalCardId;
        public int PrevCardId;
        public UseEffectCardC2S OriginalReq;
        public CardInfo PlayedCard;
        public int OriginalCount;
        public bool ReturnToCasterTurnPrompt;
    }

    private readonly Stack<PendingQuickCardContext> _quickCardStack = new();
    private PendingQuickCardContext _quickCardCtx => _quickCardStack.Count > 0 ? _quickCardStack.Peek() : null;
    private readonly List<Task> _pendingTrapTasks = new();
    private Func<Task> _afterAbandonCallback;
    private readonly HashSet<int> _plantedLandNodeIds = new(); // 本局通过植物建筑牌(21026~21031)实际种植的地块 ID

    private void ResetCardsAndCountersStateLocked()
    {
        _quickCardStack.Clear();
        _pendingTrapTasks.Clear();
        _afterAbandonCallback = null;
        _plantedLandNodeIds.Clear();
    }

    // ==================== 1. 反击/快捷牌拦截系统 (5073 UseQuickCardC2S / 5074) ====================

    /// <summary>
    /// 预判目标是否持有可反制当前效果牌的反制牌（用于提前设置 UseEffectCardS2C.EnterReverse）。
    /// </summary>
    private bool CanTargetCounterCardLocked(Player caster, Player target, int cardId)
    {
        if (caster == null || target == null || target.Id == caster.Id || IsMonsterActor(target))
            return false;
        if (target.Hero == null || target.Hero.Hp <= 0 || _configs.Card == null)
            return false;
        if (!_configs.Card.InfoDict.TryGetValue(cardId, out var cfg) || cfg.CardIds.Count == 0)
            return false;
        return target.Hero.Cards.Any(c => cfg.CardIds.Contains(c.CardId));
    }

    /// <summary>
    /// 在单体敌对效果牌生效前，检查目标是否持有官方 CardIds 指定的反制牌（20003/20015/20017）。
    /// 返回 true 表示进入反制等待流程（原效果暂挂），返回 false 表示无需反制可直接结算。
    /// </summary>
    private async Task<bool> TryInterceptWithQuickCardLockedAsync(
        Player caster,
        Player target,
        UseEffectCardC2S req,
        CardInfo playedCard,
        int originalCount,
        bool returnToCasterTurnPrompt,
        bool alreadySentEnterReverse = false)
    {
        if (!CanTargetCounterCardLocked(caster, target, req.CardId))
            return false;

        var cfg = _configs.Card.InfoDict[req.CardId];
        var counterCards = target.Hero.Cards
            .Where(c => cfg.CardIds.Contains(c.CardId))
            .ToList();

        if (!alreadySentEnterReverse)
        {
            // 广播 UseEffectCardS2C(EnterReverse = true) 通知客户端进入反制堆叠视图
            var usePush = new UseEffectCardS2C
            {
                PlayerId = caster.Id,
                CardId = req.CardId,
                EnterReverse = true
            };
            usePush.TargetIds.Add(target.Id);
            await _sink.SendPushAsync(CmdIds.UseEffectCardS2C, usePush);
        }

        _quickCardStack.Clear();
        _quickCardStack.Push(new PendingQuickCardContext
        {
            OriginalCasterId = caster.Id,
            CurrentCasterId = caster.Id,
            CurrentTargetId = target.Id,
            OriginalCardId = req.CardId,
            PrevCardId = req.CardId,
            OriginalReq = req.Clone(),
            PlayedCard = playedCard,
            OriginalCount = originalCount,
            ReturnToCasterTurnPrompt = returnToCasterTurnPrompt
        });

        if (!target.IsBot)
        {
            long sn = NextSn();
            var qData = new UseQuickCardC2S
            {
                PrevPlayerId = caster.Id,
                PrevCardId = req.CardId,
                PrevTargetId = target.Id
            };
            _pending = new PendingAction { Sn = sn, CmdId = CmdIds.UseQuickCardC2S, PlayerId = target.Id };
            await PushPredictActionLockedAsync(CmdIds.UseQuickCardC2S, target.Id, sn, qData);
            Console.WriteLine($"[QuickCard] 提示 {target.Nick} 使用反制牌拦截 {caster.Nick} 的卡牌 {req.CardId}");
            return true;
        }

        await ResolveQuickCardDecisionLockedAsync(target, ChooseBotCounter(counterCards), upSn: 0);
        return true;
    }

    private static int ChooseBotCounter(List<CardInfo> counterCards)
    {
        if (counterCards.Count == 0 || Random.Shared.Next(100) >= 70) return 0;
        return counterCards.FirstOrDefault(c => c.CardId == 20015)?.CardId
            ?? counterCards.FirstOrDefault(c => c.CardId == 20003)?.CardId
            ?? counterCards[0].CardId;
    }

    public async Task HandleUseQuickCardAsync(long upSn, UseQuickCardC2S req, long playerId)
    {
        await _gate.WaitAsync();
        try
        {
            var actor = GetPlayer(playerId);
            if (_quickCardCtx == null || Room == null || Room.State != Room.Types.State.Running || actor == null)
            {
                await _sink.SendAckAsync(CmdIds.UseQuickCardS2C, upSn, new UseQuickCardS2C { PlayerId = playerId, CardId = 0 });
                return;
            }
            await ResolveQuickCardDecisionLockedAsync(actor, req.CardId, upSn);
        }
        finally { _gate.Release(); }
    }

    private const int MaxQuickCardStackDepth = 16;

    private async Task ResolveQuickCardDecisionLockedAsync(Player responder, int counterCardId, long upSn)
    {
        if (_quickCardStack.Count == 0) return;
        var ctx = _quickCardStack.Peek();

        bool playedCounter = false;
        if (counterCardId > 0)
        {
            bool allowed = _configs.Card != null
                && _configs.Card.InfoDict.TryGetValue(ctx.PrevCardId, out var prevCfg)
                && prevCfg.CardIds.Contains(counterCardId);
            if (allowed)
            {
                var cardInfo = responder.Hero.Cards.FirstOrDefault(c => c.CardId == counterCardId);
                if (cardInfo != null)
                {
                    responder.Hero.Cards.Remove(cardInfo);
                    playedCounter = true;
                }
            }
        }

        long finalTargetId = ctx.CurrentTargetId;
        long nextCasterId = ctx.CurrentCasterId;
        bool canceledCurrent = false;

        if (playedCounter)
        {
            if (counterCardId == 20003) // 保护屏障：无效当前栈顶效果（不可被再次反制）
            {
                canceledCurrent = true;
                finalTargetId = responder.Id;
                Console.WriteLine($"[QuickCard] {responder.Nick} 打出【保护屏障】，无效了卡牌 {ctx.PrevCardId}！");
            }
            else if (counterCardId == 20015) // 以牙还牙：反弹给当前施法者，反制者成为新施法者
            {
                nextCasterId = responder.Id;
                finalTargetId = ctx.CurrentCasterId;
                Console.WriteLine($"[QuickCard] {responder.Nick} 打出【以牙还牙】，将卡牌 {ctx.OriginalCardId} 反弹给 {GetActor(finalTargetId)?.Nick}！");
            }
            else if (counterCardId == 20017) // 错误的目标：随机转移给另一名合法存活敌对角色（排除队友/NotSelect/住院）
            {
                var others = Room.Players
                    .Where(p => p.Id != responder.Id
                        && p.Hero is { Hp: > 0, NotSelect: false }
                        && p.Hero.TeamId != responder.Hero.TeamId
                        && _hospitalSkipTurns.GetValueOrDefault(p.Id) <= 0
                        && (_board.GetNode(p.Hero.NodeId)?.LandType ?? 0) != (int)LandType.Hospital)
                    .ToList();
                if (others.Count > 0)
                {
                    finalTargetId = others[Random.Shared.Next(others.Count)].Id;
                    nextCasterId = responder.Id;
                }
                Console.WriteLine($"[QuickCard] {responder.Nick} 打出【错误的目标】，将卡牌 {ctx.OriginalCardId} 转移给 {GetActor(finalTargetId)?.Nick}！");
            }
        }

        var s2c = new UseQuickCardS2C
        {
            PlayerId = responder.Id,
            CardId = playedCounter ? counterCardId : 0,
            OriginalCardId = ctx.OriginalCardId,
            TargetId = finalTargetId
        };
        if (upSn != 0) await _sink.SendAckAsync(CmdIds.UseQuickCardS2C, upSn, s2c);
        else await _sink.SendPushAsync(CmdIds.UseQuickCardS2C, s2c);

        if (playedCounter)
        {
            await PushHeroAttrsLockedAsync(responder.Id, CauseOrigin.Types.source.Card, counterCardId, new[]
            {
                BuildCardChangeEffect(responder.Id, responder.Hero)
            });
        }

        var originalCaster = GetPlayer(ctx.OriginalCasterId);
        bool returnToPrompt = ctx.ReturnToCasterTurnPrompt;
        var originalReq = ctx.OriginalReq;

        if (playedCounter && counterCardId is 20015 or 20017)
        {
            var nextFrame = new PendingQuickCardContext
            {
                OriginalCasterId = ctx.OriginalCasterId,
                CurrentCasterId = nextCasterId,
                CurrentTargetId = finalTargetId,
                OriginalCardId = ctx.OriginalCardId,
                PrevCardId = counterCardId,
                OriginalReq = originalReq,
                PlayedCard = ctx.PlayedCard,
                OriginalCount = ctx.OriginalCount,
                ReturnToCasterTurnPrompt = returnToPrompt
            };
            _quickCardStack.Push(nextFrame);

            var nextTarget = GetActor(finalTargetId);
            // 若新目标持有可反制当前反制牌（20015/20017）的卡牌，继续压栈询问，支持多层堆叠反制
            if (_quickCardStack.Count < MaxQuickCardStackDepth
                && nextTarget != null
                && nextTarget.Id != responder.Id
                && CanTargetCounterCardLocked(responder, nextTarget, counterCardId))
            {
                var nextCfg = _configs.Card.InfoDict[counterCardId];
                var nextCounters = nextTarget.Hero.Cards.Where(c => nextCfg.CardIds.Contains(c.CardId)).ToList();
                if (!nextTarget.IsBot)
                {
                    long sn = NextSn();
                    var qData = new UseQuickCardC2S
                    {
                        PrevPlayerId = responder.Id,
                        PrevCardId = counterCardId,
                        PrevTargetId = nextTarget.Id
                    };
                    _pending = new PendingAction { Sn = sn, CmdId = CmdIds.UseQuickCardC2S, PlayerId = nextTarget.Id };
                    await PushPredictActionLockedAsync(CmdIds.UseQuickCardC2S, nextTarget.Id, sn, qData);
                    Console.WriteLine($"[QuickCard] 堆叠反制：提示 {nextTarget.Nick} 应对 {responder.Nick} 的卡牌 {counterCardId}");
                    return;
                }
                await ResolveQuickCardDecisionLockedAsync(nextTarget, ChooseBotCounter(nextCounters), upSn: 0);
                return;
            }
        }
        else if (canceledCurrent)
        {
            // 保护屏障抵消当前栈顶帧；若下方还有前一层未被抵消的帧，则回退并直接结算该前一层帧
            _quickCardStack.Pop();
            if (_quickCardStack.Count == 0)
            {
                _pending = null;
                await ResumeCasterAfterQuickCardLockedAsync(originalCaster, returnToPrompt);
                return;
            }
        }

        // 栈顶帧无人继续反制（或被保护屏障回退至前一层），直接结算当前栈顶帧并清空反制栈
        var resolveFrame = _quickCardStack.Pop();
        _quickCardStack.Clear();
        _pending = null;

        var effectiveCaster = GetPlayer(resolveFrame.CurrentCasterId) ?? originalCaster;
        if (effectiveCaster != null)
        {
            var finalReq = resolveFrame.OriginalReq.Clone();
            finalReq.TargetIds.Clear();
            finalReq.TargetIds.Add(resolveFrame.CurrentTargetId);
            await ResolveCardInstanceAsync(effectiveCaster, finalReq, true, false, resolveFrame.PlayedCard,
                effectiveCaster.Id == resolveFrame.OriginalCasterId ? resolveFrame.OriginalCount : null);
        }

        await ResumeCasterAfterQuickCardLockedAsync(originalCaster, returnToPrompt);
    }

    private async Task ResumeCasterAfterQuickCardLockedAsync(Player originalCaster, bool returnToCasterTurnPrompt)
    {
        if (Room != null && Room.State == Room.Types.State.Running && originalCaster != null && returnToCasterTurnPrompt)
        {
            if (!originalCaster.IsBot)
            {
                await PromptPostEffectCardNextActionLockedAsync(originalCaster);
            }
        }
    }

    // ==================== 2. 手牌超上限弃牌系统 (5075 AbandonCardC2S / 5076) ====================

    private void DrawCardsAllowOverflowLocked(Player player, int count, CardType? filterType = null)
    {
        if (player?.Hero == null || count <= 0) return;
        int mapId = Room?.MapId ?? 0;
        int mapType = Room?.MapType ?? 1;
        var pool = _configs.GetPublicDeckCards(mapId, mapType, filterType);
        if (pool.Count == 0) pool = _configs.GetPublicDeckCards(mapId, mapType, null);
        if (pool.Count == 0) return;

        DealFromPublicPool(player.Hero, pool, count, int.MaxValue);
    }

    private void DiscardRandomCard(Player p, List<HeroAttrEffect> effects)
    {
        var card = p.Hero.Cards[Random.Shared.Next(p.Hero.Cards.Count)];
        p.Hero.Cards.Remove(card);
        if (p.Hero.HeroId == 108 && IsCombatCard(card)) AddEdgeGold(p, 1, effects);
    }

    /// <summary>
    /// 检查玩家手牌是否超出模式上限；超出时人类弹 5075 AbandonCard 选牌弃置，Bot 自动弃牌。
    /// 返回 true 表示已挂起等待人类弃牌（调用方应立即 return）。
    /// </summary>
    private Task<bool> TryPromptAbandonCardIfOverflowLockedAsync(Player player, Func<Task> onAfterAbandon = null)
    {
        // 合作中只在持牌人本次行动结束时处理超限，不能打断其他玩家。
        if (IsPveRoom) return Task.FromResult(false);
        return ResolveHandOverflowAsync(player, onAfterAbandon);
    }

    // This affects the receiving hand only. Deck stock, draw count and costs still apply.
    private int DealLimit(int mapType) => IsPveRoom ? int.MaxValue : _configs.GetHandCardLimit(mapType);

    private async Task<bool> ResolveHandOverflowAsync(Player player, Func<Task> onAfterAbandon)
    {
        if (player?.Hero == null || Room == null || Room.State != Room.Types.State.Running)
            return false;
        int limit = _configs.GetHandCardLimit(Room.MapType);
        if (_shopOverflowUntilTurnEnd.Contains(player.Id)) return false;
        int overflow = player.Hero.Cards.Count(c => !c.IsTemp) - limit;
        if (overflow <= 0) return false;

        if (!player.IsBot)
        {
            _afterAbandonCallback = onAfterAbandon;
            long sn = NextSn();
            _pending = new PendingAction { Sn = sn, CmdId = CmdIds.AbandonCardC2S, PlayerId = player.Id };
            await PushPredictActionLockedAsync(CmdIds.AbandonCardC2S, player.Id, sn, new AbandonCardC2S());
            Console.WriteLine($"[AbandonCard] {player.Nick} 手牌 {player.Hero.Cards.Count}/{limit} 超上限，弹出弃牌窗口需弃 {overflow} 张");
            return true;
        }

        // Bot 自动弃掉多余手牌
        var droppedUids = new List<int>();
        int coins = 0;
        foreach (var drop in player.Hero.Cards.Where(c => !c.IsTemp).TakeLast(overflow).Reverse().ToArray())
        {
            player.Hero.Cards.Remove(drop);
            if (player.Hero.HeroId == 108 && IsCombatCard(drop)) coins++;
            droppedUids.Add(drop.UniqueId);
        }
        var push = new AbandonCardS2C { PlayerId = player.Id };
        push.CardUniqueIds.AddRange(droppedUids);
        await _sink.SendPushAsync(CmdIds.AbandonCardS2C, push);
        var effects = new List<HeroAttrEffect> { BuildCardChangeEffect(player.Id, player.Hero) };
        if (coins > 0) AddEdgeGold(player, coins, effects);
        await PushHeroAttrsLockedAsync(player.Id, CauseOrigin.Types.source.Unknown, 0, effects);
        return false;
    }

    public async Task HandleAbandonCardAsync(long upSn, AbandonCardC2S req, long playerId)
    {
        Func<Task> nextAction = null;
        await _gate.WaitAsync();
        try
        {
            var player = GetPlayer(playerId);
            var resp = new AbandonCardS2C { PlayerId = playerId };
            if (Room?.State == Room.Types.State.Running && player?.Hero != null &&
                _pending?.CmdId == CmdIds.AbandonCardC2S && _pending.PlayerId == playerId &&
                (req.Info == null || req.Info.Sn == 0 || req.Info.Sn == _pending.Sn))
            {
                int limit = _configs.GetHandCardLimit(Room.MapType);
                int overflow = Math.Max(0, player.Hero.Cards.Count(c => !c.IsTemp) - limit);
                var discardedBattle = player.Hero.Cards.Where(IsCombatCard).Select(c => c.UniqueId).ToHashSet();
                var uids = new HashSet<int>(req.CardUniqueIds);
                var removed = new List<int>();
                for (int i = player.Hero.Cards.Count - 1; i >= 0 && removed.Count < overflow; i--)
                {
                    if (!player.Hero.Cards[i].IsTemp && uids.Contains(player.Hero.Cards[i].UniqueId))
                    {
                        removed.Add(player.Hero.Cards[i].UniqueId);
                        player.Hero.Cards.RemoveAt(i);
                    }
                }
                // 若仍超上限（如超时传空），自动从末尾补弃到上限
                while (player.Hero.Cards.Count(c => !c.IsTemp) > limit)
                {
                    var last = player.Hero.Cards.Last(c => !c.IsTemp);
                    removed.Add(last.UniqueId);
                    player.Hero.Cards.Remove(last);
                }
                resp.CardUniqueIds.AddRange(removed);
                await _sink.SendAckAsync(CmdIds.AbandonCardS2C, upSn, resp);
                var effects = new List<HeroAttrEffect> { BuildCardChangeEffect(playerId, player.Hero) };
                int coins = removed.Count(discardedBattle.Contains);
                if (player.Hero.HeroId == 108 && coins > 0) AddEdgeGold(player, coins, effects);
                await PushHeroAttrsLockedAsync(playerId, CauseOrigin.Types.source.Unknown, 0, effects);
                Console.WriteLine($"[AbandonCard] {player.Nick} 弃牌完成 ({removed.Count} 张)，当前手牌 {player.Hero.Cards.Count}/{limit}");
                _pending = null;
                nextAction = _afterAbandonCallback;
                _afterAbandonCallback = null;
            }
            else
            {
                await _sink.RetryActionAsync(CmdIds.AbandonCardS2C, upSn, resp);
                return;
            }

            if (nextAction != null)
            {
                await nextAction();
            }
            else
            {
                await EndCurrentTurnLockedAsync();
            }
        }
        finally { _gate.Release(); }
    }

    // ==================== 3. 传递炸弹掷骰 (5059 BombThrowDiceC2S / 5060) ====================

    public async Task HandleBombThrowDiceAsync(long upSn, BombThrowDiceC2S req, long playerId)
    {
        await _gate.WaitAsync();
        try
        {
            var holder = GetPlayer(playerId);
            if (Room?.State != Room.Types.State.Running || holder?.Hero?.Hp is not > 0 ||
                _pending?.CmdId != CmdIds.BombThrowDiceC2S || _pending.PlayerId != playerId ||
                (upSn != 0 && req.Info?.Sn != _pending.Sn) || !HasBomb(holder))
            {
                await _sink.RetryActionAsync(CmdIds.BombThrowDiceS2C, upSn, new BombThrowDiceS2C { PlayerId = playerId });
                return;
            }
            _pending = null;
            int pt = _sink is not OfflineServer.Net.HostedRoom && req.DevPoint is >= 1 and <= 6
                ? req.DevPoint : Random.Shared.Next(1,7);
            await _sink.SendAckAsync(CmdIds.BombThrowDiceS2C,upSn,new BombThrowDiceS2C
                { PlayerId = playerId, Point = pt, IsNext = pt != 1 });
            var effects = new List<HeroAttrEffect>();
            ResolveBomb(holder,pt,effects);
            await PushHeroAttrsLockedAsync(playerId,CauseOrigin.Types.source.BombDie,20021,effects);
            if (await CheckVictoryLockedAsync()) return;
            if (holder.Hero.Hp > 0 && HasBomb(holder)) await PromptAfterTurnEffectsAsync(holder);
            else await BeginTurnActionAfterBombLockedAsync(holder);
        }
        finally { _gate.Release(); }
    }

    // ==================== 4. 23 张专属/活动/建筑效果牌实装 ====================

    /// <summary>
    /// 处理 20025~21031 等专属、活动、诅咒与建筑效果牌。
    /// 返回 true 表示已由本方法完成处理。
    /// </summary>
    private bool TryApplySpecialEffectCardLocked(
        Player caster,
        Player targetPlayer,
        UseEffectCardC2S req,
        CardInfoConfigure cfg,
        List<HeroAttrEffect> effects,
        Action<Player, int> applyDamage,
        Action<Player, int> applyHeal,
        Action<Player, int> teleportToNode,
        Action<Player, int, int, int> applyTimedAtkDef,
        ref bool waitingFollowup,
        ref bool startQuickFight,
        ref Player quickFightMonster)
    {
        var hero = caster.Hero;
        var th = targetPlayer?.Hero;
        int handLimit = DealLimit(Room?.MapType ?? 1);

        switch (SpiritCard(req))
        {
            case 20025: // 雪球攻击：1 点伤害 + 目标移速 -4 持续 1 回合
                if (targetPlayer != null && targetPlayer.Id != caster.Id)
                {
                    applyDamage(targetPlayer, 1);
                    if (th?.Hp > 0 && !HasStatus(targetPlayer,2002501))
                    {
                        _turnMoveBonus[targetPlayer.Id] = _turnMoveBonus.GetValueOrDefault(targetPlayer.Id) - 4;
                        AddTimedCardStatus(targetPlayer,2002501,20025,1,effects);
                        AppendAddMoveSyncEffectLocked(targetPlayer,effects);
                    }
                }
                return true;

            case 20026: // 定向加速：移动速度 +3、自由选向并挂 2002601（持续 1 轮）
                _turnMoveBonus[caster.Id] = _turnMoveBonus.GetValueOrDefault(caster.Id) + 3;
                _supportFreeRoll.Add(caster.Id);
                AddTimedCardStatus(caster, 2002601, 20026, 1, effects);
                AppendAddMoveSyncEffectLocked(caster, effects);
                return true;

            case 20027: // 符卡-福：回复 2 血 + 本回合自身出牌数 +1
                var blessed = th != null && th.TeamId == hero.TeamId ? targetPlayer : caster;
                applyHeal(blessed, 2);
                if (IsPveRoom && hero.HeroId == 123 && blessed.Hero.HeroId == 113)
                    ChangeFocus(blessed, 1, effects);
                GrantExtraCardPlayThisTurnLocked(caster, 1, effects);
                return true;

            case 20028: // 符卡-祸 (PVP)
            case 20029: // 符卡-祸 (PVE)
                if (targetPlayer != null && targetPlayer.Id != caster.Id)
                {
                    applyDamage(targetPlayer, 1);
                }
                return true;

            case 20030: // 活体书页 (PVP)：2 伤害 + 1 层标记
            case 20031: // 活体书页 (PVE)：2 伤害 + 1 层标记，标记 >= 3 时本回合出牌数 +1
                if (targetPlayer != null && targetPlayer.Id != caster.Id)
                {
                    bool grows = hero.HeroId == 121 && req.CardId == 20031 && IsPveRoom;
                    int bonus = grows ? Layers(caster, 1211201) : 0;
                    int marks = targetPlayer.Hero.MarkNum; // 已含前置筹码效果，书页自身的标记不计入本次判定。
                    applyDamage(targetPlayer, 2 + bonus);
                    if (grows) PutHeroStatus(caster, 1211201, 12112, bonus + 1, 0, effects);
                    if (req.CardId == 20031 && marks >= 3)
                    {
                        GrantExtraCardPlayThisTurnLocked(caster, 1, effects);
                    }
                    AddMarkStacksLocked(targetPlayer, 1, effects);
                }
                return true;

            case 20032: // 命运的指引：1~6 自选步数 + 主动技能 CD -1 + 出牌数 +1
                waitingFollowup = true;
                ReduceHeroSkillCdLocked(caster, 1, effects);
                GrantExtraCardPlayThisTurnLocked(caster, 1, effects);
                return true;

            case 20033: // 强化拒止：放置路障并赋予踩中者下次移动 +2
            {
                int targetNode = req.TargetNodeIds.Count > 0 ? req.TargetNodeIds[0] : hero.NodeId;
                if (_board.GetNode(targetNode) != null)
                {
                    PlaceLandTrapLocked(caster, targetNode, summonId: 2101);
                    GrantExtraCardPlayThisTurnLocked(caster, 1, effects);
                }
                return true;
            }

            case 21009: // 高升炮：3 伤害 + 移除目标防护/金鳞并禁反击
                if (targetPlayer != null && targetPlayer.Id != caster.Id)
                {
                    applyDamage(targetPlayer, 3);
                    if (th != null)
                    {
                        WaterCleanse(targetPlayer, effects);
                        if (th.CanCounter)
                        {
                            _waterSuppressed.Add(targetPlayer.Id);
                            _cannonSuppressedCounters.Add(targetPlayer.Id);
                        }
                        if (th.Hp > 0) PutHeroStatus(targetPlayer, 2100901, 21009, 1, 1, effects, buff_source.Types.source.Card);
                        th.CanCounter = false;
                        effects.Add(new HeroAttrEffect { PlayerId = targetPlayer.Id, CanCounter = new HeroCounterChangeS2C { PlayerId = targetPlayer.Id, CanCounter = false } });
                    }
                }
                return true;

            case 21010: // 是他干的：友方受到 1 伤并施加问题学生，自身 +3 星币
                if (targetPlayer != null)
                {
                    applyDamage(targetPlayer, 1);
                    if (targetPlayer.Hero?.Hp > 0)
                        PutHeroStatus(targetPlayer, 2101001, 21010, 1, 0, effects, buff_source.Types.source.Card);
                }
                {
                    int ori = hero.Gold;
                    hero.Gold += 3;
                    effects.Add(new HeroAttrEffect { PlayerId = caster.Id, Gold = new HeroGoldChangeS2C { PlayerId = caster.Id, ChangeGold = 3, OriGold = ori, CurrGold = hero.Gold } });
                }
                return true;

            case 21014: // 支援口香糖：回复 2 血，移除改造，自身本回合出牌数 +1
            {
                var t = targetPlayer ?? caster;
                applyHeal(t, 2);
                RemoveBuffByIdLocked(t, 10009, effects);
                RemoveBuffByIdLocked(t, 102001, effects);
                GrantExtraCardPlayThisTurnLocked(caster, 1, effects);
                return true;
            }

            case 21015: // 能量补充棒：攻击 +3、移速 +2 持续 2 回合
            {
                var t = targetPlayer ?? caster;
                if (!HasModification(t)) return true;
                ApplyModification(t, 2, 21015, effects);
                applyTimedAtkDef(t, +3, 0, 2);
                if (!_candySpeed.TryGetValue(t.Id, out var turns)) _candySpeed[t.Id] = turns = new();
                turns.Add(2);
                AddTimedCardStatus(t, 2101501, 21015, 2, effects);
                AppendAddMoveSyncEffectLocked(t, effects);
                return true;
            }

            case 21016: // 大聪明软糖：目标抽 3 张牌并移除改造
            {
                var t = targetPlayer ?? caster;
                int firstGift = t.Hero.Cards.Count;
                DrawCardsAllowOverflowLocked(t, 3);
                effects.Add(BuildCardChangeEffect(t.Id, t.Hero));
                if (caster.Id != t.Id && caster.Hero.HeroId == HeroIdEma)
                    for (int i = firstGift; i < t.Hero.Cards.Count; i++)
                        OnHero308GrantedCardToOtherLocked(caster, t, t.Hero.Cards[i].CardId, effects);
                RemoveBuffByIdLocked(t, 10009, effects);
                RemoveBuffByIdLocked(t, 102001, effects);
                return true;
            }

            case 21018: // 青魂的攻防修正只用于这一次交战。
                if (targetPlayer != null && IsMonsterActor(targetPlayer) && targetPlayer.Hero.Hp > 0)
                {
                    startQuickFight = true;
                    quickFightMonster = targetPlayer;
                }
                return true;

            case 21019: // 释放赤魂：自身 -1 血，对怪物造成 3 伤害（每移除 1 个诅咒/毒额外打 1 次）
                applyDamage(caster, 1);
                if (targetPlayer != null && targetPlayer.Id != caster.Id)
                {
                    int hits = 1;
                    if (RemoveBuffByIdLocked(caster, 10081102, effects)) hits++;
                    if (RemoveBuffByIdLocked(caster, 10091202, effects)) hits++;
                    for (int i = 0; i < hits; i++) applyDamage(targetPlayer, 3);
                }
                return true;

            case 21020: // 彩羽：传送到目标格并回复 3 血
            {
                foreach (var boss in LivingMonsters(1053))
                {
                    int left = Layers(boss,10531201)-1;
                    if (left>0) PutHeroStatus(boss,10531201,105312,left,0,effects);
                    else RemoveBuffByIdLocked(boss,10531201,effects);
                }

                int dest = req.TargetNodeIds.Count > 0 ? req.TargetNodeIds[0] : hero.NodeId;
                if (_board.GetNode(dest) != null) teleportToNode(caster, dest);
                applyHeal(caster, 3);
                return true;
            }

            case 21021: // 振作起来
                if (targetPlayer?.Hero?.HeroId == 1050)
                    EncourageGardenAlly(targetPlayer,effects);
                return true;

            case 21023: // 吉星高照：出牌数 +8、+888 星币、永久攻击 +8、全体满血
            {
                GrantExtraCardPlayThisTurnLocked(caster, 8, effects);
                int ori = hero.Gold;
                AddSalaryStacksLocked(caster, 88, effects);
                hero.Gold += 888;
                hero.Attack += 8;
                effects.Add(new HeroAttrEffect { PlayerId = caster.Id, Gold = new HeroGoldChangeS2C { PlayerId = caster.Id, ChangeGold = 888, OriGold = ori, CurrGold = hero.Gold } });
                effects.Add(new HeroAttrEffect { PlayerId = caster.Id, Atk = new HeroAtkChangeS2C { PlayerId = caster.Id, CurrAtk = hero.Attack } });
                foreach (var p in Room.Players.Where(x => x.Hero != null && x.Hero.Hp > 0)) applyHeal(p, 88);
                return true;
            }

            case 21024: // 人机交融：目标心智 +1，自身本回合出牌数 +1
                ChangeMindStacksLocked(targetPlayer ?? caster, 1, effects);
                GrantExtraCardPlayThisTurnLocked(caster, 1, effects);
                return true;

            case 21025: // 罪证嫌疑：塞给友方 1 张罪证嫌疑
                if (targetPlayer != null && targetPlayer.Hero != null)
                {
                    targetPlayer.Hero.Cards.Add(CreateCardInfo(21025));
                    effects.Add(BuildCardChangeEffect(targetPlayer.Id, targetPlayer.Hero));
                    if (targetPlayer.Id != caster.Id)
                    {
                        OnHero308GrantedCardToOtherLocked(caster, targetPlayer, 21025, effects);
                    }
                }
                return true;

            case 21026: // 疾行菇 -> 变更为 MoveAgain(12)
            case 21027: // 仙品杨桃 -> 变更为 FillingStation(2)
            case 21028: // 芳香蜜桃，保留原地块
            case 21029: // 招财树 -> 变更为 Pveshop(22)
            case 21030: // 开花仙人球 -> 变更为 MonsterPursuit(21)
            case 21031: // 电流蒲公英，保留原地块
            {
                int targetNodeId = req.TargetNodeIds.Count > 0 ? req.TargetNodeIds[0] : hero.NodeId;
                var targetNode = _board.GetNode(targetNodeId);
                if (targetNode != null)
                {
                    int newLandType = req.CardId switch
                    {
                        21026 => (int)LandType.MoveAgain,
                        21027 => (int)LandType.FillingStation,
                        21028 => targetNode.LandType,
                        21029 => (int)LandType.Pveshop,
                        21030 => (int)LandType.MonsterPursuit,
                        _ => targetNode.LandType
                    };
                    int oldLandType = targetNode.LandType;
                    targetNode.LandType = newLandType;
                    bool newPlant = _plantedLandNodeIds.Add(targetNode.Id);
                    if (newPlant && _plantedLandNodeIds.Count <= 8 && _plantedLandNodeIds.Count % 2 == 0)
                        foreach (var wing in Room.Players.Where(p => HasRelic(p, 50095)))
                            AppendAddMoveSyncEffectLocked(wing, effects);
                    if (oldLandType != newLandType)
                    {
                        effects.Add(new HeroAttrEffect
                        {
                            PlayerId = caster.Id,
                            LandTypeChange = new LandTypeChangeS2C
                            {
                                NodeId = targetNodeId,
                                OldLandType = oldLandType,
                                NewLandType = newLandType
                            }
                        });
                    }
                    SyncPlant(caster, req, targetNodeId, effects);
                    AdvanceNonKillMissionsLocked(MapMissionTarget.Types.Type.BuildBuilding, 1, caster.Id);
                }
                GrantExtraCardPlayThisTurnLocked(caster, 1, effects);
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// 回合结束时结算滞留在手牌中的诅咒卡（20028/20029 符卡-祸、21010 是他干的、21025 罪证嫌疑）。
    /// </summary>
    private async Task ResolveEndOfTurnCurseCardsLockedAsync(Player player)
    {
        if (player?.Hero == null || player.Hero.Hp <= 0) return;
        var h = player.Hero;
        var effects = new List<HeroAttrEffect>();
        var misfortuneCards = new List<int>();
        int curseDmg = 0;
        bool cardsModified = false;

        for (int i = h.Cards.Count - 1; i >= 0; i--)
        {
            int cid = h.Cards[i].CardId;
            if (cid == 20028 || cid == 20029)
            {
                misfortuneCards.Add(cid);
            }
            else if (cid == 21010)
            {
                curseDmg += 1;
            }
            else if (cid == 21025)
            {
                h.Cards.RemoveAt(i);
                cardsModified = true;
                AddCrimeStacksLocked(player, 1, effects);
            }
        }
        misfortuneCards.Reverse();

        // 20028/20029 符卡-祸按张独立结算与推送来源，途中倒地立即中断后续扣血。
        foreach (int cid in misfortuneCards)
        {
            if (h.Hp <= 0) break;
            var cardEffects = new List<HeroAttrEffect>();
            int actualDmg = ApplyDirectDamageModsLocked(player, 1, cardEffects);
            if (actualDmg > 0)
            {
                int ori = h.Hp;
                h.Hp = Math.Max(0, ori - actualDmg);
                cardEffects.Add(new HeroAttrEffect
                {
                    PlayerId = player.Id,
                    Hp = new HeroHpChangeS2C { PlayerId = player.Id, ChangeHp = IsPveRoom ? -actualDmg : h.Hp - ori, OriHp = ori, CurrHp = h.Hp, RealChangeHp = h.Hp - ori, RealHp = h.Hp, MaxHp = h.MaxHp }
                });
                if (h.Hp == 0) HandleHeroKilledLocked(null, player, cardEffects);
                else if (h.Hp < ori) TryTriggerDamagedPassiveLocked(player, cardEffects);
            }
            if (cardEffects.Count > 0)
            {
                await PushHeroAttrsLockedAsync(player.Id, CauseOrigin.Types.source.Card, cid, cardEffects);
            }
            if (h.Hp <= 0) break;
        }

        if (h.Hp > 0 && curseDmg > 0)
        {
            int actualCurseDmg = ApplyDirectDamageModsLocked(player, curseDmg, effects);
            if (actualCurseDmg > 0)
            {
                int ori = h.Hp;
                h.Hp = Math.Max(0, ori - actualCurseDmg);
                effects.Add(new HeroAttrEffect
                {
                    PlayerId = player.Id,
                    Hp = new HeroHpChangeS2C { PlayerId = player.Id, ChangeHp = IsPveRoom ? -actualCurseDmg : h.Hp - ori, OriHp = ori, CurrHp = h.Hp, RealChangeHp = h.Hp - ori, RealHp = h.Hp, MaxHp = h.MaxHp }
                });
                if (h.Hp == 0) HandleHeroKilledLocked(null, player, effects);
                else if (h.Hp < ori) TryTriggerDamagedPassiveLocked(player, effects);
            }
        }
        if (cardsModified)
        {
            effects.Add(BuildCardChangeEffect(player.Id, h));
        }

        if (effects.Count > 0)
        {
            await PushHeroAttrsLockedAsync(player.Id, CauseOrigin.Types.source.RoundEnd, 0, effects);
        }
        if (h.Hp <= 0)
        {
            await CheckVictoryLockedAsync();
        }
    }

    private int _reportsPlayed;

    private void GrantExtraCardPlayThisTurnLocked(Player player, int extra, List<HeroAttrEffect> effects)
    {
        if (player?.Hero == null || extra <= 0) return;
        player.Hero.UseCardMaxNum = Math.Min(MaxUseCardNumCap, player.Hero.UseCardMaxNum + extra);
        effects.Add(new HeroAttrEffect
        {
            PlayerId = player.Id,
            UseCardNum = new HeroUseCardNumChangeS2C
            {
                PlayerId = player.Id,
                UseCardNum = Math.Max(0, player.Hero.UseCardMaxNum - _turnCardUsedCount.GetValueOrDefault(player.Id)),
                UseCardMaxNum = player.Hero.UseCardMaxNum
            }
        });
    }

    private void ReduceHeroSkillCdLocked(Player player, int delta, List<HeroAttrEffect> effects)
    {
        if (player?.Hero == null || delta <= 0) return;
        bool changed = false;
        foreach (int k in player.Hero.SkillCds.Keys.ToList())
        {
            if (player.Hero.SkillCds[k] > 0)
            {
                player.Hero.SkillCds[k] = Math.Max(0, player.Hero.SkillCds[k] - delta);
                changed = true;
            }
        }
        if (changed)
        {
            int activeSk = GetPlayerActiveSkillId(player);
            int curCd = activeSk > 0 ? player.Hero.SkillCds.GetValueOrDefault(activeSk, 0) : (player.Hero.SkillCds.Count > 0 ? player.Hero.SkillCds.Values.First() : 0);
            effects.Add(new HeroAttrEffect { PlayerId = player.Id, Cd = new HeroCdChangeS2C { PlayerId = player.Id, Cd = curCd } });
        }
    }

    private bool RemoveBuffByIdLocked(Player target, int buffId, List<HeroAttrEffect> effects)
    {
        if (target?.Hero == null) return false;
        var b = target.Hero.Buffs.Values.FirstOrDefault(x => x.BuffId == buffId);
        if (b == null) return false;
        if (buffId == 10091202 && HasRelic(target, 50037)) return false;
        if (buffId is 1071101 or 1071102) _turnDamageShield.Remove(target.Id);
        OnChipStatusRemoved(target, buffId, effects);
        if (buffId == 10091202) OnBlueCurseRemovedRollbackLocked(target, effects);
        // SYS-111: 2001901 过期便当被提前移除（驱散/倒地等）时同样在脚下放置 2005 陷阱并清理剩余 DOT
        if (buffId == 2001901)
        {
            var pendingDots = _expiredBentoDot.Where(x => x.Target == target.Id).ToList();
            if (pendingDots.Count > 0)
            {
                foreach (var d in pendingDots) _expiredBentoDot.Remove(d);
                if (target.Hero != null && _board?.GetNode(target.Hero.NodeId) != null)
                {
                    PlaceLandTrapLocked(GetActor(pendingDots[0].OwnerId) ?? target, target.Hero.NodeId, 2005);
                }
            }
        }
        target.Hero.Buffs.Remove(b.UniqueId);
        if (buffId == 10009) SyncModification(target, 0, effects);
        if (buffId == 10331101 && target.Hero.HeroId == 1033 && target.Hero.NotSelect)
        {
            target.Hero.NotSelect = false;
            effects.Add(new HeroAttrEffect { PlayerId = target.Id,
                NotSelect = new HeroNotSelectS2C { PlayerId = target.Id, NotSelect = false } });
        }
        effects.Add(new HeroAttrEffect
        {
            PlayerId = target.Id,
            Buff = new HeroBuffChangeS2C { PlayerId = target.Id, Buff = b.Clone(), Op = HeroBuffChangeS2C.Types.Oper.Delete }
        });
        return true;
    }

    private void PlaceLandTrapLocked(Player caster, int targetNodeId, int summonId)
    {
        var task = PlaceLandTrapLockedAsync(targetNodeId, summonId, caster.Id);
        _pendingTrapTasks.Add(task);
    }

    private async Task FlushPendingTrapTasksLockedAsync()
    {
        if (_pendingTrapTasks.Count == 0) return;
        var pending = _pendingTrapTasks.ToArray();
        _pendingTrapTasks.Clear();
        await Task.WhenAll(pending);
    }

    private Task PromptPostEffectCardNextActionLockedAsync(Player player) =>
        PromptCardsOrDiceLockedAsync(player, afterSkill: false);

    private async Task PromptCardsOrDiceLockedAsync(Player player, bool afterSkill, bool checkSkill = true)
    {
        if (Room == null || Room.State != Room.Types.State.Running || player?.Hero == null) return;
        if (player.Hero.Hp <= 0)
        {
            await EndCurrentTurnLockedAsync();
            return;
        }
        bool hasPlays = _turnCardUsedCount.GetValueOrDefault(player.Id) < player.Hero.UseCardMaxNum;
        var nextCards = hasPlays ? GetUsableEffectCardIds(player.Hero) : new List<int>();
        bool canStillUseSkill = checkSkill && CanUseActiveSkill(player);
        // 合作和礼物大作战中，真人发动主动技能后，剩余次数决定能否回到出牌阶段。空列表仍可点移动。
        bool keepMenu = afterSkill && (IsPveRoom || Room.MapType == 7) && !player.IsBot && hasPlays;
        if (keepMenu || nextCards.Count > 0 || canStillUseSkill)
        {
            await PromptUseEffectCardLockedAsync(player, nextCards, canStillUseSkill);
        }
        else
        {
            await PromptThrowDiceLockedAsync(player);
        }
    }

    private async Task BeginTurnActionAfterBombLockedAsync(Player player)
    {
        if (player.Hero.Hp <= 0)
        {
            await EndCurrentTurnLockedAsync();
            return;
        }
        if (player.IsBot)
        {
            _ = RunDelayedAsync(1200, () => ExecuteBotTurnAsync(player.Id));
        }
        else
        {
            await PromptPostEffectCardNextActionLockedAsync(player);
        }
    }
}
