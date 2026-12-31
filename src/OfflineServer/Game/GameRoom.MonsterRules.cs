using OfflineServer.Data;
using OfflineServer.Protocol;
using party.model;
using party.protocol;

namespace OfflineServer.Game;

public sealed partial class GameRoom
{
    private readonly HashSet<long> _shells = new(), _sharkBuff = new(), _drankTea = new(),
        _hurtJelly = new(), _silenced = new(), _joinedBattle = new(), _ruleDeaths = new();
    private readonly Dictionary<long,int> _swiftUntil = new(), _pirateGrowth = new(), _phoenixDamage = new();
    private readonly HashSet<long> _lowPhoenix = new();
    private readonly Dictionary<(long,int),(int Attack,int Defense,int Until)> _timedStats = new();
    private readonly Dictionary<long, int> _blueCurseDefPenalty = new();
    private readonly HashSet<long> _cannonSuppressedCounters = new();
    private readonly Queue<(long Source,long Target)> _monsterChallenges = new();
    private readonly HashSet<long> _partnerLost = new();
    private int _mindLost;
    private bool _resumeMonsterMove;

    private void ResetMonsterRules()
    {
        _hitsThisRound.Clear();
        _shells.Clear();
        _sharkBuff.Clear();
        _drankTea.Clear();
        _hurtJelly.Clear();
        _silenced.Clear();
        _joinedBattle.Clear();
        _partnerLost.Clear();
        _ruleDeaths.Clear();
        _swiftUntil.Clear();
        _pirateGrowth.Clear();
        _phoenixDamage.Clear();
        _lowPhoenix.Clear();
        _timedStats.Clear();
        _blueCurseDefPenalty.Clear();
        _cannonSuppressedCounters.Clear();
        _monsterChallenges.Clear();
        _resumeMonsterMove = false;
        _mindLost = 0;
    }

    private void ClearShell(Player m,List<HeroAttrEffect> fx)
    {
        if (_shells.Remove(m.Id)) AdjustHeroStats(m,0,-9,fx);
        RemoveBuffByIdLocked(m, 10170101, fx);
    }

    private void Courage(Player m, int amount,List<HeroAttrEffect> fx)
    {
        if(amount<=0) return;
        PutHeroStatus(m,10131101,101311,Layers(m,10131101)+amount,0,fx);
        AdjustHeroStats(m,amount,0,fx);
    }

    private void ScaleUp(Player m,int n,List<HeroAttrEffect> fx)
    {
        PutHeroStatus(m,10271101,102711,Layers(m,10271101)+n,0,fx);
        AdjustHeroStats(m,n,n,fx);
    }

    private void TimedStats(Player p,int source,int attack,int defense,int duration,List<HeroAttrEffect> fx)
    {
        var key=(p.Id,source);
        if(_timedStats.Remove(key,out var last)) AdjustHeroStats(p,-last.Attack,-last.Defense,fx);
        attack=Math.Max(-p.Hero.Attack,attack);
        defense=Math.Max(-p.Hero.Defense,defense);
        AdjustHeroStats(p,attack,defense,fx);
        _timedStats[key]=(attack,defense,Room.Round+duration);
    }

    private void MonsterTag(Player p,List<HeroAttrEffect> fx)
    {
        PutHeroStatus(p,10711103,107112,1,2,fx);
        TimedStats(p,10711103,0,-1,2,fx);
        AppendAddMoveSyncEffectLocked(p,fx);
    }

    private void ConsumeTag(Player p,List<HeroAttrEffect> fx)
    {
        if (_timedStats.Remove((p.Id,10711103),out var old))
            AdjustHeroStats(p,0,-old.Defense,fx);
        RemoveBuffByIdLocked(p,10711103,fx);
        AppendAddMoveSyncEffectLocked(p,fx);
    }

    // 记录并执行青之诅咒(10091202)的难度被动校验及面板防御扣减/回退。
    private bool TryApplyBlueCurseLocked(Player sourceMonster, Player target, int keepRounds, List<HeroAttrEffect> effects)
    {
        if (target?.Hero == null || target.Hero.Hp <= 0 || IsMonsterActor(target)) return false;
        bool fromSwordSpirit = sourceMonster != null && IsMonsterActor(sourceMonster) && sourceMonster.Hero?.HeroId == 1009;
        // 1009 刀剑灵体在 D0/D1 难度配置中无 100912 被动，禁止越权挂毒。
        if (fromSwordSpirit && !HasMonsterPassive(sourceMonster, 100912)) return false;

        int sourceSkill = fromSwordSpirit ? 100912 : (sourceMonster?.Hero?.HeroId == 1041 ? 104101 : 50037);
        var sourceKind = sourceSkill == 50037 ? buff_source.Types.source.Unknown : buff_source.Types.source.Skill;

        // 50037 诅咒之剑持有者的永久青之诅咒不被限时来源降级。
        if (HasRelic(target, 50037) && sourceSkill != 50037) return false;

        bool alreadyHas = target.Hero.Buffs.Values.Any(b => b.BuffId == 10091202);
        PutHeroStatus(target, 10091202, sourceSkill, 1, keepRounds, effects, sourceKind);
        if (!alreadyHas)
        {
            int actualDrop = Math.Min(2, Math.Max(0, target.Hero.Defense));
            _blueCurseDefPenalty[target.Id] = actualDrop;
            if (actualDrop > 0) AdjustHeroStats(target, 0, -actualDrop, effects);
        }
        return true;
    }

