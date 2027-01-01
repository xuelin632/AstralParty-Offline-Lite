using OfflineServer.Data;
using OfflineServer.Protocol;
using party.model;
using party.protocol;

namespace OfflineServer.Game;

public sealed partial class GameRoom
{
    private bool HasMonsterPassive(Player p, int id) =>
        p?.Hero != null && IsPveRoom && IsMonsterActor(p) &&
        _configs.GetMonsterAttributeForDifficulty(p.Hero.HeroId, Room.Difficulty)?.PvePassiveSkills.Contains(id) == true;

    private int Distance(Player a, Player b) => _board.GetDistance(a.Hero.NodeId,b.Hero.NodeId);

    private IEnumerable<Player> LivingMonsters(params int[] ids) =>
        Room.Monsters.Where(x => x.Hero?.Hp > 0 && (ids.Length == 0 || ids.Contains(x.Hero.HeroId)));

    private static void ChangeMonsterHp(Player p, int value, List<HeroAttrEffect> fx)
    {
        var h = p.Hero;
        int old = h.Hp;
        // 学院党魁锁血期间治疗仍需发包，实际恢复量为零。
        if (h.IsLockHp && h.HeroId is 1018 or 1019 && value > old) value = old;
        h.Hp = Math.Clamp(value, 0, h.MaxHp);
        fx.Add(new HeroAttrEffect { PlayerId = p.Id, Hp = new HeroHpChangeS2C
        {
            PlayerId = p.Id, OriHp = old, CurrHp = h.Hp, MaxHp = h.MaxHp,
            ChangeHp = h.Hp - old, RealChangeHp = h.Hp - old, RealHp = h.Hp
        } });
        // CORE-46: 1071 孩子王嘎呜血量越过 60% 阈值时双向同步 CanCounter 协议字段
        if (h.HeroId == 1071 && h.MaxHp > 0 && h.Hp > 0)
        {
            bool shouldCounter = h.Hp * 10 <= h.MaxHp * 6;
            if (h.CanCounter != shouldCounter)
            {
                h.CanCounter = shouldCounter;
                fx.Add(new HeroAttrEffect { PlayerId = p.Id, CanCounter = new HeroCounterChangeS2C { PlayerId = p.Id, CanCounter = shouldCounter } });
            }
        }
    }

    // Replacements do not count as defeats (no bounty, mission progress or boss victory).
    private async Task ReplaceMonstersAsync(Player[] old, Player next)
    {
        var fx = new List<HeroAttrEffect>();
        foreach (var m in old)
        {
            RestoreTermPenaltyForMonsterLocked(m, fx);
            ChangeMonsterHp(m,0,fx);
        }
        await PushHeroAttrsLockedAsync(old[0].Id,CauseOrigin.Types.source.Skill,0,fx);
        Room.Monsters.Add(next);
        RegisterLateMonster(next);
        await PublishMonsterSpawnLockedAsync(next);
    }

    private async Task<Player> SpawnAtAsync(int id, int tile)
    {
        var next = CreateMonsterActor(id,tile);
        if (next == null) return null;
        Room.Monsters.Add(next);
        RegisterLateMonster(next);
        await PublishMonsterSpawnLockedAsync(next);
        return next;
    }

    private void GiveReports(Player m, int skill, List<Player> players, List<HeroAttrEffect> fx)
    {
        bool extreme = skill == 101802;
        if (extreme)
            foreach (var p in players.Where(x => x.Hero.Cards.Any(c => c.CardId == 21010)))
                PutHeroStatus(p,2101001,skill,1,0,fx);
        bool low = extreme ? m.Hero.Hp * 2 < m.Hero.MaxHp : m.Hero.Hp * 2 <= m.Hero.MaxHp;
        foreach (var p in players.OrderBy(x => Distance(m,x)).Take((extreme ? 2 : 1) + (low ? 1 : 0)))
            GrantSkillCard(p,21010,fx);
    }

    private async Task TeaTimeAsync(Player m, int skill, List<HeroAttrEffect> fx)
    {
        bool extreme = skill == 101902;
        bool low = m.Hero.Hp * 2 < m.Hero.MaxHp;
        _drankTea.Remove(m.Id);
        if (extreme)
        {
            int node = low ? m.Hero.NodeId : PickMonsterTiles(_board.Nodes.Count, AcademyElection)
                .FirstOrDefault(i => _board.GetDistance(m.Hero.NodeId,i) > 5, -1);
            if (node >= 0) await SpawnAtAsync(1023,node);
            if (low)
            {
                int extra = PickFreeMonsterSpawnNodes(1).FirstOrDefault(-1);
                if (extra >= 0) await SpawnAtAsync(1024, extra);
            }
        }
        var nearby = LivingMonsters(1023,1024).Where(t => (!extreme || t.Hero.HeroId == 1023)
            && Distance(m,t) <= 5).OrderBy(t => Distance(m,t)).Take(extreme ? int.MaxValue : 1).ToArray();
        if (!extreme && nearby.Length == 0)
        {
            await SpawnAtAsync(1023,m.Hero.NodeId);
            if (low) await SpawnAtAsync(1024,m.Hero.NodeId);
        }
        foreach (var t in nearby)
        {
            ChangeMonsterHp(t,0,fx);
            _drankTea.Add(m.Id);
            if (t.Hero.HeroId != 1023) continue;
            AdjustHeroStats(m,1,1,fx);
            if (extreme) ChangeMonsterHp(m,m.Hero.Hp + m.Hero.MaxHp / 20,fx);
        }
    }

