using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using party.model;

namespace OfflineServer.Data;

public sealed class SavedPlayerProfile
{
    public long PlayerId { get; set; } = 10001;
    public ulong AccountId { get; set; } = 10001;
    public string Nick { get; set; } = "星趴离线玩家";
    // Null only for profiles predating automatic local nicknames.
    public bool? AutoNick { get; set; }
    public int UsePlan { get; set; } = 1;
    public Dictionary<int, Dictionary<int, int>> FashionPlans { get; set; } = new();
    public Dictionary<int, int> HeroSkins { get; set; } = new();
    public Dictionary<int, int> ClientSettings { get; set; } = new();
}

/// <summary>
/// 离线全解锁玩家档案管理器：自动解锁全部角色、立绘皮肤、头像/卡背/骰子/特效/KV 与全部难度。
/// </summary>
public sealed class AccountStore
{
    private readonly ConfigStore _configs;
    private readonly string _savePath;
    public SavedPlayerProfile Profile { get; private set; }

    public AccountStore(ConfigStore configs, string serverDataRoot)
    {
        _configs = configs;
        Directory.CreateDirectory(serverDataRoot);
        _savePath = Path.Combine(serverDataRoot, "player_save.json");
        LoadOrCreate();
    }

    private void LoadOrCreate()
    {
        if (File.Exists(_savePath))
        {
            try
            {
                Profile = JsonSerializer.Deserialize<SavedPlayerProfile>(File.ReadAllText(_savePath));
            }
            catch { }
        }
        Profile ??= new SavedPlayerProfile();
        Profile.AutoNick ??= IsPlaceholder(Profile.Nick);
        if (Profile.AutoNick == true)
            Profile.Nick = LocalNickname(Environment.UserName, Environment.MachineName);
        EnsureDefaultFashion();
        Save();
    }

    public void Save()
    {
        try
        {
            var opts = new JsonSerializerOptions { WriteIndented = true };
            File.WriteAllText(_savePath, JsonSerializer.Serialize(Profile, opts));
        }
        catch { }
    }

    public void EnsureDefaultFashion()
    {
        // 从 Item/Fashion 表获取各部位合法默认装扮 ID（1=头像, 2=背景, 3=卡背, 4=骰子, 5=击杀特效, 6=主页KV）
        int defHead = GetFirstFashionId(ItemType.AccountHeadShot, 71001);
        int defBg = GetFirstFashionId(ItemType.AccountBackground, 72001);
        int defCardBack = GetFirstFashionId(ItemType.CardBack, 73001);
        int defDice = GetFirstFashionId(ItemType.Dice, 74001);
        int defEffect = GetFirstFashionId(ItemType.Effect, 75001);
        int defKv = GetFirstFashionId(ItemType.Kv, 76001);

        if (_configs.Fashion != null)
        {
            if (_configs.Fashion.AccountHeadShots.Count > 0) defHead = _configs.Fashion.AccountHeadShots[0].Id;
            if (_configs.Fashion.AccountBackgrounds.Count > 0) defBg = _configs.Fashion.AccountBackgrounds[0].Id;
            if (_configs.Fashion.CardBacks.Count > 0) defCardBack = _configs.Fashion.CardBacks[0].Id;
            if (_configs.Fashion.Dices.Count > 0) defDice = _configs.Fashion.Dices[0].Id;
            if (_configs.Fashion.Effects.Count > 0) defEffect = _configs.Fashion.Effects[0].Id;
            var curKv = _configs.Fashion.KVDict.Values.FirstOrDefault(k => k.Current) ?? _configs.Fashion.KVDict.Values.FirstOrDefault();
            if (curKv != null) defKv = curKv.Id;
        }

        for (int plan = 1; plan <= 3; plan++)
        {
            if (!Profile.FashionPlans.TryGetValue(plan, out var map) || map == null)
            {
                map = new Dictionary<int, int>();
                Profile.FashionPlans[plan] = map;
            }
            if (!map.ContainsKey(1)) map[1] = defHead;
            if (!map.ContainsKey(2)) map[2] = defBg;
            if (!map.ContainsKey(3)) map[3] = defCardBack;
            if (!map.ContainsKey(4)) map[4] = defDice;
            if (!map.ContainsKey(5)) map[5] = defEffect;
            if (!map.ContainsKey(6)) map[6] = defKv;
        }
        if (Profile.UsePlan < 1 || Profile.UsePlan > 3) Profile.UsePlan = 1;
    }

    private int GetFirstFashionId(ItemType type, int fallback)
    {
        if (_configs.Item == null) return fallback;
        var item = _configs.Item.Infos.FirstOrDefault(i => i.ItemType == type);
        return item?.Id ?? fallback;
    }

    private static bool IsPlaceholder(string value) =>
        string.IsNullOrWhiteSpace(value) || value.Trim() is "星趴离线玩家" or "SmokeTester";