    private void OnBlueCurseRemovedRollbackLocked(Player target, List<HeroAttrEffect> effects)
    {
        if (target?.Hero == null) return;
        if (!_blueCurseDefPenalty.Remove(target.Id, out int penalty)) return;
        if (penalty > 0) AdjustHeroStats(target, 0, penalty, effects);
    }

    // CurrentAction 状态（10711103 嘎呜的关注、10750101 救急援助、2100901 高升炮）按持有者行动结束递减。
    private void DecayCurrentActionMonsterAndCardStatusesOnActionEndLocked(Player actor, List<HeroAttrEffect> effects)
    {
        if (actor?.Hero == null) return;

        var tag = actor.Hero.Buffs.Values.FirstOrDefault(x => x.BuffId == 10711103);
        if (tag != null)
        {
            if (--tag.KeepRound <= 0) ConsumeTag(actor, effects);
            else PublishStatus(actor, tag, false, effects);
        }

        var aid = actor.Hero.Buffs.Values.FirstOrDefault(x => x.BuffId == 10750101);
        if (aid != null)
        {
            if (--aid.KeepRound <= 0)
            {
                if (_timedStats.Remove((actor.Id, 107501), out var oldAid))
                    AdjustHeroStats(actor, -oldAid.Attack, -oldAid.Defense, effects);
                RemoveBuffByIdLocked(actor, 10750101, effects);
            }
            else
            {
                PublishStatus(actor, aid, false, effects);
            }
        }

        var cannon = actor.Hero.Buffs.Values.FirstOrDefault(x => x.BuffId == 2100901);
        if (cannon != null)
        {
            if (--cannon.KeepRound <= 0)
            {
                RemoveBuffByIdLocked(actor, 2100901, effects);
                bool restore = _cannonSuppressedCounters.Remove(actor.Id);
                if (_waterSuppressed.Remove(actor.Id)) restore = true;
                if (restore && actor.Hero.Hp > 0 && !actor.Hero.CanCounter)
                {
                    actor.Hero.CanCounter = true;
                    effects.Add(new HeroAttrEffect
                    {
                        PlayerId = actor.Id,
                        CanCounter = new HeroCounterChangeS2C { PlayerId = actor.Id, CanCounter = true }
                    });
                }
            }
            else
            {
                PublishStatus(actor, cannon, false, effects);
            }
        }
    }

    private void ChangeCuriosity(Player m,int change,List<HeroAttrEffect> fx)
    {
        int old=Layers(m,10711102), next=Math.Max(0,old+change);
        if(next==old) return;
        if(next==0) RemoveBuffByIdLocked(m,10711102,fx);
        else PutHeroStatus(m,10711102,107111,next,0,fx);
        AdjustHeroStats(m,2*(next-old),0,fx);
    }

    private void BurnFeathers(Player p,int count,List<HeroAttrEffect> fx)
    {
        if (p?.Hero?.Hp is not > 0 || count <= 0) return;
        PutHeroStatus(p,10490101,104901,Layers(p,10490101)+count,0,fx);
    }

    // Map skills, ash cards, healing and the fan all use one visible status.
    private bool SpendWarmth(Player p, int count, List<HeroAttrEffect> effects)
    {
        int current = Layers(p, 10490101);
        if (count <= 0 || current < count) return false;
        if (current == count) RemoveBuffByIdLocked(p, 10490101, effects);
        else PutHeroStatus(p, 10490101, 104901, current - count, 0, effects);
        // Each ash card tracks its own purification. Expiration is not an explicit spend.
        bool changed = false;
        foreach (var card in p.Hero.Cards)
        {
            if (card.CardId != 21022) continue;
            changed = true;
            card.PurifyNum += count;
            if (card.PurifyNum < 4) continue;
            card.CardId = 21020;
            card.BattleCost = _configs.Card.InfoDict[21020].Cost;
            card.PurifyNum = 0;
        }
        if (changed) effects.Add(BuildCardChangeEffect(p.Id, p.Hero));
        return true;
    }

    private int Mind(Player p) => _actorMindStacks.GetValueOrDefault(p.Id,3);

