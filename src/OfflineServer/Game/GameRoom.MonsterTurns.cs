using OfflineServer.Data;
using OfflineServer.Protocol;
using party.model;
using party.protocol;

namespace OfflineServer.Game;

public sealed partial class GameRoom
{

private int collected, dragonMilestone;

    private bool HasGourdAt(int node) =>
        _landTraps.TryGetValue(node,out var list) && list.Any(t=>t.SummonId==2300);

    private async Task GatherGourdAsync(Player p)
    {
        if (Room.MapId != 82013 || p?.Hero?.Hp is not > 0 || IsMonsterActor(p)) return;
        int node = p.Hero.NodeId;
        if (!_landTraps.TryGetValue(node,out var list)) return;
        var items = list.Where(t=>t.SummonId==2300).ToArray();
        if (items.Length==0) return;
        var fx = new List<HeroAttrEffect>();
        foreach (var t in items)
        {
            list.Remove(t);
            if (Room.LandBuffs.TryGetValue(node,out var arr)) arr.Buffs.Remove(t.BuffUid);
            if (HasMonsterPassive(GetActor(t.OwnerId),202711))
            {
                AdjustHeroStats(p,1,0,fx);
                PutHeroStatus(p,20271101,202711,Layers(p,20271101)+1,0,fx);
            }
            if (Room.CampId==2027)
            {
                collected++;
            }
        }
        await BroadcastLandBuffNodeLockedAsync(node);
        if (Room.CampId == 2027)
        {
            DrawCardsAllowOverflowLocked(p, 3 * items.Length);
            fx.Add(BuildCardChangeEffect(p.Id, p.Hero));
        }
        if (fx.Count>0) await PushHeroAttrsLockedAsync(p.Id,CauseOrigin.Types.source.Skill,202711,fx);
        if (Room.CampId==2027) await DragonObjective(p.Id);
    }

    // 320560 counts the real pickup objects. 320570 reads the boss's live scale count.
    // Commit completion before broadcasting rewards to avoid a second grant on reentry.
    private async Task DragonObjective(long collector=0)
    {
        if (Room.MapId!=82013 || Room.CampId is not (2026 or 2027) || dragonMilestone!=0) return;
        bool scales=Room.CampId==2026;
        int job=scales?320570:320560;
        var q=Room.MapMissions.FirstOrDefault(x=>x.MissionId==job && x.MissionState==MapMission.Types.State.Accept);
        var boss=LivingMonsters(scales?1027:1026).FirstOrDefault();
        if (q==null || q.Targets.Count==0 || boss==null ||
            !_configs.PVEMission.InfoDict.TryGetValue(job,out var row) ||
            row.MissionParam.Count==0 || row.RewardParam.Count<3) return;
        int have=scales?Layers(boss,10271101):collected;
        int left=Math.Max(0,row.MissionParam[0]-have);
        if (left>0 && left==q.Targets[0].TargetNum) return;
        q.Targets[0].TargetNum=left;
        if (collector>0) q.LastProgressPlayerId=collector;
        if (left==0)
        {
            dragonMilestone=job;
            q.MissionState=MapMission.Types.State.Complete;
        }
        await _sink.SendPushAsync(CmdIds.MapMissionNotifyS2C,new MapMissionNotifyS2C { Mission=q.Clone() });
        if (left!=0) return;

        // 金鳞 task 320570 publishes each fixed reward before scaling down the boss.
        if (scales)
        {
            foreach (var member in Room.Players)
            {
                if (member.Hero == null || HasRelic(member, row.RewardParam[1])) continue;
                await _sink.SendPushAsync(CmdIds.SelectRelicS2C,
                    new SelectRelicS2C { PlayerId = member.Id, RelicId = row.RewardParam[1] });
                await GrantAndApplyRelicLockedAsync(member, row.RewardParam[1]);
            }
        }
        var fx=new List<HeroAttrEffect>();
        if (scales)
        {
            int stacks=Layers(boss,10271101);
            if (stacks>0)
            {
                AdjustHeroStats(boss,-stacks,-stacks,fx);
                RemoveBuffByIdLocked(boss,10271101,fx);
            }
        }
        else ClearChainArmor(boss,fx);
        int loss=Math.Min(boss.Hero.Hp,boss.Hero.MaxHp*row.RewardParam[0]/100);
        ChangeMonsterHp(boss,boss.Hero.Hp-loss,fx);
        await PushHeroAttrsLockedAsync(boss.Id,CauseOrigin.Types.source.Mission,job,fx);
        foreach (var member in Room.Players)
            if (!scales && member.Hero!=null && !HasRelic(member,row.RewardParam[1]))
                await GrantAndApplyRelicLockedAsync(member,row.RewardParam[1]);
        if (boss.Hero.Hp<=0) await OnMonsterKilledInPveLockedAsync(null,boss);
    }

