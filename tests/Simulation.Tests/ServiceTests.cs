using System.Text.Json;
using Ultfront.Simulation.Colony;
using Xunit;

namespace Ultfront.Simulation.Tests;

public sealed class ServiceTests
{
    private static Enterprise[] Firms(ColonyWorld world) =>
        world.State.Enterprises.Where(e => world.TypeOf(e).Site == EnterpriseSite.InCity).ToArray();
    private static int[] Services(ColonyWorld world) =>
        Enumerable.Range(0, world.Config.Goods.Length).Where(g => world.Config.Goods[g].Kind == GoodKind.Service).ToArray();

    [Fact]
    public void PrivateCapitalOpensFirmsAndHiresUnemployedResidents()
    {
        var world = ColonyWorlds.New();
        Assert.Empty(Firms(world));
        world.AdvanceHours(24 * 60);
        var firms = Firms(world);
        Assert.Equal(3, firms.Select(e => e.Type).Distinct().Count());
        Assert.All(firms, e => Assert.Equal(Owner.Private, e.Owner));
        Assert.True(firms.Sum(e => e.Workers) > 100);
        Assert.All(Services(world), g => Assert.True(world.Capital.ConsumedYesterday[g] > 0));
        world.CheckInvariants();
        world.CheckAccountingHistory();
    }

    [Fact]
    public void ServicesAreNeverStockedShippedOrImported()
    {
        var world = ColonyWorlds.New();
        for (int day = 0; day < 40; day++)
        {
            world.AdvanceHours(24);
            foreach (int g in Services(world))
            {
                Assert.Equal(0, world.Capital.Stock[g] + world.Capital.InTransit[g] + world.State.Enterprises.Sum(e => e.Stock[g]));
                Assert.DoesNotContain(world.State.Shipments, s => s.Good == g);
                Assert.Equal(0, world.State.ExternalInflow[g]);
                Assert.Equal(world.State.Produced[g], world.State.Consumed[g]);
            }
        }
        Assert.True(Services(world).Sum(g => world.State.Produced[g]) > 0);
    }

    [Fact]
    public void FirmsShrinkAndCloseWhenResidentsHaveNoMoney()
    {
        var world = ColonyWorlds.New();
        world.AdvanceHours(24 * 60);
        long before = Firms(world).Sum(e => e.Workers);
        for (int day = 0; day < 20; day++)
        {
            foreach (long account in new[] { Ledger.Treasury, Ledger.Investors, Ledger.CityAccount(world.Capital.Id) }.Concat(Firms(world).Select(e => Ledger.EnterpriseAccount(e.Id))))
                if (world.State.Ledger.Balance(account) is > 0 and var left) world.Pay(account, Ledger.Galaxy, left, MoneyReason.Import, 0, 1);
            world.AdvanceHours(24);
        }
        Assert.True(Firms(world).Sum(e => e.Workers) < before / 2);
        Assert.Contains(Firms(world), e => e.Suspended);
        world.CheckInvariants();
    }

    [Fact]
    public void ServicePriceNeverFallsBelowWagesEvenWhenTheyJump()
    {
        var world = ColonyWorlds.New();
        world.AdvanceHours(24 * 60);
        foreach (var e in world.State.Enterprises) e.Wage *= 20;
        long[] wages = Firms(world).Select(e => e.Wage).ToArray();
        world.AdvanceHours(24);
        foreach (var (firm, wage) in Firms(world).Zip(wages).Where(x => !x.First.Suspended))
        {
            var type = world.TypeOf(firm);
            Assert.True(firm.Price[world.Config.GoodIndex(type.Outputs[0].Good)] * type.Outputs[0].Kg >= type.Workers * wage);
        }
    }

