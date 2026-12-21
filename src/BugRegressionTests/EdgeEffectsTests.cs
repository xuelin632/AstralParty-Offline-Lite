using OfflineServer.Game;
using OfflineServer.Protocol;
using party.model;
using party.protocol;

internal static partial class Program
{
    private static async Task CheckEdge(string scenario)
    {
        using var f = new Fixture(16);
        var g = f.Game;
        var p = f.Player;
        var h = p.Hero;
        var m = f.First;
        var n = f.Second;
        var ally = Actor(2, 102, 6, false);
        g.Room.Players.Add(ally);
        var fx = new List<HeroAttrEffect>();
        object Run(string method, params object[] args) => Invoke(g, method, args);
        void Give(int id) => h.Cards.Add((CardInfo)Run("CreateCardInfo", id));
        Task Skill() => g.HandleUseEffectCardAsync(100, new UseEffectCardC2S
        {
            UseSkill = true, SkillId = (int)Run("GetPlayerActiveSkillId", p), TargetIds = { m.Id }
        }, p.Id);
        int Speed(Player who) => (int)Run("GetEffectiveMoveBonusLocked", who);
        IEnumerable<HeroAttrEffect> Updates() => f.Sink.Pushes.OfType<UpdateHeroAttrS2C>().SelectMany(x => x.EffectDatas);
        h.UseCardMaxNum = (int)Run("GetPlayerUseCardMaxNum", p);

        switch (scenario)
        {
            case "NancyRemote":
            case "NancyUpgrade":
            case "NancyFinish":
            case "HiroFinish":
            {
                bool hiro = scenario == "HiroFinish";
                bool fatal = scenario.EndsWith("Finish");
                h.HeroId = hiro ? 307 : 120;
                m.Hero.NodeId = 4;
                m.Hero.CanCounter = false;
                n.Hero.NodeId = 15;
                if (hiro) Run("OnMonsterDamagedPlayerForHero307Locked", m, p, 1, fx);
                else if (scenario != "NancyRemote") h.PveHeroStrengthen = new PveHeroStrengthen { Level = 6, Talent = { 12001 } };
                if (fatal)
                {
                    await GiveChips(f, 50087);
                    m.Hero.Hp = hiro ? 5 : 2;
                }
                await Call(g, "StartCurrentPlayerTurnAsync");
                if (!hiro)
                    Require(h.Attack == 4 && h.Defense == 3 && h.Cards.Count == 1 &&
                        Status(p, scenario == "NancyRemote" ? 1201202 : 1201302) != null, "Firewall passive missing");
                await Skill();
                if (fatal)
                {
                    Require(m.Hero.Hp == 0 && ChipCount(f, "_playerKills") == 1, "Glove finisher missing");
                }
                else
                {
                    await Until(() => PendingCommand(g) == CmdIds.BattleUseCardC2S, "No remote battle");
                    long sn = Get<long>(Get<object>(g, "_pending"), "Sn");
                    await g.HandleBattleUseCardAsync(10, new BattleUseCardC2S { Info = new ActionInfo { Sn = sn }, CardUid = 0 }, p.Id);
                    await g.HandleBattleThrowDiceAsync(11, new BattleThrowDiceC2S { DevPoint = 2 }, p.Id);
                    await g.HandleBattleChoiceAsync(12, new BattleChoiceC2S { DevPoint = 1 }, m.Id);
                }
                await Until(() => PendingCommand(g) == CmdIds.ThrowDiceC2S, "Missing move after remote skill");
                Require(Get<object>(g, "_battle") == null && Get<int>(g, "_currentTurnIndex") == 0, "Stale fight or wrong turn");
                break;
            }
            case "HiroSword":
                h.HeroId = 307;
                await GiveChips(f, 50100);
                await Skill();
                Require(m.Hero.Hp == 4 && Updates().Count(x => x.PlayerId == m.Id && x.Hp?.RealChangeHp == -2) == 3, "Per-hit bonus missing");
                break;
            case "ShadowSword":
                h.HeroId = 111;
                await GiveChips(f, 50100);
                await Call(g, "PlaceLandTrapLockedAsync", m.Hero.NodeId, 11111, p.Id);
                await Call(g, "ResolveShadowStopLockedAsync", m);
                Require(m.Hero.Hp == 8, "Shadow lost attack bonus");
                break;
            case "BannerDeath":
                await GiveChips(f, 50102, 50074);
                await PlayChipCard(f, 20002, p);
                Require((int)Run("GetNewRelicAllDamageBonusLocked", p, m, false) == 1, "Banner not active");
                Run("DealEventDamageLocked", p, 10, fx);
                await Call(g, "EndCurrentTurnLockedAsync");
                Require(h.Hp == 0 && (int)Run("GetNewRelicAllDamageBonusLocked", p, m, false) == 0, "Banner survived turn end");
                break;
            case "IndependentCounters":
                await GiveChips(f, 50028, 50045, 50029);
                await PlayChipCard(f, 20002, p);
                await GiveChips(f, 50035);
                await PlayChipCard(f, 20002, p);
                Require(h.Gold == 0 && Status(p, 5002901)?.Progress == 2 && Status(p, 5003501)?.Progress == 1, "Shared progress");
                await PlayChipCard(f, 21012, m);
                Require(h.Gold == 3 && h.Cards.Count == 1, "Separate thresholds not paid");
                break;
            case "CardCap":
                await GiveChips(f, 50033, 50102);
                await PlayChipCard(f, 20002, p);
                Require(h.UseCardMaxNum == 4, "Temporary plays missing");
                await GiveChips(f, 50050);
                Require(h.UseCardMaxNum == 5 && (int)Run("GetPlayerUseCardMaxNum", p) == 2, "Temporary and permanent plays mixed");
                break;
            case "FriendStew":
                await GiveChips(f, 50041, 50034);
                await Call(g, "ProcessTurnStartBuffsLockedAsync", p);
                Require(ally.Hero.Hp == 10 && ally.Hero.CureNum == 3 && h.CureNum == 3, "Friendship skipped at full HP");
                break;
            case "Bombardment":
                h.HeroId = 122;
                Give(20002);
                await Skill();
                Require(m.Hero.Hp == 10 && n.Hero.Hp == 10, "Bombarded with one card");
                break;
            case "PrecisionStrike":
                // The marked target must survive both hits, including a random 4+ cost card.
                m.Hero.Hp = m.Hero.MaxHp = 30;
                h.HeroId = 122;
                h.PveHeroStrengthen = new PveHeroStrengthen { Level = 6, Talent = { 12201 } };
                await PlayChipCard(f, 21001, m);
                Require(h.Cards.Count == 1 && m.Hero.Hp == 24 - h.Cards[0].BattleCost && n.Hero.Hp == 10 - h.Cards[0].BattleCost &&
                    Status(n, 1221202) != null && Status(m, 1221202) != null, "Missing precision strike or splash");
                break;
            case "Abyss":
                h.HeroId = 129;
                n.Hero.NodeId = 5;
                await g.HandleUseEffectCardAsync(20, new UseEffectCardC2S { UseSkill = true, SkillId = 12902, TargetNodeIds = { 2 } }, p.Id);
                Require(m.Hero.Hp == 9 && n.Hero.Hp == 10 && Status(m, 1291202) != null && Status(m, 1290201) != null &&
                    Status(n, 1290201) == null, "Abyss radius or erosion wrong");
                await Call(g, "ProcessTurnStartBuffsLockedAsync", p);
                Require((bool)Run("HasAbyssAt", 2, 12912) && !(bool)Run("HasAbyssAt", 2, 12922), "Abyss and tentacles expired together");
                break;
            case "AbyssEnd":
                h.HeroId = 129;
                await PlayChipCard(f, 21012, m);
                Require(Status(m, 1291202)?.Progress == 1, "No erosion from laser");
                await Call(g, "EndCurrentTurnLockedAsync");
                Require(m.Hero.Hp == 5 && (bool)Run("HasAbyssAt", 1, 12912), "No end-turn tentacle");
                break;
            case "HannaPass":
            case "HannaTrap":
                h.HeroId = 305;
                h.Gold = 10;
                m.Hero.NodeId = 12;
                n.Hero.NodeId = 14;
                if (scenario == "HannaPass")
                {
                    ally.Hero.HeroId = 306;
                    ally.Hero.NodeId = 3;
                    await GiveChips(f, 50042, 50093);
                }
                else await Call(g, "PlaceLandTrapLockedAsync", 4, 2001, ally.Id);
                await g.HandleUseEffectCardAsync(20, new UseEffectCardC2S { UseSkill = true, SkillId = 30502 }, p.Id);
                await g.HandleThrowDiceAsync(11, new ThrowDiceC2S { DevPoint = scenario == "HannaPass" ? 4 : 1 }, p.Id);
                await ConfirmSingleExitMoveAsync(f);
                if (scenario == "HannaPass")
                    Require(h.NodeId == 7 && h.Gold == 10 && ally.Hero.Gold == 4 && Status(p, 3051201)?.Progress == 1 &&
                        Status(ally, 3061201)?.Progress == 1 && Speed(ally) == 2, "Pass and transfer failed");
                else Require(h.NodeId == 4 && ally.Hero.Gold == 0, "Triggered trap while floating");
                break;
            case "CandySpeed":
                Run("ApplyModification", ally, 3, 103301, fx);
                await PlayChipCard(f, 21015, ally);
                await Call(g, "EndCurrentTurnLockedAsync");
                await Call(g, "ProcessTurnStartBuffsLockedAsync", ally);
                Require(Speed(ally) == 2 && ally.Hero.Attack == 5, "Candy ended early");
                await Call(g, "ClearTurnTempBonusesLockedAsync", ally.Id);
                g.Room.Round++;
                await Call(g, "ProcessTurnStartBuffsLockedAsync", ally);
                Require(Speed(ally) == 0 && ally.Hero.Attack == 2, "Candy expiry out of sync");
                break;
            case "ReplayCard":
            case "BeyondCardLimit":
                bool extraSlot = scenario == "ReplayCard";
                if (extraSlot) await GiveChips(f, 50028);
                else Give(21012);
                await PlayChipCard(f, 21012, m);
                Require(m.Hero.Hp == 7 && ChipCount(f, "_turnCardUsedCount") == 1, "First card failed");
                await g.HandleUseEffectCardAsync(33, new UseEffectCardC2S { CardId = 21012, TargetIds = { m.Id } }, p.Id);
                Require(m.Hero.Hp == 7 && h.Cards.Count == (extraSlot ? 0 : 1) && ChipCount(f, "_turnCardUsedCount") == 1,
                    $"Second use damaged target or consumed resources, HP={m.Hero.Hp} hand={h.Cards.Count}");
                break;
            case "CandyInvalid":
                await GiveChips(f, 50064);
                h.SkillCds[10201] = 3;
                await PlayChipCard(f, 21015, ally);
                Require(h.Cards.Count == 1 && h.SkillCds[10201] == 3 && ChipCount(f, "_turnCardUsedCount") == 0, "Invalid candy consumed resources");
                break;
            case "PlantOverflow":
            case "PlantWrongSlot":
                g.Room.MapId = 82017;
                for (int i = 0; i < 8; ++i) Give(20002);
                await GiveChips(f, 50094, 50027);
                Give(21026);
                Require(((List<int>)Run("GetUsableEffectCardIds", h)).Contains(21026), "Build card missing from action list");
                var plant = new UseEffectCardC2S { CardId = 21026, TargetBuildingGuids = { 2 } };
                if (scenario == "PlantWrongSlot") plant.TargetNodeIds.Add(4);
                await g.HandleUseEffectCardAsync(20, plant, p.Id);
                if (scenario == "PlantWrongSlot")
                    Require(h.Cards.Count == 9 && h.Gold == 0 && !Updates().Any(x => x.BuildingChange != null), "Accepted mismatched slot");
                else
                {
                    Require(h.Gold == 3 && h.Cards.Count == 9 && h.CureNum == 1 && PendingCommand(g) == CmdIds.UseEffectCardC2S &&
                        g.Room.Buildings[2] == 30001 && Updates().Count(x => x.BuildingChange != null) == 1, $"Plant coins={h.Gold}, hand={h.Cards.Count}, cure={h.CureNum}, next={PendingCommand(g)}, build={g.Room.Buildings[2]}, updates={Updates().Count(x => x.BuildingChange != null)}");
                    await Call(g, "EndCurrentTurnLockedAsync");
                    Require(PendingCommand(g) == CmdIds.AbandonCardC2S, "Overflow left unresolved");
                }
                break;
            case "MoveProgress":
                await GiveChips(f, 50036, 50054, 50084);
                await Call(g, "OnPlayerMoveDiceRolledLockedAsync", p, 9);
                Require(Status(p, 5003601)?.Progress == 9 && Status(p, 5005401)?.Progress == 9 && Status(p, 5008401)?.Progress == 4, "Wrong move counters");
                break;
            case "EnergySpeed":
                await GiveChips(f, 50084);
                await Call(g, "OnPlayerMoveDiceRolledLockedAsync", p, 15);
                Require(Speed(p) == 1 && ChipCount(f, "_actorEnergyStacks") == 6 && Updates().Any(x => x.AddMove?.CurrAddMove == 1), "Speed not synced");
                break;
            default: throw new ArgumentException(scenario);
        }
    }
}