    private async Task MapRoundAsync()
    {
        _silenced.Clear();
        _hurtJelly.Clear();
        var fx = new List<HeroAttrEffect>();
        RefreshMonsterStatuses(fx);
        bool hadBarrelTerm = Room.RoomTerms.Contains(60008);
        foreach(var pair in _timedStats.Where(x=>x.Value.Until<=Room.Round).ToArray())
        {
            var (actor,source)=pair.Key;
            var p=GetActor(actor);
            if (p?.Hero!=null)
            {
                if (source==10711103) ConsumeTag(p,fx);
                else
                {
                    AdjustHeroStats(p,-pair.Value.Attack,-pair.Value.Defense,fx);
                    if (source==107501) RemoveBuffByIdLocked(p,10750101,fx);
                    if (source==106401) RemoveBuffByIdLocked(p,10640101,fx);
                    if (source==104811) SyncMonsterSpeed(p,fx);
                }
            }
            _timedStats.Remove(pair.Key);
        }
        if(Room.Round==5 && LivingMonsters().Any(m=>HasMonsterPassive(m,106112)) &&
            _configs.Mutator!=null && _configs.GetMapDifficultyItem(Room.MapId,Room.MapDifficultyId,Room.Difficulty) is {} diff &&
            _configs.Mutator.PoolDict.TryGetValue(diff.MutatorPool,out var pool))
        {
            var term=pool.MutatorPoolConfigureItems.Where(t=>!Room.RoomTerms.Contains(t.MutatorId))
                .OrderBy(_=>Random.Shared.Next()).FirstOrDefault();
            if(term!=null)
            {
                Room.RoomTerms.Add(term.MutatorId);
                foreach(var p in Room.Players.Where(p=>p.Hero!=null))
                {
                    AdjustHeroStats(p,1,0,fx);
                    p.Hero.UseCardMaxNum=GetPlayerUseCardMaxNum(p);
                }
            }
        }
        await ProcessTermRoundAsync(hadBarrelTerm, fx);
        if(fx.Count>0) await PushHeroAttrsLockedAsync(fx[0].PlayerId,CauseOrigin.Types.source.Unknown,0,fx);
    }

    private int FirewallDamage(Player monster, Player target, int damage) =>
        Layers(target, 1201302) > 0 && Distance(monster, target) > 2 ? Math.Max(0, damage - 1) : damage;

    private void DealMonsterHit(Player monster, Player target, int damage, List<HeroAttrEffect> effects)
    {
        int before = target.Hero.Hp;
        DealEventDamageLocked(target, FirewallDamage(monster, target, damage), effects);
        OnMonsterDamagedPlayerForHero307Locked(monster, target, before - target.Hero.Hp, effects);
    }

    private async Task MonsterPassingAsync(Player m,IEnumerable<Player> players)
    {
        var fx=new List<HeroAttrEffect>();
        foreach(var p in players.Where(p=>p.Hero.Hp>0 && p.Hero.NodeId==m.Hero.NodeId && !IsFloating(p)))
        {
            if(HasMonsterPassive(m,100111))
            {
                int n=Math.Min(4,Math.Max(0,p.Hero.Gold));
                AddEdgeGold(p,-n,fx);
                AddEdgeGold(m,n,fx);
            }
            if(HasMonsterPassive(m,104011)) DealMonsterHit(m,p,2,fx);
        }
        if(fx.Count>0) await PushHeroAttrsLockedAsync(m.Id,CauseOrigin.Types.source.Skill,0,fx);
    }

