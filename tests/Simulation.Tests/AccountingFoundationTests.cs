using System.Text.Json;
using System.Text.Json.Nodes;
using Ultfront.Simulation.Colony;
using Ultfront.Simulation.Persistence;
using Xunit;

namespace Ultfront.Simulation.Tests;

public sealed class AccountingFoundationTests
{
    private static ColonyState Copy(ColonyWorld world) =>
        JsonSerializer.Deserialize<ColonyState>(world.ExportJson(), ColonyWorld.SaveOptions())!;

    [Fact]
    public void ReferenceCatalogSeparatesInventoryNetworkProductsAndServices()
    {
        var config = ColonyWorlds.Config;
        var catalog = config.Catalog;
        Assert.Equal(1, catalog.Version);
        Assert.Equal(18, catalog.Industries.Length);
        Assert.Equal(16, catalog.ServiceGroups.Length);
        Assert.Equal(110, catalog.Goods.Length);
        Assert.Equal(80, catalog.Services.Length);
        Assert.Equal(190, catalog.Goods.Select(g => g.Id).Concat(catalog.Services.Select(s => s.Id)).Distinct().Count());
        Assert.All(catalog.Services, s => Assert.NotEqual(DeliveryMode.Stock, s.Delivery));
        var electricity = catalog.Goods.Single(g => g.Id == "g031");
        Assert.False(electricity.IsStorable);
        Assert.Equal((CatalogUnit.Joule, DeliveryMode.Network), (electricity.Unit, electricity.Delivery));
        Assert.Equal(CatalogUnit.License, catalog.Goods.Single(g => g.Id == "g105").Unit);
        Assert.Equal(CatalogUnit.TonneKilometre, catalog.Services.Single(s => s.Id == "s006").Unit);
        Assert.Equal("coal", catalog.Goods.Single(g => g.Id == "g021").ActiveGoodId);
        Assert.Equal(20, config.Goods.Length);
        Assert.Equal(6, config.Basins.Length);
        Assert.Equal(20, ColonyWorlds.New().Capital.Stock.Length);
    }

    [Theory]
    [InlineData("goods", 1, "id", "g001")]
    [InlineData("goods", 30, "unit", "gram")]
    [InlineData("goods", 20, "activeGoodId", "unknown")]
    [InlineData("goods", 0, "industryId", "99")]
    [InlineData("services", 0, "delivery", "stock")]
    [InlineData("services", 0, "unit", "gram")]
    [InlineData("goods", 0, "industryId", "02")]
    [InlineData("services", 5, "unit", "byte")]
    public void InvalidReferenceDefinitionsAreRejected(string section, int index, string field, string value)
    {
        var catalog = JsonNode.Parse(ColonyWorlds.CatalogJson)!;
        catalog[section]![index]![field] = value;
        Assert.Throws<ArgumentException>(() => ColonyConfig.Parse(ColonyWorlds.ConfigJson, catalog.ToJsonString()));
    }

    [Fact]
    public void CashLedgerDoesNotDebitPayerIfReceiverOverflows()
    {
        var ledger = new Ledger();
        ledger.Balances[Ledger.Treasury] = 1;
        ledger.Balances[Ledger.Investors] = long.MaxValue;
        ledger.Balances[Ledger.Galaxy] = long.MinValue;
        Assert.Equal(0, ledger.Sum());
        Assert.Throws<OverflowException>(() => ledger.Transfer(Ledger.Treasury, Ledger.Investors, 1));
        Assert.Equal(1, ledger.Balance(Ledger.Treasury));
        Assert.Equal(long.MaxValue, ledger.Balance(Ledger.Investors));
        Assert.Equal(0, ledger.Sum());
    }

