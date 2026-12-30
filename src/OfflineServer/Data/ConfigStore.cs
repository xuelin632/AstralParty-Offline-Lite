using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Google.Protobuf;

namespace OfflineServer.Data;

public sealed class MapNodeData
{
    public int Id { get; set; }
    public int LandType { get; set; }
    public int InitDirLandId { get; set; }
    public int PlayerSerialNumber { get; set; }
    public int JumpNodeId { get; set; }
    public List<int> NeighborLandIds { get; set; } = new();
}

public sealed class MapTopologyData
{
    public string AssetName { get; set; } = "";
    public List<MapNodeData> Nodes { get; set; } = new();
}

/// <summary>
/// 统一加载客户端导出的 3.3.0 静态配置表与 28 张地图棋盘拓扑。
/// 优先读取 ServerData\configs。
/// </summary>
public sealed class ConfigStore
{
    public string ConfigDir { get; }
    public string FallbackConfigDir { get; }
    public string MapDir { get; }

    public ChoosingTimeLimitConfigure ChoosingTime { get; private set; }
    public CharacterConfigure Character { get; private set; }
    public SkinConfigure Skin { get; private set; }
    public ItemConfigure Item { get; private set; }
    private HashSet<int> _shortChats = new();
    private HashSet<int> _expressions = new();
    internal bool IsExpression(int id) => _expressions.Contains(id);
    internal bool IsShortChat(int id) => _shortChats.Contains(id);
    public CardConfigure Card { get; private set; }
    public MapConfigure Map { get; private set; }
    public MonsterConfigure Monster { get; private set; }
    public EventConfigure Event { get; private set; }
    public MapEventConfigure MapEvent { get; private set; }
    public DestinyConfigure Destiny { get; private set; }
    public DivinationConfigure Divination { get; private set; }
    public LandConfigure Land { get; private set; }
    public MutatorConfigure Mutator { get; private set; }
    public RoundConfigure Round { get; private set; }
    public RelicConfigure Relic { get; private set; }
    public FashionConfigure Fashion { get; private set; }
    public SkillConfigure Skill { get; private set; }
    public BuffConfigure Buff { get; private set; }
    public UpgradeConfigure Upgrade { get; private set; }
    public BotConfigure Bot { get; private set; }
    public GameModeConfigure GameMode { get; private set; }
    public GlobalConfigure Global { get; private set; }
    public PVEMissionConfigure PVEMission { get; private set; }
    public PVENurturanceConfigure PVENurturance { get; private set; }
    public SummonConfigure Summon { get; private set; }
    public STRPVEMissionConfigure STRPVEMission { get; private set; }
    public STRPVENurturanceConfigure STRPVENurturance { get; private set; }
    public STRCharacterConfigure STRCharacter { get; private set; }
    public STRSkinConfigure STRSkin { get; private set; }
    public STRMapConfigure STRMap { get; private set; }
    public STRCardConfigure STRCard { get; private set; }
    public STRSkillConfigure STRSkill { get; private set; }
    public STRBuffConfigure STRBuff { get; private set; }
    public STRRelicConfigure STRRelic { get; private set; }
    public STRMonsterConfigure STRMonster { get; private set; }
    public STREventConfigure STREvent { get; private set; }
    public STRMapEventConfigure STRMapEvent { get; private set; }
    public STRDestinyConfigure STRDestiny { get; private set; }
    public STRDivinationConfigure STRDivination { get; private set; }
    public LuckyStarBattleConfigure LuckyStarBattle { get; private set; }
    public STRLuckyStarBattleConfigure STRLuckyStarBattle { get; private set; }
    public STRMutatorConfigure STRMutator { get; private set; }
    public STRSummonConfigure STRSummon { get; private set; }

    public Dictionary<string, MapTopologyData> MapsByAsset { get; } = new(StringComparer.OrdinalIgnoreCase);

    public ConfigStore(string serverDataRoot, string fallbackGameDataDir)
    {
        ConfigDir = Path.Combine(serverDataRoot, "configs");
        MapDir = Path.Combine(serverDataRoot, "maps");
        FallbackConfigDir = fallbackGameDataDir;
        Reload();
    }