    // Display name only. Neither Windows names nor hostnames are account identifiers.
    private static string LocalNickname(string user, string machine)
    {
        string name = user?.Trim() ?? "";
        if (name.Length == 0 || name.Equals("Administrator", StringComparison.OrdinalIgnoreCase)
            || name.Equals("DefaultAccount", StringComparison.OrdinalIgnoreCase)
            || name.Equals("Guest", StringComparison.OrdinalIgnoreCase)
            || name.Equals("User", StringComparison.OrdinalIgnoreCase))
        {
            name = machine?.Trim().ToLowerInvariant() ?? "";
        }
        return name.Length > 0 ? name : "本地玩家";
    }

    public AccountInfo BuildAccountInfo(string overrideNick = null)
    {
        // Ignore the stock mod nickname and test fixtures. An explicit in-game rename wins.
        if (Profile.AutoNick == true && !IsPlaceholder(overrideNick))
            UpdateNick(overrideNick);
        return new AccountInfo
        {
            AccountId = Profile.AccountId,
            Nick = Profile.Nick,
            PlayerId = Profile.PlayerId,
            Token = "offline_token",
            Plat = "pc",
            DeviceId = "offline_device",
            SteamId = "0"
        };
    }

    public Player BuildFullUnlockedPlayer()
    {
        EnsureDefaultFashion();
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        var player = new Player
        {
            Id = Profile.PlayerId,
            Nick = Profile.Nick,
            Level = 30,
            Exp = 0,
            UsePlan = Profile.UsePlan,
            CreateTime = now - 86400 * 30,
            SaveTime = now,
            LoginTime = now,
            UpdateTime = now,
            NextOverDayTime = now + 86400,
            NextOverWeekTime = now + 86400 * 7,
            NextOverMonthTime = now + 86400 * 30,
            ServerId = "1",
            Plat = "pc",
            DeviceId = "offline_device",
            SteamId = "0",
            UnLockDifficulty = 99,
            WinCount = 10,
            OnlineStatus = 1,
            GameServerId = 1,
            RoomServerId = 1,
            ClientData = new ClientData(),
            ShowPlayer = new ShowPlayerInfo
            {
                StandingPainting = 101,
                IsShowData = true,
                IsShowFight = true,
                PraiseNum = 99
            },
            Task = new TaskInfo { IsTeaching = true },
            BattlePass = new BattlePass { DefId = 1, Lv = 50, Exp = 0, Gear = 1 },
            Friends = new FriendList(),
            ShopInfo = new PlayerShopInfo { LastResetTime = now },
            InviteInfo = new InviteInfo(),
            MissionMod = new MissionMod(),
            CreditInfo = new CreditInfo { DeductScore = 0 },
            SportsMeetInfo = new SportsMeetInfo
            {
                IsKnockoutMatch = true,
                IsFinalMatch = true,
                PassMapIds = { 83001, 83002, 83003 }
            },
            ReturnInfo = new ReturnInfo(),
            GuildInfo = new PlayerGuildInfo(),
            TagInfo = new PlayerTagInfo()
        };

        // 预填商店各页签随机商品与购买记录容器，防止 StoreLogic.GetDailyRefresh 空引用
        for (int tab = 1; tab <= 10; tab++)
        {
            player.ShopInfo.ShopRandomItem[tab] = new ShopRandomItem();
            player.ShopInfo.Record[tab] = new ShopBuyRecord();
            player.ShopInfo.RechargeRecord[tab] = new ShopBuyRecord();
            player.ShopInfo.FirstBuy[tab] = new RechargeBuyFirst();
        }

        // 标记全部新手教程与引导均已完成，登录直接进入主大厅（不触发地图 1001/1002 强制教学）
        player.Task.Condition[1] = 1;
        int[] completedGuides =
        {
            1, 2, 3, 4, 5, 6, 7, 8, 9, 10,
            23, 24, 26, 201,
            1001, 1002, 1003, 1004, 1005, 1006, 1007,
            2001, 10011, 100111
        };
        foreach (int g in completedGuides)
        {
            player.ClientData.GuideData[g] = 1;
        }
        foreach (var kv in Profile.ClientSettings)
        {
            player.ClientData.SettingData[kv.Key] = kv.Value;
        }

        // 装扮方案
        foreach (var kv in Profile.FashionPlans.OrderBy(x => x.Key))
        {
            var fp = new FashionPlan { Plan = kv.Key };
            foreach (var slot in kv.Value)
            {
                fp.Fashion[slot.Key] = slot.Value;
            }
            player.FashionPlan.Add(fp);
        }

        // 解锁全部已实装角色（满级 6 级 + 自动解锁该角色全部官方潜能突破）
        if (_configs.Character != null)
        {
            int maxPveLv = _configs.GetMaxPveHeroLevel();
            foreach (var ch in _configs.Character.Infos.Where(_configs.IsValidPlayableHero))
            {
                int adorn = Profile.HeroSkins.TryGetValue(ch.Id, out int savedAdorn) && savedAdorn != 0
                    ? savedAdorn
                    : _configs.GetDefaultStandingPaintingItemId(ch.Id);
                var strengthen = new PveHeroStrengthen { Level = maxPveLv, Exp = 0 };
                strengthen.Talent.AddRange(_configs.GetHeroBreakIds(ch.Id));
                player.RoleCard[ch.Id] = new RoleCard
                {
                    DefId = ch.Id,
                    Lv = 10,
                    Exp = 9999,
                    UseAdorn = adorn,
                    IsBreakThrough = true,
                    Collected = true,
                    FightCount = 1,
                    PveStrengthen = strengthen
                };
            }
        }

        // 解锁全部皮肤、头像、卡背、骰子、特效、KV、货币与常规道具
        if (_configs.Item != null)
        {
            foreach (var item in _configs.Item.Infos)
            {
                if (item.Id <= 0) continue;
                int count = item.ItemType == ItemType.Currency ? 999999 : 1;
                player.BagItems.Add(new ItemEtc
                {
                    ItemId = item.Id,
                    Count = count
                });
            }
        }

        // 标记全部地图为已通关，避免卡 PVE 首次强制教学弹窗
        if (_configs.Map != null)
        {
            foreach (var m in _configs.Map.Infos)
            {
                player.WinMap[m.Id] = 1;
            }
        }

        return player;
    }

