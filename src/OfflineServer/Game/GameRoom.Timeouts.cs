using OfflineServer.Protocol;
using party.model;
using party.protocol;

namespace OfflineServer.Game;

public sealed partial class GameRoom
{
    // HostedRoom serializes this with real inputs. Snapshot the decision under the
    // game gate, then release it before calling a handler which takes the same gate.
    internal async Task<bool> TryBotDecisionAsync(party.model.Action action)
    {
        long id = action.PlayerId;
        Func<Task> run;
        await _gate.WaitAsync();
        try
        {
            if (Room?.State != Room.Types.State.Running || GetPlayer(id) is not { IsBot: false, Hero: not null } p)
                return false;
            switch (action.Id)
            {
                case CmdIds.SelectRewardCardC2S:
                    if (_rewardOffer is not { } offer || offer.PlayerId != id || offer.Sn != action.Sn) return false;
                    run = () => HandleSelectRewardCardAsync(0, new() { Info = new ActionInfo { Sn = action.Sn },
                        Idx = Random.Shared.Next(offer.Ids.Length) }, id);
                    break;
                case CmdIds.SelectRelicC2S when _missionChoices.Count > 0:
                    if (!_missionChoices.TryGetValue(id, out var ticket) || ticket.Sn != action.Sn) return false;
                    int selected = ticket.Offers.IndexOf(ChooseBotRelic(p, ticket.Offers));
                    run = () => HandleSelectRelicAsync(0, new() { Idx = Math.Max(0, selected), Info = new ActionInfo { Sn = action.Sn } }, id);
                    break;
                case CmdIds.VoteC2S:
                    if (_pending?.CmdId != action.Id || !_ballots.TryGetValue(id, out long sn) || sn != action.Sn) return false;
                    if (!_manualVotes.Contains(id))
                    {
                        // As for bots, prefer the majority of confirmed votes, then seat order.
                        var majority = _votes.Where(x => !_ballots.ContainsKey(x.Key)).GroupBy(x => x.Value)
                            .OrderByDescending(g => g.Count()).FirstOrDefault();
                        if (majority != null) _votes[id] = majority.Key;
                    }
                    run = () => HandleBranchVoteAsync(0, id, 0, true, action.Sn);
                    break;
                case CmdIds.RelicContendC2S:
                    if (!_libMilestone3EvolvePending || _evolutionReady.Contains(id) ||
                        !_libContendSn.TryGetValue(id, out long expected) || expected != action.Sn) return false;
                    int free = _libContendSelections.GetValueOrDefault(id);
                    if (free == 0) free = Lib82016EvolvedRelicIds.FirstOrDefault(x => !_libContendSelections.ContainsValue(x));
                    if (free == 0) return false;
                    run = () => HandleRelicContendAsync(0, new RelicContendC2S { Info = new ActionInfo { Sn = action.Sn }, RelicIds = { free } }, id);
                    break;
                case CmdIds.BattleUseCardC2S:
                    if (_battle == null || !_battle.InCardPhase || _battle.DicePhaseStarted) return false;
                    bool attack = _battle.AttackerPlayer.Id == id;
                    if (!attack && _battle.DefenderPlayer.Id != id) return false;
                    if (action.Sn != (attack ? _battle.AttackerCardActionSn : _battle.DefenderCardActionSn)) return false;
                    long battleId = _battle.Proto.BattleId;
                    run = () => ExecuteBotBattleUseCardsAsync(battleId, id, attack);
                    break;
                case CmdIds.StartGambleC2S:
                case CmdIds.GambleThrowDicC2S:
                    if (!IsGamblePrompt(id, action.Id, action.Sn)) return false;
                    var info = new ActionInfo { Sn = action.Sn };
                    run = action.Id == CmdIds.StartGambleC2S
                        ? () => HandleStartGambleAsync(0, new() { Info = info, GuessCode = Random.Shared.Next(1, 3) }, id)
                        : () => HandleGambleThrowDiceAsync(0, new() { Info = info }, id);
                    break;
                case CmdIds.SelectEventC2S:
                    if (_pending?.CmdId != action.Id || _pending.PlayerId != id || _pending.Sn != action.Sn
                        || _pending.Context is not int[] choices || choices.Length == 0) return false;
                    run = () => HandleSelectEventAsync(0, new()
                    {
                        Info = new ActionInfo { Sn = action.Sn }, Idx = Random.Shared.Next(choices.Length)
                    }, id);
                    break;
                default:
                    if (_pending?.PlayerId != id || _pending.CmdId != action.Id || _pending.Sn != action.Sn)
                        return false;
                    run = BotInputLocked(p, action.Id);
                    break;
            }
        }
        finally { _gate.Release(); }
        if (run == null) return false;
        await run();
        return true;
    }

