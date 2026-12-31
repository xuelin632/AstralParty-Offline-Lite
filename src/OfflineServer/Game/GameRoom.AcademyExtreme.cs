using OfflineServer.Data;
using OfflineServer.Protocol;
using party.model;
using party.protocol;

namespace OfflineServer.Game;

public sealed partial class GameRoom
{
    private bool _academyOpeningPending;
    private long _academyCurfew;
    private (long Player, int Tile)? _academyPursuit;

    private static int AcademyWeight(int id, bool boss) => id switch
    {
        1077 or 1078 or 1022 => 20,
        1018 or 1019 or 1059 => 40,
        1023 or 1024 => 50,
        1020 => 90,
        1021 => 99,
        _ => SpawnActionWeight(id, boss)
    };

    private void AttachAcademyTermBuff(Hero hero, int term, int buffId)
    {
        if (hero.Buffs.Values.Any(b => b.BuffId == buffId)) return;
        var buff = CreateBuff(buffId, 0, 0, buff_source.Types.source.Terms, term);
        buff.Priority = buffId switch { 20002 => 1, 6015801 => 50, 6015401 or 6015501 => 80, _ => 100 };
        buff.Chain.Add(buff.Source.Clone());
        hero.Buffs[buff.UniqueId] = buff;
    }

    private void AttachAcademyPlayerTerms()
    {
        foreach (var p in Room.Players.Where(p => p.Hero != null))
            foreach (int term in Room.RoomTerms)
                if (term is 60004 or 60006 or 60007 or 60009 or 60010 or 60014 or 60154 or 60155 or 60158 or 60159 or 60253)
                    AttachAcademyTermBuff(p.Hero, term, term * 100 + 1);
    }

    // 保留实体、受伤状态和登场次序，只在新图重新确定位置与朝向。旧怪之间允许同格。
    private void MoveAcademySurvivors(List<Player> survivors, List<HeroAttrEffect> moves)
    {
        var tiles = _board.Nodes.Values.Where(n => n.LandType != (int)LandType.Born)
            .Select(n => (n.Id, Exits: n.NeighborLandIds.Where(x => _board.GetNode(x) != null).ToArray()))
            .Where(n => n.Exits.Length != 0).ToArray();
        if (tiles.Length == 0) return;
        foreach (var actor in survivors)
        {
            var tile = tiles[Random.Shared.Next(tiles.Length)];
            var h = actor.Hero;
            h.NodeId = tile.Id;
            h.BackNodeId = -1;
            h.FrontNodeIds.Clear();
            h.FrontNodeIds.Add(tile.Exits[Random.Shared.Next(tile.Exits.Length)]);
            moves.Add(new HeroAttrEffect { PlayerId = actor.Id,
                Place = new HeroPlaceChangeS2C { PlayerId = actor.Id, Place = BuildHeroPlace(h) } });
        }
    }

    private async Task RestoreAcademyTentaclesAsync(long[] owners)
    {
        if (owners.Length == 0) return;
        // 保留数量和归属，重建实例。官服实录允许落至含出生格在内的新图地块（普通怪物迁移仍排除出生格）。
        var tiles = _board.Nodes.Values.Select(n => n.Id).ToArray();
        if (tiles.Length == 0) return;
        Random.Shared.Shuffle(tiles);
        for (int i = 0; i < owners.Length; i++)
            await PlaceLandTrapLockedAsync(tiles[i % tiles.Length], 12912, owners[i]);
    }

    private async Task ApplyAcademyCardTermsAsync(Player caster, int cardId, int handCount, CardInfo paidCard)
    {
        async Task Apply(int term, Action<List<HeroAttrEffect>> resolve)
        {
            if (!Room.RoomTerms.Contains(term)) return;
            var buff = caster.Hero.Buffs.Values.FirstOrDefault(b => b.BuffId == term * 100 + 1);
            var fx = new List<HeroAttrEffect>();
            resolve(fx);
            if (fx.Count == 0) return;
            await PushHeroAttrsLockedAsync(caster.Id,
                buff == null ? CauseOrigin.Types.source.RoomTerms : CauseOrigin.Types.source.HeroBuff,
                buff?.UniqueId ?? term, fx);
        }
        await Apply(60007, fx => OnTerm60007EffectCardUsedLocked(caster, fx));
        await Apply(60155, fx => OnTerm60155EffectCardUsedLocked(caster, cardId, handCount, fx, paidCard));
    }

    private static int AcademyHpFloor(Hero h) => h.MaxHp * (h.HeroId == 1018 ? 70 : 60) / 100;

    private static HeroAttrEffect AcademyHpLock(Player boss, bool locked)
    {
        boss.Hero.IsLockHp = locked;
        return new HeroAttrEffect { PlayerId = boss.Id,
            LockHp = new HeroLockHpS2C { PlayerId = boss.Id, IsLockHp = locked } };
    }

    // 仅响应已提交的伤害。预览、重复零伤及召唤后的伤害不应再次上锁。
    private async Task ObserveAcademyHpFloorAsync(List<HeroAttrEffect> effects)
    {
        if (!AcademyElection || _deputySummoned) return;
        foreach (var effect in effects)
        {
            if (effect.Hp is not { } hp || hp.CurrHp <= 0 || hp.CurrHp >= hp.OriHp) continue;
            var boss = GetActor(effect.PlayerId);
            if (boss?.Hero is not { HeroId: 1018 or 1019, IsLockHp: false } h ||
                hp.CurrHp > AcademyHpFloor(h) || !IsMonsterActor(boss)) continue;
            await SendHeroAttrsAsync(boss.Id, CauseOrigin.Types.source.Skill, h.HeroId * 100 + 13,
                new() { AcademyHpLock(boss, true) });
        }
    }

    private async Task PublishAcademyDeputyAsync(Player boss, Player deputy)
    {
        int skill = boss.Hero.HeroId * 100 + 13;
        var passive = boss.Hero.Buffs.Values.FirstOrDefault(b => b.BuffId == skill * 100 + 1);
        await SendHeroAttrsAsync(boss.Id, CauseOrigin.Types.source.Skill, skill, new()
        {
            new HeroAttrEffect { PlayerId = boss.Id, SummonMonster = new SummonMonsterS2C
                { PlayerId = boss.Id, MonsterPlayerIds = { deputy.Id } } },
            AcademyHpLock(boss, false)
        });
        await PublishMonsterSpawnLockedAsync(deputy);
        var fx = new List<HeroAttrEffect>();
        if (passive != null && RemoveBuffByIdLocked(boss, passive.BuffId, fx))
            await PushHeroAttrsLockedAsync(boss.Id, CauseOrigin.Types.source.HeroBuff, passive.UniqueId, fx);
    }

    private Task SendCurfewAsync(long source, int stage) =>
        SendHeroAttrsAsync(source, CauseOrigin.Types.source.Skill, 101812,
            new() { new HeroAttrEffect { PlayerId = source, SkillEffect = stage } });
}
