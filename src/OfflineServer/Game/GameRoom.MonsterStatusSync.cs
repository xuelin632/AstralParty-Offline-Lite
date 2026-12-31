using party.model;
using party.protocol;

namespace OfflineServer.Game;

public sealed partial class GameRoom
{
    private void InitializeMonsterStatuses(Hero hero)
    {
        var skills = _configs.GetMonsterAttributeForDifficulty(hero.HeroId, Room.Difficulty)?.PvePassiveSkills;
        if (AcademyElection)
        {
            foreach (int term in Room.RoomTerms)
                if (term is 60006 or 60159) AttachAcademyTermBuff(hero, term, term * 100 + 1);
            if (Room.RoomTerms.Contains(60015) &&
                hero.MonsterType is Hero.Types.MonsterType.PveBoss or Hero.Types.MonsterType.Boss or Hero.Types.MonsterType.PveEliteMonster &&
                hero.HeroId is not (1023 or 1024 or 1059))
                AttachAcademyTermBuff(hero, 60015, 6001501);
        }
        if (AcademyElection && hero.HeroId == 1059)
        {
            hero.CanCounter = false;
            AttachAcademyTermBuff(hero, 60008, 20002);
            AttachAcademyTermBuff(hero, 60008, 6000802);
            return;
        }
        if (skills == null) return;
        foreach (int skill in skills)
        {
            int id = skill switch
            {
                103011 => 20004,
                101312 => 10131102,
                101313 => 10131103,
                101413 or 101711 => 20003,
                104011 => 20004,
                101311 => 10131101,
                102711 => 10271101,
                107111 or 107113 => 10711102,
                104611 => 10461101,
                104911 => 10491101,
                100111 or 100112 or 101812 or 101813 or 101911 or 101912 or 101913 or 107711 or 107712
                    or 102011 or 102111 or 102311 or 102411 when AcademyElection => skill * 100 + 1,
                101411 or 101414 or 101412 or 105511 or 104411 or 105811 or 107812 or 107211 or 107411 or 101811 or 106511 => skill * 100 + 1,
                _ => 0
            };
            if (id != 0 && !hero.Buffs.Values.Any(b => b.BuffId == id))
                AttachInitialMonsterBuffLocked(hero, id, skill);
            if (AcademyElection && skill == 100111 && !hero.Buffs.Values.Any(b => b.BuffId == 10701102))
                AttachInitialMonsterBuffLocked(hero, 10701102, skill);
            if (skill is 101313 or 101414 && IsWaterTrial) hero.IsLockHp = true;
        }
        if (hero.HeroId == 1059)
        {
            hero.CanCounter = false;
            AttachInitialMonsterBuffLocked(hero, 10591101, 105911);
        }
    }

    private void GrowForestMonster(Player m, int skill, List<HeroAttrEffect> fx)
    {
        AdjustHeroStats(m,1,0,fx);
        int id = skill * 100 + 1;
        PutHeroStatus(m,id,skill,Layers(m,id)+1,0,fx);
    }

    private static int AnalysisStats(int layers) =>
        layers >= 9 ? 4 : layers >= 6 ? 2 : layers >= 3 ? 1 : 0;

    private int MonsterSpeed(Player m) =>
        (m.Hero.HeroId is 1008 or 1031 || IsWaterTrial && m.Hero.HeroId == 1014 ||
            HasMonsterPassive(m,104011) || HasMonsterPassive(m,106111) ? 0 : GetTermMoveSpeedBonusLocked())
        + _electedSpeed.GetValueOrDefault(m.Id)
        + (_lowPhoenix.Contains(m.Id) ? 2 : 0)
        + ((HasStatus(m, 10430101) || (_swiftUntil.TryGetValue(m.Id, out int swiftUntil) && swiftUntil > Room.Round)) ? 2 : 0)
        + (_timedStats.TryGetValue((m.Id,104811), out var solitary) && solitary.Until > Room.Round ? 2 : 0)
        + ((m.Hero.HeroId is 1065 or 1066 || HasStatus(m, 6011301)) && _mindLost >= 9 ? 2 : 0);

    private void SyncMonsterSpeed(Player m, List<HeroAttrEffect> fx) =>
        fx.Add(new HeroAttrEffect { PlayerId = m.Id, AddMove = new HeroAddMoveChangeS2C
            { PlayerId = m.Id, CurrAddMove = MonsterSpeed(m) } });

    private void RefreshMonsterStatuses(List<HeroAttrEffect> fx)
    {
        foreach (var m in LivingMonsters())
        {
            // 指挥平台(1014)/合体舞狮(1055) 的受击层数正常在其自身行动前归零；
            // 若因时间怀表等冻结跳过怪物阶段，轮次切换时兜底把进度归零且保留图标不删。
            if (RoundHits(m) == 0)
            {
                if (Layers(m, 10141101) > 0) PutHeroStatus(m, 10141101, 101411, 0, 0, fx);
                if (Layers(m, 10551101) > 0) PutHeroStatus(m, 10551101, 105511, 0, 0, fx);
            }
        }
        foreach (var p in Room.Players)
            if (_timedStats.TryGetValue((p.Id,106401), out var row) && row.Until > Room.Round)
                PutHeroStatus(p,10640101,106401,1,row.Until-Room.Round,fx);
    }
}
