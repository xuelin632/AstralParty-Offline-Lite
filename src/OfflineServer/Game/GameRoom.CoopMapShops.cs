using OfflineServer.Protocol;
using party.model;
using party.protocol;

namespace OfflineServer.Game;
public sealed partial class GameRoom
{
    // One visit, one outstanding question. Never trust price, number of choices,
    // inventory IDs or the remaining movement counter sent by a client.
    private sealed record MapShopOffer(int Round, int Node, int Left, int Price, int[] Offers = null);
    private MapShopOffer CheckMapShop(Player p, int cmd, long ticket)
    {
        if (p == null || !CurrentWalker(p) || _pending?.CmdId != cmd || _pending.PlayerId != p.Id || _pending.Sn != ticket || _pending.Context is not MapShopOffer shop || shop.Round != Room.Round || shop.Node != p.Hero.NodeId || shop.Left != _currentMoveRemaining)
            return null;
        return shop;
    }

    private PredictActionS2C ShopRetry(Player player, int command)
    {
        if (player == null || _pending?.CmdId != command || _pending.PlayerId != player.Id || _pending.Context is not MapShopOffer offer)
            return null;
        if (command == CmdIds.BuyPlantC2S)
            return BuildPrompt(command, player.Id, _pending.Sn, new BuyPlantC2S { Gold = offer.Price, CandidateNum = 3 });
        if (command == CmdIds.VendorBuyCardC2S)
            return BuildPrompt(command, player.Id, _pending.Sn, new VendorBuyCardC2S { Gold = offer.Price });
        if (offer.Offers == null)
            return null;
        var data = new SelectPlantCardC2S();
        data.CardIds.AddRange(offer.Offers);
        return BuildPrompt(command, player.Id, _pending.Sn, data);
    }

    private async Task FinishMapShopAsync(Player p, MapShopOffer shop)
    {
        if (!CurrentWalker(p) || shop.Round != Room.Round || shop.Node != p.Hero.NodeId || shop.Left != _currentMoveRemaining)
            return;
        if (shop.Left > 0)
            await AdvanceMovementAfterDiceLockedAsync(p);
        else
            await EndCurrentTurnLockedAsync();
    }

    private int[] DrawPlantOffers()
    {
        var row = _configs.GetLandParams(LandType.PlantBuildingShop);
        if (row.Count < 8 || row[0] <= 0 || row[1] != 3 || row.Count % 2 != 0)
            throw new InvalidOperationException("Incomplete plant shop settings");
        var pool = new List<(int Id, int Weight)>();
        for (int j = 2; j + 1 < row.Count; j += 2)
            if (row[j + 1] > 0 && _configs.Card.InfoDict.ContainsKey(row[j]))
                pool.Add((row[j], row[j + 1]));
        var result = new int[row[1]];
        for (int j = 0; j < result.Length; j++)
        {
            if (pool.Count == 0)
                throw new InvalidOperationException("Incomplete plant choice");
            int roll = Random.Shared.Next(pool.Sum(x => x.Weight));
            int pick = pool.First(x => (roll -= x.Weight) < 0).Id;
            result[j] = pick;
            pool.RemoveAll(x => x.Id == pick);
        }

        return result;
    }

    private bool ShouldBotBuyPlant(Player p, int fee) => p.Hero.Gold >= fee && p.Hero.Hp > 0 && GardenNodes.Skip(2).Any(FreeForestPlot) && (!p.Hero.Cards.Any(c => c.CardId is >= 21026 and <= 21031) || p.Hero.Cards.Count < 8);
    private async Task PromptPlantShopAsync(Player p)
    {
        var row = _configs.GetLandParams(LandType.PlantBuildingShop);
        if (row.Count < 8 || row[0] <= 0 || row[1] != 3 || row.Count % 2 != 0 || Enumerable.Range(1, row.Count / 2 - 1).Where(i => row[2 * i + 1] > 0).Select(i => row[2 * i]).Where(_configs.Card.InfoDict.ContainsKey).Distinct().Count() < 3)
        {
            if (_currentMoveRemaining > 0)
                await AdvanceMovementAfterDiceLockedAsync(p);
            else
                await EndCurrentTurnLockedAsync();
            return;
        }

        var shop = new MapShopOffer(Room.Round, p.Hero.NodeId, _currentMoveRemaining, row[0]);
        if (!p.IsBot)
        {
            long sn = NextSn();
            _pending = new PendingAction
            {
                Sn = sn,
                CmdId = CmdIds.BuyPlantC2S,
                PlayerId = p.Id,
                Context = shop
            };
            await PushPredictActionLockedAsync(CmdIds.BuyPlantC2S, p.Id, sn, new BuyPlantC2S { Gold = shop.Price, CandidateNum = row[1] });
            return;
        }

        await PayForPlantAsync(p, shop, ShouldBotBuyPlant(p, shop.Price), 0);
    }

