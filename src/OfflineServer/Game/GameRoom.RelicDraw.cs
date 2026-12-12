using party.model;

namespace OfflineServer.Game;

public sealed partial class GameRoom
{
    // 仅已生效的筹码参与流派计算。失效项仍由 IsRelicEligibleForRandomPoolLocked 排除。
    private sealed class RelicBuild
    {
        public readonly Dictionary<CharacterTagType, int> Points = new();
        public readonly HashSet<RelicKeyWordType> Keywords = new();
        public int KeywordLimit;
    }

    private RelicBuild GetRelicBuild(Hero hero)
    {
        var build = new RelicBuild();
        var config = _configs.Relic;
        int limit = config?.ParamsDict.Values.FirstOrDefault()?.KeyWordLimit ?? 0;
        build.KeywordLimit = limit > 0 ? limit : 2;
        if (config == null || hero == null) return build;

        config.CharacterRelicDict.TryGetValue(hero.HeroId, out var role);
        var points = build.Points;
        points[CharacterTagType.Attack] = role?.AttackPt ?? 15;
        points[CharacterTagType.Card] = role?.CardPt ?? 15;
        points[CharacterTagType.Support] = role?.SupportPt ?? 15;
        points[CharacterTagType.Tank] = role?.TankPt ?? 15;
        foreach (var (id, active) in hero.SelectRelics)
        {
            if (!active || !config.InfoDict.TryGetValue(id, out var r)) continue;
            points[CharacterTagType.Attack] += r.AttackPt;
            points[CharacterTagType.Card] += r.CardPt;
            points[CharacterTagType.Support] += r.SupportPt;
            points[CharacterTagType.Tank] += r.TankPt;
            if (r.KeyWordType != RelicKeyWordType.None) build.Keywords.Add(r.KeyWordType);
        }
        return build;
    }

    private IEnumerable<RelicInfoConfigure> AvailableRelics(Hero hero, RelicBuild build)
    {
        if (_configs.Relic == null) yield break;
        foreach (var r in _configs.Relic.Infos)
        {
            if (!IsRelicEligibleForRandomPoolLocked(r, hero)) continue;
            if (r.Id == Lib82016RelicUnsolvedForm || Lib82016EvolvedRelicIds.Contains(r.Id)) continue;
            if (build.Keywords.Count >= build.KeywordLimit && r.KeyWordType != RelicKeyWordType.None &&
                !build.Keywords.Contains(r.KeyWordType)) continue;
            yield return r;
        }
    }

    private bool HasAvailableRelicLocked(Hero hero) => AvailableRelics(hero, GetRelicBuild(hero)).Any();

    // 官服三选一记录拟合：普通槽位同关键词约为其他候选的两倍，同一关键词不按件数叠乘。
    private static int KeywordPickIndex(List<RelicInfoConfigure> pool, RelicBuild build)
    {
        int Weight(RelicInfoConfigure r) => build.Keywords.Contains(r.KeyWordType) ? 2 : 1;
        int ticket = Random.Shared.Next(pool.Sum(Weight));
        for (int i = 0; i < pool.Count; i++)
            if ((ticket -= Weight(pool[i])) < 0) return i;
        throw new InvalidOperationException("Empty relic draw");
    }

    // 升星和商店的首位先按四维点数抽流派，再从该流派抽一张。双标签可从任一流派进入。
    private static int FocusedPickIndex(List<RelicInfoConfigure> pool, RelicBuild build)
    {
        int total = build.Points.Values.Sum();
        if (total <= 0) return KeywordPickIndex(pool, build);
        int ticket = Random.Shared.Next(total);
        foreach (var (tag, points) in build.Points)
        {
            if ((ticket -= points) >= 0) continue;
            int n = pool.Count(r => r.TagType.Contains(tag));
            if (n == 0) break;
            int rank = Random.Shared.Next(n);
            for (int i = 0; i < pool.Count; i++)
                if (pool[i].TagType.Contains(tag) && rank-- == 0) return i;
        }
        // 该品质下所选流派已经没有可用项，仍保留保底品质。
        return KeywordPickIndex(pool, build);
    }

    // 任务用任务档位，升星、商店和 50083 用当前星级。按房间的 Upgrade.bin 方案逐张抽品质。
    private (int Blue, int Purple, int Orange) RelicQualityWeights(int tier)
    {
        tier = Math.Clamp(tier, 1, 3);
        if (_configs.Upgrade != null && _configs.Upgrade.DataDict.TryGetValue(Room.UpgradePlan, out var plan))
        {
            var weights = plan.UpgradeDataConfigureItems.FirstOrDefault(item => item.Star == tier)?.RelicWeights;
            if (weights?.Count == 3 && weights.All(w => w >= 0) && weights.Any(w => w > 0))
                return (weights[0], weights[1], weights[2]);
        }

        // 老存档或配置缺失时沿用 PVE 方案 4 的比例。
        return tier switch
        {
            1 => (60, 37, 3),
            2 => (40, 45, 15),
            _ => (25, 50, 25)
        };
    }