    [Fact]
    public void IncompletePaymentsLeaveMoneyAndBothJournalsUnchanged()
    {
        var world = ColonyWorlds.New();
        string before = world.StateHash();
        Assert.Throws<InvalidOperationException>(() =>
            world.Pay(Ledger.Treasury, Ledger.CityAccount(999999), 1, MoneyReason.PublicSpending));
        Assert.Throws<ArgumentException>(() =>
            world.Pay(Ledger.Treasury, Ledger.Galaxy, 10, MoneyReason.Import));
        Assert.Throws<InvalidOperationException>(() =>
            world.Pay(Ledger.Treasury, Ledger.Galaxy, world.State.Ledger.Balance(Ledger.Treasury) + 1, MoneyReason.ColonyFounding));
        Assert.Equal(before, world.StateHash());
        world.CheckAccountingHistory();
    }

    [Fact]
    public void DailyAggregateOverflowCannotCommitASecondPayment()
    {
        var world = ColonyWorlds.New();
        long grant = long.MaxValue / 2 + 1_000_000;
        world.Pay(Ledger.Galaxy, Ledger.Treasury, grant, MoneyReason.Endowment);
        world.Pay(Ledger.Treasury, Ledger.Galaxy, grant, MoneyReason.ColonyFounding);
        string before = world.StateHash();
        Assert.Throws<OverflowException>(() => world.Pay(Ledger.Galaxy, Ledger.Treasury, grant, MoneyReason.Endowment));
        Assert.Equal(before, world.StateHash());
        world.CheckAccountingHistory();
    }

    [Fact]
    public void ExactPaymentsHaveBalancedPostingsAndCorrectDayAtMidnight()
    {
        var world = ColonyWorlds.New();
        Assert.NotEmpty(world.State.PaymentHistory!.Entries);
        ColonyWorlds.Run(world, 24);
        long city = Ledger.CityAccount(world.Capital.Id);
        var view = world.Finance();
        world.Pay(Ledger.Treasury, city, 123, MoneyReason.PublicSpending);
        var history = world.State.PaymentHistory!;
        var payment = history.Entries.Last();
        Assert.Equal(2, payment.Day);
        Assert.Equal(24, payment.Hour);
        Assert.Contains(history.Entries, x => x.Hour == 24 && x.Day == 1);
        Assert.Equal(123, payment.Value.MinorUnits);
        Assert.Equal(Ledger.CurrencyCode, payment.Value.Currency);
        Assert.Equal((city, 123L, 0L), (payment.Debit.AccountId, payment.Debit.Debit, payment.Debit.Credit));
        Assert.Equal((Ledger.Treasury, 0L, 123L), (payment.Credit.AccountId, payment.Credit.Debit, payment.Credit.Credit));
        Assert.Equal(view.Payments.LastId + 1, world.Finance().Payments.LastId);
        Assert.Equal(payment, world.Finance().Payments.BySector[(int)MoneySector.Government][0]);
        Assert.Contains(history.Entries, x => x.Reason == MoneyReason.Sale && x.GoodId != null && x.Grams > 0);
        world.CheckAccountingHistory();
    }

    [Fact]
    public void RetainedPaymentAndDayCheckpointsSurviveEvictionAndReload()
    {
        var config = ColonyWorlds.Config with
        {
            NaturalLandscape = false,
            Finance = ColonyWorlds.Config.Finance with { JournalDays = 2, PaymentHistoryLimit = 16 }
        };
        var world = ColonyWorld.Create(config);
        ColonyWorlds.Run(world, 5 * 24 + 3);
        var history = world.State.PaymentHistory!;
        Assert.Equal(16, history.Entries.Count);
        Assert.Equal(history.NextId - 16, history.Entries.Peek().Id);
        Assert.True(history.Entries.Peek().Id > 1);
        Assert.Equal(2, world.State.Journal.Count);
        Assert.NotEmpty(world.State.JournalAccountBase!);
        world.CheckAccountingHistory();
        var restored = ColonyWorld.Restore(config, Copy(world));
        Assert.Equal(world.StateHash(), restored.StateHash());
        ColonyWorlds.Run(restored, 24);
        ColonyWorlds.Run(world, 24);
        Assert.Equal(world.StateHash(), restored.StateHash());
        restored.CheckAccountingHistory();
    }