    private Func<Task> BotInputLocked(Player player, int cmd)
    {
        long id = player.Id;
        switch (cmd)
        {
            // A bot skips optional effect cards. The subsequent roll remains the
            // player's own prompt. Reuse normal dice handling for modifiers.
            case CmdIds.UseEffectCardC2S: return () => HandleUseEffectCardAsync(0, new(), id);
            case CmdIds.ThrowDiceC2S: return () => HandleThrowDiceAsync(0, new(), id);
            case CmdIds.ThrowDiceResultC2S: return () => HandleThrowDiceResultAsync(0, new() { Point = RollMovementDie() }, id);
            case CmdIds.MoveC2S:
                var options = _board.GetForwardCandidates(player.Hero.NodeId, player.Hero.BackNodeId);
                int dir = options.Count > 0 ? PickBotNextDirection(player.Hero, options) : 0;
                return () => HandleMoveAsync(0, new() { Direction = dir }, id);
            case CmdIds.AskBattleC2S:
                bool fight = _pending.Context is Player other && (IsMonsterActor(other) || !IsPveRoom);
                return () => HandleAskBattleAsync(0, new() { IsBattle = fight }, id);
            case CmdIds.BattleThrowDiceC2S: return () => ExecuteBattleAttackDiceAsync(0, id, 0);
            case CmdIds.BattleChoiceC2S: return () => ExecuteBattleDefendChoiceAsync(0, id, false, 0);
            case CmdIds.SelectRelicC2S:
                if (_currentRelicOffers.Count == 0) return null;
                int index = _currentRelicOffers.IndexOf(ChooseBotRelic(player, _currentRelicOffers));
                return () => HandleSelectRelicAsync(0, new() { Idx = Math.Max(0, index) }, id);
            case CmdIds.SelectCardC2S: return () => HandleHero308DiscoverCardRawAsync(0, Array.Empty<byte>(), id);
            case CmdIds.UseQuickCardC2S:
                if (_quickCardCtx == null || !_configs.Card.InfoDict.TryGetValue(_quickCardCtx.OriginalCardId, out var cfg)) return null;
                int counter = ChooseBotCounter(player.Hero.Cards.Where(c => cfg.CardIds.Contains(c.CardId)).ToList());
                return () => HandleUseQuickCardAsync(0, new() { CardId = counter }, id);
            case CmdIds.AbandonCardC2S: return () => HandleAbandonCardAsync(0, new(), id);
            case CmdIds.ShopBuyC2S: return () => HandleShopBuyAsync(0, new(), id);
            case CmdIds.PVEShopBuyC2S: return () => HandlePveShopBuyAsync(0, new() { IsClose = true }, id);
            case CmdIds.BuyRelicC2S: return () => HandleBuyRelicAsync(0, new() { Select = 2 }, id);
            case CmdIds.MoveAgainC2S: return () => HandleMoveAgainAsync(0, new(), id);
            case CmdIds.MonsterPursuitC2S: return () => HandleMonsterPursuitAsync(0, new(), id);
            case CmdIds.PursuitC2S: return () => HandlePursuitAsync(0, new(), id);
            case CmdIds.LotteryChoiceC2S: return () => HandleLotteryChoiceAsync(0, new(), id);
            case CmdIds.TriggerEventC2S: return () => HandleTriggerEventAsync(0, new(), id);
            case CmdIds.BombThrowDiceC2S: return () => HandleBombThrowDiceAsync(0, new(), id);
            case CmdIds.RollGoldC2S: return () => HandleRollGoldAsync(0, new(), id);
            case CmdIds.StopOrContinueC2S: return () => HandleStopOrContinueAsync(0, new(), id);
            case CmdIds.TriggerHospitalC2S: return () => HandleTriggerHospitalAsync(0, new(), id);
            case CmdIds.LandChoiceTargetC2S: return () => HandleLandChoiceTargetAsync(0, new() { Exit = true }, id);
            case CmdIds.TriggerDestinyC2S: return () => HandleTriggerDestinyAsync(0, new(), id);
            case CmdIds.TriggerDivinationC2S: return () => HandleTriggerDivinationAsync(0, new(), id);
            case CmdIds.AskReviveTeammateC2S: return () => HandleAskReviveTeammateAsync(0, new() { IsRevive = false }, id);
            case CmdIds.SelectMechanismC2S: return () => HandleSelectMechanismAsync(0, new(), id);
            case CmdIds.VendorBuyCardC2S:
            case CmdIds.BuyPlantC2S:
            case CmdIds.SelectPlantCardC2S:
            {
                var info = new ActionInfo { Sn = _pending.Sn };
                if (cmd == CmdIds.VendorBuyCardC2S) return () => HandleVendorBuyCardAsync(0, new() { Info = info }, id);
                if (cmd == CmdIds.BuyPlantC2S) return () => HandleBuyPlantAsync(0, new() { Info = info }, id);
                // Already paid. Preserve the grant and take the first displayed option.
                return () => HandleSelectPlantCardAsync(0, new() { Info = info, Idx = 0 }, id);
            }
            default: return null;
        }
    }
}
