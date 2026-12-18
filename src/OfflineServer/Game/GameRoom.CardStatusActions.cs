using OfflineServer.Protocol;
using party.model;
using party.protocol;

namespace OfflineServer.Game;

public sealed partial class GameRoom
{
    private static bool HasBomb(Player p) => p.Hero.Bombs.Any(b => b.CardId == 20021);

    private static void SyncBombs(Player p, List<HeroAttrEffect> fx)
    {
        var change = new HeroBombChangeS2C { PlayerId = p.Id };
        change.Bombs.AddRange(p.Hero.Bombs.Select(b => b.Clone()));
        fx.Add(new HeroAttrEffect { PlayerId = p.Id, Bomb = change });
    }

    private static void PassBomb(Player next, Bomb bomb, List<HeroAttrEffect> fx)
    {
        bomb.PlayerId = next.Id;
        next.Hero.Bombs.Add(bomb);
        SyncBombs(next,fx);
    }

    private void ResolveBomb(Player holder, int point, List<HeroAttrEffect> fx)
    {
        var bomb = holder.Hero.Bombs.FirstOrDefault(b => b.CardId == 20021);
        if (bomb == null) return;
        holder.Hero.Bombs.Remove(bomb);
        SyncBombs(holder,fx);
        if (point == 1) DealEventDamageLocked(holder,99,fx);
        else if (FindNextAlivePlayer(holder.Id) is Player next) PassBomb(next,bomb,fx);
    }

    private async Task FreeGardenAllyAsync()
    {
        if (LivingMonsters(1050).Any()) return;
        var ally = CreateMonsterActor(1050,23);
        if (ally == null) return;
        ally.Hero.TeamId = Room.Players[0].Hero.TeamId;
        ally.Hero.CanCounter = false;
        Room.Monsters.Add(ally);
        await PublishMonsterSpawnLockedAsync(ally);
        var fx = new List<HeroAttrEffect>();
        foreach (var p in Room.Players.Where(p => p.Hero != null))
        {
            p.Hero.Cards.Add(CreateCardInfo(21021));
            fx.Add(BuildCardChangeEffect(p.Id,p.Hero));
        }
        if (fx.Count > 0) await PushHeroAttrsLockedAsync(ally.Id,CauseOrigin.Types.source.Mission,320880,fx);
    }

    private void EncourageGardenAlly(Player ally, List<HeroAttrEffect> fx) =>
        PutHeroStatus(ally,2102101,21021,Layers(ally,2102101)+1,0,fx,buff_source.Types.source.Card);

    private async Task BotEncourageAsync(Player bot)
    {
        if (Room.MapId != 82015 || Room.SkipStory || bot.Hero.Hp <= 0 ||
            _turnCardUsedCount.GetValueOrDefault(bot.Id) >= bot.Hero.UseCardMaxNum ||
            bot.Hero.Cards.FirstOrDefault(c => c.CardId == 21021) is not { } card ||
            LivingMonsters(1050).FirstOrDefault() is not Player ally) return;
        bot.Hero.Cards.Remove(card);
        _turnCardUsedCount[bot.Id] = _turnCardUsedCount.GetValueOrDefault(bot.Id)+1;
        var fx = new List<HeroAttrEffect> { BuildCardChangeEffect(bot.Id,bot.Hero) };
        EncourageGardenAlly(ally,fx);
        await PushHeroAttrsLockedAsync(bot.Id,CauseOrigin.Types.source.Card,21021,fx);
    }
}