    [Fact]
    public void ClosedSectorAndExactPaymentCorruptionAreRejected()
    {
        var world = ColonyWorlds.New();
        ColonyWorlds.Run(world, 3 * 24);
        var closed = Copy(world);
        closed.Journal[0].SectorClosing[(int)MoneySector.Government] += 1;
        closed.Journal[0].SectorClosing[(int)MoneySector.Galaxy] -= 1;
        Assert.Throws<InvalidOperationException>(() => ColonyWorld.Restore(world.Config, closed));

        var exact = Copy(world);
        var entries = exact.PaymentHistory!.Entries.ToArray();
        entries[^1] = entries[^1] with { Amount = entries[^1].Amount + 1 };
        exact.PaymentHistory.Entries = new Queue<CashPayment>(entries);
        Assert.Throws<InvalidOperationException>(() => ColonyWorld.Restore(world.Config, exact));

        var incompatible = Copy(world);
        incompatible.CatalogVersion += 1;
        Assert.Throws<ArgumentException>(() => ColonyWorld.Restore(world.Config, incompatible));
    }

    [Fact]
    public async Task VersionFiveSaveKeepsBalancesAndStartsExactHistoryAtLoad()
    {
        var world = ColonyWorlds.New();
        ColonyWorlds.Run(world, 3 * 24 + 5);
        var node = JsonNode.Parse(world.ExportJson())!.AsObject();
        node["SchemaVersion"] = 5;
        foreach (string field in new[] { "CatalogVersion", "JournalAccountBase", "OpenJournalDay", "PaymentHistory" })
            node.Remove(field);
        var legacy = JsonSerializer.Deserialize<ColonyState>(node.ToJsonString(), ColonyWorld.SaveOptions())!;
        var restored = ColonyWorld.Restore(world.Config, legacy);
        Assert.Equal(ColonyState.CurrentSchemaVersion, restored.State.SchemaVersion);
        Assert.Equal(world.State.Ledger.Balances.ToArray(), restored.State.Ledger.Balances.ToArray());
        Assert.Equal(world.State.Journal.Count, restored.State.Journal.Count);
        Assert.Equal(world.State.Journal[^1].Lines, restored.State.Journal[^1].Lines);
        Assert.Empty(restored.State.PaymentHistory!.Entries);
        Assert.Equal(world.Hour, restored.State.PaymentHistory.StartHour);
        restored.CheckAccountingHistory();
        ColonyWorlds.Run(restored, 24);
        Assert.NotEmpty(restored.State.PaymentHistory.Entries);
        Assert.Equal(1, restored.State.PaymentHistory.Entries.Peek().Id);
        restored.CheckAccountingHistory();

        string path = Path.Combine(Path.GetTempPath(), $"ultfront-accounting-{Guid.NewGuid():N}.json");
        try
        {
            var old = JsonSerializer.Deserialize<ColonyState>(node.ToJsonString(), ColonyWorld.SaveOptions())!;
            var store = new SaveStore<ColonyState>(new SaveVersions(2, "colony-5", "colony-config-5"), options: ColonyWorld.SaveOptions());
            store.Save(path, old);
            using var host = new Ultfront.Simulation.Application.ColonyHost(world.Config);
            await host.LoadAsync(path);
            Assert.Equal(world.Hour, host.Latest.World.Hour);
            await host.SaveAsync(path);
            await host.LoadAsync(path);
            Assert.Equal(world.Hour, host.Latest.World.Hour);
            Assert.True(File.Exists(path + ".old"));
        }
        finally
        {
            foreach (string suffix in new[] { "", ".bak", ".old" }) File.Delete(path + suffix);
        }
    }

    [Fact]
    public void OffsettingNegativeStockCannotHideBehindTheGlobalMassSum()
    {
        var world = ColonyWorlds.New();
        int good = world.Config.GoodIndex("food");
        long mass = world.Capital.Stock[good] + 1;
        world.Capital.Stock[good] -= mass;
        world.State.Enterprises[0].Stock[good] += mass;
        Assert.Throws<InvalidOperationException>(world.CheckInvariants);
    }
}
