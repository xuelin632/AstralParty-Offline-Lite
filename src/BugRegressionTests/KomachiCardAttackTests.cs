// Adapted from @YouBaoWW’s cooperative mode regression cases.
using party.model;
using party.protocol;

internal static partial class Program
{
    private static int[] CardAttackPackets20(Fixture f) => f.Sink.Pushes
        .OfType<UpdateHeroAttrS2C>().SelectMany(m => m.EffectDatas)
        .Where(e => e.PlayerId == f.Player.Id && e.CardAtk?.PlayerId == f.Player.Id)
        .Select(e => e.CardAtk.Atk).ToArray();

    private static async Task Shoot20(Fixture f)
    {
        f.Player.Hero.Cards.Add((CardInfo)Invoke(f.Game, "CreateCardInfo", 21012));
        var req = new UseEffectCardC2S { CardId = 21012, TargetIds = { f.First.Id } };
        await Call(f.Game, "ResolveEffectCardLockedAsync", f.Player, req, false, false);
    }

    private static async Task CardSeries20(int hero, int talent, int bookAfter)
    {
        using var f = F(hero, talent);
        var h = f.Player.Hero;
        f.First.Hero.MaxHp = f.First.Hero.Hp = 200;
        var expected = new List<int>();
        int bonus = 0;
        for (int i = 1; i <= 9; i++)
        {
            if (i - 1 == bookAfter)
            {
                await GiveChips(f, 50081);
                bonus += 2;
                expected.Add(bonus);
                Require(h.CardAtk == bonus, "bookmark overwrote or missed existing bonus");
            }
            int before = f.First.Hero.Hp;
            await Shoot20(f);
            Require(before - f.First.Hero.Hp == 3 + bonus, $"wrong damage at card {i}");
            if (talent == 10401 && i % 3 == 0) expected.Add(++bonus);
            Require(h.CardAtk == bonus && h.Clone().CardAtk == bonus, $"bad hero snapshot at card {i}");
            Require(CardAttackPackets20(f).SequenceEqual(expected), $"wrong absolute CardAtk stream at card {i}");
        }
        if (hero == 104) Require(h.Cards.Count(c => c.CardId == 21012) == 3, "copy count");
        if (talent == 10401) Require(Status(f.Player, 1041201)?.Progress == 3, "passive layers");
    }

    private static async Task CardRepeatGrant20()
    {
        using var f = F(104, 10401);
        await GiveChips(f, 50081, 50081);
        Require(f.Player.Hero.CardAtk == 2 && CardAttackPackets20(f).SequenceEqual(new[] { 2 }),
            "duplicate bookmark notification");
        Require(f.Player.Hero.Buffs.Values.Count(b => b.BuffId == 5008101) == 1, "duplicate bookmark icon");
    }

    private static async Task CardDamageSource20()
    {
        using var f = F(104, 10401);
        f.First.Hero.MaxHp = f.First.Hero.Hp = 100;
        for (int i = 0; i < 3; i++) await Shoot20(f);
        await GiveChips(f, 50081);
        f.Player.Hero.CardAtk = 77;
        int before = f.First.Hero.Hp;
        await Shoot20(f);
        Require(before - f.First.Hero.Hp == 6, "damage must read the passive and bookmark once");
    }
}