    internal async Task HandleBuyPlantAsync(long up, BuyPlantC2S req, long id)
    {
        await _gate.WaitAsync();
        try
        {
            var p = GetPlayer(id);
            var shop = CheckMapShop(p, CmdIds.BuyPlantC2S, req.Info?.Sn ?? -1);
            if (shop == null || shop.Offers != null || req.IsBuy && p.Hero.Gold < shop.Price)
            {
                if (up != 0)
                    await _sink.RetryActionAsync(CmdIds.BuyPlantS2C, up, new BuyPlantS2C { PlayerId = id }, ShopRetry(p, CmdIds.BuyPlantC2S));
                return;
            }

            _pending = null;
            await PayForPlantAsync(p, shop, req.IsBuy, up);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task PayForPlantAsync(Player p, MapShopOffer shop, bool buy, long up)
    {
        bool paid = buy && p.Hero.Gold >= shop.Price;
        var choices = paid ? DrawPlantOffers() : null;
        var ack = new BuyPlantS2C
        {
            PlayerId = p.Id,
            IsBuy = paid
        };
        if (up != 0)
            await _sink.SendAckAsync(CmdIds.BuyPlantS2C, up, ack);
        else
            await _sink.SendPushAsync(CmdIds.BuyPlantS2C, ack);
        if (!paid)
        {
            await FinishMapShopAsync(p, shop);
            return;
        }

        int before = p.Hero.Gold;
        p.Hero.Gold -= shop.Price;
        await PushHeroAttrsLockedAsync(p.Id, CauseOrigin.Types.source.Land, shop.Node, new[] { new HeroAttrEffect { PlayerId = p.Id, Gold = new HeroGoldChangeS2C { PlayerId = p.Id, OriGold = before, ChangeGold = -shop.Price, CurrGold = p.Hero.Gold } } });
        var menu = shop with
        {
            Offers = choices
        };
        if (p.IsBot)
        {
            await GrantPlantAsync(p, menu, 0, 0);
            return;
        }

        var data = new SelectPlantCardC2S();
        data.CardIds.AddRange(choices);
        long sn = NextSn();
        _pending = new PendingAction
        {
            Sn = sn,
            CmdId = CmdIds.SelectPlantCardC2S,
            PlayerId = p.Id,
            Context = menu
        };
        await PushPredictActionLockedAsync(CmdIds.SelectPlantCardC2S, p.Id, sn, data);
    }

    internal async Task HandleSelectPlantCardAsync(long up, SelectPlantCardC2S req, long id)
    {
        await _gate.WaitAsync();
        try
        {
            var p = GetPlayer(id);
            var shop = CheckMapShop(p, CmdIds.SelectPlantCardC2S, req.Info?.Sn ?? -1);
            if (shop?.Offers == null || req.Idx < 0 || req.Idx >= shop.Offers.Length || (req.CardIds.Count > 0 && !req.CardIds.SequenceEqual(shop.Offers)))
            {
                if (up != 0)
                    await _sink.RetryActionAsync(CmdIds.SelectPlantCardS2C, up, new SelectPlantCardS2C { PlayerId = id }, ShopRetry(p, CmdIds.SelectPlantCardC2S));
                return;
            }

            _pending = null;
            await GrantPlantAsync(p, shop, req.Idx, up);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task GrantPlantAsync(Player p, MapShopOffer shop, int index, long up)
    {
        int id = shop.Offers[index];
        var result = new SelectPlantCardS2C
        {
            PlayerId = p.Id,
            CardId = id
        };
        if (up != 0)
            await _sink.SendAckAsync(CmdIds.SelectPlantCardS2C, up, result);
        else
            await _sink.SendPushAsync(CmdIds.SelectPlantCardS2C, result);
        p.Hero.Cards.Add(CreateCardInfo(id));
        await PushHeroAttrsLockedAsync(p.Id, CauseOrigin.Types.source.Land, shop.Node, new[] { BuildCardChangeEffect(p.Id, p.Hero) });
        await FinishMapShopAsync(p, shop);
    }
}
