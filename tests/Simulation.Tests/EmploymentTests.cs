using System.Text.Json;
using System.Text.Json.Nodes;
using Ultfront.Simulation.Colony;
using Xunit;

namespace Ultfront.Simulation.Tests;

/// <summary>Who hires, on what money, and what happens to the profit: the causes of employment.</summary>
public sealed class EmploymentTests
{
    private static Enterprise Plant(ColonyWorld world, string type) => world.State.Enterprises.First(e => e.Type == type && e.Owner == Owner.State);

    private static void Drain(ColonyWorld world, long account)
    {
        long balance = world.State.Ledger.Balance(account);
        if (balance > 0) world.Pay(account, Ledger.Galaxy, balance, MoneyReason.Import, 0, 1);
    }

    /// <summary>A mill that sells everything it makes, has materials for weeks and stands in a town with people to hire.</summary>
    private static (ColonyWorld World, Enterprise Mill, int Steel) BusyMill()
    {
        var world = ColonyWorlds.New();
        var mill = Plant(world, "steel-mill");
        int steel = ColonyWorlds.Good(world, "steel");
        foreach (string id in new[] { "coal", "iron" }) world.Inflow(mill.Stock, mill.Lots, ColonyWorlds.Good(world, id), 2_000_000_000);
        mill.UsualSales[steel] *= 10;
        return (world, mill, steel);
    }

    [Fact]
    public void StaffIsReducedStepByStepWhenSalesStop()
    {
        var world = ColonyWorlds.New();
        var mine = Plant(world, "iron-mine");
        int iron = ColonyWorlds.Good(world, "iron");
        var mill = Plant(world, "steel-mill");
        world.SetEnterpriseActive(mill.Id, false);
        var staff = new List<long> { mine.Workers };
        for (int day = 0; day < 12; day++) { ColonyWorlds.Run(world, 24); staff.Add(mine.Workers); }
        Assert.True(staff[^1] < staff[1] / 2, string.Join(" ", staff));
        Assert.True(staff[3] > 0, "Nobody is laid off all at once because of a few bad days: " + string.Join(" ", staff));
        Assert.True(mine.UsualSales[iron] < mine.Level * 1_000_000_000L);
    }

    [Fact]
    public void APlantThatCannotPayNeitherKeepsPeopleNorBidsWagesUp()
    {
        var (world, mill, _) = BusyMill();
        ColonyWorlds.Run(world, 24);
        Assert.True(mill.Workers > 0);
        long wage = mill.Wage;
        for (int day = 0; day < 5; day++)
        {
            // The shelves are empty, so nothing is sold; the owner has nothing either.
            foreach (long account in new[] { Ledger.Treasury, Ledger.EnterpriseAccount(mill.Id) }) Drain(world, account);
            world.State.StateIncomeToday = 0;
            mill.RevenueToday = 0;
            foreach (int g in Enumerable.Range(0, mill.Stock.Length).Where(g => mill.Stock[g] > 0 && world.TypeOf(mill).Outputs.Any(o => ColonyWorlds.Good(world, o.Good) == g)))
            {
                long left = mill.Stock[g];
                world.TakeStock(mill.Stock, mill.Lots, g, left); world.State.Consumed[g] += left;
            }
            ColonyWorlds.Run(world, 23 - (int)(world.Hour % 24));
            foreach (long account in new[] { Ledger.Treasury, Ledger.EnterpriseAccount(mill.Id) }) Drain(world, account);
            world.State.StateIncomeToday = 0;
            mill.RevenueToday = 0;
            ColonyWorlds.Run(world, 1);
        }
        Assert.True(mill.Workers * mill.Wage * 24 <= world.State.Ledger.Balance(Ledger.Treasury) + world.State.StateIncomeYesterday +
            world.State.Ledger.Balance(Ledger.EnterpriseAccount(mill.Id)) + mill.RevenueYesterday, "No more people than there is money for a day.");
        Assert.True(mill.Wage <= wage, "A plant without money does not outbid the others.");
        world.CheckInvariants();
    }

    [Theory]
    [InlineData(1, true)]
    [InlineData(0, false)]
    public void DirectorsExpandABusyPlantOnItsOwnProfitOnlyWhenTheLawLetsThem(int law, bool grows)
    {
        var (world, mill, steel) = BusyMill();
        world.State.Policies[(int)PolicyKind.StateInvestment] = law;
        // Steel is short and dear: people wait for it every day.
        bool started = false;
        for (int day = 0; day < 20 && !started; day++)
        {
            mill.UsualSales[steel] = Math.Max(mill.UsualSales[steel], 1_000_000_000_000);
            world.State.Shortage[steel] = 1_000_000_000_000;
            world.State.MarketPrice[steel] = mill.Price[steel] = 2_000;
            long left = mill.Stock[steel];
            world.TakeStock(mill.Stock, mill.Lots, steel, left); world.State.Consumed[steel] += left;
            world.Pay(Ledger.Galaxy, Ledger.EnterpriseAccount(mill.Id), 5_000 * ColonyConfig.MilliPerCredit, MoneyReason.Endowment);
            mill.Status = EnterpriseStatus.Working;
            ColonyWorlds.Run(world, 24);
            started = world.State.Projects.Any(p => p.Kind == ProjectKind.Upgrade && p.EnterpriseId == mill.Id);
        }
        Assert.Equal(grows, started);
        Assert.Equal(grows, world.State.Journal.SelectMany(d => d.Lines).Any(l => l.Reason == MoneyReason.StateProfit && l.From == Ledger.EnterpriseAccount(mill.Id)) && started);
        world.CheckInvariants();
        world.CheckAccountingHistory();
    }