    public void Reload()
    {
        ChoosingTime = TryLoad("ChoosingTimeLimit.bin", ChoosingTimeLimitConfigure.Parser) ?? ChoosingTime;
        Character = TryLoad("Character.bin", CharacterConfigure.Parser) ?? Character;
        Skin = TryLoad("Skin.bin", SkinConfigure.Parser) ?? Skin;
        Item = TryLoad("Item.bin", ItemConfigure.Parser) ?? Item;
        _expressions = Item?.Infos.Where(x => x.ItemType == ItemType.HeroExpression && x.Id > 0)
            .Select(x => x.Id).ToHashSet() ?? new();
        var chat = TryLoad("Chat.bin", ChatConfigure.Parser);
        // Clients send ChatID, not the position of a button. Older exports omitted Chat.bin.
        _shortChats = chat?.Infos.Count > 0 ? chat.Infos.Where(x => x.ChatID > 0).Select(x => x.ChatID).ToHashSet() :
            new HashSet<int> { 10001,10002,10003,10004,10005,10006,20001,20002,20003,20004,20005,20006,
                20011,20012,21007,21008,21009,21010,21013,21014,21016,23001,23002,23003,
                30001,30002,30003,30004,30005,30006,30007,30008 };
        Card = TryLoad("Card.bin", CardConfigure.Parser) ?? Card;
        Map = TryLoad("Map.bin", MapConfigure.Parser) ?? Map;
        Monster = TryLoad("Monster.bin", MonsterConfigure.Parser) ?? Monster;
        Event = TryLoad("Event.bin", EventConfigure.Parser) ?? Event;
        MapEvent = TryLoad("MapEvent.bin", MapEventConfigure.Parser) ?? MapEvent;
        Destiny = TryLoad("Destiny.bin", DestinyConfigure.Parser) ?? Destiny;
        Divination = TryLoad("Divination.bin", DivinationConfigure.Parser) ?? Divination;
        Land = TryLoad("Land.bin", LandConfigure.Parser) ?? Land;
        Mutator = TryLoad("Mutator.bin", MutatorConfigure.Parser) ?? Mutator;
        Round = TryLoad("Round.bin", RoundConfigure.Parser) ?? Round;
        Relic = TryLoad("Relic.bin", RelicConfigure.Parser) ?? Relic;
        Fashion = TryLoad("Fashion.bin", FashionConfigure.Parser) ?? Fashion;
        Skill = TryLoad("Skill.bin", SkillConfigure.Parser) ?? Skill;
        Buff = TryLoad("Buff.bin", BuffConfigure.Parser) ?? Buff;
        Upgrade = TryLoad("Upgrade.bin", UpgradeConfigure.Parser) ?? Upgrade;
        Bot = TryLoad("Bot.bin", BotConfigure.Parser) ?? Bot;
        GameMode = TryLoad("GameMode.bin", GameModeConfigure.Parser) ?? GameMode;
        Global = TryLoad("Global.bin", GlobalConfigure.Parser) ?? Global;
        PVEMission = TryLoad("PVEMission.bin", PVEMissionConfigure.Parser) ?? PVEMission;
        PVENurturance = TryLoad("PVENurturance.bin", PVENurturanceConfigure.Parser) ?? PVENurturance;
        Summon = TryLoad("Summon.bin", SummonConfigure.Parser) ?? Summon;
        STRPVEMission = TryLoad("STRPVEMission.bin", STRPVEMissionConfigure.Parser) ?? STRPVEMission;
        STRPVENurturance = TryLoad("STRPVENurturance.bin", STRPVENurturanceConfigure.Parser) ?? STRPVENurturance;
        STRCharacter = TryLoad("STRCharacter.bin", STRCharacterConfigure.Parser) ?? STRCharacter;
        STRSkin = TryLoad("STRSkin.bin", STRSkinConfigure.Parser) ?? STRSkin;
        STRMap = TryLoad("STRMap.bin", STRMapConfigure.Parser) ?? STRMap;
        STRCard = TryLoad("STRCard.bin", STRCardConfigure.Parser) ?? STRCard;
        STRSkill = TryLoad("STRSkill.bin", STRSkillConfigure.Parser) ?? STRSkill;
        STRBuff = TryLoad("STRBuff.bin", STRBuffConfigure.Parser) ?? STRBuff;
        STRRelic = TryLoad("STRRelic.bin", STRRelicConfigure.Parser) ?? STRRelic;
        STRMonster = TryLoad("STRMonster.bin", STRMonsterConfigure.Parser) ?? STRMonster;
        STREvent = TryLoad("STREvent.bin", STREventConfigure.Parser) ?? STREvent;
        STRMapEvent = TryLoad("STRMapEvent.bin", STRMapEventConfigure.Parser) ?? STRMapEvent;
        STRDestiny = TryLoad("STRDestiny.bin", STRDestinyConfigure.Parser) ?? STRDestiny;
        STRDivination = TryLoad("STRDivination.bin", STRDivinationConfigure.Parser) ?? STRDivination;
        LuckyStarBattle = TryLoad("LuckyStarBattle.bin", LuckyStarBattleConfigure.Parser) ?? LuckyStarBattle;
        STRLuckyStarBattle = TryLoad("STRLuckyStarBattle.bin", STRLuckyStarBattleConfigure.Parser) ?? STRLuckyStarBattle;
        STRMutator = TryLoad("STRMutator.bin", STRMutatorConfigure.Parser) ?? STRMutator;
        STRSummon = TryLoad("STRSummon.bin", STRSummonConfigure.Parser) ?? STRSummon;

        LoadAllMaps();
    }

    private T TryLoad<T>(string fileName, MessageParser<T> parser) where T : class, IMessage<T>
    {
        string p1 = Path.Combine(ConfigDir, fileName);
        string p2 = Path.Combine(FallbackConfigDir, fileName);
        string path = File.Exists(p1) ? p1 : (File.Exists(p2) ? p2 : null);
        if (path == null) return null;
        try
        {
            return parser.ParseFrom(File.ReadAllBytes(path));
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[ConfigStore] 加载 {fileName} 失败: {ex.Message}");
            return null;
        }
    }