    private void TrackLostMind(int count,List<HeroAttrEffect> fx)
    {
        if(count<=0 || !LivingMonsters(1065).Any()) return;
        int old=_mindLost;
        _mindLost+=count;
        foreach (var boss in LivingMonsters(1065))
        {
            PutHeroStatus(boss, 10651101, 106511, _mindLost, 0, fx);
            ResolveAnalysisApex(boss, fx);
        }
        int gain = AnalysisStats(_mindLost) - AnalysisStats(old);
        foreach (var x in LivingMonsters(1065, 1066, 1061).Where(m => m.Hero.HeroId != 1061 || HasStatus(m, 6011301)))
        {
            if (gain > 0) AdjustHeroStats(x, gain, gain, fx);
            if (old < 9 && _mindLost >= 9) SyncMonsterSpeed(x, fx);
        }
    }

    private void ChallengeMonster(Player attacker,Player defender,bool counter,List<HeroAttrEffect> fx)
    {
        if(!IsPveRoom) return;
        if(counter && IsMonsterActor(attacker))
        {
            if(HasMonsterPassive(attacker,102711)) ScaleUp(attacker,2,fx);
            if(HasMonsterPassive(attacker,300411)) ScaleUp(attacker,1,fx);
        }
        if(!counter && IsMonsterActor(defender) && !IsMonsterActor(attacker))
        {
            if(HasMonsterPassive(defender,106111)) _joinedBattle.Add(defender.Id);
            if(HasMonsterPassive(defender,100511) && _pirateGrowth.GetValueOrDefault(defender.Id)<3)
            {
                _pirateGrowth[defender.Id]=_pirateGrowth.GetValueOrDefault(defender.Id)+1;
                AdjustHeroStats(defender,1,0,fx);
            }
            if(HasMonsterPassive(defender,107112))
            {
                MonsterTag(attacker,fx);
                ChangeCuriosity(defender,-1,fx);
            }
        }
    }

    private void BattleMonsterStats(Player a,Player b,ref int atk,ref int def)
    {
        if(!IsPveRoom) return;
        // 孔雀开屏只在与铜盏孔雀交战时提供临时攻防。
        if (b.Hero.HeroId == 1046 && IsMonsterActor(b) && !IsMonsterActor(a))
            atk += 2 * Math.Max(0, Layers(a, 10460101) - Layers(b, 10460101));
        if (a.Hero.HeroId == 1046 && IsMonsterActor(a) && !IsMonsterActor(b))
            def += 2 * Math.Max(0, Layers(b, 10460101) - Layers(a, 10460101));
        if(HasMonsterPassive(a,101811) && Layers(b,2101001)>0) atk+=2;
        if(HasMonsterPassive(a,102911) && b.Hero.Cards.Count<4) atk+=3;
        if(HasModification(b))
        {
            if(HasMonsterPassive(a,103411)) atk=Math.Max(0,atk-2);
            if(HasMonsterPassive(a,103611)) atk+=3;
        }
        if(HasMonsterPassive(a,104711) && Layers(b,10470101)>0) atk+=2;
        if(HasMonsterPassive(b,104711) && Layers(a,10470101)>0) def+=2;
        if(HasMonsterPassive(a,104811) && Layers(b,10470101)>0) atk+=3;
        if(HasMonsterPassive(b,106512) && !IsMonsterActor(a)) atk+=2*Mind(a);
    }

    private void MonsterAfterStrike(Player a,Player b,bool counter,int damage,List<HeroAttrEffect> fx)
    {
        if(!IsPveRoom) return;
        if (HasMonsterPassive(a,101811)) RemoveBuffByIdLocked(b,2101001,fx);
        if (!counter && HasMonsterPassive(a,106311))
            ChangeMindStacksLocked(b,damage>1?-1:1,fx);
        if(damage<=0 || a.Hero.Hp<=0) return;
        if(HasMonsterPassive(a,103611) && HasModification(b)) ChangeMonsterHp(a,a.Hero.Hp+3,fx);
        if(b.Hero.Hp<=0) return;
        if(HasMonsterPassive(a,104811)) PutHeroStatus(b,10470101,104801,1,3,fx);
        if(HasMonsterPassive(a,104911)||HasMonsterPassive(a,105011)) BurnFeathers(b,2,fx);
    }

