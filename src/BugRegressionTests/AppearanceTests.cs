using OfflineServer.Data;
using OfflineServer.Game;
using party.model;
using party.protocol;

internal static partial class Program
{
    private static async Task CheckAppearance(string scenario)
    {
        var temp = Directory.CreateTempSubdirectory("AP Lite ");
        try
        {
            string file = Path.Combine(temp.FullName, "Appearance.txt");
            AccountStore Load(string value)
            {
                if (value != null) File.WriteAllText(file, value);
                return new AccountStore(_configs, temp.FullName, file);
            }
            if (scenario == "defaults")
            {
                Require(!new AccountStore(_configs, temp.FullName).ExtendedAppearance, "No launcher option");
                foreach (string bad in new[] { null, "0", "", "true", "01", "2", "1 0" })
                    Require(!Load(bad).ExtendedAppearance, "Missing or invalid switch must stay off");
                Require(Load(" 1\r\n").ExtendedAppearance, "Numeric switch with newline");
                return;
            }

            var standard = Load("0").BuildLobbyPlayer();
            var slots = standard.FashionPlan.First().Fashion;
            var types = new[] { ItemType.AccountHeadShot, ItemType.AccountBackground, ItemType.CardBack,
                ItemType.Dice, ItemType.Effect, ItemType.Kv };
            var custom = new Dictionary<int,int>();
            var byId = _configs.Item.Infos.ToDictionary(x => x.Id, x => x.ItemType);
            for (int i = 0; i < types.Length; i++)
            {
                Require(byId[slots[i+1]] == types[i], "Wrong default for " + types[i]);
                custom[i+1] = byId.First(k => k.Value == types[i] && k.Key != slots[i+1]).Key;
            }
            int initial = _configs.GetDefaultStandingPaintingItemId(101);
            int alternate = byId.First(k => k.Value == ItemType.HeroStandingPainting &&
                k.Key / 1000 == initial / 1000 && k.Key != initial).Key;
            var full = Load("1");
            if (scenario == "inventory")
            {
                var all = full.BuildLobbyPlayer();
                var owned = standard.BagItems.Select(i => i.ItemId).ToHashSet();
                var heroes = _configs.GetAllPlayableHeroIds();
                var skins = heroes.Select(_configs.GetDefaultStandingPaintingItemId).ToHashSet();
                Require(heroes.All(id => standard.RoleCard[id].UseAdorn == _configs.GetDefaultStandingPaintingItemId(id)),
                    "Standard hero selection");
                Require(standard.RoleCard.Count == all.RoleCard.Count && standard.WinMap.Count == all.WinMap.Count,
                    "Gameplay unlocks changed");
                foreach (var item in _configs.Item.Infos.Where(x => x.Id > 0))
                {
                    bool expected = item.ItemType == ItemType.HeroStandingPainting ? skins.Contains(item.Id) :
                        types.Contains(item.ItemType) ? slots.Values.Contains(item.Id) : item.ItemType != ItemType.SkinFittings;
                    Require(owned.Contains(item.Id) == expected, $"Wrong ownership {item.Id}");
                }
                Require(skins.All(owned.Contains) && !owned.Contains(0), "Missing default skin");
                Require(all.BagItems.Select(i => i.ItemId).ToHashSet().SetEquals(byId.Keys.Where(id => id > 0)), "Restore all items");
                Console.WriteLine($"Appearance: {skins.Count} default skins, slots {string.Join(",",slots.Values)}, inventory {owned.Count}/{all.BagItems.Count}");
                return;
            }
            full.UpdateHeroSkin(101, alternate);
            foreach (int plan in new[] { 1, 2, 3 }) full.UpdateFashion(plan, custom);
            full.SelectFashionPlan(2);
            var off = Load("0");
            if (scenario == "restore")
            {
                off.UpdateHeroSkin(101, initial);
                off.SelectFashionPlan(1);
                off.UpdateFashion(2, slots);
                foreach (var store in new[] { off, Load("1") })
                {
                    bool on = store.ExtendedAppearance;
                    var lobby = store.BuildLobbyPlayer();
                    var host = store.BuildRoomHostPlayer();
                    var bot = store.BuildBotPlayer(1, 1);
                    Require(lobby.UsePlan == 2 && lobby.FashionPlan.Count == 3, "Preserve active plan");
                    foreach (var plan in lobby.FashionPlan.Concat(host.FashionPlan).Concat(bot.FashionPlan))
                        Require(custom.All(k => plan.Fashion[k.Key] == (on ? k.Value : slots[k.Key])), "Plan round trip");
                    foreach (var player in new[] { lobby, host })
                        Require(player.RoleCard[101].UseAdorn == (on ? alternate : initial), "Skin round trip");
                }
                return;
            }
            foreach (var store in new[] { off, full })
            {
                var game = new GameRoom(_configs, store, new Sink());
                var host = store.BuildRoomHostPlayer();
                var room = new Room { Id = 1, MapId = 81003, State = Room.Types.State.ChoiceHero, Box = new HeroBarBox() };
                room.Players.Add(host);
                var bar = new HeroBar { PlayerId = host.Id };
                room.Box.Box[host.Id] = bar;
                typeof(GameRoom).GetProperty(nameof(GameRoom.Room)).SetValue(game, room);
                await game.HandleChoiceHeroAsync(1, new ChoiceHeroC2S2 { HeroId = 101, UseAdorn = alternate, SkinPendant = 98001 }, host.Id);
                int expected = store.ExtendedAppearance ? alternate : initial;
                Require(bar.UseAdorn == expected, "Hero selection");
                await game.HandleChooseSkinAsync(2, new ChooseSkinC2S { UseAdorn = alternate, SkinPendant = 98001 }, host.Id);
                Require(bar.UseAdorn == expected && bar.SkinPendant == (store.ExtendedAppearance ? 98001 : 0), "Skin confirmation");
                game.DisposeRoom();
            }
        }
        finally { temp.Delete(true); }
    }
}
