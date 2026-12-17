using Ultfront.Simulation.Colony;
using Xunit;

namespace Ultfront.Simulation.Tests;

public class SeamTests
{
    [Fact]
    public void SeamAndCornerParcelsAgreeWithPicking()
    {
        var grid = new PlanetGrid(236);
        for (int face = 0; face < 6; face++)
        foreach (int i in new[] { 0, 117, 235 })
        foreach (int j in new[] { 0, 117, 235 })
        {
            int id = (face * 236 + j) * 236 + i;
            var site = grid.Survey(id);
            var vertices = grid.ParcelOutline(id);
            Assert.True(vertices.Length >= 3);
            foreach (var corner in vertices)
                Assert.Equal(id, grid.ParcelAt(Geography.Between(site, corner, .999)));
        }
    }

    [Fact]
    public void MineKeepsTheClickedPosition()
    {
        var world = ColonyWorlds.New();
        var plot = ColonyWorlds.FreePlots(world, "coal", world.Capital.Position)
            .First(p => ColonyWorlds.Km(world, p, world.Capital.Position) > 10);
        var at = world.Grid.Survey(plot.Cell).Offset(.1, .0003);
        Assert.True(world.BuildEnterprise("coal-mine", at).Ok);
        Assert.True(world.State.Projects.Last().Position.AngleTo(at) < 1e-8);
    }
}
