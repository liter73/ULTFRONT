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
            long people = world.Capital.Population;
            world.AdvanceHours(24);
            Assert.Equal(1500 * people, world.Capital.RequiredYesterday[world.Config.GoodIndex("food")]);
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
