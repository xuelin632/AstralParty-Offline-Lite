using System;
using System.Collections.Generic;
using System.Linq;
using party.model;
using party.protocol;

namespace OfflineServer.Game;

public sealed partial class GameRoom
{
    // 侦探出击(30611/30612)：主动挑战后获得一层推理时间，最高四层；
    // 每层攻击力 +1，自身回合结束时减少一层，倒地不会清除。
    private void OnSherryChallengeStartedLocked(Player attacker, Player defender, bool isFightBack, List<HeroAttrEffect> effects)
    {
        if (isFightBack || attacker?.Hero == null || attacker.Hero.HeroId != 306 ||
            attacker.Hero.Hp <= 0 || IsMonsterActor(attacker) || defender?.Hero == null || defender.Hero.Hp <= 0)
            return;

        bool enemy = IsPveRoom
            ? IsMonsterActor(defender)
            : !IsMonsterActor(defender) && defender.Id != attacker.Id && defender.Hero.TeamId != attacker.Hero.TeamId;
        if (!enemy) return;

        int buffId = IsPveRoom ? 3061201 : 3061101;
        int current = attacker.Hero.Buffs.Values.FirstOrDefault(b => b.BuffId == buffId)?.Progress ?? 0;
        SetSherryReasoningStacksLocked(attacker, current + 1, effects);
    }

    private void SetSherryReasoningStacksLocked(Player player, int stacks, List<HeroAttrEffect> effects)
    {
        if (player?.Hero == null || player.Hero.HeroId != 306 || IsMonsterActor(player)) return;
        var hero = player.Hero;
        int buffId = IsPveRoom ? 3061201 : 3061101;
        var buff = hero.Buffs.Values.FirstOrDefault(b => b.BuffId == buffId);
        int current = buff?.Progress ?? 0;
        int next = Math.Clamp(stacks, 0, 4);
        if (current == next) return;

        hero.Attack = Math.Max(0, hero.Attack + next - current);
        effects.Add(new HeroAttrEffect
        {
            PlayerId = player.Id,
            Atk = new HeroAtkChangeS2C { PlayerId = player.Id, CurrAtk = hero.Attack }
        });

        HeroBuffChangeS2C.Types.Oper op;
        if (next == 0)
        {
            hero.Buffs.Remove(buff.UniqueId);
            op = HeroBuffChangeS2C.Types.Oper.Delete;
        }
        else if (buff != null)
        {
            buff.Progress = next;
            op = HeroBuffChangeS2C.Types.Oper.Update;
        }
        else
        {
            buff = CreateBuff(buffId, 0, next, buff_source.Types.source.Skill, IsPveRoom ? 30612 : 30611);
            hero.Buffs[buff.UniqueId] = buff;
            op = HeroBuffChangeS2C.Types.Oper.Insert;
        }
        effects.Add(new HeroAttrEffect
        {
            PlayerId = player.Id,
            Buff = new HeroBuffChangeS2C { PlayerId = player.Id, Buff = buff, Op = op }
        });
    }

    private void DecaySherryReasoningLocked(Player player, List<HeroAttrEffect> effects)
    {
        if (player?.Hero == null || player.Hero.HeroId != 306 || IsMonsterActor(player)) return;
        int buffId = IsPveRoom ? 3061201 : 3061101;
        int current = player.Hero.Buffs.Values.FirstOrDefault(b => b.BuffId == buffId)?.Progress ?? 0;
        if (current > 0) SetSherryReasoningStacksLocked(player, current - 1, effects);
    }

    // PVE 挚友守护(30613)：四格内有存活的橘雪莉时，远野汉娜每次受到伤害 -1。
    // 3061301 是不展示的判定 Buff，按实际位置即时判断，无须维护可见图标。
    private int ApplySherryFriendGuardLocked(Player target, int damage)
    {
        if (damage <= 0 || !IsPveRoom || target?.Hero == null || target.Hero.HeroId != 305 ||
            target.Hero.Hp <= 0 || IsMonsterActor(target) || _board == null)
            return damage;

        bool guarded = Room.Players.Any(p => p.Hero != null && p.Hero.HeroId == 306 && p.Hero.Hp > 0 &&
            p.Hero.TeamId == target.Hero.TeamId && _board.GetDistance(target.Hero.NodeId, p.Hero.NodeId) <= 4);
        return guarded ? Math.Max(0, damage - 1) : damage;
    }
}
