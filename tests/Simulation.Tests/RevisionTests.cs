using Ultfront.Simulation.Colony;
using Xunit;

namespace Ultfront.Simulation.Tests;

public class RevisionTests
{
    [Fact]
    public void FullDaysReconcileWithActualSpending()
    {
        var world = ColonyWorlds.New();
        for (int d = 0; d < 2; d++)
        {
            // The wealthy eat by the norms of a settlement one tier higher.
            long people = world.Capital.Population, wealthy = world.Capital.Families[(int)FamilyGroup.Wealthy].People;
            var food = world.Config.Needs.First(n => n.Good == "food");
            world.AdvanceHours(24);
            Assert.Equal(food.GramsPerCapitaDay[0] * (people - wealthy) + food.GramsPerCapitaDay[1] * wealthy, world.Capital.RequiredYesterday[world.Config.GoodIndex("food")]);
            Assert.Equal(world.Finance().Yesterday!.Sectors[0].Out, world.Capital.SpentYesterday);
            world.CheckInvariants();
        }
    }

    [Fact]
    public void LargeIdsAndDuplicateSites()
    {
        var w = ColonyWorlds.New();
        w.State.NextId = 1_000_000;
        var site = ColonyWorlds.Near(w, w.Capital.Position, 32);
        Assert.True(w.BuildEnterprise("farm", site).Ok);
        Assert.False(w.BuildEnterprise("farm", site).Ok);
        ColonyWorlds.Run(w, 240);
        Assert.Contains(w.State.Enterprises, e => e.Id > 1_000_000);
        Assert.False(w.BuildEnterprise("farm", site).Ok);
    }

    [Fact]
    public void RejectReorderedGoods()
    {
        var w = ColonyWorlds.New();
        var cfg = ColonyWorlds.Config;
        (cfg.Goods[6], cfg.Goods[7]) = (cfg.Goods[7], cfg.Goods[6]);
        Assert.Throws<ArgumentException>(() => ColonyWorld.Restore(cfg, w.State));
    }
}
