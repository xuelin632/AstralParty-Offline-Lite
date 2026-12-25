using OfflineServer.Game;
using party.model;
using party.protocol;

internal static partial class Program
{
    private static IEnumerable<(string Name, Func<Task> Run)> PanelTests()
    {
        foreach (var (id,attack,defense) in new[] {
            (50009,3,1), (50010,4,1), (50011,6,1), (50024,10,1), (50038,7,6), (50051,6,5),
            (50062,4,1), (50072,4,3), (50075,4,1), (50082,6,1), (50085,4,1), (50092,6,5), (50096,4,1)
        })
            yield return ("Panel stat "+id, () => CheckStat(id,attack,defense));
        foreach(var id in new[]{50004,50005,50006,50054,50068,50084,50090,50095,50097,50098})
            yield return ("Panel movement "+id, () => CheckMovement(id));
        foreach(var id in new[]{50028,50045,50050,50058,50101})
            yield return ("Panel plays "+id, () => CheckPlays(id));
        yield return ("Panel knives and half-HP transition", PanelKnives);
        yield return ("Panel energy threshold and deactivation", PanelCharge);
        yield return ("Panel crime cap and loss", PanelCrime);
        yield return ("Panel timer changes", PanelTimer);
        yield return ("Panel mind both directions", PanelMind);
        yield return ("Panel student gained and removed", PanelStudent);
        yield return ("Panel one layer consumed on challenge", PanelBranch);
        yield return ("Panel attack-only items", PanelStrike);
        yield return ("Panel modifier removed, permanent attack retained", PanelRemoval);
        yield return ("Panel concurrent bonuses and repeated sync", PanelStacking);
    }

    private static Task SendPanel(Fixture f,List<HeroAttrEffect> fx=null) =>
        Call(f.Game,"PushHeroAttrsLockedAsync", f.Player.Id, CauseOrigin.Types.source.Unknown, 0L,
            fx ?? new List<HeroAttrEffect>());

    private static (int A,int D,bool Block) PanelFight(Fixture f,bool attacking=true) =>
        ((int,int,bool))Invoke(f.Game,"ComputeRelicBattleStartBonusesLocked",
            attacking?f.Player:f.First,attacking?f.First:f.Player,false,new List<HeroAttrEffect>());

    private static HeroAttrEffect[] PanelMessages(Fixture f) => f.Sink.Pushes.OfType<UpdateHeroAttrS2C>()
        .SelectMany(x=>x.EffectDatas).Where(x=>x.PlayerId==f.Player.Id).ToArray();

    private static async Task CheckStat(int id,int attack,int defense)
    {
        using var f=F(102);
        var p=f.Player;var h=p.Hero;
        switch(id)
        {
            case 50024:case 50082:h.Hp=5;break;
            case 50038:Seed(f,10091202,1);Seed(f,10081102,1);break;
            case 50051:Seed(f,2101001,1);break;
            case 50062:Seed(f,10009,5);break;
            case 50085:Invoke(f.Game,"AddEnergyStacksLocked",p,8,new List<HeroAttrEffect>());break;
            case 50092:Invoke(f.Game,"AddCrimeStacksLocked",p,6,new List<HeroAttrEffect>());break;
        }
        await GiveChips(f,id);
        if (id==50096)
        {
            var fx=new List<HeroAttrEffect>();
            Invoke(f.Game,"OnRelicTurnStartLocked",p,fx);
            if(fx.Count>0) await SendPanel(f,fx);
        }
        var msgs=PanelMessages(f);
        int atk=h.Attack,def=h.Defense;
        int shownA=msgs.LastOrDefault(x=>x.Atk!=null)?.Atk.CurrAtk??2;
        int shownD=msgs.LastOrDefault(x=>x.Def!=null)?.Def.CurrDef??1;
        var a=PanelFight(f); int finalAtk=h.Attack+a.A;
        int finalDef=id==50096?def:PanelFight(f,false).D+h.Defense;
        Console.WriteLine($"PANEL {id} atk={atk} def={def} shown={shownA}/{shownD} fight={finalAtk}/{finalDef}");
        Require((atk,def)==(attack,defense) && (shownA,shownD)==(attack,defense),"panel or outgoing message");
        Require(finalAtk==attack && finalDef==defense,"battle repeated or lost bonus");
        if(id==50024)Require(a.Block,"adrenaline lost counter protection");
    }

