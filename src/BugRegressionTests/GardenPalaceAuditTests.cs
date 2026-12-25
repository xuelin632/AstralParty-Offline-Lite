using OfflineServer.Data;
using OfflineServer.Game;
using party.model;
using party.protocol;

internal static partial class Program
{
    // In-memory checks against the crazy PvE table. No client or lobby is started.
    private static Player AuditMonster(Fixture f, int map, int hero, int tile = 2)
    {
        var room = f.Game.Room;
        room.MapId = map;
        room.MapDifficultyId = _configs.GetDefaultMapDifficultyId(map, 3);
        room.MapType = 4;
        room.Difficulty = 3;
        room.Monsters.Clear();
        var m = (Player)Invoke(f.Game, "CreateMonsterActor", hero, tile);
        room.Monsters.Add(m);
        return m;
    }

    private static async Task GardenPlumeAudit(bool defending)
    {
        using var f = new Fixture(12);
        var g = f.Game;
        var p = f.Player;
        var bird = AuditMonster(f, 82015, 1046);
        p.Hero.Hp = 6;
        var fx = new List<HeroAttrEffect>();
        await Call(g, "CastMapMonsterAsync", bird, 104601, new List<Player>{p}, fx, (Action<Player,int>)((_,_)=>{}));
        Require(Status(p,10460101)!=null && Buff(p,10460101)==0 && Status(bird,10460101)!=null && Buff(bird,10460101)==0, "No initial feather pair");
        await PlayChipCard(f,20002,p);
        int own=Buff(p,10460101), their=Buff(bird,10460101);
        int baseline=defending?p.Hero.Defense:p.Hero.Attack;
        await Call(g,"StartFightLockedAsync",defending?bird:p,defending?p:bird,false,true,0);
        var battle=f.Sink.Pushes.OfType<BattleS2C>().Last().Battle;
        int delta=(defending?battle.Defender.InitDef:battle.Attacker.InitAtk)-baseline;
        string report=$"map=82015 id=10460101 defending={defending} hp=6->{p.Hero.Hp} stacks={own}/{their} bonus={delta} expected=2";
        Console.WriteLine("OBS "+report);
        Require(p.Hero.Hp==8 && own==1 && their==0 && delta==2,report);
    }

    private static async Task GardenWarmthAudit()
    {
        using var f=new Fixture(12);
        var g=f.Game;
        var p=f.Player;
        var bird=AuditMonster(f,82015,1049);
        p.Hero.Hp=6;
        await Call(g,"CastMapMonsterAsync",bird,104901,new List<Player>{p},new List<HeroAttrEffect>(),(Action<Player,int>)((_,_)=>{}));
        Require(Buff(p,10490101)==2,"Expected two warmth layers before healing");
        int attack=p.Hero.Attack;
        await PlayChipCard(f,20002,p);
        int after=Buff(p,10490101), delta=p.Hero.Attack-attack;
        string report=$"map=82015 id=10490101 hp=6->{p.Hero.Hp} layers=2->{after} attackDelta={delta} expected=1/1";
        Console.WriteLine("OBS "+report);
        Require(p.Hero.Hp==8 && after==1 && delta==1, report);
    }

    private static async Task PalaceScaleAudit(int initialStacks)
    {
        using var f=new Fixture(12);
        var p=f.Player;
        var g=f.Game;
        var fish=AuditMonster(f,82013,1027);
        int attack=fish.Hero.Attack, defense=fish.Hero.Defense;
        Invoke(g,"ScaleUp",fish,initialStacks,new List<HeroAttrEffect>());
        Require(fish.Hero.Attack==attack+initialStacks && fish.Hero.Defense==defense+initialStacks,"Scale setup failed");
        Card(f,p,10011);
        await Call(g,"StartFightLockedAsync",p,fish,false,true,0);
        var battle=f.Sink.Pushes.OfType<BattleS2C>().Last().Battle;
        var card=p.Hero.Cards.Single(x=>x.CardId==10011);
        var cfg=_configs.Card.InfoDict[10011];
        Invoke(g,"ApplyBattleCardEffectLocked",p,fish,battle.Attacker,battle.Defender,true,card,cfg,cfg.Cost,new List<HeroAttrEffect>());
        int after=Buff(fish,10271101), atk=fish.Hero.Attack-attack, def=fish.Hero.Defense-defense;
        string report=$"map=82013 target=1027 item=10011 layers={initialStacks}->{after} persistentAtk={atk} persistentDef={def} expected={Math.Max(0,initialStacks-2)}";
        Console.WriteLine("OBS "+report);
        Require(after==Math.Max(0,initialStacks-2) && atk==after && def==after,report);
    }

    private static async Task MandarinTurnAudit(bool linked)
    {
        using var f=new Fixture(18);
        var g=f.Game;
        var m=AuditMonster(f,82015,1047,4);
        f.Player.Hero.NodeId=3;
        m.Hero.BackNodeId=3;
        if(linked)
            Invoke(g,"PutHeroStatus",f.Player,10470101,104701,1,3,new List<HeroAttrEffect>(),buff_source.Types.source.Skill);
        Get<Dictionary<long,int>>(g,"_monsterSkillCd")[m.Id]=2;
        Set(g,"_inMonsterPhase",true);
        Get<Queue<long>>(g,"_monsterTurnQueue").Enqueue(m.Id);
        await Call(g,"ExecuteNextMonsterTurnAsync");
        var path=f.Sink.Pushes.OfType<MoveS2C>().First(x=>x.PlayerId==m.Id).NodeIds;
        int first=path.First();
        string report=$"map=82015 target=1047 linked={linked} current=4 previous=3 player=3 actual={first} expected={(linked?3:5)}";
        Console.WriteLine("OBS "+report);
        Require(first==(linked?3:5),report);
    }
}