    private async Task StartMapMonsterAsync(Player m)
    {
        var fx=new List<HeroAttrEffect>();
        var h=m.Hero;
        // 水乡指挥平台(1014)与合体舞狮(1055)在自身行动开始前重置同轮受击计数与状态进度为 0（保留图标不删）
        if (h.HeroId is 1014 or 1055)
        {
            _hitsThisRound.Remove(m.Id);
            int hitBuffId = h.HeroId == 1014 ? 10141101 : 10551101;
            int hitSkillId = h.HeroId == 1014 ? 101411 : 105511;
            if (Layers(m, hitBuffId) > 0)
                PutHeroStatus(m, hitBuffId, hitSkillId, 0, 0, fx);
        }
        var players=Room.Players.Where(p=>p.Hero?.Hp>0).ToList();
        bool Has(int id)=>HasMonsterPassive(m,id);
        if(Has(102011) && !_hurtJelly.Remove(m.Id)) AdjustHeroStats(m,1,0,fx);
        if(Has(107111)||Has(107113))
        {
            bool low=h.Hp*5<=h.MaxHp*3;
            ChangeCuriosity(m,low?2:1,fx);
            foreach(var p in players.Where(x=>Distance(m,x)<=5))
            {
                bool marked=Layers(p,10711103)>0;
                if(marked || low && Has(107113)) DealMonsterHit(m,p,3,fx);
                if(marked) ConsumeTag(p,fx);
            }
        }
        if(Has(107411) && h.Hp*2<=h.MaxHp) GrowForestMonster(m,107411,fx);
        if(Has(104811) && !players.Any(p=>Distance(m,p)<=4))
        {
            TimedStats(m,104811,0,2,1,fx);
            SyncMonsterSpeed(m,fx);
        }
        if(Has(105311))
        {
            foreach(var p in players.Where(p=>Distance(m,p)<=5)) BurnFeathers(p,1,fx);
            int lost=h.Hp/10;
            ChangeMonsterHp(m,h.Hp-lost,fx);
            PhoenixLoss(m,lost,fx);
        }
        if(Has(106511) && Room.Round%3==0) await SpawnAtAsync(1066,h.NodeId);
        if(fx.Count>0) await PushHeroAttrsLockedAsync(m.Id,CauseOrigin.Types.source.Skill,0,fx);
    }

    private void EndMapMonster(Player m,List<HeroAttrEffect> fx)
    {
        var h=m.Hero;
        bool Has(int id)=>HasMonsterPassive(m,id);
        if(Has(102611)) ClearChainArmor(m,fx);
        if(Has(104011)) CountDownModification(m,fx);
        if(Has(104611)) ChangeMonsterHp(m,h.Hp+2,fx);
        if(Has(101911) && !_drankTea.Remove(m.Id))
        {
            int loss=LimitBranchDamage(m,h.MaxHp/10);
            ChangeMonsterHp(m,h.Hp-loss,fx);
            if(h.Hp==0) { _bossDefeated=true; return; }
        }
        if(Has(101912) && h.Hp*2<h.MaxHp)
            Lightning(m,Room.Players.Where(p=>p.Hero?.Hp>0).ToList(),(p,d)=>DealMonsterHit(m,p,d,fx));
        if(Has(101812)||Has(107711))
        {
            var targets=Room.Players.Where(p=>p.Hero?.Hp>0 && Layers(p,2101001)>0).ToList();
            if(Has(101812) && targets.Count>=(h.Hp*2<h.MaxHp?2:3))
                foreach(var p in targets) _monsterChallenges.Enqueue((m.Id,p.Id));
            if(Has(107711) && targets.Count>0 && LivingMonsters(1018).FirstOrDefault() is Player boss)
                ChangeMonsterHp(boss,boss.Hero.Hp+5*targets.Count,fx);
        }
    }

    private async Task<bool> TryMonsterChallengeAsync()
    {
        while(_monsterChallenges.TryDequeue(out var next))
        {
            var m=GetActor(next.Source);
            var p=GetPlayer(next.Target);
            if(m?.Hero?.Hp is not > 0 || p?.Hero?.Hp is not > 0 || IsAlanaIronMaidenActiveLocked(p) ||
                Layers(p,2101001)==0 || p.Hero.Buffs.Values.Any(b=>b.BuffId==1270202)) continue;
            await StartFightLockedAsync(m,p,allowCounter:HasMosesWeakness(m,p));
            return true;
        }
        return false;
    }
}