    private static async Task CheckMovement(int id)
    {
        using var f=F(102);
        if(id==50068)Seed(f,10470101,1);
        if(id==50084)Invoke(f.Game,"AddEnergyStacksLocked",f.Player,6,new List<HeroAttrEffect>());
        if(id==50095)Get<HashSet<int>>(f.Game,"_plantedLandNodeIds").UnionWith(new[]{1,2,3,4});
        await GiveChips(f,id);
        var last=PanelMessages(f).LastOrDefault(e=>e.AddMove!=null)?.AddMove;
        int shown=last==null?-99:last.CurrAddMove-last.CurrDecMove;
        int real=Move(f);
        Console.WriteLine($"PANEL {id} move={real} shown={shown}");
        int expected=id switch{50004 or 50084 or 50097=>1,50006=>4,_=>2};
        Require(shown==real && real==expected,"movement display");
    }

    private static async Task CheckPlays(int id)
    {
        using var f=F(102);
        f.Player.Hero.UseCardMaxNum=4;
        Get<Dictionary<long,int>>(f.Game,"_turnCardUsedCount")[1]=1;
        await GiveChips(f,id);
        var last=PanelMessages(f).Last(e=>e.UseCardNum!=null).UseCardNum;
        Console.WriteLine($"PANEL {id} max={last.UseCardMaxNum} shown={last.UseCardNum}");
        Require(last.UseCardNum==4 && last.UseCardMaxNum==5 && f.Player.Hero.UseCardMaxNum==5,"remaining plays");
    }

    private static async Task PanelKnives()
    {
        using var f=F(102);
        await GiveChips(f,50010,50011,50024,50082);
        var h=f.Player.Hero;
        h.CureNum=3;
        foreach(var hp in new[]{10,9,5,1,0,10,10})
        {
            h.Hp=hp;
            await SendPanel(f);
            int expected=hp==10?8:hp>0 && hp<=5?14:2;
            Require(h.Attack==expected,"threshold "+hp);
            if(hp>0)Require(PanelFight(f).A==(hp==10 ? 6 : 0) && h.Attack==expected,"knives require full HP, flat bonus only once");
        }
    }

    private static async Task PanelCharge()
    {
        using var f=F(102);await GiveChips(f,50085,50084);
        int last=0;
        foreach(int target in new[]{5,6,7,8,9,7,4})
        {
            var fx=new List<HeroAttrEffect>();
            Invoke(f.Game,"AddEnergyStacksLocked",f.Player,target-last,fx);
            last=target;
            Require(f.Player.Hero.Attack==(target>7?4:2) && Move(f)==(target>5?1:0),"energy "+target);
        }
    }

    private static async Task PanelCrime()
    {
        using var f=F(102);await GiveChips(f,50092);
        foreach(int delta in new[]{2,3,5,-7,-5})
        {
            int n=(int)Invoke(f.Game,"AddCrimeStacksLocked",f.Player,delta,new List<HeroAttrEffect>());
            int v=Math.Min(n,4);
            Require(f.Player.Hero.Attack==2+v && f.Player.Hero.Defense==1+v,"crime "+n);
        }
    }

    private static async Task PanelTimer()
    {
        using var f=F(102);await GiveChips(f,50062);
        Seed(f,10009,5);
        foreach(int n in new[]{5,4,3,2,1,0})
        {
            Status(f.Player,10009).Progress=n;
            await SendPanel(f);
            Require(f.Player.Hero.Attack==2+n/2,"modification "+n);
        }
    }

