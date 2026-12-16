using Ultfront.Simulation.Inventory;

namespace Ultfront.Simulation.Application;

/// <summary>Explicit engineering fixture, not a campaign or implicit stock from content definitions.</summary>
public static class InventoryDemo
{
    public static InventorySetup Create() => new(
        [new("base.iron_ore", "Железная руда", "g", 1)],
        [new(new(1), "Склад сырья", new(1), new(1), 2_000_000),
         new(new(2), "Приёмный склад", new(1), new(1), 500_000)],
        [new(new(1), "base.iron_ore", 1_200_000, "inventory-demo-1:opening-stock")]);
}
