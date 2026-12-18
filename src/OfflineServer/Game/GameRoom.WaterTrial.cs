using party.model;
using party.protocol;
namespace OfflineServer.Game;

public sealed partial class GameRoom
{
    // Paired HP is shared by every Water Town difficulty. Transformation is a separate passive.
    private bool IsWaterTrial => IsPveRoom && Room.MapId == 82010;
    private int _platformAttempt = -1;
    private readonly HashSet<long> _waterSuppressed = new();
    private readonly Dictionary<long,(int Round,int Hits)> _hitsThisRound = new();
    private int RoundHits(Player p) => _hitsThisRound.TryGetValue(p.Id, out var row) && row.Round == Room.Round ? row.Hits : 0;
    private void AddRoundHit(Player p) => _hitsThisRound[p.Id] = (Room.Round, RoundHits(p) + 1);

    // No mutation here. The defence frame and the delayed commit use the same damage.
    private int PreviewMonsterDamage(Player target, int amount)
    {
        if (amount <= 0 || !IsMonsterActor(target)) return amount;
        int id = target.Hero.HeroId;
        if (id == 1059) return Math.Min(amount, 1);
        if (id == 1014 && IsWaterTrial) amount += RoundHits(target);
        if (id == 1055) amount -= RoundHits(target);
        if (id == 1053) amount -= Layers(target, 10531201);
        if (HasMonsterPassive(target, 102611)) amount -= 2 * Layers(target, 10261101);
        if (IsWaterTrial && id is 1013 or 1014 && HasMonsterPassive(target, id == 1013 ? 101313 : 101414))
            amount = Math.Min(amount, target.Hero.Hp - 188);
        return Math.Max(0, LimitBranchDamage(target, amount));
    }

    private async Task MergeFrogsAsync(Player owner, int radius)
    {
        var near = LivingMonsters(1016).Where(m => Distance(owner,m) <= radius)
            .OrderBy(m => Distance(owner,m)).Take(2).ToArray();
        if (near.Length != 2) return;
        var next = CreateMonsterActor(1054, near[0].Hero.NodeId);
        if (next != null) await ReplaceMonstersAsync(near, next);
    }

    private async Task FuseLionAsync()
    {
        if (!IsWaterTrial) return;
        var lion = LivingMonsters(1013).FirstOrDefault();
        var pad = LivingMonsters(1014).FirstOrDefault();
        if (lion == null || pad == null || !HasMonsterPassive(lion,101313) ||
            (Room.Round < 8 && lion.Hero.Hp > 188)) return;
        var fused = CreateMonsterActor(1055, lion.Hero.NodeId);
        if (fused == null) return;
        fused.Hero.MonsterType = Hero.Types.MonsterType.PveBoss;
        await ReplaceMonstersAsync(new[]{lion,pad},fused);
        _bossAwakened = true;
    }


    private void WaterCleanse(Player monster, List<HeroAttrEffect> fx)
    {
        if (!IsWaterTrial || !IsMonsterActor(monster)) return;
        ClearShell(monster, fx);
        int courage = Layers(monster, 10131101);
        int aura = Layers(monster, 10150101);
        if (courage > 0 || aura > 0) AdjustHeroStats(monster, -courage-aura, -aura, fx);
        RemoveBuffByIdLocked(monster, 10131101, fx);
        RemoveBuffByIdLocked(monster, 10150101, fx);
        if (monster.Hero.CanCounter) _waterSuppressed.Add(monster.Id);
    }

    private void RestoreWaterCounters(List<HeroAttrEffect> fx)
    {
        foreach (var actor in Room.Players.Concat(Room.Monsters))
            RemoveBuffByIdLocked(actor, 2100901, fx);
        foreach (long id in _waterSuppressed)
        {
            var m = GetActor(id);
            if (m?.Hero?.Hp is not > 0) continue;
            m.Hero.CanCounter = true;
            fx.Add(new HeroAttrEffect { PlayerId = id, CanCounter = new HeroCounterChangeS2C
                { PlayerId = id, CanCounter = true } });
        }
        _waterSuppressed.Clear();
    }

    private void InitWaterPair()
    {
        if (!IsWaterTrial) return;
        var lion = Room.Monsters.FirstOrDefault(m => m.Hero?.HeroId == 1013);
        var pad = Room.Monsters.FirstOrDefault(m => m.Hero?.HeroId == 1014);
        if (lion == null || pad == null) return;
        pad.Hero.MaxHp = lion.Hero.MaxHp;
        pad.Hero.Hp = lion.Hero.Hp;
        pad.Hero.CanCounter = false;
    }

    // Apply only on an actual positive damage commit. Never invoke from previews.
    // The mirror is a state update only. It does not increment stacks or cause a second kill.
    private int CommitMonsterDamage(Player target, int amount, List<HeroAttrEffect> effects, bool previewed = false)
    {
        if (amount <= 0 || target?.Hero?.Hp is not > 0 || !IsMonsterActor(target)) return amount;
        if (!previewed) amount = PreviewMonsterDamage(target, amount);
        if (amount <= 0) return 0;
        var id = target.Hero.HeroId;
        if (id == 1055 || (id == 1014 && IsWaterTrial))
        {
            AddRoundHit(target);
            int skill = id == 1014 ? 101411 : 105511;
            PutHeroStatus(target, skill*100+1, skill, RoundHits(target), 0, effects);
        }
        if (!IsWaterTrial || id is not (1013 or 1014)) return amount;
        var other = Room.Monsters.FirstOrDefault(m => m.Hero?.HeroId == (id == 1014 ? 1013 : 1014));
        if (other?.Hero == null || other.Hero.Hp <= 0) return amount;
        var h = other.Hero;
        int before = h.Hp;
        h.Hp = Math.Max(0, target.Hero.Hp - amount);
        effects.Add(new HeroAttrEffect
        {
            PlayerId = other.Id,
            Hp = new HeroHpChangeS2C
            {
                PlayerId = other.Id, OriHp = before, CurrHp = h.Hp, MaxHp = h.MaxHp,
                ChangeHp = h.Hp-before, RealChangeHp = h.Hp-before, RealHp = h.Hp
            }
        });
        return amount;
    }

    // This cap belongs to skill 101401 alone, not the wave or land spawn methods.
    private async Task<bool> WaterRefill(Player pad)
    {
        if (_platformAttempt == Room.Round) return false;
        _platformAttempt = Room.Round;
        if (HasMonsterPassive(pad, 101415)) await MergeFrogsAsync(pad, 4);
        if (Room.Monsters.Count(m => m.Hero?.HeroId == 1016 && m.Hero.Hp > 0) >= 3) return false;
        var frog = CreateMonsterActor(1016, pad.Hero.NodeId);
        if (frog == null) return false;
        Room.Monsters.Add(frog);
        RegisterLateMonster(frog);
        await _sink.SendPushAsync(OfflineServer.Protocol.CmdIds.UseEffectCardS2C,
            new UseEffectCardS2C { PlayerId = pad.Id, UseSkill = true, SkillId = 101401 });
        await PublishMonsterSpawnLockedAsync(frog);
        return true;
    }
}
