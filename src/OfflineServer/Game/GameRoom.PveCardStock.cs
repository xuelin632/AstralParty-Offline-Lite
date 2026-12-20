using party.model;

namespace OfflineServer.Game;

public sealed partial class GameRoom
{
    // 12 月 8 日图书馆同步包可见的公共库存上限。生成副本不占用公共名额。
    private readonly HashSet<int> _generatedCardUids = new();

    private static int PublicCardLimit(int id) => id switch
    {
        10007 or 10008 => 4,
        10009 => 3,
        _ => 30
    };

    private CardInfo CreateGeneratedCard(int id)
    {
        var card = CreateCardInfo(id);
        if (IsPveRoom) _generatedCardUids.Add(card.UniqueId);
        return card;
    }

    // Count real instances in all hands, including downed players. Also count
    // a hand still being dealt before it is assigned to its seat. A transfer
    // moves the UID; discarding or playing immediately releases the slot.
    private int PublicHeld(int id, Hero dealing, bool reserveShelf)
    {
        int count = 0;
        void Scan(Hero h)
        {
            if (h == null) return;
            foreach (var c in h.Cards)
                if (c.CardId == id && !_generatedCardUids.Contains(c.UniqueId)) count++;
        }
        foreach (var seat in Room.Players)
        {
            if (ReferenceEquals(seat.Hero, dealing)) dealing = null;
            Scan(seat.Hero);
        }
        Scan(dealing);
        if (reserveShelf) count += _currentShopOffers.Count(c => c == id);
        return count;
    }

    private bool PublicCardAvailable(int id, Hero dealing, bool reserveShelf, bool generated)
    {
        if (!IsPveRoom) return true;
        if (id == 10009 && Math.Max(Room.GameProgress, Room.GameMaxProgress) < 5) return false;
        return generated || PublicHeld(id, dealing, reserveShelf) < PublicCardLimit(id);
    }

    private int PickPublicIndex<T>(List<T> pool, Func<T, int> cardId, Hero dealing = null,
        bool reserveShelf = false, bool generated = false)
    {
        if (pool.Count == 0) return -1;
        if (!IsPveRoom) return Random.Shared.Next(pool.Count);
        // 保持原有按牌池条目等概率抽取的方式，只移除未解锁或已耗尽的牌。
        Span<int> available = pool.Count <= 128 ? stackalloc int[pool.Count] : new int[pool.Count];
        int count = 0;
        for (int i = 0; i < pool.Count; i++)
            if (PublicCardAvailable(cardId(pool[i]), dealing, reserveShelf, generated))
                available[count++] = i;
        return count == 0 ? -1 : available[Random.Shared.Next(count)];
    }

    private void DealFromPublicPool(Hero hand, List<CardInfoConfigure> pool, int count,
        int limit, bool generated = false)
    {
        for (int i=0; i<count && hand.Cards.Count<limit; i++)
        {
            int index = PickPublicIndex(pool, c => c.Id, hand, generated: generated);
            if (index < 0) return;
            int id = pool[index].Id;
            hand.Cards.Add(generated ? CreateGeneratedCard(id) : CreateCardInfo(id));
        }
    }

    // Shop gifts are effects. On a draw tile the first valid card sets the pool for the pair.
    private int DealLandingCards(Player player, bool shop)
    {
        var hero = player.Hero;
        int before = hero.Cards.Count;
        var effects = _configs.GetPublicDeckCards(Room.MapId, Room.MapType, CardType.Effect)
            .Where(c => c.CardType == CardType.Effect).ToList();
        if (shop)
            DealFromPublicPool(hero, effects, 1, int.MaxValue);
        else
        {
            var combat = _configs.GetPublicBattleCards(Room.MapId, Room.MapType, null)
                .Where(c => c.CardType is CardType.Attack or CardType.Defend).ToList();
            var pool = effects.Concat(combat).ToList();
            int first = PickPublicIndex(pool, c => c.Id, hero);
            if (first < 0) return 0;
            hero.Cards.Add(CreateCardInfo(pool[first].Id));
            DealFromPublicPool(hero, pool[first].CardType == CardType.Effect ? effects : combat, 1, int.MaxValue);
        }
        NormalizeHeroCards(hero);
        return hero.Cards.Count - before;
    }

    // Only for an effect that names a specific card (e.g. map event 30019).
    private CardInfo TakeNamedPublicCard(Hero owner, int id) =>
        PublicCardAvailable(id, owner, false, false) ? CreateCardInfo(id) : CreateGeneratedCard(id);
}