    private void LoadAllMaps()
    {
        if (!Directory.Exists(MapDir)) return;
        foreach (string file in Directory.GetFiles(MapDir, "*.json"))
        {
            try
            {
                var topo = JsonSerializer.Deserialize<MapTopologyData>(File.ReadAllText(file));
                if (topo != null && !string.IsNullOrEmpty(topo.AssetName) && topo.Nodes.Count > 0)
                {
                    MapsByAsset[topo.AssetName] = topo;
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[ConfigStore] 加载地图拓扑 {Path.GetFileName(file)} 失败: {ex.Message}");
            }
        }
    }

    public string GetMapAssetName(int mapId, int mapIndex = 0)
    {
        if (Map != null && Map.InfoDict.TryGetValue(mapId, out var info))
        {
            if (mapIndex >= 0 && mapIndex < info.Mids.Count)
            {
                int sceneId = info.Mids[mapIndex];
                if (Map.SceneDict.TryGetValue(sceneId, out var sc))
                {
                    return sc.AssetName;
                }
            }
        }
        return "Map_003";
    }

    public MapTopologyData GetMapTopology(int mapId, int mapIndex = 0)
    {
        string asset = GetMapAssetName(mapId, mapIndex);
        if (MapsByAsset.TryGetValue(asset, out var topo)) return topo;
        if (MapsByAsset.TryGetValue("Map_003", out var fallback)) return fallback;
        return MapsByAsset.Values.FirstOrDefault();
    }

    public string GetHeroName(int heroId)
    {
        if (Character != null && Character.InfoDict.TryGetValue(heroId, out var info) &&
            STRCharacter != null && STRCharacter.LocalDict.TryGetValue(info.NameID, out var loc))
        {
            return loc.Simplified;
        }
        return $"Hero_{heroId}";
    }

    public int GetDefaultStandingPaintingItemId(int heroId)
    {
        if (Character == null) return 0;
        if (!Character.InfoDict.TryGetValue(heroId, out var ch)) return 0;
        if (Skin != null && Skin.StandingPaintingDict.TryGetValue(ch.StandingPainting, out var sp))
        {
            var def = sp.SkinStandingPaintingConfigureItems.FirstOrDefault(x => x.IsDefault)
                      ?? sp.SkinStandingPaintingConfigureItems.FirstOrDefault();
            if (def != null && def.ItemID > 0) return def.ItemID;
        }
        // Skin.bin 缺失该角色配置时（如苍鲤 130），按官方道具规则从 Item.bin 回退匹配默认立绘
        if (Item != null)
        {
            int expectedDefaultId = 100000000 + heroId * 1000 + 1;
            var exact = Item.Infos.FirstOrDefault(i => i.ItemType == ItemType.HeroStandingPainting && i.Id == expectedDefaultId);
            if (exact != null) return exact.Id;
            int prefix = 100000 + heroId;
            var fallback = Item.Infos.FirstOrDefault(i => i.ItemType == ItemType.HeroStandingPainting && i.Id / 1000 == prefix);
            if (fallback != null) return fallback.Id;
        }
        return 0;
    }

    public bool IsValidPlayableHero(CharacterInfoConfigure ch)
    {
        if (ch == null || ch.HeroType != CharacterType.Hero) return false;
        // 过滤缺少文本名称或立绘配置的未实装占位角色
        if (STRCharacter != null && !STRCharacter.LocalDict.ContainsKey(ch.NameID)) return false;
        if (GetDefaultStandingPaintingItemId(ch.Id) == 0) return false;
        return true;
    }

    public List<int> GetAllPlayableHeroIds()
    {
        if (Character == null) return new List<int> { 101, 102, 103, 104 };
        var list = Character.Infos
            .Where(IsValidPlayableHero)
            .Select(c => c.Id)
            .ToList();
        return list.Count > 0 ? list : new List<int> { 101, 102, 103, 104 };
    }

    public int GetDefaultMapDifficultyId(int mapId, int requestedDifficulty)
    {
        if (Map != null && Map.InfoDict.TryGetValue(mapId, out var info) && info.DifficultyIds.Count > 0)
        {
            if (requestedDifficulty > 0 && info.DifficultyIds.Contains(requestedDifficulty))
            {
                return requestedDifficulty;
            }
            return info.DifficultyIds[0];
        }
        if (Map != null && Map.GameDifficultyDict.ContainsKey(mapId))
        {
            return mapId;
        }
        return 0;
    }

    public bool IsPveMode(int mapType)
    {
        if (GameMode != null && GameMode.InfoDict.TryGetValue(mapType, out var gm))
        {
            return gm.MapModeGroup == 1;
        }
        return mapType == 4 || mapType == 6 || mapType == 9 || mapType == 10 || mapType == 12 || mapType == 13;
    }

    public MapGameDifficultyConfigureItem GetMapDifficultyItem(int mapId, int mapDiffId, int difficulty)
    {
        if (Map == null) return null;
        int key = mapDiffId > 0 ? mapDiffId : GetDefaultMapDifficultyId(mapId, difficulty);
        if (key == 0 || !Map.GameDifficultyDict.TryGetValue(key, out var gd) || gd.MapGameDifficultyConfigureItems.Count == 0)
        {
            return null;
        }
        // 客户端 Room.Difficulty 为 0-based 难度索引（0=简单, 1=普通, 2=噩梦, 3=疯狂, 4=极限）
        int idx = Math.Clamp(difficulty, 0, gd.MapGameDifficultyConfigureItems.Count - 1);
        return gd.MapGameDifficultyConfigureItems.FirstOrDefault(x => x.Index == idx)
               ?? gd.MapGameDifficultyConfigureItems[idx];
    }

    public int GetMaxPveHeroLevel()
    {
        if (PVENurturance != null && PVENurturance.Levelups.Count > 0)
        {
            return PVENurturance.Levelups.Max(x => x.Id);
        }
        return 6;
    }

    public List<int> GetHeroBreakIds(int heroId)
    {
        if (Character != null && Character.InfoDict.TryGetValue(heroId, out var ch) && ch.PveBreak.Count > 0)
        {
            return ch.PveBreak.ToList();
        }
        return new List<int>();
    }

    public sealed class HeroPveStarBonus
    {
        public int Gold;
        public int MaxHp;
        public int Atk;
        public int Def;
        public int MoveSpeed;
    }

    public sealed class HeroPveNurturanceProfile
    {
        public int InitGoldBonus;
        public int InitReRollBonus;
        public int ReRollPerStar;
        public Dictionary<int, HeroPveStarBonus> StarBonuses { get; } = new();
    }

    private static int ParseSignedBonus(string text, string keyword)
    {
        int idx = text.IndexOf(keyword, StringComparison.Ordinal);
        if (idx < 0) return 0;
        int pos = idx + keyword.Length;
        while (pos < text.Length && (text[pos] == '+' || text[pos] == '＋')) pos++;
        int val = 0;
        while (pos < text.Length && char.IsDigit(text[pos]))
        {
            val = val * 10 + (text[pos] - '0');
            pos++;
        }
        return val;
    }

    /// <summary>
    /// 严格按官方 PVENurturance.bin + STRPVENurturance.bin 解析指定角色在 pveLv 等级下已解锁的全部局外养成强化。
    /// </summary>
    public HeroPveNurturanceProfile GetHeroPveNurturanceProfile(int heroId, int pveLv)
    {
        var profile = new HeroPveNurturanceProfile();
        if (pveLv <= 0 || PVENurturance == null || STRPVENurturance == null) return profile;
        if (!PVENurturance.EnhancementDict.TryGetValue(heroId, out var enh)) return profile;

        foreach (var item in enh.PVENurturanceEnhancementConfigureItems)
        {
            if (item.Lv > pveLv) continue;
            if (!STRPVENurturance.LocalDict.TryGetValue(item.DescriptionID, out var loc)) continue;
            string txt = loc.Simplified ?? "";
            if (string.IsNullOrEmpty(txt)) continue;

            if (txt.Contains("初始星币"))
            {
                profile.InitGoldBonus += ParseSignedBonus(txt, "初始星币");
            }
            else if (txt.Contains("获得星星时") && txt.Contains("重选次数"))
            {
                profile.ReRollPerStar += 1;
            }
            else if (txt.Contains("强化筹码重选次数"))
            {
                int n = 0;
                foreach (char c in txt) if (char.IsDigit(c)) { n = c - '0'; break; }
                profile.InitReRollBonus += Math.Max(1, n);
            }
            else
            {
                int star = 0;
                if (txt.Contains("达到1星")) star = 1;
                else if (txt.Contains("达到2星")) star = 2;
                else if (txt.Contains("达到3星")) star = 3;
                if (star > 0)
                {
                    if (!profile.StarBonuses.TryGetValue(star, out var sb))
                    {
                        sb = new HeroPveStarBonus();
                        profile.StarBonuses[star] = sb;
                    }
                    sb.Atk += ParseSignedBonus(txt, "攻击力");
                    sb.Def += ParseSignedBonus(txt, "防御力");
                    sb.MaxHp += ParseSignedBonus(txt, "生命值上限");
                    sb.MoveSpeed += ParseSignedBonus(txt, "移动速度");
                    if (txt.Contains("获得10星币")) sb.Gold += 10;
                    else if (txt.Contains("星币+")) sb.Gold += ParseSignedBonus(txt, "星币");
                }
            }
        }
        return profile;
    }

    public int GetHeroActiveSkillId(int heroId, bool isPve, int pveTalentId = 0)
    {
        if (Character == null || !Character.InfoDict.TryGetValue(heroId, out var ch)) return 0;
        if (isPve && pveTalentId > 0 && PVENurturance != null &&
            PVENurturance.BreakDict.TryGetValue(pveTalentId, out var bk) &&
            bk.ReplaceActiveSkill > 0)
        {
            return bk.ReplaceActiveSkill;
        }
        if (isPve && ch.PveActiveSkill > 0) return ch.PveActiveSkill;
        return ch.ActiveSkill;
    }

    public string GetSkillName(int skillId)
    {
        if (Skill != null && Skill.InfoDict.TryGetValue(skillId, out var sk) &&
            STRSkill != null && STRSkill.LocalDict.TryGetValue(sk.NameID, out var loc))
        {
            return loc.Simplified;
        }
        return $"Skill_{skillId}";
    }

    public string GetSkillDesc(int skillId)
    {
        if (Skill != null && Skill.InfoDict.TryGetValue(skillId, out var sk) &&
            STRSkill != null && STRSkill.LocalDict.TryGetValue(sk.DescID, out var loc))
        {
            return loc.Simplified;
        }
        return "";
    }

    public string GetMonsterName(int monsterId)
    {
        if (Monster != null && Monster.InfoDict.TryGetValue(monsterId, out var mon) &&
            STRMonster != null && STRMonster.LocalDict.TryGetValue(mon.NameID, out var loc))
        {
            return loc.Simplified;
        }
        return $"Monster_{monsterId}";
    }

    /// <summary>
    /// 读取指定怪物在当前难度下标（0=简单, 1=普通, 2=噩梦, 3=疯狂, 4=极限）下的完整难度配置项（含血攻防与 PVE 技能表）。
    /// </summary>
    public MonsterAttributeConfigureItem GetMonsterAttributeForDifficulty(int monsterId, int difficultyIndex)
    {
        if (Monster != null && Monster.AttributeDict.TryGetValue(monsterId, out var attr) && attr.MonsterAttributeConfigureItems.Count > 0)
        {
            int idx = Math.Clamp(difficultyIndex, 0, attr.MonsterAttributeConfigureItems.Count - 1);
            return attr.MonsterAttributeConfigureItems.FirstOrDefault(x => x.Index == idx)
                   ?? attr.MonsterAttributeConfigureItems[idx];
        }
        return null;
    }

    /// <summary>
    /// 读取指定怪物在当前难度下标（0=简单, 1=普通, 2=噩梦, 3=疯狂, 4=极限）下的官方真实血量/攻击/防御。
    /// </summary>
    public (int Blood, int Attack, int Defense) GetMonsterStatsForDifficulty(int monsterId, int difficultyIndex)
    {
        var item = GetMonsterAttributeForDifficulty(monsterId, difficultyIndex);
        if (item != null)
        {
            return (Math.Max(1, item.Blood), item.Attack, item.Defense);
        }
        if (Monster != null && Monster.InfoDict.TryGetValue(monsterId, out var mon))
        {
            return (Math.Max(1, mon.Blood), mon.Attack, mon.Defense);
        }
        return (6, 1, 0);
    }

    public string GetMapEventDesc(int mapEventId)
    {
        if (MapEvent != null && MapEvent.InfoDict.TryGetValue(mapEventId, out var me) &&
            MapEvent.MapEventCardDict.TryGetValue(me.CardID, out var card) &&
            STRMapEvent != null && STRMapEvent.LocalDict.TryGetValue(card.DescId, out var loc))
        {
            return loc.Simplified;
        }
        return "";
    }

    public string GetEventName(int eventId)
    {
        if (Event != null && Event.InfoDict.TryGetValue(eventId, out var e) &&
            STREvent != null && STREvent.LocalDict.TryGetValue(e.NameID, out var loc))
        {
            return loc.Simplified;
        }
        return $"Event_{eventId}";
    }

    public PVEMissionInfoConfigure GetPveMission(int missionId)
    {
        if (PVEMission != null && PVEMission.InfoDict.TryGetValue(missionId, out var m))
        {
            return m;
        }
        return null;
    }

    public PVEMissionClueConfigure GetPveClue(int clueId)
    {
        if (PVEMission != null && PVEMission.ClueDict.TryGetValue(clueId, out var clue))
        {
            return clue;
        }
        return null;
    }

    public IReadOnlyList<PVEMissionClueConfigure> GetAllPveClues()
    {
        return PVEMission != null ? PVEMission.Clues : Array.Empty<PVEMissionClueConfigure>();
    }

    public string GetPveMissionText(int strId)
    {
        if (STRPVEMission != null && STRPVEMission.LocalDict.TryGetValue(strId, out var loc))
        {
            return loc.Simplified ?? "";
        }
        return "";
    }

    public string GetRelicName(int relicId)
    {
        if (Relic != null && Relic.InfoDict.TryGetValue(relicId, out var r) &&
            STRRelic != null && STRRelic.LocalDict.TryGetValue(r.NameID, out var loc))
        {
            return loc.Simplified;
        }
        return $"Relic_{relicId}";
    }

    public string GetRelicDesc(int relicId)
    {
        if (Relic != null && Relic.InfoDict.TryGetValue(relicId, out var r) &&
            STRRelic != null && STRRelic.LocalDict.TryGetValue(r.DescID, out var loc))
        {
            return loc.Simplified ?? "";
        }
        return "";
    }

    public string GetBuffName(int buffId)
    {
        if (Buff != null && Buff.InfoDict.TryGetValue(buffId, out var b) &&
            STRBuff != null && STRBuff.LocalDict.TryGetValue(b.NameId, out var loc))
        {
            return loc.Simplified;
        }
        return $"Buff_{buffId}";
    }

    public string GetBuffDesc(int buffId)
    {
        if (Buff != null && Buff.InfoDict.TryGetValue(buffId, out var b) &&
            STRBuff != null && STRBuff.LocalDict.TryGetValue(b.DescId, out var loc))
        {
            return loc.Simplified ?? "";
        }
        return "";
    }

    public string GetCardName(int cardId)
    {
        if (Card != null && Card.InfoDict.TryGetValue(cardId, out var c) &&
            STRCard != null && STRCard.LocalDict.TryGetValue(c.NameID, out var loc))
        {
            return loc.Simplified;
        }
        return $"Card_{cardId}";
    }

    public string GetCardDesc(int cardId)
    {
        if (Card != null && Card.InfoDict.TryGetValue(cardId, out var c) &&
            STRCard != null && STRCard.LocalDict.TryGetValue(c.DescId, out var loc))
        {
            return loc.Simplified ?? "";
        }
        return "";
    }

    public int GetGlobalInt(string key, int fallback)
    {
        if (Global == null) return fallback;
        var item = Global.Datas.FirstOrDefault(d => string.Equals(d.Key, key, StringComparison.OrdinalIgnoreCase));
        if (item != null && int.TryParse(item.Value, out int val))
        {
            return val;
        }
        return fallback;
    }

    public int InitialGold => GetGlobalInt("GAME_INITIAL_GOLD", 6);
    public int InitialEffectCardCount => GetGlobalInt("GAME_INITIAL_EFFECTCARD_COUNT", 2);
    public int InitialCombatCardCount => GetGlobalInt("GAME_INITIAL_COMBATCARD_COUNT", 2);
    public int ShopFreeCardCount => GetGlobalInt("GAME_LAND_SHOP_FREECARDNUMB", 1);
    public int ShopCardPrice => 3;

    /// <summary>
    /// 按官方 GameMode.bin 返回当前模式每回合基础出牌数（Standard/PVE 为 1，Ultra 乱斗为 2）。
    /// </summary>
    public int GetBaseUseCardMaxNum(int mapType)
    {
        if (GameMode != null && GameMode.InfoDict.TryGetValue(mapType, out var gm))
        {
            return Math.Max(1, 1 + gm.CardNumFix);
        }
        return 1;
    }

    public int GetHandCardLimit(int mapType)
    {
        if (GameMode != null && GameMode.InfoDict.TryGetValue(mapType, out var gm) && gm.CardInHandLimit > 0)
        {
            return gm.CardInHandLimit;
        }
        return IsPveMode(mapType) ? 8 : GetGlobalInt("GAME_CARDINHAND_LIMIT", 7);
    }

    public int GetBattleCost(int mapType)
    {
        if (GameMode != null && GameMode.InfoDict.TryGetValue(mapType, out var gm) && gm.Battlecost > 0)
        {
            return gm.Battlecost;
        }
        return 3;
    }

    /// <summary>
    /// 按官方 GameMode.bin 返回当前模式主动技能冷却修正（如 Ultra 激战模式为 -1）。
    /// </summary>
    public int GetCoolDownFix(int mapType)
    {
        if (GameMode != null && GameMode.InfoDict.TryGetValue(mapType, out var gm))
        {
            return gm.CoolDownFix;
        }
        return 0;
    }

    public IReadOnlyList<int> GetGameModeBuffs(int mapType)
    {
        if (GameMode != null && GameMode.InfoDict.TryGetValue(mapType, out var gm) && gm.Buffs.Count > 0)
        {
            return gm.Buffs;
        }
        return Array.Empty<int>();
    }

    public IReadOnlyList<int> GetGameModeChristmasParams()
    {
        if (GameMode != null && GameMode.InfoDict.TryGetValue(7, out var gm) && gm.ChristmasParams.Count > 0)
        {
            return gm.ChristmasParams;
        }
        return Array.Empty<int>();
    }

    public GameModeAsymmetricalBattleConfigure GetAsymmetricalBattleConfig()
    {
        if (GameMode != null && GameMode.AsymmetricalBattles.Count > 0)
        {
            return GameMode.AsymmetricalBattles[0];
        }
        return null;
    }

    /// <summary>
    /// 依据官方地图难度配置判断是否启用了畸变词条机制（ExtraModes 含 Mutator 或 MutatorPool > 0）。
    /// </summary>
    public bool MapSupportsMutator(int mapId, int mapDiffId, int difficulty)
    {
        var diff = GetMapDifficultyItem(mapId, mapDiffId, difficulty);
        if (diff == null) return false;
        return diff.ExtraModes.Contains(PVEExtraModeType.Mutator) || diff.MutatorPool > 0;
    }

    /// <summary>
    /// 按玩家行动顺位与轮次计算发薪奖励（保留原 GetRoundDistributeReward 签名不变）。
    /// 官方 GameMode.bin DistributeResources 格式为 [interval, stageRound, tier1..tier5, cards, ...]。
    /// 当前官表未定义独立顺位偏移数组，第 stageRound 轮后按最高档位（tier5）发薪，后续如补录官服实录差异再接入 seatOrder 修正。
    /// </summary>
    public (int Gold, int Cards) GetRoundDistributeRewardForSeat(int mapType, int round, int difficulty, int seatOrder)
    {
        if (round <= 0) return (0, 0);
        if (GameMode != null)
        {
            // PVE 类模式（含 4/9/12/13）优先按 DifficultyDatas 读取对应难度发薪表
            if (IsPveMode(mapType) && difficulty >= 0 && GameMode.DifficultyDatas != null)
            {
                var dd = GameMode.DifficultyDatas.FirstOrDefault(x => (int)x.MapModeType == mapType)
                         ?? GameMode.DifficultyDatas.FirstOrDefault(x => (int)x.MapModeType == 4);
                var item = dd?.GameModeDifficultyDataConfigureItems?.FirstOrDefault(x => x.Index == difficulty);
                if (item != null && item.DistributeResources.Count >= 8)
                {
                    int dInterval = Math.Max(1, item.DistributeResources[0]);
                    if (round % dInterval != 0) return (0, 0);
                    int dCycleIdx = Math.Clamp((round / dInterval) - 1, 0, 4);
                    return (item.DistributeResources[2 + dCycleIdx], item.DistributeResources[7]);
                }
            }
            if (GameMode.InfoDict.TryGetValue(mapType, out var gm) && gm.DistributeResources.Count >= 8)
            {
                int interval = Math.Max(1, gm.DistributeResources[0]);
                if (round % interval != 0) return (0, 0);
                int stageRound = gm.DistributeResources[1];
                int cycleIdx = (!IsPveMode(mapType) && stageRound > 0 && round > stageRound && seatOrder >= 0)
                    ? 4
                    : Math.Clamp((round / interval) - 1, 0, 4);
                return (gm.DistributeResources[2 + cycleIdx], gm.DistributeResources[7]);
            }
        }
        return GetRoundDistributeReward(mapType, round, difficulty);
    }

    /// <summary>
    /// 严格按官方 GameMode.bin 的 DistributeResources（及 PVE DifficultyDatas 难度专表）计算每 N 轮发放的星币与抽牌数：
    /// PVE D0/D1 为 6 星币 + 1 牌，D2~D4 为 5 星币 + 1 牌；PVP 标准按轮次依次 5/7/8/9/10 星币 + 1 牌；激战 6/7/8/9/10 星币 + 2 牌。
    /// </summary>
    public (int Gold, int Cards) GetRoundDistributeReward(int mapType, int round, int difficulty = -1)
    {
        if (round <= 0) return (0, 0);
        if (GameMode != null)
        {
            // PVE 优先按难度专表 DifficultyDatas 读取（D0/D1 为 6 币，D2~D4 为 5 币）
            if (mapType == 4 && difficulty >= 0 && GameMode.DifficultyDatas != null)
            {
                foreach (var dd in GameMode.DifficultyDatas)
                {
                    if ((int)dd.MapModeType != mapType) continue;
                    var item = dd.GameModeDifficultyDataConfigureItems?.FirstOrDefault(x => x.Index == difficulty);
                    if (item != null && item.DistributeResources.Count >= 8)
                    {
                        int dInterval = Math.Max(1, item.DistributeResources[0]);
                        if (round % dInterval != 0) return (0, 0);
                        int dCycleIdx = Math.Clamp((round / dInterval) - 1, 0, 4);
                        return (item.DistributeResources[2 + dCycleIdx], item.DistributeResources[7]);
                    }
                }
            }
            if (GameMode.InfoDict.TryGetValue(mapType, out var gm) && gm.DistributeResources.Count >= 8)
            {
                int interval = Math.Max(1, gm.DistributeResources[0]);
                if (round % interval != 0) return (0, 0);
                int cycleIdx = Math.Clamp((round / interval) - 1, 0, 4);
                int gold = gm.DistributeResources[2 + cycleIdx];
                int cards = gm.DistributeResources[7];
                return (gold, cards);
            }
        }
        if (round % 3 != 0) return (0, 0);
        return (5, 1);
    }

    private static int ResolvePoolIdFromMapPool(object poolField)
    {
        if (poolField is int intId) return intId;
        if (poolField is System.Collections.IDictionary dict)
        {
            if (dict.Contains(0) && dict[0] is int d0 && d0 > 0) return d0;
            foreach (var v in dict.Values)
            {
                if (v is int iv && iv > 0) return iv;
            }
        }
        return 0;
    }

    /// <summary>
    /// 按官方 Card.bin 的 EffectPools 与 Map.bin 的 MapPoolDict 返回当前地图/模式的公共效果牌池（兼容 12.08 新卡池 10000/20000/21000 及旧池 1004/1001）。
    /// </summary>
    public List<CardInfoConfigure> GetPublicEffectCards(int mapId, int mapType)
    {
        if (Card == null) return new List<CardInfoConfigure>();
        CardEffectPoolConfigure pool = null;
        if (Map != null && mapId > 0 && Map.MapPoolDict.TryGetValue(mapId * 1000 + mapType, out var mapPool))
        {
            int pid = ResolvePoolIdFromMapPool(mapPool.EffectCardPool);
            if (pid > 0) Card.EffectPoolDict.TryGetValue(pid, out pool);
        }
        if (pool == null && Card.EffectPoolDict.TryGetValue(mapId, out var byMap))
        {
            pool = byMap;
        }
        else if (pool == null && Card.EffectPoolDict.TryGetValue(1000 + mapType, out var byMode))
        {
            pool = byMode;
        }
        if (pool == null)
        {
            // 12.08 新版主池：PVE=10000, PVP标准=20000, 超级乱斗=21000；旧版回退 1004/1001
            int[] fallbacks = IsPveMode(mapType)
                ? new[] { 10000, 1004 }
                : (mapType == 3 ? new[] { 21000, 1003, 20000, 1001 } : new[] { 20000, 1001 });
            foreach (int fid in fallbacks)
            {
                if (Card.EffectPoolDict.TryGetValue(fid, out pool)) break;
            }
        }

        if (pool != null && pool.CardEffectPoolConfigureItems.Count > 0)
        {
            var list = new List<CardInfoConfigure>();
            foreach (var item in pool.CardEffectPoolConfigureItems)
            {
                if (Card.InfoDict.TryGetValue(item.CardId, out var cfg) && cfg.IsPlayable && !cfg.IsDedicated)
                {
                    list.Add(cfg);
                }
            }
            if (list.Count > 0) return list;
        }

        return Card.Infos
            .Where(c => c.IsPlayable && !c.IsDedicated && c.CardNumb > 0 && (c.CardType == CardType.Effect || c.CardType == CardType.Counter))
            .ToList();
    }

    // 不可直接从公共牌堆抽出的条件/衍生卡（如 10010 全力攻击 只能由 10009 蓄力 衍生）
    private static readonly HashSet<int> NonDrawableDerivedCards = new() { 10010 };

    public bool IsNonDrawableDerivedCard(int cardId)
    {
        if (NonDrawableDerivedCards.Contains(cardId)) return true;
        if (Card != null && Card.InfoDict.TryGetValue(cardId, out var cfg) &&
            (cfg.CardType == CardType.Attack || cfg.CardType == CardType.Defend))
        {
            // 若该战斗牌被其他战斗牌的 Params/CardIds 指定为衍生目标，则禁止从公共牌堆直接抽到
            foreach (var other in Card.Infos)
            {
                if (other.Id == cardId) continue;
                if (other.CardIds.Contains(cardId)) return true;
                if (other.CardType == CardType.Attack || other.CardType == CardType.Defend)
                {
                    foreach (int p in other.Params)
                    {
                        if (p == cardId) return true;
                    }
                }
            }
        }
        return false;
    }

    public int RelicShopPrice => 10;

    /// <summary>
    /// 按官方 Card.bin 的 BattlePools 与 Map.bin 的 MapPoolDict 返回当前地图/模式的公共战斗牌池（兼容 12.08 新卡池 10000 含 10014 闪避反击）。
    /// </summary>
    public List<CardInfoConfigure> GetPublicBattleCards(int mapId, int mapType, CardType? filterType = null)
    {
        // 合作模式允许先买下高费牌，能否打出由战斗剩余费用决定。
        int maxModeCost = IsPveMode(mapType) ? int.MaxValue : GetBattleCost(mapType);
        if (Card == null) return new List<CardInfoConfigure>();
        CardBattlePoolConfigure pool = null;
        if (Map != null && mapId > 0 && Map.MapPoolDict.TryGetValue(mapId * 1000 + mapType, out var mapPool))
        {
            int pid = ResolvePoolIdFromMapPool(mapPool.BattleCardPool);
            if (pid > 0) Card.BattlePoolDict.TryGetValue(pid, out pool);
        }
        if (pool == null && Card.BattlePoolDict.TryGetValue(mapId, out var byMap))
        {
            pool = byMap;
        }
        else if (pool == null && Card.BattlePoolDict.TryGetValue(1000 + mapType, out var byMode))
        {
            pool = byMode;
        }
        if (pool == null)
        {
            int[] fallbacks = IsPveMode(mapType)
                ? new[] { 10000, 1004 }
                : (mapType == 3 ? new[] { 1003, 1001 } : new[] { 1001 });
            foreach (int fid in fallbacks)
            {
                if (Card.BattlePoolDict.TryGetValue(fid, out pool)) break;
            }
        }

        if (pool != null && pool.CardBattlePoolConfigureItems.Count > 0)
        {
            var list = new List<CardInfoConfigure>();
            foreach (var item in pool.CardBattlePoolConfigureItems)
            {
                if (Card.InfoDict.TryGetValue(item.CardId, out var cfg) && cfg.IsPlayable && !cfg.IsDedicated &&
                    !IsNonDrawableDerivedCard(cfg.Id) &&
                    cfg.Cost <= maxModeCost &&
                    (!filterType.HasValue || cfg.CardType == filterType.Value))
                {
                    list.Add(cfg);
                }
            }
            if (list.Count > 0) return list;
        }

        return Card.Infos
            .Where(c => c.IsPlayable && !c.IsDedicated && c.CardNumb > 0 &&
                        !IsNonDrawableDerivedCard(c.Id) &&
                        c.Cost <= maxModeCost &&
                        (c.CardType == CardType.Attack || c.CardType == CardType.Defend) &&
                        (!filterType.HasValue || c.CardType == filterType.Value))
            .ToList();
    }

    public List<CardInfoConfigure> GetPublicDeckCards(int mapId, int mapType, CardType? filterType = null)
    {
        if (filterType == CardType.Effect || filterType == CardType.Counter)
        {
            return GetPublicEffectCards(mapId, mapType);
        }
        if (filterType == CardType.Attack || filterType == CardType.Defend)
        {
            return GetPublicBattleCards(mapId, mapType, filterType);
        }
        var all = new List<CardInfoConfigure>();
        all.AddRange(GetPublicEffectCards(mapId, mapType));
        all.AddRange(GetPublicBattleCards(mapId, mapType));
        return all;
    }

    public List<CardInfoConfigure> GetPlayableCards(CardType? filterType = null)
    {
        return GetPublicDeckCards(0, 1, filterType);
    }

    public IReadOnlyList<int> GetLandParams(LandType lt)
    {
        if (Land != null && Land.InfoDict.TryGetValue((int)lt, out var info))
        {
            return info.Params;
        }
        return Array.Empty<int>();
    }

    public int GetDefaultUpgradePlan(int mapType)
    {
        return IsPveMode(mapType) ? 4 : (mapType == 3 ? 4 : 1);
    }

    /// <summary>
    /// 按房间模式与难度返回官方默认升星方案（保留原 GetDefaultUpgradePlan 签名不变）。
    /// PVE D0=5, D1-D4=4; 幸运星(11)=6; Standard/Ultra=GameMode.Upgrade[0](1)。
    /// </summary>
    public int GetDefaultUpgradePlanForRoom(int mapType, int difficulty)
    {
        if (GameMode != null)
        {
            if (IsPveMode(mapType) && difficulty >= 0 && GameMode.DifficultyDatas != null)
            {
                var dd = GameMode.DifficultyDatas.FirstOrDefault(x => (int)x.MapModeType == mapType)
                         ?? GameMode.DifficultyDatas.FirstOrDefault(x => (int)x.MapModeType == 4);
                var item = dd?.GameModeDifficultyDataConfigureItems?.FirstOrDefault(x => x.Index == difficulty);
                if (item != null && item.UpgradeId > 0)
                {
                    return item.UpgradeId;
                }
            }
            if (GameMode.InfoDict.TryGetValue(mapType, out var gm) && gm.Upgrade.Count > 0 && gm.Upgrade[0] > 0)
            {
                return gm.Upgrade[0];
            }
        }
        if (mapType == 11) return 6;
        if (IsPveMode(mapType)) return difficulty == 0 ? 5 : 4;
        return 1;
    }

    /// <summary>
    /// 按官方 Upgrade.bin 返回升星实际消耗星币数（Goldcost）；方案 1/2/3 为 0，方案 4/5/6 为实际扣费。
    /// </summary>
    public int GetUpgradeGoldCost(int upgradePlan, int currentLv)
    {
        if (Upgrade != null)
        {
            if (!Upgrade.DataDict.TryGetValue(upgradePlan, out var plan))
            {
                Upgrade.DataDict.TryGetValue(1, out plan);
            }
            if (plan != null && currentLv >= 0 && currentLv < plan.UpgradeDataConfigureItems.Count)
            {
                return Math.Max(0, plan.UpgradeDataConfigureItems[currentLv].Goldcost);
            }
        }
        return upgradePlan is 1 or 2 or 3 ? 0 : (currentLv + 1) * 15;
    }

    public int GetUpgradeGoldNeed(int upgradePlan, int currentLv)
    {
        if (Upgrade != null)
        {
            if (!Upgrade.DataDict.TryGetValue(upgradePlan, out var plan))
            {
                Upgrade.DataDict.TryGetValue(1, out plan);
            }
            if (plan != null && currentLv >= 0 && currentLv < plan.UpgradeDataConfigureItems.Count)
            {
                return Math.Max(1, plan.UpgradeDataConfigureItems[currentLv].Gold);
            }
        }
        return (currentLv + 1) * 15;
    }
}