    [Fact]
    public void OrdersOfBuildingSitesFillTheMillAndThenTheMineThatSuppliesIt()
    {
        var world = ColonyWorlds.New();
        ColonyWorlds.Run(world, 24 * 30);
        var mill = Plant(world, "steel-mill"); var mine = Plant(world, "iron-mine");
        long before = mine.Workers;
        Assert.True(mill.Workers < world.TypeOf(mill).Workers * mill.Level);
        bool founded = false;
        for (int k = 0; k < 40 && !founded; k++) founded = world.FoundCity(world.Capital.Position.Offset(k * .3, (90 + k * 3) / world.RadiusKm), "Вторая").Ok;
        Assert.True(founded);
        bool full = false, busier = false;
        for (int day = 0; day < 5; day++)
        {
            ColonyWorlds.Run(world, 24);
            full |= mill.Workers == world.TypeOf(mill).Workers * mill.Level;
            busier |= mine.Workers > before;
        }
        Assert.True(full, "The mill takes on everyone it has places for.");
        Assert.True(busier, "The mine follows the mill's orders.");
    }

    [Fact]
    public void APlantWaitingForImportsKeepsBuyingNearby()
    {
        var (world, mill, _) = BusyMill();
        int iron = ColonyWorlds.Good(world, "iron");
        ColonyWorlds.Run(world, 24);
        long left = mill.Stock[iron];
        world.TakeStock(mill.Stock, mill.Lots, iron, left); world.State.Consumed[iron] += left;
        var cargo = new List<StockLot>();
        var stock = new long[world.Config.Goods.Length];
        world.Inflow(stock, cargo, iron, 60_000_000);
        world.State.Shipments.Add(new Shipment
        {
            Id = 1_000_000, Good = iron, Grams = 60_000_000, Lots = cargo, BuyerKind = BuyerKind.Enterprise, BuyerId = mill.Id, DepartHour = world.Hour,
            ArriveHour = world.Hour + 100, From = world.Capital.Position, To = mill.Position, Galactic = true
        });
        mill.InTransit[iron] += 60_000_000;
        ColonyWorlds.Run(world, 12);
        Assert.Contains(world.State.Shipments, s => s.Good == iron && s.BuyerId == mill.Id && !s.Galactic);
    }

    [Fact]
    public void WorkingFamiliesWithoutPayGetTheNecessities()
    {
        var world = ColonyWorlds.New();
        ColonyWorlds.Run(world, 24);
        foreach (var family in world.Capital.Families) family.IncomeToday = 0;
        Drain(world, Ledger.CityAccount(world.Capital.Id));
        foreach (var family in world.Capital.Families) family.Cash = 0;
        foreach (var e in world.State.Enterprises) { Drain(world, Ledger.EnterpriseAccount(e.Id)); e.RevenueToday = 0; }
        Drain(world, Ledger.Treasury); Drain(world, Ledger.Investors);
        ColonyWorlds.Run(world, 24);
        Assert.Contains(world.State.Journal[^1].Lines, l => l.Reason == MoneyReason.UnemploymentBenefit);
        Assert.True(world.Capital.Families[(int)FamilyGroup.Working].IncomeYesterday > 0);
        world.CheckInvariants();
    }

    [Fact]
    public void CapitalSavesOnlyForAProjectWorthBuilding()
    {
        var world = ColonyWorlds.New();
        for (int day = 0; day < 90; day++)
        {
            ColonyWorlds.Run(world, 24);
            Assert.InRange(world.State.CapitalGoal, 0, long.MaxValue);
            // Whatever is worth building and can be paid for is started the same day.
            if (world.State.CapitalGoal > 0 && world.State.Ledger.Balance(Ledger.Investors) >= world.State.CapitalGoal * 2)
                Assert.Contains(world.State.Projects, p => p.Owner == Owner.Private);
        }
    }

    [Fact]
    public void SavesOfVersionTwelveGetTheNewLawAndASalesMemory()
    {
        var world = ColonyWorlds.New();
        ColonyWorlds.Run(world, 24 * 20);
        var node = JsonNode.Parse(world.ExportJson())!.AsObject();
        node["SchemaVersion"] = 12;
        foreach (string list in new[] { "Policies", "PolicyHour" }) node[list]!.AsArray().RemoveAt((int)PolicyKind.StateInvestment);
        Assert.True(node.Remove("CapitalGoal"));
        foreach (var e in node["Enterprises"]!.AsArray())
            foreach (string gone in new[] { "SoldToday", "Orders", "UsualSales" }) Assert.True(e!.AsObject().Remove(gone), gone);
        var restored = ColonyWorld.Restore(ColonyWorlds.Config with { NaturalLandscape = false }, node.Deserialize<ColonyState>(ColonyWorld.SaveOptions())!);
        Assert.Equal(ColonyState.CurrentSchemaVersion, restored.State.SchemaVersion);
        Assert.Equal(1, restored.PolicyValue(PolicyKind.StateInvestment));
        long before = restored.Capital.Employed;
        ColonyWorlds.Run(restored, 24);
        Assert.InRange(restored.Capital.Employed, before * 7 / 10, before * 14 / 10);
        restored.CheckInvariants();
    }
}