    private static async Task PanelMind()
    {
        using var f=F(102);await GiveChips(f,50072,50075);
        int n=3;
        foreach(int d in new[]{-1,1,1,-1})
        {
            Invoke(f.Game,"ChangeMindStacksLocked",f.Player,d,new List<HeroAttrEffect>());n+=d;
            Require(f.Player.Hero.Attack==(n>=3?6:2) && f.Player.Hero.Defense==(n>=3?3:1) &&
                B(f.Player).Contains(5007501)==(n<=3) && B(f.Player).Contains(5007502)==(n<=3) && B(f.Player).Contains(5007503)==(n>=3) &&
                DirectDamage(f,4)==(n<=3?3:4),"mind "+n);
        }
    }

    private static async Task PanelStudent()
    {
        using var f=F(102);await GiveChips(f,50051);
        Seed(f,2101001,1);await SendPanel(f);
        Require(f.Player.Hero.Defense==5,"student gained");
        Invoke(f.Game,"RemoveBuffByIdLocked",f.Player,2101001,new List<HeroAttrEffect>());
        await SendPanel(f);
        Require(f.Player.Hero.Defense==1 && f.Player.Hero.Attack==6,"student cleared");
    }

    private static async Task PanelBranch()
    {
        using var f=F(102);await GiveChips(f,50096);
        for(int i=0;i<2;i++)Invoke(f.Game,"OnRelicTurnStartLocked",f.Player,new List<HeroAttrEffect>());
        Require(f.Player.Hero.Attack==6 && Buff(f.Player,5009602)==2,"branch growth");
        PanelFight(f,false);
        Require(f.Player.Hero.Attack==6 && Buff(f.Player,5009602)==2,"branch preserved during challenge");
        Invoke(f.Game,"TryConsumePerfectBranchAfterChallengedLocked",f.Player,false,new List<HeroAttrEffect>());
        Require(f.Player.Hero.Attack==4 && Buff(f.Player,5009602)==1,"branch consumed");
        Invoke(f.Game,"TryConsumePerfectBranchAfterChallengedLocked",f.Player,true,new List<HeroAttrEffect>());
        Require(f.Player.Hero.Attack==4 && Buff(f.Player,5009602)==1,"branch must not drop on counterattack");
        Invoke(f.Game,"TryConsumePerfectBranchAfterChallengedLocked",f.Player,false,new List<HeroAttrEffect>());
        Require(f.Player.Hero.Attack==2 && !B(f.Player).Contains(5009602),"last stack");
    }

    private static async Task PanelStrike()
    {
        using var f=F(102);await GiveChips(f,50013,50044);
        Invoke(f.Game,"AddSalaryStacksLocked",f.Player,8,new List<HeroAttrEffect>());
        f.First.Hero.MarkNum=1;
        int before=f.Player.Hero.Attack;
        var start=PanelFight(f);
        Require(before==2 && f.Player.Hero.Attack==before && start.A==6,"attack-specific bonus leaked");
    }

    private static async Task PanelRemoval()
    {
        using var f=F(102);await GiveChips(f,50010,50003);
        Require(f.Player.Hero.Attack==9,"combined bonus");
        f.Player.Hero.SelectRelics[50010]=false;await SendPanel(f);
        Require(f.Player.Hero.Attack==7,"permanent bonus lost");
    }

    private static async Task PanelStacking()
    {
        using var f=F(102);
        await GiveChips(f,50009,50008,50011,50003);
        int hp=f.Player.Hero.Hp;
        Require(f.Player.Hero.Attack==14,"3 extra from HP plus 4 full plus 5");
        for(int i=0;i<4;i++)await SendPanel(f);
        Require(f.Player.Hero.Attack==14 && f.Player.Hero.Hp==hp,"repeated refresh");
        f.Player.Hero.Hp--;
        await SendPanel(f);
        Require(f.Player.Hero.Attack==10,"only full HP attack rolled back");
    }
}
