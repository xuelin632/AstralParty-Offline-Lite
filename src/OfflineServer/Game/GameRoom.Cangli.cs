using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using OfflineServer.Data;
using party.model;
using party.protocol;

namespace OfflineServer.Game;

public sealed partial class GameRoom
{
    private const int CangliPvpDrinkSummonId = 13011;
    private const int CangliPveDrinkSummonId = 13012;
    private const int CangliPveXianNiangSummonId = 13013;

    // 追踪玩家身上 1301205(+3 ATK) / 1301207(+4 ATK) 的实例与攻击力加成，便于 2 回合到期与倒地时精准清理
    private readonly Dictionary<long, List<(long BuffUid, int BuffId, int AtkBonus)>> _cangliDrinkBuffBonuses = new();
    // 踩中仙酿(13013)后保留至当前停留格/战斗结算完成再触发 1 次疾行（不与疾行格叠加）
    private readonly HashSet<long> _pendingXianNiangMoveAgain = new();
    private int _landBuffIndexCounter;

    private static bool IsCangliDrinkSummon(int summonId)
        => summonId is CangliPvpDrinkSummonId or CangliPveDrinkSummonId or CangliPveXianNiangSummonId;

    private static int GetCangliDrinkLandBuffId(int summonId) => summonId switch
    {
        CangliPvpDrinkSummonId => 1301102,
        CangliPveDrinkSummonId => 1301204,
        CangliPveXianNiangSummonId => 1301206,
        _ => summonId
    };

    private void ResetCangliStateLocked()
    {
        _cangliDrinkBuffBonuses.Clear();
        _pendingXianNiangMoveAgain.Clear();
        _landBuffIndexCounter = 0;
    }

    private bool IsCangliAwakenedLocked(Player player)
        => player?.Hero?.Buffs.Values.Any(b => b.BuffId == 1301203) == true;

    private void InitCangliPassivesOnMatchStartLocked(Player player)
    {
        if (player?.Hero == null || IsMonsterActor(player) || player.Hero.HeroId != 130) return;

        if (IsPveRoom)
        {
            var b1301201 = CreateBuff(1301201, 0, 0, buff_source.Types.source.Skill, 13012);
            player.Hero.Buffs[b1301201.UniqueId] = b1301201;

            var b1301301 = CreateBuff(1301301, 0, 0, buff_source.Types.source.Skill, 13013);
            player.Hero.Buffs[b1301301.UniqueId] = b1301301;
        }
        else
        {
            var b1301101 = CreateBuff(1301101, 0, 0, buff_source.Types.source.Skill, 13011);
            player.Hero.Buffs[b1301101.UniqueId] = b1301101;
        }
    }

    private int ResolveCangliSkillTargetNodeLocked(Player caster, UseEffectCardC2S req)
    {
        int origin = caster.Hero.NodeId;
        int maxRange = IsPveRoom ? 10 : 5;

        if (req?.TargetNodeIds != null && req.TargetNodeIds.Count > 0)
        {
            foreach (int nodeId in req.TargetNodeIds)
            {
                if (_board.GetNode(nodeId) != null && _board.GetDistance(origin, nodeId) <= maxRange)
                {
                    return nodeId;
                }
            }
            int firstValid = req.TargetNodeIds.FirstOrDefault(id => _board.GetNode(id) != null);
            if (firstValid > 0) return firstValid;
        }

        // 无指定格子（如 Bot 施放）时优先找 1..3 格内尚未放酒的合法格，再扩展至射程上限
        int fallbackInRange = origin;
        foreach (int limit in new[] { Math.Min(3, maxRange), maxRange })
        {
            var visited = new HashSet<int> { origin };
            var queue = new Queue<(int NodeId, int Dist)>();
            queue.Enqueue((origin, 0));
            while (queue.Count > 0)
            {
                var (cur, dist) = queue.Dequeue();
                if (dist >= 1 && dist <= limit)
                {
                    if (fallbackInRange == origin) fallbackInRange = cur;
                    if (!HasCangliDrinkAtNodeLocked(cur)) return cur;
                }
                if (dist >= limit) continue;
                var curNode = _board.GetNode(cur);
                if (curNode == null) continue;
                foreach (int nb in curNode.NeighborLandIds)
                {
                    if (visited.Add(nb))
                    {
                        queue.Enqueue((nb, dist + 1));
                    }
                }
            }
        }
        return fallbackInRange;
    }

