using party.model;
using party.protocol;
using OfflineServer.Protocol;

namespace OfflineServer.Game;

public sealed partial class GameRoom
{
    private readonly Dictionary<int,int> _refereeNextRound = new();
    private readonly Dictionary<long,(long Player,int Atk,int Def)> _penalties = new();
    private readonly HashSet<long> _barrelRewards = new();
    private bool _dragonReward;
    private int _lastTermRound;

    private void ResetTermState()
    {
        _refereeNextRound.Clear();
        _penalties.Clear();
        _barrelRewards.Clear();
        _dragonReward = false;
        _lastTermRound = -1;
    }

    private async Task ProcessTermRoundAsync(bool hadBarrelTerm, List<HeroAttrEffect> fx)
    {
        if (_lastTermRound == Room.Round) return;
        _lastTermRound = Room.Round;
        if (Room.RoomTerms.Contains(60008) && (!hadBarrelTerm || Room.Round > 1 && (Room.Round-1)%5 == 0))
        {
            var nodes = PickFreeMonsterSpawnNodes(1);
            if (nodes.Count > 0) await SpawnAtAsync(1059, nodes[0]);
        }
        if (Room.RoomTerms.Contains(60157))
        {
            var order = Room.Players.Where(p => p.Hero != null).ToList();
            int last = order.FindIndex(p => HasStatus(p,6015702));
            if (last >= 0)
            {
                var prev = order[last];
                RemoveBuffByIdLocked(prev,6015702,fx);
                AdjustHeroStats(prev,-2,-2,fx);
                AppendAddMoveSyncEffectLocked(prev,fx);
            }
            if (order.Count > 0)
            {
                var next = order[(last+1)%order.Count];
                PutHeroStatus(next,6015702,60157,1,0,fx,buff_source.Types.source.Terms);
                AdjustHeroStats(next,2,2,fx);
                AppendAddMoveSyncEffectLocked(next,fx);
            }
        }
        if (Room.RoomTerms.Contains(60201))
        {
            var guards = LivingMonsters(1021).ToArray();
            foreach (var m in guards) RemoveBuffByIdLocked(m,6020102,fx);
            if (guards.Length > 0)
                PutHeroStatus(guards[Random.Shared.Next(guards.Length)],6020102,60201,1,1,fx,buff_source.Types.source.Terms);
        }
    }

    private async Task ResolveTermDefeatAsync(Player killer, Player m, List<HeroAttrEffect> fx)
    {
        if (m.Hero.HeroId == 1059 && killer?.Hero != null && !IsMonsterActor(killer) && _barrelRewards.Add(m.Id))
        {
            var build = GetRelicBuild(killer.Hero);
            var pool = AvailableRelics(killer.Hero, build).ToList();
            if (pool.Count != 0)
            {
                int id = pool[KeywordPickIndex(pool,build)].Id;
                await _sink.SendPushAsync(CmdIds.SelectRelicS2C, new SelectRelicS2C { PlayerId = killer.Id, RelicId = id });
                await GrantAndApplyRelicLockedAsync(killer,id);
            }
        }
        if (_penalties.Remove(m.Id,out var penalty) && GetPlayer(penalty.Player) is Player p)
        {
            AdjustHeroStats(p,penalty.Atk,penalty.Def,fx);
            RemoveBuffByIdLocked(p,penalty.Atk > 0 ? 6015202 : 6015203,fx);
            RemoveBuffByIdLocked(m,penalty.Atk > 0 ? 6015204 : 6015205,fx);
        }
        if (m.Hero.HeroId is 3006 or 3004 or 1027 && Room.RoomTerms.Contains(60108))
            foreach (var boss in LivingMonsters(3003,1026)) RemoveBuffByIdLocked(boss,6010602,fx);
    }

