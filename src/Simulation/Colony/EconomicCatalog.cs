using System;
using System.Collections.Generic;
using System.Linq;

namespace Ultfront.Simulation.Colony;

/// <summary>Physical, energy, digital and service quantities have distinct units.</summary>
public enum CatalogUnit
{
    Gram, Piece, Joule, License, Dataset, TonneKilometre, PassengerKilometre,
    TonneHour, Tonne, Transaction, Hour, Byte, StudentHour, Visit, BedDay,
    SquareMetre, SquareMetreDay, CubicMetre, Meal, PersonHour, Contract
}

public enum DeliveryMode { Stock, Network, Digital, Local, Transport }
public enum CommodityKind { RawMaterial, Intermediate, ConsumerGood, CapitalGood, NetworkEnergy, DigitalGood, Recyclable }

public sealed record CatalogGroup(string Id, string Name, int ItemCount);
public sealed record CatalogGood(string Id, string Name, string IndustryId, CommodityKind Kind,
    CatalogUnit Unit, DeliveryMode Delivery, bool Perishable, string? ActiveGoodId = null)
{
    public bool IsStorable => Delivery == DeliveryMode.Stock;
}
public sealed record CatalogService(string Id, string Name, string GroupId, CatalogUnit Unit, DeliveryMode Delivery);

/// <summary>
/// Target nomenclature. Only ColonyConfig.Goods are simulated and have stock slots.
/// A catalog link identifies an existing mass good without duplicating its price or balance.
/// </summary>
public sealed record EconomicCatalog(int Version, CatalogGroup[] Industries, CatalogGroup[] ServiceGroups,
    CatalogGood[] Goods, CatalogService[] Services)
{
    public const int CurrentVersion = 1;

    public void Validate(IEnumerable<GoodDefinition> activeGoods)
    {
        if (Version != CurrentVersion || Goods is not { Length: 110 } ||
            Services is not { Length: 80 })
            throw new ArgumentException("Economic catalog version 1 requires 110 goods and 80 services.");

        var industryIds = ValidateGroups(Industries, 18, n => $"{n + 1:D2}");
        var serviceGroupIds = ValidateGroups(ServiceGroups, 16, n => ((char)('A' + n)).ToString());
        var activeIds = activeGoods.Select(g => g.Id).ToHashSet(StringComparer.Ordinal);
        var linked = new HashSet<string>(StringComparer.Ordinal);
        var ids = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < Goods.Length; i++)
        {
            var item = Goods[i];
            if (item is null) throw new ArgumentException($"Missing good g{i + 1:D3}.");
            ValidateItem(item.Id, item.Name, item.Unit, item.Delivery, $"g{i + 1:D3}", ids);
            if (!industryIds.Contains(item.IndustryId) || !Enum.IsDefined(item.Kind))
                throw new ArgumentException($"Unknown goods sector or kind: {item.Id}.");
            bool validUnit = item.Kind switch
            {
                CommodityKind.NetworkEnergy => item.Delivery == DeliveryMode.Network && item.Unit == CatalogUnit.Joule,
                CommodityKind.DigitalGood => item.Delivery == DeliveryMode.Digital && (item.Unit is CatalogUnit.License or CatalogUnit.Dataset),
                _ => item.IsStorable && (item.Unit is CatalogUnit.Gram or CatalogUnit.Piece)
            };
            if (!validUnit || (item.Perishable && !item.IsStorable))
                throw new ArgumentException($"Invalid goods delivery or unit: {item.Id}.");
            if (item.ActiveGoodId is { } active &&
                (!activeIds.Contains(active) || !linked.Add(active) || item.Unit != CatalogUnit.Gram))
                throw new ArgumentException($"Invalid or duplicate active good link: {item.Id}.");
        }
        for (int i = 0; i < Services.Length; i++)
        {
            var item = Services[i];
            if (item is null) throw new ArgumentException($"Missing service s{i + 1:D3}.");
            ValidateItem(item.Id, item.Name, item.Unit, item.Delivery, $"s{i + 1:D3}", ids);
            bool validUnit = item.Delivery switch
            {
                DeliveryMode.Transport => item.Unit is CatalogUnit.TonneKilometre or CatalogUnit.PassengerKilometre,
                DeliveryMode.Network => item.Unit is CatalogUnit.Joule or CatalogUnit.CubicMetre,
                DeliveryMode.Digital => item.Unit is CatalogUnit.Byte or CatalogUnit.Hour or CatalogUnit.Contract or CatalogUnit.Transaction,
                DeliveryMode.Local => item.Unit is CatalogUnit.TonneHour or CatalogUnit.Tonne or CatalogUnit.Transaction or CatalogUnit.Hour or
                    CatalogUnit.StudentHour or CatalogUnit.Visit or CatalogUnit.BedDay or CatalogUnit.SquareMetre or CatalogUnit.SquareMetreDay or
                    CatalogUnit.Meal or CatalogUnit.PersonHour or CatalogUnit.Contract,
                _ => false
            };
            if (!serviceGroupIds.Contains(item.GroupId) || !validUnit)
                throw new ArgumentException($"Invalid service group, delivery or unit: {item.Id}.");
        }
        foreach (var group in Industries)
            if (Goods.Count(g => g.IndustryId == group.Id) != group.ItemCount)
                throw new ArgumentException($"Incorrect goods count for industry {group.Id}.");
        foreach (var group in ServiceGroups)
            if (Services.Count(s => s.GroupId == group.Id) != group.ItemCount)
                throw new ArgumentException($"Incorrect service count for group {group.Id}.");
    }

    private static HashSet<string> ValidateGroups(CatalogGroup[] groups, int count, Func<int, string> expected)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        if (groups is null || groups.Length != count)
            throw new ArgumentException($"Economic catalog must define {count} groups.");
        for (int i = 0; i < groups.Length; i++)
        {
            var group = groups[i];
            if (group is null || group.Id != expected(i) || !ids.Add(group.Id) || string.IsNullOrWhiteSpace(group.Name) || group.ItemCount <= 0)
                throw new ArgumentException($"Invalid catalog group: {expected(i)}.");
        }
        return ids;
    }

    private static void ValidateItem(string id, string name, CatalogUnit unit, DeliveryMode delivery,
        string expectedId, HashSet<string> ids)
    {
        if (id != expectedId || !ids.Add(id) || string.IsNullOrWhiteSpace(name) ||
            !Enum.IsDefined(unit) || !Enum.IsDefined(delivery))
            throw new ArgumentException($"Invalid catalog item: {expectedId}.");
    }
}