    private bool HasCangliDrinkAtNodeLocked(int nodeId)
        => _landTraps.TryGetValue(nodeId, out var list) && list.Any(x => IsCangliDrinkSummon(x.SummonId));

    private async Task ResolveCangliDrinksOnNodeLockedAsync(Player mover, int nodeId)
    {
        if (Room == null || mover?.Hero == null || mover.Hero.Hp <= 0 || IsMonsterActor(mover)) return;
        if (!_landTraps.TryGetValue(nodeId, out var list) || list.Count == 0) return;

        var drinks = list.Where(x => IsCangliDrinkSummon(x.SummonId)).ToList();
        if (drinks.Count == 0) return;

        foreach (var d in drinks)
        {
            list.Remove(d);
            if (Room.LandBuffs.TryGetValue(nodeId, out var arr))
            {
                arr.Buffs.Remove(d.BuffUid);
            }
        }

        long firstUid = drinks[0].BuffUid;
        var effects = new List<HeroAttrEffect>();

        foreach (var drink in drinks)
        {
            bool isXianNiang = drink.SummonId == CangliPveXianNiangSummonId;
            int healAmt = isXianNiang ? 3 : 2;
            if (mover.Hero.HeroId == 110) healAmt += 2; // 潘大猛被动：所有回血 +2

            int oriHp = mover.Hero.Hp;
            int newHp = Math.Min(mover.Hero.MaxHp, oriHp + healAmt);
            int realHeal = newHp - oriHp;
            mover.Hero.Hp = newHp;
            effects.Add(new HeroAttrEffect
            {
                PlayerId = mover.Id,
                Hp = new HeroHpChangeS2C
                {
                    PlayerId = mover.Id,
                    ChangeHp = healAmt,
                    OriHp = oriHp,
                    CurrHp = newHp,
                    RealChangeHp = realHeal,
                    RealHp = newHp,
                    MaxHp = mover.Hero.MaxHp,
                    DamageType = 9
                }
            });
            SyncPaparaLowHpPassiveLocked(mover, effects);

            var owner = GetActor(drink.OwnerId);
            if (owner?.Hero != null)
            {
                int oriCtr = owner.Hero.CounterNum;
                owner.Hero.CounterNum = oriCtr + 1;
                effects.Add(new HeroAttrEffect
                {
                    PlayerId = owner.Id,
                    CounterNum = new HeroCounterNumChangeS2C
                    {
                        PlayerId = owner.Id,
                        ChangeNum = 1,
                        OriNum = oriCtr,
                        CurrNum = owner.Hero.CounterNum
                    }
                });
            }

            if (drink.SummonId is CangliPveDrinkSummonId or CangliPveXianNiangSummonId)
            {
                int buffId = isXianNiang ? 1301207 : 1301205;
                int atkBonus = isXianNiang ? 4 : 3;

                var buff = CreateBuff(buffId, keepRound: 2, progress: 0, buff_source.Types.source.Summon, drink.SummonId);
                buff.Priority = 100;
                buff.Chain.Add(new buff_source { S = buff_source.Types.source.Summon, Id = drink.SummonId });
                mover.Hero.Buffs[buff.UniqueId] = buff;

                if (!_cangliDrinkBuffBonuses.TryGetValue(mover.Id, out var bonusList))
                {
                    bonusList = new List<(long BuffUid, int BuffId, int AtkBonus)>();
                    _cangliDrinkBuffBonuses[mover.Id] = bonusList;
                }
                bonusList.Add((buff.UniqueId, buffId, atkBonus));

                mover.Hero.Attack += atkBonus;
                effects.Add(new HeroAttrEffect
                {
                    PlayerId = mover.Id,
                    Buff = new HeroBuffChangeS2C { PlayerId = mover.Id, Buff = buff.Clone(), Op = HeroBuffChangeS2C.Types.Oper.Insert }
                });
                effects.Add(new HeroAttrEffect
                {
                    PlayerId = mover.Id,
                    Atk = new HeroAtkChangeS2C { PlayerId = mover.Id, CurrAtk = mover.Hero.Attack }
                });

                // 苍鲤被动 13013「留给你的」：真梦梓(126)饮用葫芦饮/仙酿时额外获得 1 层觉醒(1261201)
                if (mover.Hero.HeroId == 126)
                {
                    var awakeBuff = mover.Hero.Buffs.Values.FirstOrDefault(b => b.BuffId == 1261201);
                    if (awakeBuff != null)
                    {
                        awakeBuff.Progress += 1;
                        effects.Add(new HeroAttrEffect
                        {
                            PlayerId = mover.Id,
                            Buff = new HeroBuffChangeS2C { PlayerId = mover.Id, Buff = awakeBuff.Clone(), Op = HeroBuffChangeS2C.Types.Oper.Update }
                        });
                    }
                    else
                    {
                        awakeBuff = CreateBuff(1261201, 0, 1, buff_source.Types.source.Skill, 13013);
                        mover.Hero.Buffs[awakeBuff.UniqueId] = awakeBuff;
                        effects.Add(new HeroAttrEffect
                        {
                            PlayerId = mover.Id,
                            Buff = new HeroBuffChangeS2C { PlayerId = mover.Id, Buff = awakeBuff.Clone(), Op = HeroBuffChangeS2C.Types.Oper.Insert }
                        });
                    }
                }

                if (isXianNiang)
                {
                    _pendingXianNiangMoveAgain.Add(mover.Id);
                }
            }
        }

        if (effects.Count > 0)
        {
            await PushHeroAttrsLockedAsync(mover.Id, CauseOrigin.Types.source.LandBuff, firstUid, effects);
        }
        await BroadcastLandBuffNodeLockedAsync(nodeId);
    }