    private void Lightning(Player m, IEnumerable<Player> players, Action<Player,int> hit)
    {
        var center = players.Where(x => x.Hero.Hp > 0 && Distance(m,x)>5).MaxBy(x => x.Hero.Hp);
        if (center != null)
            foreach (var p in players.Where(x => Distance(center,x) <= 4)) hit(p,3);
    }

    private void SendHome(Player p, List<HeroAttrEffect> fx)
    {
        var node = _board.GetNode(p.Hero.BeBornNodeId) ?? _board.BornNodes.FirstOrDefault();
        if (node != null) SyncSkillPlace(p,node.Id,-1,node.NeighborLandIds,fx);
    }

    private async Task<bool> CastMapMonsterAsync(Player m, int id, List<Player> players,
        List<HeroAttrEffect> fx, Action<Player,int> hit)
    {
        var h = m.Hero;
        int D(Player x) => Distance(m,x);
        IEnumerable<Player> Near(int n) => players.Where(x => x.Hero.Hp>0 && D(x)<=n);
        Player Highest(IEnumerable<Player> xs) => xs.Where(x=>x.Hero.Hp>0).MaxBy(x=>x.Hero.Hp);
        void Tag(Player x) { if (x.Hero.Hp>0) MonsterTag(x,fx); }
        switch (id)
        {
            case 101301:
                var frog = LivingMonsters(1016,1054).Where(x=>D(x)<=6).MinBy(D);
                if (frog == null) return false;
                Courage(frog,2,fx);
                break;
            case 101501:
                // CORE-48: 1015 炒热气氛每次插入独立 10150101 实例(Progress=0)，不合并为单实例叠层
                foreach (var unit in LivingMonsters().Where(x=>D(x)<=4))
                {
                    AdjustHeroStats(unit,1,1,fx);
                    var aura = CreateBuff(10150101, 0, 0, buff_source.Types.source.Skill, id);
                    PublishStatus(unit, aura, true, fx);
                }
                break;
            case 101601:
            case 105401:
                var center = Highest(Near(id==105401 ? 5 : 4));
                if (center==null) return false;
                foreach (var x in players.Where(x=>x==center || id==105401 && Distance(center,x)<=2)) hit(x,h.Attack);
                break;
            case 101701:
                var turtle = LivingMonsters().Where(x=>D(x)<=5).OrderBy(_=>Random.Shared.Next()).FirstOrDefault();
                if (turtle==null) return false;
                if (_shells.Add(turtle.Id))
                {
                    AdjustHeroStats(turtle,0,9,fx);
                    PutHeroStatus(turtle,10170101,101701,1,0,fx);
                }
                break;
            case 105501:
                await MergeFrogsAsync(m,5);
                for(int i=0;i<2;i++) await SpawnAtAsync(1016,h.NodeId);
                Courage(m,LivingMonsters().Count(x=>D(x)<=6),fx);
                break;
            case 102201:
            case 107601:
                var far = Highest(players.Where(x=>D(x)>(id==102201 ? 5 : 6)));
                if (far==null) return AcademyElection && id == 102201;
                hit(far, id == 102201 ? 3 : Math.Max(1, 6 - far.Hero.CrimeNum));
                break;
            case 107701:
                var close = Near(6).MinBy(D);
                if (close==null) return AcademyElection;
                hit(close,2);
                if (close.Hero.Hp>0 && Layers(close,2101001)>0) _monsterChallenges.Enqueue((m.Id,close.Id));
                break;
            case 107801:
                var mage = Highest(players.Where(x=>D(x)>5));
                // 仅核实了无远端目标、无存活茶壶、未达到放逐层数的空放。
                // 其余无目标分支沿用原先的跳过逻辑，等待对局证据。
                if (mage == null) return AcademyElection && Layers(m, 10781102) < 5 && !LivingMonsters(1023).Any();
                await SpawnAtAsync(1023,mage.Hero.NodeId);
                foreach(var p in players.Where(x=>Distance(x,mage)<=3)) hit(p,2);
                int stacks = Layers(m,10781102);
                if (stacks>=2) Lightning(m,players,hit);
                if (stacks>=5 && players.Where(x=>x.Hero.Hp>0).MinBy(D) is Player exile)
                {
                    SendHome(exile,fx);
                    hit(exile,3);
                }
                PutHeroStatus(m,10781102,107811,stacks+LivingMonsters(1023).Count(),0,fx);
                break;
            case 102501:
                var shark = LivingMonsters().Where(x=>!_sharkBuff.Contains(x.Id)).OrderBy(_=>Random.Shared.Next()).FirstOrDefault();
                if (shark==null) return false;
                _sharkBuff.Add(shark.Id);
                PutHeroStatus(shark,10250101,102501,1,0,fx);
                AdjustHeroStats(shark,1,1,fx);
                break;
            case 105701:
                foreach (var x in LivingMonsters(1056,1057,1058))
                {
                    AdjustHeroStats(x,1,1,fx);
                    PutHeroStatus(x,10570101,105701,Layers(x,10570101)+1,0,fx);
                }
                break;
            case 105801:
                var injured = LivingMonsters().Where(x=>x.Hero.Hp<x.Hero.MaxHp &&
                    x.Hero.MonsterType==Hero.Types.MonsterType.PveMonster).MinBy(D);
                if (injured==null) return false;
                if (injured.Hero.HeroId is 1056 or 1057 or 1058) ChangeMonsterHp(injured,injured.Hero.MaxHp,fx);
                else if (CreateMonsterActor(1056,injured.Hero.NodeId) is Player robot)
                    await ReplaceMonstersAsync(new[]{injured},robot);
                break;
            case 103001:
            case 305101:
                var carp = LivingMonsters(1027,3004,3006).FirstOrDefault();
                if (carp==null) return false;
                ScaleUp(carp,1,fx);
                break;
            case 103101:
                foreach(var x in Near(4)) hit(x,2);
                break;
            case 103701:
                int restored = 0;
                foreach(var x in players.Where(HasModification))
                {
                    int before=x.Hero.Hp;
                    hit(x,2);
                    restored+=before-x.Hero.Hp;
                }
                if(restored>0) ChangeMonsterHp(m,h.Hp+restored,fx);
                break;
            case 104001:
                ApplyModification(m,4,id,fx);
                break;
            case 104301:
                // 疾驰排除施法者自身、精确范围 4 格、初始进度 0；空放也正常进入冷却。
                foreach (var x in LivingMonsters().Where(x => x.Id != m.Id && D(x) <= 4))
                {
                    _swiftUntil[x.Id] = Room.Round + 2;
                    PutHeroStatus(x, 10430101, 104301, 0, 2, fx);
                    SyncMonsterSpeed(x, fx);
                }
                break;
            case 104501:
                foreach(var x in Near(3).ToList())
                {
                    hit(x,2);
                    if (x.Hero.Hp>0) CraneReturnHome(x,fx);
                }
                break;
            case 104601:
                // 优先选择未持有孔雀开屏的最高血玩家，初始进度为 0。
                var marked = Highest(players.Where(x => !HasStatus(x, 10460101))) ?? Highest(players);
                if (marked == null) return false;
                if (!HasStatus(marked, 10460101)) PutHeroStatus(marked, 10460101, id, 0, 0, fx);
                if (!HasStatus(m, 10460101)) PutHeroStatus(m, 10460101, id, 0, 0, fx);
                break;
            case 104901:
                foreach(var x in Near(5)) BurnFeathers(x,2,fx);
                break;
            case 105301:
                foreach(var x in players)
                {
                    if(D(x)>6 && x.Hero.Cards.Count>0)
                    {
                        x.Hero.Cards[Random.Shared.Next(x.Hero.Cards.Count)]=CreateCardInfo(21022);
                        fx.Add(BuildCardChangeEffect(x.Id,x.Hero));
                    }
                    PutHeroStatus(x,10470101,id,1,3,fx);
                }
                break;
            case 106201:
                if(Near(4).Any()) return false;
                var pitcher=Highest(players);
                hit(pitcher,Mind(pitcher)==0 ? 3 : 2);
                break;
            case 106401:
                var sensor=Near(5).MaxBy(Mind);
                if(sensor==null) return false;
                if(Mind(sensor)>0) ChangeMindStacksLocked(sensor,-1,fx);
                else
                {
                    TimedStats(sensor,106401,0,-2,2,fx);
                    PutHeroStatus(sensor,10640101,106401,1,2,fx);
                }
                break;
            case 106601:
                var air=Near(6).MinBy(D);
                if(air==null) return false;
                hit(air,Math.Max(1, (_mindLost >= 6 ? 6 : 4) - Mind(air)));
                if (_mindLost>=3 && air.Hero.Hp>0) ChangeMindStacksLocked(air,-1,fx);
                break;
            case 107301:
                var bear=Near(5).MinBy(D);
                if(bear==null) break; // 空放仍进入本次技能冷却
                hit(bear,2);
                Tag(bear);
                break;
            case 107501:
                void Treat(Player x)
                {
                    if(x.Hero.Hp*5<=x.Hero.MaxHp*3)
                    {
                        PutHeroStatus(x,10750101,id,0,2,fx);
                        TimedStats(x,id,2,2,2,fx);
                    }
                    ChangeMonsterHp(x,x.Hero.Hp+6,fx);
                }
                Treat(m);
                if(h.Hp==h.MaxHp && LivingMonsters(1071).FirstOrDefault() is Player king) Treat(king);
                break;
            case 202601:
                GrantSkillCard(players.MinBy(D),10011,fx);
                break;
            case 202701:
                foreach(var tile in PickFreeMonsterSpawnNodes(2)) await PlaceLandTrapLockedAsync(tile,2300,m.Id);
                break;
            default:
                return false;
        }
        return true;
    }
}