    private static int CurrentRelicTier(Player player) => Math.Clamp(player.Hero.Lv, 1, 3);

    private List<int> PickRelicOffers(Player player, int count, bool forUpgradeStar = false, HashSet<int> excludeIds = null) =>
        DrawRelicOffers(player, count, CurrentRelicTier(player), forUpgradeStar || _loopSelection != player.Id, excludeIds);

    private List<int> PickLibraryRelicOffersForTierLocked(Player player, int count, int tier, HashSet<int> excludeIds) =>
        DrawRelicOffers(player, count, tier, false, excludeIds);

    private List<int> DrawRelicOffers(Player player, int count, int tier, bool focusedFirst, HashSet<int> excludeIds)
    {
        var picks = new List<int>();
        if (count <= 0 || player?.Hero == null) return picks;
        tier = Math.Clamp(tier, 1, 3);
        var weights = RelicQualityWeights(tier);
        var build = GetRelicBuild(player.Hero);
        var pool = AvailableRelics(player.Hero, build).ToList();
        // 关键词限制只看已持有的筹码，同屏未领取的候选不占用名额。
        void Draw(bool previous)
        {
            var blue = new List<RelicInfoConfigure>();
            var purple = new List<RelicInfoConfigure>();
            var orange = new List<RelicInfoConfigure>();
            foreach (var r in pool)
            {
                if ((excludeIds?.Contains(r.Id) == true) != previous) continue;
                switch (r.RelicQualityType)
                {
                    case RelicQualityType.Blue: blue.Add(r); break;
                    case RelicQualityType.Purple: purple.Add(r); break;
                    case RelicQualityType.Orange: orange.Add(r); break;
                }
            }

            while (picks.Count < count && blue.Count + purple.Count + orange.Count > 0)
            {
                bool focused = focusedFirst && picks.Count == 0;
                var group = tier == 1 ? blue : tier == 2 ? purple : orange;
                if (!focused || group.Count == 0)
                {
                    long b = blue.Count == 0 ? 0 : weights.Blue;
                    long p = purple.Count == 0 ? 0 : weights.Purple;
                    long o = orange.Count == 0 ? 0 : weights.Orange;
                    if (b + p + o == 0) (b, p, o) = (blue.Count, purple.Count, orange.Count);
                    long roll = Random.Shared.NextInt64(b + p + o);
                    group = roll < b ? blue : roll < b + p ? purple : orange;
                }
                int index = focused ? FocusedPickIndex(group, build) : KeywordPickIndex(group, build);
                picks.Add(group[index].Id);
                group.RemoveAt(index);
            }
        }
        Draw(false);
        if (picks.Count < count && excludeIds?.Count > 0) Draw(true);
        return picks;
    }

    // 推荐分用于 Bot 在已经抽出的三张中做选择，不混入玩家候选的出现概率。
    private int ChooseBotRelic(Player player, List<int> offers)
    {
        if (offers.Count == 0) return 0;
        var hero = player.Hero;
        var build = GetRelicBuild(hero);
        var rp = _configs.Relic.ParamsDict.Values.FirstOrDefault();
        int Score(int id)
        {
            var r = _configs.Relic.InfoDict[id];
            int score = r.RelicRecBaseScore + (r.RelicQualityType switch
            {
                RelicQualityType.Orange => rp?.RelicRecOrangeScore ?? 30,
                RelicQualityType.Purple => rp?.RelicRecPurpleScore ?? 20,
                _ => rp?.RelicRecBlueScore ?? 10
            });
            if (r.RelicRecRole.Contains(hero.HeroId)) score += rp?.RelicRecRoleScore ?? 100;
            else if (r.RelicRecRoleNormal.Contains(hero.HeroId)) score += rp?.RelicRecRoleNormalScore ?? 50;
            if (r.TagType.Any(t => build.Points.GetValueOrDefault(t) >= (rp?.RelicRecTagTypeNdPt ?? 100)))
                score += rp?.RelicRecTagTypeScore ?? 40;
            if (build.Keywords.Contains(r.KeyWordType)) score += rp?.RelicRecWordTypeScore ?? 30;
            if (r.RelicRecGrowth > 0 && hero.Lv <= 1) score += rp?.RelicRecGrowthScore ?? 50;
            return score;
        }
        return offers.MaxBy(Score);
    }
}