    /// <summary>
    /// 构造用于房间内传输的轻量宿主玩家对象，避免重复携带全量背包/商店导致房间包体积膨胀。
    /// </summary>
    public Player BuildRoomHostPlayer()
    {
        EnsureDefaultFashion();
        var p = new Player
        {
            Id = Profile.PlayerId,
            Nick = Profile.Nick,
            IsBot = false,
            Slot = 0,
            ChangeSlot = 0,
            RoomReady = true,
            Progress = 0,
            Level = 30,
            UsePlan = Profile.UsePlan,
            OnlineStatus = 1,
            GameServerId = 1,
            RoomServerId = 1,
            ShowPlayer = new ShowPlayerInfo { StandingPainting = 101, IsShowData = true, IsShowFight = true, PraiseNum = 99 },
            BattlePass = new BattlePass { DefId = 1, Lv = 50, Exp = 0, Gear = 1 }
        };

        int planKey = Profile.FashionPlans.ContainsKey(Profile.UsePlan) ? Profile.UsePlan : 1;
        var fp = new FashionPlan { Plan = planKey };
        foreach (var kv in Profile.FashionPlans[planKey])
        {
            fp.Fashion[kv.Key] = kv.Value;
        }
        p.FashionPlan.Add(fp);

        // 保留已选皮肤映射与满级 6 级潜能突破，供房间选人与进图读取
        if (_configs.Character != null)
        {
            int maxPveLv = _configs.GetMaxPveHeroLevel();
            foreach (var ch in _configs.Character.Infos.Where(_configs.IsValidPlayableHero))
            {
                int adorn = Profile.HeroSkins.TryGetValue(ch.Id, out int savedAdorn) && savedAdorn != 0
                    ? savedAdorn
                    : _configs.GetDefaultStandingPaintingItemId(ch.Id);
                var strengthen = new PveHeroStrengthen { Level = maxPveLv, Exp = 0 };
                strengthen.Talent.AddRange(_configs.GetHeroBreakIds(ch.Id));
                p.RoleCard[ch.Id] = new RoleCard
                {
                    DefId = ch.Id,
                    Lv = 10,
                    IsBreakThrough = true,
                    UseAdorn = adorn,
                    PveStrengthen = strengthen
                };
            }
        }
        return p;
    }

    public Player BuildBotPlayer(int slotIndex, int botIndex)
    {
        EnsureDefaultFashion();
        long botId = 90000 + botIndex;
        string[] botNames = { "星趴Bot·露娜", "星趴Bot·咪呜", "星趴Bot·小星" };
        string nick = botNames[(botIndex - 1) % botNames.Length];

        var p = new Player
        {
            Id = botId,
            Nick = nick,
            IsBot = true,
            Slot = slotIndex,
            ChangeSlot = slotIndex,
            RoomReady = true,
            Progress = 100,
            Level = 30,
            UsePlan = 1,
            ShowPlayer = new ShowPlayerInfo { StandingPainting = 101 + botIndex },
            BattlePass = new BattlePass { Gear = 0 }
        };

        var fp = new FashionPlan { Plan = 1 };
        foreach (var kv in Profile.FashionPlans[1])
        {
            fp.Fashion[kv.Key] = kv.Value;
        }
        p.FashionPlan.Add(fp);
        return p;
    }

    public void UpdateFashion(int plan, IDictionary<int, int> fashion)
    {
        if (!Profile.FashionPlans.TryGetValue(plan, out var map))
        {
            map = new Dictionary<int, int>();
            Profile.FashionPlans[plan] = map;
        }
        foreach (var kv in fashion)
        {
            map[kv.Key] = kv.Value;
        }
        Save();
    }

    public void SelectFashionPlan(int plan)
    {
        Profile.UsePlan = plan;
        Save();
    }

    public void UpdateHeroSkin(int heroId, int itemId)
    {
        Profile.HeroSkins[heroId] = itemId;
        Save();
    }

    public void UpdateNick(string nick)
    {
        if (!string.IsNullOrWhiteSpace(nick))
        {
            Profile.AutoNick = false;
            Profile.Nick = nick.Trim();
            Save();
        }
    }
}