    private void OnMapMonsterHit(Player m,List<HeroAttrEffect> fx)
    {
        if(m?.Hero==null || !IsMonsterActor(m)) return;
        if(fx.LastOrDefault(x=>x.PlayerId==m.Id && x.Hp!=null)?.Hp?.RealChangeHp==0) return;
        ClearShell(m,fx);
        int lost=fx.LastOrDefault(x=>x.PlayerId==m.Id && x.Hp?.RealChangeHp<0)?.Hp?.RealChangeHp ?? 0;
        if(HasMonsterPassive(m,102011) || HasMonsterPassive(m,102111))
        {
            if(HasMonsterPassive(m,102011)) _hurtJelly.Add(m.Id);
            // 不稳定护甲、脆弱护甲只削减基础防御，不能消耗本局的全局强化。
            int floor = AcademyElection ? Math.Max(0, Room.MonsterDefAdd) : 0;
            AdjustHeroStats(m, 0, -Math.Clamp(m.Hero.Defense - floor, 0, 2), fx);
        }
        if(HasMonsterPassive(m,102811)) AdjustHeroStats(m,1,0,fx);
        if(HasMonsterPassive(m,102611))
        {
            if(lost < -20)
            {
                ClearChainArmor(m,fx);
                _silenced.Add(m.Id);
            }
            else
            {
                PutHeroStatus(m,10261101,102611,Layers(m,10261101)+1,0,fx);
                AdjustHeroStats(m,2,0,fx);
            }
        }
        if(HasMonsterPassive(m,105311)) PhoenixLoss(m,-lost,fx);
    }

    private void ClearChainArmor(Player m,List<HeroAttrEffect> fx)
    {
        int stacks=Layers(m,10261101);
        if(stacks<=0) return;
        AdjustHeroStats(m,-2*stacks,0,fx);
        RemoveBuffByIdLocked(m,10261101,fx);
    }

    private void PhoenixLoss(Player m,int damage,List<HeroAttrEffect> fx)
    {
        int sum=_phoenixDamage.GetValueOrDefault(m.Id)+damage;
        _phoenixDamage[m.Id]=sum%30;
        if(sum>=30) AdjustHeroStats(m,sum/30,0,fx);
        bool low=m.Hero.Hp*2<=m.Hero.MaxHp;
        if(low && _lowPhoenix.Add(m.Id)) { AdjustHeroStats(m,2,0,fx); SyncMonsterSpeed(m,fx); }
        if(!low && _lowPhoenix.Remove(m.Id)) { AdjustHeroStats(m,-2,0,fx); SyncMonsterSpeed(m,fx); }
    }

    private void MonsterDrops(Player killer,Player unit,List<HeroAttrEffect> fx,List<HeroAttrEffect> teapotEffects=null)
    {
        if(!_ruleDeaths.Add(unit.Id)) return;
        foreach(var other in LivingMonsters(1031,1032))
        {
            if(other.Hero.HeroId+unit.Hero.HeroId!=2063 || !_partnerLost.Add(other.Id)) continue;
            bool speaker=other.Hero.HeroId==1031;
            if (speaker) PutHeroStatus(other,10311102,103211,0,0,fx);
            AdjustHeroStats(other,speaker?2:3,speaker?2:0,fx);
            if(speaker)
            {
                other.Hero.CanCounter=true;
                fx.Add(new HeroAttrEffect{PlayerId=other.Id,CanCounter=new HeroCounterChangeS2C{PlayerId=other.Id,CanCounter=true}});
            }
        }
        if(killer?.Hero?.Hp is not > 0 || IsMonsterActor(killer)) return;
        if(HasMonsterPassive(unit,101611)) GrantSkillCard(killer,21009,fx);
        if(HasMonsterPassive(unit,102311)) HealWithOverflowLocked(killer,2,teapotEffects??fx);
        if(HasMonsterPassive(unit,102411))
        {
            int before=killer.Hero.Cards.Count;
            DrawCardsIntoHero(killer.Hero,1,null);
            if(killer.Hero.Cards.Count>before) (teapotEffects??fx).Add(BuildCardChangeEffect(killer.Id,killer.Hero));
        }
        if(HasMonsterPassive(unit,106113)) GrantSkillCard(killer,21024,fx);
        if(HasMonsterPassive(unit,107311)) GiveWeightedDrop(killer,107311,fx);
        if(HasMonsterPassive(unit,103511)) GiveWeightedDrop(killer,103511,fx);
        if(HasMonsterPassive(unit,104011)) GiveWeightedDrop(killer,104011,fx);
    }

    private void GiveWeightedDrop(Player p,int skill,List<HeroAttrEffect> fx)
    {
        // Plant cards are followed by their weights. Candy drops use alternating pairs.
        var data = _configs.Skill.InfoDict[skill].Params;
        int offset=skill==104011?3:0;
        int count=(data.Count-offset)/2;
        int Card(int i)=>data[skill==107311?i:offset+2*i];
        int Weight(int i)=>Math.Max(0,data[skill==107311?count+i:offset+2*i+1]);
        int sum=Enumerable.Range(0,count).Sum(Weight);
        if(sum<=0) return;
        int roll=Random.Shared.Next(sum);
        for(int i=0;i<count;i++)
            if((roll-=Weight(i))<0)
            {
                GrantSkillCard(p,Card(i),fx);
                break;
            }
    }
}