    private async Task OnDefenderCounterAttackTriggeredLockedAsync(Player defender)
    {
        if (Room == null || defender?.Hero == null || defender.Hero.Hp <= 0 || IsMonsterActor(defender)) return;

        var effects = new List<HeroAttrEffect>();
        if (defender.Hero.CounterNum > 0)
        {
            int ori = defender.Hero.CounterNum;
            defender.Hero.CounterNum = ori - 1;
            effects.Add(new HeroAttrEffect
            {
                PlayerId = defender.Id,
                CounterNum = new HeroCounterNumChangeS2C
                {
                    PlayerId = defender.Id,
                    ChangeNum = -1,
                    OriNum = ori,
                    CurrNum = defender.Hero.CounterNum
                }
            });
        }

        bool isCangliPve = IsPveRoom && defender.Hero.HeroId == 130;
        if (isCangliPve)
        {
            var stackBuff = defender.Hero.Buffs.Values.FirstOrDefault(b => b.BuffId == 1301202);
            int curStacks = stackBuff?.Progress ?? 0;
            if (curStacks < 4)
            {
                int nextStacks = curStacks + 1;
                if (stackBuff == null)
                {
                    stackBuff = CreateBuff(1301202, 0, nextStacks, buff_source.Types.source.Skill, 13012);
                    defender.Hero.Buffs[stackBuff.UniqueId] = stackBuff;
                    effects.Add(new HeroAttrEffect
                    {
                        PlayerId = defender.Id,
                        Buff = new HeroBuffChangeS2C { PlayerId = defender.Id, Buff = stackBuff.Clone(), Op = HeroBuffChangeS2C.Types.Oper.Insert }
                    });
                }
                else
                {
                    stackBuff.Progress = nextStacks;
                    effects.Add(new HeroAttrEffect
                    {
                        PlayerId = defender.Id,
                        Buff = new HeroBuffChangeS2C { PlayerId = defender.Id, Buff = stackBuff.Clone(), Op = HeroBuffChangeS2C.Types.Oper.Update }
                    });
                }

                defender.Hero.Defense += 1;
                effects.Add(new HeroAttrEffect
                {
                    PlayerId = defender.Id,
                    Def = new HeroDefChangeS2C { PlayerId = defender.Id, CurrDef = defender.Hero.Defense }
                });

                if (nextStacks == 4 && !IsCangliAwakenedLocked(defender))
                {
                    var awakeBuff = CreateBuff(1301203, 0, 0, buff_source.Types.source.Skill, 13012);
                    awakeBuff.UseTime = 1;
                    defender.Hero.Buffs[awakeBuff.UniqueId] = awakeBuff;
                    effects.Add(new HeroAttrEffect
                    {
                        PlayerId = defender.Id,
                        Buff = new HeroBuffChangeS2C { PlayerId = defender.Id, Buff = awakeBuff.Clone(), Op = HeroBuffChangeS2C.Types.Oper.Insert }
                    });

                    defender.Hero.Attack += nextStacks;
                    effects.Add(new HeroAttrEffect
                    {
                        PlayerId = defender.Id,
                        Atk = new HeroAtkChangeS2C { PlayerId = defender.Id, CurrAtk = defender.Hero.Attack }
                    });
                }
            }
        }

        if (effects.Count > 0)
        {
            await PushHeroAttrsLockedAsync(
                defender.Id,
                isCangliPve ? CauseOrigin.Types.source.Skill : CauseOrigin.Types.source.Battle,
                isCangliPve ? 13012 : 0,
                effects);
        }
    }

