using Ultfront.Simulation.Application;
using Ultfront.Simulation.Colony;
using Xunit;

namespace Ultfront.Simulation.Tests;

public sealed class HostTests : IDisposable
{
    private static readonly ColonyConfig Config = ColonyWorlds.Config with { NaturalLandscape = false };
    private readonly string folder = Directory.CreateTempSubdirectory("ultfront-host-").FullName;
    public void Dispose() => Directory.Delete(folder, recursive: true);

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    [InlineData(7)]
    [InlineData(8)]
    [InlineData(9)]
    [InlineData(10)]
    [InlineData(11)]
    [InlineData(12)]
    [InlineData(13)]
    [InlineData(14)]
    [InlineData(16)]
    public void RejectsOtherSchemasWithoutConversion(int version)
    {
        var world = ColonyWorlds.New();
        world.State.SchemaVersion = version;
        string before = world.StateHash();
        Assert.Throws<ArgumentException>(() => ColonyWorld.Restore(world.Config, world.State));
        Assert.Equal(before, world.StateHash());
    }

    [Fact]
    public async Task OldEnvelopeCannotReplaceTheCurrentGame()
    {
        using var host = new ColonyHost(Config);
        await host.Step(10);
        string before = await host.Ask(w => w.StateHash());
        string file = Path.Combine(folder, "old.json");
        new Ultfront.Simulation.Persistence.SaveStore<ColonyState>(new(2, "colony-14", "colony-config-14"),
            options: ColonyWorld.SaveOptions()).Save(file, ColonyWorlds.New().State);
        await Assert.ThrowsAsync<InvalidDataException>(() => host.LoadAsync(file));
        Assert.Equal(before, await host.Ask(w => w.StateHash()));
        Assert.True(File.Exists(file));
    }

    private static async Task Until(Func<bool> done)
    {
        for (int i = 0; i < 400 && !done(); i++) await Task.Delay(25, TestContext.Current.CancellationToken);
        Assert.True(done());
    }
    private static CommandResult Tax(ColonyWorld w) => w.SetPolicy(PolicyKind.IncomeTax, 2);

    [Fact]
    public async Task FailureReturnsTheGameToTheLastWholeHour()
    {
        var control = ColonyWorld.Create(Config);
        control.AdvanceHours(50); Assert.True(Tax(control).Ok); control.AdvanceHours(150);

        using var host = new ColonyHost(Config);
        host.Autosave(new SaveShelf(folder), TimeSpan.FromHours(1));
        await host.Step(50);
        Assert.True((await host.Send(Tax)).Ok);
        host.WithinHour = w =>
        {
            if (w.Hour != 201) return;
            w.State.Hour += 7; w.Capital.Population = -5;
            throw new InvalidOperationException("Искусственный сбой");
        };
        host.SetSpeed(64);
        await Until(() => host.Latest.Error is not null);
        Assert.Equal(200, host.Latest.World.Hour);
        Assert.Equal(0, host.Latest.Speed);
        Assert.Equal(control.StateHash(), await host.Ask(w => w.StateHash()));
        Assert.Contains("Искусственный сбой", File.ReadAllText(Path.Combine(folder, "crash-200.txt")));

        // The report opens as a save, and the game goes on once the cause is gone.
        host.WithinHour = null;
        await host.LoadAsync(Path.Combine(folder, "crash-200.json"));
        await host.Step(5);
        control.AdvanceHours(5);
        Assert.Equal(control.StateHash(), await host.Ask(w => w.StateHash()));
    }

    [Fact]
    public async Task CommandThatFailsChangesNothing()
    {
        using var host = new ColonyHost(Config);
        await host.Step(30);
        string before = await host.Ask(w => w.StateHash());
        await Assert.ThrowsAsync<InvalidOperationException>(() => host.Send(w =>
        {
            w.Capital.Population += 1000;
            throw new InvalidOperationException("Искусственный сбой");
        }));
        Assert.Equal(before, await host.Ask(w => w.StateHash()));
        Assert.NotNull(host.Latest.Error);
        await host.Step();
        Assert.Null(host.Latest.Error);
    }

    [Fact]
    public async Task AutosavesRotateAndTheLastOneIsWrittenOnExit()
    {
        var shelf = new SaveShelf(folder);
        long last;
        using (var host = new ColonyHost(Config))
        {
            host.Autosave(shelf, TimeSpan.FromMilliseconds(50));
            await Task.Delay(200, TestContext.Current.CancellationToken);
            Assert.Empty(shelf.List()); // an untouched game is not worth a file
            host.SetSpeed(64);
            await Until(() => host.Latest.World.Hour > 400);
            host.SetSpeed(0);
            await host.SaveAsync(shelf.PathOf("Моя: партия"));
            host.Autosave(shelf, TimeSpan.FromHours(1));
            last = (await host.Step(3)).Hour;
        }
        var saves = shelf.List();
        Assert.Equal(SaveShelf.Autosaves, saves.Count(s => s.Auto));
        Assert.All(saves, s => Assert.Null(s.Problem));
        Assert.Equal(last, saves[0].Hour);
        Assert.True(saves[0].Auto && saves[0].Population > 0);
        Assert.Equal(last - 3, saves.Single(s => s.Name == "Моя_ партия").Hour);

        using var next = new ColonyHost(Config);
        await next.LoadAsync(saves[0].Path);
        Assert.Equal(last, next.Latest.World.Hour);
    }

    [Fact]
    public async Task LoadingKeepsTheGameThatIsLeftAndTheFileThatIsLoaded()
    {
        var shelf = new SaveShelf(folder);
        using var host = new ColonyHost(Config);
        host.Autosave(shelf, TimeSpan.FromHours(1));
        await host.Step(5);
        string first = shelf.NextAutosave();
        await host.SaveAsync(first);
        await host.Step(5);
        await host.LoadAsync(first);
        Assert.Equal([5, 10], shelf.List().Select(s => s.Hour).Order());
        Assert.Equal(5, host.Latest.World.Hour);
    }

    [Fact]
    public void ShelfShowsDamagedFilesAndDeletesOnlyItsOwn()
    {
        var shelf = new SaveShelf(folder);
        Assert.Throws<ArgumentException>(() => shelf.PathOf("  "));
        Assert.Equal(folder, Path.GetDirectoryName(shelf.PathOf("../../чужое")));
        File.WriteAllText(shelf.PathOf("плохое"), "{ не сохранение");
        var slot = Assert.Single(shelf.List());
        Assert.Equal("файл повреждён", slot.Problem);
        Assert.Throws<ArgumentException>(() => shelf.Delete(slot with { Path = Path.Combine(Path.GetTempPath(), "x.json") }));
        shelf.Delete(slot);
        Assert.Empty(shelf.List());
    }
}
