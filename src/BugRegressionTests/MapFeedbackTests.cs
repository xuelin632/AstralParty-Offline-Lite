// Additional in-memory observations for Offline Lite's BugRegressionTests.
// No Steam account, real save, network session or replay file is needed.
using OfflineServer.Data;
using OfflineServer.Game;
using OfflineServer.Protocol;
using party.model;
using party.protocol;

internal static partial class Program
{
    private static async Task FourSeatCheck(string test)
    {
        using var f = new Fixture();
        var g = f.Game;
        var r = g.Room;
        var p = f.Player;
        void Init(int map)
        {
            r.MapId = map;
            r.MapDifficultyId = map == 82012 ? 8201202 : map;
            r.Difficulty = 3;
            var board = new BoardMap(_configs.GetMapTopology(map));
            Set(g, "_board", board);
            p.Hero.NodeId = board.BornNodes.First().Id;
            Invoke(g, "InitPveMissionsAndMonstersLocked");
        }
        void Hit(Player t, int v, List<HeroAttrEffect> fx = null)
            => Invoke(g, "DealEventDamageLocked", t, v, fx ?? new List<HeroAttrEffect>());
        void Log(bool ok, string actual)
        {
            Console.WriteLine($"OBS {test} {actual}");
            Require(ok, actual);
        }
        Player Mob(int k) => r.Monsters.First(m => m.Hero.HeroId == k);
        int Alive(int k) => r.Monsters.Count(m => m.Hero.HeroId == k && m.Hero.Hp > 0);
        Task Go(int n) => Call(g, "AdvancePveProgressLockedAsync", n);
        if (test == "FixedDice")
        {
            p.IsBot = true;
            var pinned = Get<Dictionary<long,int>>(g, "_turnFixedDice");
            var twice = Get<Dictionary<long,bool>>(g, "_turnDoubleDice");
            pinned[p.Id] = 3; twice[p.Id] = true;
            Task job = (Task)Invoke(g, "ExecuteBotTurnAsync", p.Id);
            await Until(() => f.Sink.Pushes.OfType<ThrowDiceS2C>().Any(), "Missing bot dice");
            var msg = f.Sink.Pushes.OfType<ThrowDiceS2C>().First();
            bool used = !pinned.ContainsKey(p.Id);
            Log(msg.IsControlMovePoint && msg.Vals.Count == 1 && msg.Vals[0] == 3 && used && twice.ContainsKey(p.Id),
                $"faces={msg.Vals.Count} controlled={msg.IsControlMovePoint} fixedConsumed={used} doubleKept={twice.ContainsKey(p.Id)}");
            return;
        }
        if (test == "NineCap")
        {
            Init(82010);
            var effects = new List<HeroAttrEffect>();
            p.Hero.UseCardMaxNum = 2;
            Invoke(g, "GrantExtraCardPlayThisTurnLocked", p, 8, effects);
            Log(p.Hero.UseCardMaxNum == 9 && effects.Last().UseCardNum.UseCardMaxNum == 9, $"max={p.Hero.UseCardMaxNum}");
            return;
        }
        if (test == "NineCapAllPaths")
        {
            // 验证所有路径（GetPlayerUseCardMaxNum / 筹码获取 / 小町主动 / 非合作图临时加出牌）全部严格封顶 9
            Init(82010);
            var fx = new List<HeroAttrEffect>();
            p.Hero.UseCardMaxNum = 9;
            // 1) 筹码 50101（NewRelics）与 50050（RelicsAndBuffs）获得时不得突破 9
            await Call(g, "GrantAndApplyRelicLockedAsync", p, 50101);
            await Call(g, "GrantAndApplyRelicLockedAsync", p, 50050);
            int afterRelics = p.Hero.UseCardMaxNum;
            // 2) 多筹码叠满基础上限时 GetPlayerUseCardMaxNum 仍封顶 9
            foreach (int rid in new[] { 50028, 50031, 50040, 50050, 50068, 50076, 50087, 50101, 50102 })
                p.Hero.SelectRelics[rid] = true;
            int calcMax = (int)Invoke(g, "GetPlayerUseCardMaxNum", p);
            // 3) 小町(104) 主动技能不得突破 9
            p.Hero.HeroId = 104;
            p.Hero.UseCardMaxNum = 9;
            await Call(g, "ResolveActiveSkillLockedAsync", p, new UseEffectCardC2S { UseSkill = true, SkillId = 10402 }, 0L);
            int afterKomachi = p.Hero.UseCardMaxNum;
            // 4) 非合作模式（如标准 PVP）GrantExtraCardPlayThisTurnLocked 同样封顶 9
            r.MapType = 1;
            r.MapId = 81003;
            p.Hero.UseCardMaxNum = 7;
            Invoke(g, "GrantExtraCardPlayThisTurnLocked", p, 5, fx);
            int afterPvpExtra = p.Hero.UseCardMaxNum;
            Log(afterRelics == 9 && calcMax <= 9 && afterKomachi == 9 && afterPvpExtra == 9,
                $"afterRelics={afterRelics} calcMax={calcMax} afterKomachi={afterKomachi} afterPvpExtra={afterPvpExtra}");
            return;
        }
        if (test == "WaterPlatformFixedMove")
        {
            Init(82010);
            await Go(2);
            var pad = r.Monsters.First(m => m.Hero.HeroId == 1014);
            var moveBonus = Get<Dictionary<long, int>>(g, "_turnMoveBonus");
            var swift = Get<Dictionary<long, int>>(g, "_swiftUntil");
            var lowPhx = Get<HashSet<long>>(g, "_lowPhoenix");
            var queue = Get<Queue<long>>(g, "_monsterTurnQueue");
            // 1) 同时施加正加速（+5 与 swift / lowPhoenix）仍固定走 3 格
            moveBonus[pad.Id] = 5;
            swift[pad.Id] = r.Round;
            lowPhx.Add(pad.Id);
            Set(g, "_inMonsterPhase", true);
            queue.Clear();
            queue.Enqueue(pad.Id);
            await Call(g, "ExecuteNextMonsterTurnAsync");
            var diceBuffed = f.Sink.Pushes.OfType<ThrowDiceS2C>().Last(d => d.PlayerId == pad.Id);
            var moveBuffed = f.Sink.Pushes.OfType<MoveS2C>().Last(m => m.PlayerId == pad.Id);
            // 2) 同时施加负减速（-4 与深渊减速）仍固定走 3 格
            moveBonus[pad.Id] = -4;
            swift.Remove(pad.Id);
            lowPhx.Remove(pad.Id);
            pad.Hero.Buffs[99001] = new Buff { BuffId = 1290101, KeepRound = 1, Progress = 1 };
            int countBeforeSlow = f.Sink.Pushes.OfType<ThrowDiceS2C>().Count(d => d.PlayerId == pad.Id);
            Set(g, "_inMonsterPhase", true);
            queue.Clear();
            queue.Enqueue(pad.Id);
            await Call(g, "ExecuteNextMonsterTurnAsync");
            var diceSlowed = f.Sink.Pushes.OfType<ThrowDiceS2C>().Where(d => d.PlayerId == pad.Id).Skip(countBeforeSlow).Last();
            var moveSlowed = f.Sink.Pushes.OfType<MoveS2C>().Last(m => m.PlayerId == pad.Id);
            Log(diceBuffed.MovePoint == 3 && diceBuffed.Vals.Count == 1 && diceBuffed.Vals[0] is >= 1 and <= 10 && moveBuffed.NodeIds.Count == 3
                && diceSlowed.MovePoint == 3 && diceSlowed.Vals.Count == 1 && diceSlowed.Vals[0] is >= 1 and <= 10 && moveSlowed.NodeIds.Count == 3,
                $"buffed={diceBuffed.MovePoint}/{moveBuffed.NodeIds.Count}(raw={string.Join(",", diceBuffed.Vals)}) slowed={diceSlowed.MovePoint}/{moveSlowed.NodeIds.Count}(raw={string.Join(",", diceSlowed.Vals)})");
            return;
        }
        if (test.StartsWith("Clock"))
        {
            int m = int.Parse(test.Substring(5));
            Init(m);
            int limit = Get<int>(g, "_pveProgressLimit");
            r.GameProgress = r.GameMaxProgress = limit - 1;
            await Go(1);
            if (r.State == Room.Types.State.Running) await Call(g, "CheckVictoryLockedAsync");
            int count = f.Sink.Pushes.OfType<GameFinishS2C>().Count(s => s.Winer == 0);
            Log(r.State == Room.Types.State.Finish && count == 1, $"at={r.GameProgress}/{limit} state={r.State} lossMessages={count}");
            return;
        }
        if (test.StartsWith("Down"))
        {
            Init(int.Parse(test.Substring(4)));
            r.Players.Add(Actor(2,112,p.Hero.NodeId,false));
            int prev = r.GameProgress;
            p.Hero.Hp = 0;
            Invoke(g,"HandleHeroKilledLocked",null,p,new List<HeroAttrEffect>());
            await Call(g,"FlushLibrary82016PendingDeathProgressLockedAsync");
            await Call(g,"CheckVictoryLockedAsync");
            await Call(g,"FlushLibrary82016PendingDeathProgressLockedAsync");
            Log(r.GameProgress == prev+1, $"before={prev} afterTwoFlushes={r.GameProgress}");
            return;
        }
        if(test=="WaterImmune")
        {
            Init(82010); await Go(2);
            var pad=Mob(1014);var lion=Mob(1013);
            Get<Dictionary<long,int>>(g,"_turnDamageShield")[pad.Id]=10;
            int a=pad.Hero.Hp;
            Hit(pad,2); Hit(lion,2); Hit(pad,2);
            Log(a-pad.Hero.Hp==4 && lion.Hero.Hp==pad.Hero.Hp,$"lost={a-pad.Hero.Hp} pairSame={lion.Hero.Hp==pad.Hero.Hp}");
            return;
        }
        if(test=="WaterFinish")
        {
            Init(82010); await Go(2);
            var pad=Mob(1014); var lion=Mob(1013);
            Hit(pad,pad.Hero.Hp+5);
            await Call(g,"OnMonsterKilledInPveLockedAsync",p,pad);
            await Call(g,"CheckVictoryLockedAsync");
            int wins=f.Sink.Pushes.OfType<GameFinishS2C>().Count(x=>x.Winer>0);
            Log(lion.Hero.Hp==0 && pad.Hero.Hp==0 && wins==1,$"lionHp={lion.Hero.Hp} padHp={pad.Hero.Hp} wins={wins}");
            return;
        }
        if(test=="WaterResume")
        {
            Init(82010);await Go(2);
            var pad=Mob(1014);
            foreach(var m in r.Monsters.Where(m=>m.Hero.HeroId==1016).Take(2))m.Hero.Hp=0;
            for(int i=0;i<2;i++)await Call(g,"TryCastMonsterActiveSkillLockedAsync",pad);
            int a=Alive(1016);r.Round++;
            await Call(g,"TryCastMonsterActiveSkillLockedAsync",pad);
            Log(a==2 && Alive(1016)==3,$"afterTwoCalls={a} nextRound={Alive(1016)}");
            return;
        }
        if(test=="WaterLionHit" || test=="WaterLionReply" || test=="WaterMiss")
        {
            Init(82010); await Go(2);
            var lion=Mob(1013);
            int attack=lion.Hero.Attack;
            await Call(g,"StartFightLockedAsync",lion,p,test=="WaterLionReply",false,-1);
            object battle=Get<object>(g,"_battle");
            Set(battle,"PendingDamage",test=="WaterMiss"?0:test=="WaterLionHit"?1:3);
            Set(battle,"PendingNeedFightBack",false);
            await Call(g,"FinalizeSingleStrikeAndNextAsync");
            int damage=f.Sink.Pushes.OfType<UpdateHeroAttrS2C>().SelectMany(q=>q.EffectDatas)
                .Where(x=>x.PlayerId==p.Id && x.Hp!=null && x.Hp.RealChangeHp<0).Sum(x=>-x.Hp.RealChangeHp);
            Require(damage==(test=="WaterMiss"?0:test=="WaterLionHit"?1:3),"Strike observation failed");
            Log(lion.Hero.Attack-attack==(damage>0?2:0),$"hit={damage} attackDelta={lion.Hero.Attack-attack}");
            return;
        }
        if(test=="WaterFire")
        {
            Init(82010);await Go(2);
            var lion=Mob(1013);
            int a=lion.Hero.Attack, b=lion.Hero.Defense;
            var fx=new List<HeroAttrEffect>();
            Invoke(g,"PutHeroStatus",lion,10131101,101311,4,0,fx,buff_source.Types.source.Skill);
            Invoke(g,"PutHeroStatus",lion,10150101,101501,2,0,fx,buff_source.Types.source.Skill);
            lion.Hero.Attack+=6;lion.Hero.Defense+=2;
            p.Hero.Cards.Add((CardInfo)Invoke(g,"CreateCardInfo",21009));
            await Call(g,"ResolveEffectCardLockedAsync",p,new UseEffectCardC2S{CardId=21009,TargetIds={lion.Id}},false,false);
            Log(!lion.Hero.CanCounter && Status(lion,10131101)==null && Status(lion,10150101)==null && lion.Hero.Attack==a && lion.Hero.Defense==b,
                $"excessAttack={lion.Hero.Attack-a} excessDef={lion.Hero.Defense-b} canReply={lion.Hero.CanCounter}");
            return;
        }
        if (test=="ProtectedDown")
        {
            Init(82010);
            r.Players.Add(Actor(2,112,p.Hero.NodeId,false));
            int prev=r.GameProgress;
            p.Hero.SelectRelics[50063]=true;p.Hero.Hp=0;
            Invoke(g,"HandleHeroKilledLocked",null,p,new List<HeroAttrEffect>());
            await Call(g,"FlushLibrary82016PendingDeathProgressLockedAsync");
            await Call(g,"CheckVictoryLockedAsync");
            Log(prev==r.GameProgress,$"before={prev} after={r.GameProgress}");
            return;
        }
        if(test=="AlleyEnd")
        {
            Init(82014);r.Players.Add(Actor(2,112,p.Hero.NodeId,false));
            int prev=r.GameProgress;
            Invoke(g,"ApplyModification",p,1,103301,new List<HeroAttrEffect>());
            await Call(g,"EndCurrentTurnLockedAsync");
            await Call(g,"CheckVictoryLockedAsync");
            Log(p.Hero.Hp==0 && r.GameProgress==prev+1,$"hp={p.Hero.Hp} delta={r.GameProgress-prev}");
            return;
        }
        if(test=="KingHigh" || test=="KingLow")
        {
            Init(82017);await Go(2);
            var king=Mob(1071); bool low=test=="KingLow";
            king.Hero.Hp=low?king.Hero.MaxHp/2:king.Hero.MaxHp;
            await Call(g,"StartFightLockedAsync",p,king,false,true,-1);
            var battle=Get<object>(g,"_battle");
            Get<Battle>(battle,"Proto").Attacker.Atk=2;
            await Call(g,"ExecuteBattleDefendChoiceAsync",0L,king.Id,false,1);
            bool response=Get<bool>(battle,"PendingNeedFightBack");
            Log(response==low,$"counterExpected={low} actual={response}");
            return;
        }
        if(test=="ReplyChoice")
        {
            Init(82010);await Go(2);
            var lion=Mob(1013);
            p.IsBot=true;p.Hero.HeroId=130;
            p.Hero.Cards.Clear();
            p.Hero.Cards.Add((CardInfo)Invoke(g,"CreateCardInfo",10008));
            await Call(g,"StartFightLockedAsync",p,lion,true,false,-1);
            var battle=Get<object>(g,"_battle");
            long id=Get<Battle>(battle,"Proto").BattleId;
            await Call(g,"ExecuteBotBattleUseCardsAsync",id,p.Id,true);
            bool used=f.Sink.Pushes.OfType<BattleUseCardS2C>().Any(t=>t.CardId==10008);
            Log(!used,$"usedShadowOnCounter={used}");
            return;
        }


        if (test.StartsWith("Water"))
        {
            Init(82010); await Go(2);
            var lion = Mob(1013); var pad = Mob(1014);
            int start = pad.Hero.Hp, lionStart = lion.Hero.Hp;
            if (test == "WaterLink")
            {
                Hit(lion,3);
                Log(pad.Hero.Hp == start-3 && lion.Hero.Hp==lionStart-3, $"lionLost={lionStart-lion.Hero.Hp} platformLost={start-pad.Hero.Hp}");
            }
            if (test == "WaterLinkFrames")
            {
                var fx=new List<HeroAttrEffect>();
                Hit(lion,3,fx);
                await Call(g,"PushHeroAttrsLockedAsync",p.Id,CauseOrigin.Types.source.Unknown,0L,fx);
                var diff=f.Sink.Pushes.OfType<UpdateHeroAttrS2C>().SelectMany(x=>x.EffectDatas)
                    .Where(x=>x.Hp!=null && x.Hp.RealChangeHp==-3).Select(x=>x.PlayerId).ToList();
                Log(diff.Contains(lion.Id) && diff.Contains(pad.Id), $"primary={diff.Contains(lion.Id)} mirrored={diff.Contains(pad.Id)}");
            }
            if (test == "WaterStacks")
            {
                Hit(pad,2); int hp=pad.Hero.Hp;
                Hit(pad,2); int a=hp-pad.Hero.Hp;
                hp=lion.Hero.Hp; Hit(lion,2); int b=hp-lion.Hero.Hp;
                r.Round++; hp=pad.Hero.Hp; Hit(pad,2); int c=hp-pad.Hero.Hp;
                Log(a==3 && b==2 && c==2,$"secondPlatform={a} lion={b} nextRoundPlatform={c}");
            }
            if (test == "WaterLion")
            {
                Hit(lion,2); Hit(lion,2);
                Log(lionStart-lion.Hero.Hp==4,$"lionLost={lionStart-lion.Hero.Hp}");
            }
            if (test == "WaterFrog")
            {
                Require(Alive(1016)==3,"expected three opening frogs");
                Get<Dictionary<long,int>>(g,"_monsterSkillCd")[pad.Id]=0;
                await Call(g,"TryCastMonsterActiveSkillLockedAsync",pad);
                int mid=Alive(1016);
                await Call(g,"RunWaveEventLockedAsync",32037);
                Log(mid==3 && Alive(1016)>mid,$"afterSkill={mid} afterEvent={Alive(1016)}");
            }
            if (test == "WaterRefill")
            {
                Mob(1016).Hero.Hp=0;
                await Call(g,"TryCastMonsterActiveSkillLockedAsync",pad);
                Log(Alive(1016)==3,$"twoAliveFirstAction={Alive(1016)}");
            }
            if(test=="WaterNoDuel")
            {
                bool skip=(bool)Invoke(g,"SkipBranchEncounter",pad);
                Log(skip,$"platformExcludedFromContact={skip}");
            }
            return;
        }
        if (test == "DinoRange" || test == "DinoAttack")
        {
            Init(82017);
            var d=Mob(1072);var b=Get<BoardMap>(g,"_board");
            p.Hero.NodeId = b.Nodes.Keys.First(i=>b.GetDistance(i,d.Hero.NodeId)==2);
            var far=Actor(2,112,b.Nodes.Keys.First(i=>b.GetDistance(i,d.Hero.NodeId)==3),false);
            r.Players.Add(far);
            Get<Dictionary<long,int>>(g,"_monsterSkillCd")[d.Id]=0;
            int a=d.Hero.Attack;
            await Call(g,"TryCastMonsterActiveSkillLockedAsync",d);
            if(test=="DinoRange")Log(p.Hero.Hp==8 && far.Hero.Hp==10,$"hpAt2={p.Hero.Hp} hpAt3={far.Hero.Hp}");
            else Log(d.Hero.Attack==a+1,$"attackDelta={d.Hero.Attack-a}");
            return;
        }
        if(test=="Jelly")
        {
            Init(82012);var m=Mob(1020);int prev=m.Hero.Defense;
            Hit(m,1);
            Log(m.Hero.Defense==Math.Max(0,prev-2),$"before={prev} after={m.Hero.Defense}");
            return;
        }
        if(test=="ReportThird")
        {
            Init(82012);var w=Mob(1020);w.Hero.Hp=0;
            await Call(g,"OnMonsterKilledInPveLockedAsync",p,w);
            await Call(g,"OfferRoundMissionRewardsLockedAsync");
            Require(p.Hero.Cards.Count(c => c.CardId == 21010) == 1, "missing safety route reward");
            var boss=Mob(1018);var target=Actor(2,112,p.Hero.NodeId,false);
            r.Players.Add(target);
            int guards=Alive(1021),atk=boss.Hero.Attack;
            p.Hero.UseCardMaxNum=6;
            for(int turn=0;turn<3;turn++)
            {
                if(!p.Hero.Cards.Any(c=>c.CardId==21010))p.Hero.Cards.Add((CardInfo)Invoke(g,"CreateCardInfo",21010));
                await Call(g,"ResolveEffectCardLockedAsync",p,new UseEffectCardC2S{CardId=21010,TargetIds={target.Id}},false,false);
                if(turn==1)Require(Alive(1021)==guards && boss.Hero.Attack==atk,"early fury");
            }
            Require(target.Hero.Hp==7,"three report hits did not execute");
            Log(Alive(1021)==guards+1 && boss.Hero.Attack==atk+1,$"targetHp={target.Hero.Hp} guardDelta={Alive(1021)-guards} attackDelta={boss.Hero.Attack-atk}");
            return;
        }
        if(test=="ReportHeld")
        {
            Init(82012);p.Hero.HeroId=112;
            int skill=(int)Invoke(g,"GetPlayerActiveSkillId",p);p.Hero.SkillCds[skill]=2;
            p.Hero.Cards.Clear();p.Hero.Cards.Add((CardInfo)Invoke(g,"CreateCardInfo",21010));
            await Call(g,"ResolveEndOfTurnCurseCardsLockedAsync",p);
            Log(p.Hero.Hp==9 && p.Hero.SkillCds[skill]==1 && p.Hero.CureNum==1,$"hp={p.Hero.Hp} cd={p.Hero.SkillCds[skill]} cure={p.Hero.CureNum}");
            return;
        }
        if (test=="AlleyTick")
        {
            Init(82014);
            var fx=new List<HeroAttrEffect>();
            Invoke(g,"ApplyModification",p,3,103301,fx);
            int n=Status(p,10009)?.Progress??0;
            Invoke(g,"TickChipStatuses",p,fx);
            int start=Status(p,10009)?.Progress??0;
            await Call(g,"EndCurrentTurnLockedAsync");
            int end=Status(p,10009)?.Progress??0;
            Log(n==3 && start==3 && end==2,$"initial={n} afterStart={start} afterEnd={end}");
            return;
        }
        throw new ArgumentException(test);
    }
}