    [Fact]
    public void ServiceWorkersCountAsHandsForNewProduction()
    {
        var world = ColonyWorlds.New();
        world.AdvanceHours(24 * 60);
        var idle = world.State.Enterprises.First(e => e.Type == "steel-mill");
        long before = idle.Workers;
        Assert.True(before < world.TypeOf(idle).Workers * idle.Level);
        // Orders for more steel than the mill can make.
        idle.UsualSales[ColonyWorlds.Good(world, "steel")] *= 100;
        // Everybody without a job retires, so new production can only take its people from the services.
        var city = world.Capital;
        city.Elders += city.LaborForce - city.Employed - city.Leaders - city.Owners - city.Teachers - city.Medics - city.Police;
        long serving = Firms(world).Sum(e => e.Workers);
        foreach (var input in world.TypeOf(idle).Inputs)
            world.Inflow(idle.Stock, idle.Lots, ColonyWorlds.Good(world, input.Good), 1_000_000_000);
        // Empty output stores keep every producer busy: none of them frees its people on the same day.
        foreach (var e in world.State.Enterprises.Where(e => world.TypeOf(e).Site != EnterpriseSite.InCity))
            foreach (var output in world.TypeOf(e).Outputs)
            {
                int g = ColonyWorlds.Good(world, output.Good);
                long left = e.Stock[g];
                world.TakeStock(e.Stock, e.Lots, g, left); world.State.ExternalInflow[g] -= left;
            }
        world.AdvanceHours(24);
        Assert.True(idle.Workers > before);
        Assert.True(Firms(world).Sum(e => e.Workers) < serving);
    }

    [Fact]
    public void ThePlayerCannotBuildServiceFirms()
    {
        var world = ColonyWorlds.New();
        Assert.False(world.BuildEnterprise("shop", world.Capital.Position).Ok);
        Assert.Empty(world.State.Projects);
    }

    [Fact]
    public void SavesWithoutServicesAreExtendedAndKeepWorking()
    {
        var world = ColonyWorlds.New();
        world.AdvanceHours(5);
        var state = JsonSerializer.Deserialize<ColonyState>(world.ExportJson(), ColonyWorld.SaveOptions())!;
        int old = world.Config.Goods.Length - Services(world).Length;
        long[] Cut(long[] a) => a.Take(old).ToArray();
        state.SchemaVersion = 8;
        state.GoodIds = state.GoodIds.Take(old).ToArray();
        state.MarketPrice = Cut(state.MarketPrice); state.Shortage = Cut(state.Shortage); state.GalacticPressure = Cut(state.GalacticPressure);
        state.TradedToday = Cut(state.TradedToday); state.TradedValueToday = Cut(state.TradedValueToday); state.TradedYesterday = Cut(state.TradedYesterday);
        state.ImportedToday = Cut(state.ImportedToday); state.ImportedYesterday = Cut(state.ImportedYesterday); state.Spoiled = Cut(state.Spoiled);
        state.ExternalInflow = Cut(state.ExternalInflow); state.Consumed = Cut(state.Consumed); state.Produced = Cut(state.Produced);
        foreach (var c in state.Cities)
        {
            c.Stock = Cut(c.Stock); c.InTransit = Cut(c.InTransit); c.Planned = Cut(c.Planned);
            c.RequiredToday = Cut(c.RequiredToday); c.ConsumedToday = Cut(c.ConsumedToday); c.RequiredYesterday = Cut(c.RequiredYesterday);
            c.ConsumedYesterday = Cut(c.ConsumedYesterday); c.LastPrice = Cut(c.LastPrice);
        }
        foreach (var e in state.Enterprises)
        {
            e.Stock = Cut(e.Stock); e.InTransit = Cut(e.InTransit); e.Price = Cut(e.Price);
            e.LastInputPrice = Cut(e.LastInputPrice); e.UnmetToday = Cut(e.UnmetToday); e.UnmetYesterday = Cut(e.UnmetYesterday);
        }
        var restored = ColonyWorld.Restore(ColonyWorlds.Config, state);
        Assert.Equal(ColonyState.CurrentSchemaVersion, restored.State.SchemaVersion);
        restored.AdvanceHours(24 * 30);
        Assert.NotEmpty(Firms(restored));
        restored.CheckInvariants();
        restored.CheckAccountingHistory();
    }
}
