using OfflineServer.Protocol;
using party.model;
using party.protocol;

internal static partial class Program
{
    private static async Task BattleTimeout()
    {
        using var f = new Fixture();
        var game = f.Game;
        Get<CancellationTokenSource>(game, "_roomCts").Cancel();
        f.Player.Hero.Cards.Clear();
        f.Player.Hero.Cards.Add(new CardInfo { CardId = 10001, UniqueId = 81, BattleCost = 1 });
        await Call(game, "StartFightLockedAsync", f.Player, f.First, false, false, 0);
        var state = Get<object>(game, "_battle");
        var battle = Get<Battle>(state, "Proto");
        battle.Attacker.Cost = 3;
        await Call(game, "StartBattleUseCardPhaseAsync", battle.BattleId);
        var prompt = f.Sink.Pushes.OfType<PredictActionS2C>().SelectMany(x => x.Actions)
            .Last(x => x.Id == CmdIds.BattleUseCardC2S && x.PlayerId == f.Player.Id);
        var late = prompt.Clone();
        late.Sn++;
        await Call(game, "TryBotDecisionAsync", late);
        Require(!battle.CardUseState.GetValueOrDefault(f.Player.Id) && f.Player.Hero.Cards.Count == 1, "old timer played a card");
        await Call(game, "TryBotDecisionAsync", prompt);
        Require(!f.Player.IsBot && f.Player.Hero.Cards.Count == 0 && battle.CardUseState[f.Player.Id], "bot failed to finish card phase");
        int before = f.Sink.Frames.Length;
        await Call(game, "TryBotDecisionAsync", prompt);
        Require(f.Sink.Frames.Length == before, "timeout fired twice");
    }

    private static async Task CombatConfirmation(bool attack, int budget, int count, bool invalid = false, bool duel = false)
    {
        using var f = new Fixture();
        var game = f.Game;
        var player = f.Player;
        var opponent = duel ? Actor(2, 101, 2, false) : f.First;
        if (duel) game.Room.Players.Add(opponent);
        // Trigger the two animation callbacks explicitly so timing cannot mask an early roll.
        Get<CancellationTokenSource>(game, "_roomCts").Cancel();
        player.Hero.Cards.Clear();
        int cardId = attack ? 10001 : _configs.Card.InfoDict.First(c => c.Value.CardType == CardType.Defend).Key;
        for (int i = 0; i < count; i++)
            player.Hero.Cards.Add(new CardInfo { CardId = cardId, UniqueId = 81 + i, BattleCost = 1 });
        await Call(game, "StartFightLockedAsync", attack ? player : opponent, attack ? opponent : player, false, false, 0);
        var state = Get<object>(game, "_battle");
        var battle = Get<Battle>(state, "Proto");
        var role = attack ? battle.Attacker : battle.Defender;
        role.Cost = budget;
        await Call(game, "StartBattleUseCardPhaseAsync", battle.BattleId);
        long Sn() => Get<long>(state, attack ? "AttackerCardActionSn" : "DefenderCardActionSn");
        Task Play(long up, int uid) => game.HandleBattleUseCardAsync(up,
            new BattleUseCardC2S { Info = new ActionInfo { Sn = Sn() }, CardUid = uid }, player.Id);
        for (int i = 0; i < count; i++)
        {
            long previous = Sn();
            int before = f.Sink.Frames.Length;
            await Play(20 + i, 81 + i);
            Require(Get<bool>(state, "InCardPhase") && !Get<bool>(state, "DicePhaseStarted")
                && !Get<bool>(state, attack ? "AttackerCardFinished" : "DefenderCardFinished")
                && !battle.CardUseState.GetValueOrDefault(player.Id), "Card use ended the human turn before confirmation");
            var messages = f.Sink.Frames.Skip(before).Select(x => x.Message).ToArray();
            Require(messages.OfType<BattleUseCardS2C>().Single().CardId == (invalid ? -1 : cardId)
                && role.Cost == (invalid ? budget : budget - i - 1)
                && player.Hero.Cards.Count == (invalid ? count : count - i - 1), "Unexpected acknowledgement, cost or hand");
            Require(Sn() != previous && messages.Last() is PredictActionS2C prompt
                && prompt.Actions.Any(a => a.Id == CmdIds.BattleUseCardC2S && a.PlayerId == player.Id),
                "Missing fresh card prompt after battle card");
        }
        await Play(30, 0);
        Require(battle.CardUseState[player.Id] && f.Sink.Frames.Any(x => x.UpSn == 30 &&
            x.Message is BattleUseCardS2C { CardId: 0, NoCard: false }), "Explicit finish did not match the human acknowledgement");
        if (duel)
        {
            Require(!Get<bool>(state, "DicePhaseStarted"), "Skipped the other human");
            await game.HandleBattleUseCardAsync(31, new BattleUseCardC2S {
                Info = new ActionInfo { Sn = Get<long>(state, "DefenderCardActionSn") }, CardUid = 0 }, opponent.Id);
        }
        Require(Get<bool>(state, "DicePhaseStarted") && !Get<bool>(state, "InCardPhase"), "Confirmation did not release dice");
        await Call(game, "PromptFightAttackDiceAsync", battle.BattleId);
        Require(PendingCommand(game) == CmdIds.BattleThrowDiceC2S, "Attack dice unavailable after both sides confirmed");
    }
}