    private void DecayCangliDrinkBuffsLocked(Player player, List<HeroAttrEffect> effects)
    {
        if (player?.Hero == null || !_cangliDrinkBuffBonuses.TryGetValue(player.Id, out var list) || list.Count == 0) return;

        for (int i = list.Count - 1; i >= 0; i--)
        {
            var entry = list[i];
            if (!player.Hero.Buffs.TryGetValue(entry.BuffUid, out var buff))
            {
                list.RemoveAt(i);
                continue;
            }

            buff.KeepRound -= 1;
            if (buff.KeepRound > 0)
            {
                effects.Add(new HeroAttrEffect
                {
                    PlayerId = player.Id,
                    Buff = new HeroBuffChangeS2C { PlayerId = player.Id, Buff = buff.Clone(), Op = HeroBuffChangeS2C.Types.Oper.Update }
                });
            }
            else
            {
                player.Hero.Buffs.Remove(entry.BuffUid);
                list.RemoveAt(i);
                player.Hero.Attack = Math.Max(0, player.Hero.Attack - entry.AtkBonus);
                effects.Add(new HeroAttrEffect
                {
                    PlayerId = player.Id,
                    Buff = new HeroBuffChangeS2C { PlayerId = player.Id, Buff = buff.Clone(), Op = HeroBuffChangeS2C.Types.Oper.Delete }
                });
                effects.Add(new HeroAttrEffect
                {
                    PlayerId = player.Id,
                    Atk = new HeroAtkChangeS2C { PlayerId = player.Id, CurrAtk = player.Hero.Attack }
                });
            }
        }

        if (list.Count == 0)
        {
            _cangliDrinkBuffBonuses.Remove(player.Id);
        }
    }

    private void ClearCangliDrinkBuffsOnDeathLocked(Player victim, List<HeroAttrEffect> effects)
    {
        if (victim?.Hero == null) return;
        _pendingXianNiangMoveAgain.Remove(victim.Id);

        if (!_cangliDrinkBuffBonuses.Remove(victim.Id, out var list) || list.Count == 0) return;

        int totalAtkBonus = 0;
        foreach (var entry in list)
        {
            if (victim.Hero.Buffs.Remove(entry.BuffUid, out var removed))
            {
                totalAtkBonus += entry.AtkBonus;
                effects.Add(new HeroAttrEffect
                {
                    PlayerId = victim.Id,
                    Buff = new HeroBuffChangeS2C { PlayerId = victim.Id, Buff = removed.Clone(), Op = HeroBuffChangeS2C.Types.Oper.Delete }
                });
            }
        }

        if (totalAtkBonus > 0)
        {
            victim.Hero.Attack = Math.Max(0, victim.Hero.Attack - totalAtkBonus);
            effects.Add(new HeroAttrEffect
            {
                PlayerId = victim.Id,
                Atk = new HeroAtkChangeS2C { PlayerId = victim.Id, CurrAtk = victim.Hero.Attack }
            });
        }
    }
}
