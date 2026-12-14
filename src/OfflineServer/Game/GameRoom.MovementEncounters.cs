using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using party.model;
using party.protocol;

namespace OfflineServer.Game;

public sealed partial class GameRoom
{
    // Each monster is offered once per visit, even when the player spares it or it survives a fight.
    private readonly Queue<long> _movementEncounterQueue = new();
    private long _movementEncounterPlayerId;
    private int _movementEncounterNodeId;

    private void ClearMovementEncountersLocked()
    {
        _movementEncounterQueue.Clear();
        _movementEncounterPlayerId = 0;
        _movementEncounterNodeId = 0;
    }

    private void PrepareMovementEncountersLocked(Player player, Player firstEnemy)
    {
        ClearMovementEncountersLocked();
        if (!IsPveRoom) return;

        _movementEncounterPlayerId = player.Id;
        _movementEncounterNodeId = player.Hero.NodeId;
        foreach (var monster in Room.Monsters)
        {
            if (monster.Id != firstEnemy.Id && monster.Hero != null && monster.Hero.Hp > 0 && !SkipBranchEncounter(monster)
                && monster.Hero.NodeId == _movementEncounterNodeId && !IsAlanaIronMaidenActiveLocked(monster))
            {
                _movementEncounterQueue.Enqueue(monster.Id);
            }
        }
    }

    private async Task<bool> TryContinueMovementEncountersLockedAsync(Player player)
    {
        if (player?.Hero == null || player.Hero.Hp <= 0
            || player.Id != _movementEncounterPlayerId || player.Hero.NodeId != _movementEncounterNodeId)
        {
            ClearMovementEncountersLocked();
            return false;
        }

        while (_movementEncounterQueue.Count > 0)
        {
            var monster = GetActor(_movementEncounterQueue.Dequeue());
            if (monster?.Hero == null || monster.Hero.Hp <= 0 || monster.Hero.NodeId != _movementEncounterNodeId
                || (IsPveRoom && SkipBranchEncounter(monster)) || IsAlanaIronMaidenActiveLocked(monster))
                continue;

            await TriggerEncounterLockedAsync(player, monster);
            return true;
        }

        ClearMovementEncountersLocked();
        return false;
    }

    private async Task ApplyUnstoppableMovementHitLockedAsync(Player player, Player enemy)
    {
        if (enemy?.Hero == null || enemy.Hero.Hp <= 0) return;
        var hero = player.Hero;
        var ramEffects = new List<HeroAttrEffect>();
        int rawRamDmg = IsPveRoom ? (2 + Math.Max(0, hero.Attack)) : Math.Max(1, hero.MovePoint / 2);
        rawRamDmg += GetNewRelicAllDamageBonusLocked(player, enemy, true) + GetHero308CourageDamageBonusLocked(player);
        int ramDmg = ApplyDirectDamageModsLocked(enemy, rawRamDmg, ramEffects);
        if (ramDmg > 0)
        {
            int oriHp = enemy.Hero.Hp;
            enemy.Hero.Hp = Math.Max(0, oriHp - CommitMonsterDamage(enemy, ramDmg, ramEffects));
            ramEffects.Add(new HeroAttrEffect
            {
                PlayerId = enemy.Id,
                Hp = new HeroHpChangeS2C
                {
                    PlayerId = enemy.Id,
                    ChangeHp = enemy.Hero.Hp - oriHp,
                    OriHp = oriHp,
                    CurrHp = enemy.Hero.Hp,
                    RealChangeHp = enemy.Hero.Hp - oriHp,
                    RealHp = enemy.Hero.Hp,
                    MaxHp = enemy.Hero.MaxHp,
                    Killer = enemy.Hero.Hp == 0 ? player.Id : 0
                }
            });
            if (enemy.Hero.Hp == 0) HandleHeroKilledLocked(player, enemy, ramEffects);
            else if (enemy.Hero.Hp < oriHp) TryTriggerDamagedPassiveLocked(enemy, ramEffects);
        }
        if (ramEffects.Count > 0)
        {
            await PushHeroAttrsLockedAsync(player.Id, CauseOrigin.Types.source.Skill, GetPlayerActiveSkillId(player), ramEffects);
        }
        if (enemy.Hero.Hp == 0 && IsMonsterActor(enemy))
        {
            await OnMonsterKilledInPveLockedAsync(player, enemy);
            await CheckVictoryLockedAsync();
        }
    }
}
