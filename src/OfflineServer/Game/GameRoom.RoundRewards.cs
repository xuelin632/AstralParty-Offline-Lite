using OfflineServer.Protocol;
using party.model;
using party.protocol;

namespace OfflineServer.Game;

public sealed partial class GameRoom
{
    // Offer sequentially so different seats never claim the last copy simultaneously.
    private readonly Queue<long> _roundRewards = new();
    private sealed record RewardOffer(long PlayerId, long Sn, int[] Ids)
    {
        public SelectRewardCardC2S Prompt()
        {
            var msg = new SelectRewardCardC2S();
            msg.CardIds.AddRange(Ids);
            return msg;
        }
    }
    private RewardOffer _rewardOffer;

    private async Task<bool> OfferRoundRewardsLockedAsync()
    {
        while (_roundRewards.TryDequeue(out long id))
        {
            var p = GetPlayer(id);
            if (p?.Hero == null || p.Hero.Cards.Count >= DealLimit(Room.MapType)) continue;
            var choices = _configs.GetPublicDeckCards(Room.MapId, Room.MapType, null)
                .Select(c => c.Id).Distinct().Where(c => PublicCardAvailable(c, p.Hero, false, false))
                .OrderBy(_ => Random.Shared.Next()).Take(GetTermRewardCardChoiceCount()).ToArray();
            if (choices.Length == 0) continue;
            if (p.IsBot || choices.Length == 1)
            {
                await GrantRoundRewardLockedAsync(p, choices[0], 0);
                continue;
            }
            _rewardOffer = new(id, NextSn(), choices);
            await PushPredictActionLockedAsync(CmdIds.SelectRewardCardC2S, id, _rewardOffer.Sn, _rewardOffer.Prompt());
            return true;
        }
        return !AcademyElection && await TryOfferTerm60252FirstRoundRewardAsync();
    }

    private async Task GrantRoundRewardLockedAsync(Player p, int card, long up)
    {
        var result = new SelectRewardCardS2C { PlayerId = p.Id, CardId = card };
        p.Hero.Cards.Add(TakeNamedPublicCard(p.Hero, card));
        NormalizeHeroCards(p.Hero);
        if (up != 0) await _sink.SendAckAsync(CmdIds.SelectRewardCardS2C, up, result);
        else await _sink.SendPushAsync(CmdIds.SelectRewardCardS2C, result);
        await PushHeroAttrsLockedAsync(p.Id, CauseOrigin.Types.source.RoundAward, 0,
            new[] { BuildCardChangeEffect(p.Id, p.Hero) });
    }

    internal async Task HandleSelectRewardCardAsync(long up, SelectRewardCardC2S req, long id)
    {
        await _gate.WaitAsync();
        try
        {
            var offer = _rewardOffer;
            var player = GetPlayer(id);
            if (offer == null || offer.PlayerId != id || player?.Hero == null ||
                req?.Info?.Sn != offer.Sn || req.Idx < 0 || req.Idx >= offer.Ids.Length ||
                (req.CardIds.Count > 0 && !req.CardIds.SequenceEqual(offer.Ids)))
            {
                if (up != 0)
                    await _sink.RetryActionAsync(CmdIds.SelectRewardCardS2C, up, new SelectRewardCardS2C { PlayerId = id },
                        offer?.PlayerId == id ? BuildPrompt(CmdIds.SelectRewardCardC2S, id, offer.Sn, offer.Prompt()) : null);
                return;
            }
            _rewardOffer = null;
            await GrantRoundRewardLockedAsync(player, offer.Ids[req.Idx], up);
            if (!await OfferRoundRewardsLockedAsync())
                _ = RunDelayedAsync(1500, StartCurrentPlayerTurnAsync);
        }
        finally { _gate.Release(); }
    }
}