    private void AdvanceDragon(Player boss, int count, List<HeroAttrEffect> fx)
    {
        if (count <= 0 || !Room.RoomTerms.Contains(60106) || HasStatus(boss,6010603)) return;
        int total = Layers(boss,6010602) + count;
        if (total < 5) PutHeroStatus(boss,6010602,60106,total,0,fx,buff_source.Types.source.Terms);
        else
        {
            RemoveBuffByIdLocked(boss,6010602,fx);
            PutHeroStatus(boss,6010603,60106,1,0,fx,buff_source.Types.source.Terms);
            AdjustHeroStats(boss,4,0,fx);
        }
    }

    private async Task<bool> OfferDragonRewardAsync()
    {
        if (_dragonReward || Room.Round != 1 || !Room.RoomTerms.Contains(60106)) return false;
        _dragonReward = true;
        _missionRecipients.Clear();
        foreach (var p in Room.Players.Where(p => p.Hero != null))
        {
            if (!p.IsBot) { _missionRecipients.Enqueue(p.Id); continue; }
            int id = PickLibraryMissionRelicForTierLocked(p,1);
            if (id <= 0) continue;
            await _sink.SendPushAsync(CmdIds.SelectRelicS2C, new SelectRelicS2C { PlayerId = p.Id, RelicId = id });
            await GrantAndApplyRelicLockedAsync(p,id);
        }
        return await NextMissionRecipient(1);
    }

    private async Task RefereeSkillsAsync(Player referee)
    {
        if (_silenced.Contains(referee.Id)) return;
        var players = Room.Players.Where(p => p.Hero?.Hp > 0 && !p.Hero.NotSelect).ToArray();
        if (players.Length == 0) return;
        foreach (int term in new[] { 60151, 60152 })
        {
            if (!Room.RoomTerms.Contains(term) || Room.Round < _refereeNextRound.GetValueOrDefault(term)) continue;
            var fx = new List<HeroAttrEffect>();
            int skill = term == 60151 ? 106101 : 106102;
            if (term == 60151)
            {
                var p = players.MaxBy(p => Distance(referee,p));
                PutHeroStatus(p,6015102,term,1,0,fx,buff_source.Types.source.Terms);
                AppendAddMoveSyncEffectLocked(p,fx);
            }
            else
            {
                var candidates = LivingMonsters().Where(m => m.Id != referee.Id && m.Hero.HeroId != 1059 &&
                    m.Hero.MonsterType is not (Hero.Types.MonsterType.PveBoss or Hero.Types.MonsterType.Boss) &&
                    !_penalties.ContainsKey(m.Id)).ToArray();
                var targets = players.Where(p => !HasStatus(p,6015202) && !HasStatus(p,6015203) &&
                    (p.Hero.Attack > 0 || p.Hero.Defense > 0)).ToArray();
                if (candidates.Length == 0 || targets.Length == 0) continue;
                var m = candidates[Random.Shared.Next(candidates.Length)];
                var p = targets[Random.Shared.Next(targets.Length)];
                bool attack = p.Hero.Defense == 0 || p.Hero.Attack > 0 && Random.Shared.Next(2)==0;
                int atk = attack ? Math.Min(2,p.Hero.Attack) : 0;
                int def = attack ? 0 : Math.Min(2,p.Hero.Defense);
                _penalties[m.Id] = (p.Id,atk,def);
                AdjustHeroStats(p,-atk,-def,fx);
                AdjustHeroStats(m,atk,def,fx);
                PutHeroStatus(p,attack ? 6015202 : 6015203,term,1,0,fx,buff_source.Types.source.Terms);
                PutHeroStatus(m,attack ? 6015204 : 6015205,term,1,0,fx,buff_source.Types.source.Terms);
            }
            _refereeNextRound[term] = Room.Round + 3;
            var push = new UseEffectCardS2C { PlayerId = referee.Id, UseSkill = true, SkillId = skill };
            push.SkillCds[skill] = 3;
            await _sink.SendPushAsync(CmdIds.UseEffectCardS2C,push);
            await PushHeroAttrsLockedAsync(referee.Id,CauseOrigin.Types.source.Skill,skill,fx);
        }
    }
}
