using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace Ultfront.Simulation.Colony;

/// <summary>Unit direction from the planet centre. +Y is north, longitude 0 lies on +Z, +X is east.</summary>
public readonly record struct Dir(double X, double Y, double Z)
{
    public static Dir FromLatLon(double latitudeDeg, double longitudeDeg)
    {
        double lat = latitudeDeg * Math.PI / 180, lon = longitudeDeg * Math.PI / 180;
        return new Dir(Math.Cos(lat) * Math.Sin(lon), Math.Sin(lat), Math.Cos(lat) * Math.Cos(lon));
    }
    [JsonIgnore] public double Length => Math.Sqrt(X * X + Y * Y + Z * Z);
    public Dir Normalized()
    {
        double length = Length;
        if (!(length > 1e-12) || !double.IsFinite(length)) throw new ArgumentException("Direction must be finite and non-zero.");
        return new Dir(X / length, Y / length, Z / length);
    }
    public double Dot(Dir other) => X * other.X + Y * other.Y + Z * other.Z;
    public Dir Cross(Dir o) => new(Y * o.Z - Z * o.Y, Z * o.X - X * o.Z, X * o.Y - Y * o.X);
    [JsonIgnore] public double LatitudeDeg => Math.Asin(Math.Clamp(Y, -1, 1)) * 180 / Math.PI;
    [JsonIgnore] public double LongitudeDeg => Math.Atan2(X, Z) * 180 / Math.PI;
    /// <summary>Angle in radians; atan2 form stays accurate for very close points.</summary>
    public double AngleTo(Dir other) => Math.Atan2(Cross(other).Length, Math.Clamp(Dot(other), -1, 1));
    /// <summary>Point at the given bearing (radians from north, clockwise) and angular distance.</summary>
    public Dir Offset(double bearing, double angle)
    {
        Dir north = new Dir(0, 1, 0);
        Dir east = north.Cross(this);
        if (east.Length < 1e-9) east = new Dir(1, 0, 0);
        east = east.Normalized();
        Dir up = Cross(east).Normalized();
        double s = Math.Sin(angle), c = Math.Cos(angle);
        double n = Math.Cos(bearing) * s, e = Math.Sin(bearing) * s;
        return new Dir(X * c + up.X * n + east.X * e, Y * c + up.Y * n + east.Y * e, Z * c + up.Z * n + east.Z * e).Normalized();
    }
}

public enum Owner { State, Private }
public enum EnterpriseStatus { Working, NoWorkers, NoInputs, NoCash, StorageFull, Depleted, Overstocked, Maintenance, ResourceRecovering, Suspended, Strike, Closing }
public enum ProjectKind { Enterprise, City, Road, Upgrade, Housing, Demolition }
public enum BuyerKind { City, Enterprise, Project, Foreign, Depot, Hub, Warehouse }

/// <summary>Money accounts. Every transfer moves an amount between two accounts, so the sum of all balances
/// is always zero: the galaxy account (outside the star system) is the only one allowed below zero.</summary>
public sealed class Ledger
{
    public const long Galaxy = 1, Treasury = 2, Investors = 3, Carrier = 4, Transit = 5;
    public const string CurrencyCode = "CR";
    // Low two bits identify the owner. Negative values cannot overlap legacy or system accounts.
    public static long CityAccount(long city) => checked(-4 * city);
    public static long EnterpriseAccount(long enterprise) => checked(-4 * enterprise - 1);
    public static long ProjectAccount(long project) => checked(-4 * project - 2);
    public static long Entity(long account) => -(account / 4);
    public static long Kind(long account) => account < 0 ? -(account % 4) : -1;
    internal static bool IsAccountId(long account) =>
        account is Galaxy or Treasury or Investors or Carrier or Transit || Kind(account) is >= 0 and <= 2 && Entity(account) > 0;
    public SortedDictionary<long, long> Balances { get; set; } = new();

    public long Balance(long account) => Balances.TryGetValue(account, out long value) ? value : 0;
    public void Transfer(long from, long to, long amount)
    {
        if (amount < 0 || from == to || !IsAccountId(from) || !IsAccountId(to))
            throw new ArgumentException("Transfer needs a nonnegative amount between two valid accounts.");
        if (amount == 0) return;
        if (from != Galaxy && Balance(from) < amount) throw new InvalidOperationException($"Account {from} cannot pay {amount}.");
        long fromBalance = checked(Balance(from) - amount);
        long toBalance = checked(Balance(to) + amount);
        Balances[from] = fromBalance;
        Balances[to] = toBalance;
    }
    /// <summary>Pays at most what the account holds; returns the amount actually moved.</summary>
    public long TransferUpTo(long from, long to, long amount)
    {
        long paid = from == Galaxy ? amount : Math.Min(amount, Math.Max(0, Balance(from)));
        Transfer(from, to, paid);
        return paid;
    }
    public long Sum()
    {
        Int128 sum = 0;
        foreach (long value in Balances.Values) sum += value;
        return checked((long)sum);
    }
}

/// <summary>
/// A continuous zone of one resource made of grid plots (see <see cref="PlanetGrid"/>). Every plot has its own owner
/// and its own reserve; at most one mine stands on a plot. Arrays are parallel to <see cref="Cells"/>.
/// </summary>
public sealed class Basin
{
    public long Id { get; set; }
    public int Good { get; set; }
    public Dir Center { get; set; }
    /// <summary>Nominal diameter the shape was grown from; the real outline is irregular.</summary>
    public double SizeKm { get; set; }
    public int[] Cells { get; set; } = [];
    public long[] InitialGrams { get; set; } = [];
    public long[] RemainingGrams { get; set; } = [];
    public Owner[] Owners { get; set; } = [];
}

public sealed class City
{
    public int StreetLevel { get; set; }
    public FreightHub Hub { get; set; } = new();
    public List<StockLot> Lots { get; set; } = [];
    public long RegionId { get; set; }
    public long Id { get; set; }
    public string Name { get; set; } = "";
    public Dir Position { get; set; }
    public long FoundedHour { get; set; }
    public long Population { get; set; }
    public long GrowthCarry { get; set; }
    public int Tier { get; set; }
    public int WellbeingPermille { get; set; } = 1000;
    /// <summary>Working-age residents; the rest of the population (children, retired, dependants) does not work.</summary>
    public long LaborForce { get; set; }
    public long Employed { get; set; }
    /// <summary>State leadership living here: colony or city administration and directors of state enterprises.</summary>
    public long Leaders { get; set; }
    /// <summary>Owners and managers of the private enterprises of this city.</summary>
    public long Owners { get; set; }
    /// <summary>Workers who have kept a job for the whole stable period.</summary>
    public long StableWorkers { get; set; }
    /// <summary>Recently hired workers by days since hiring (index 0 = today); the last slot becomes stable next day.</summary>
    public long[] RecentByDay { get; set; } = [];
    /// <summary>Today's household income attributed to social category × income source (see SocialCategory, IncomeSource).</summary>
    public long[] CategoryIncomeToday { get; set; } = [];
    /// <summary>Closed days of attributed income, a ring of InfluenceWindowDays rows of CategoryIncomeToday.</summary>
    public long[] IncomeLog { get; set; } = [];
    public long[] Stock { get; set; } = [];
    public long[] InTransit { get; set; } = [];
    public long[] Planned { get; set; } = [];
    public long[] RequiredToday { get; set; } = [];
    public long[] ConsumedToday { get; set; } = [];
    public long[] RequiredYesterday { get; set; } = [];
    public long[] ConsumedYesterday { get; set; } = [];
    /// <summary>Last delivered price per kg (milli-credits) seen by these households, used for planning.</summary>
    public long[] LastPrice { get; set; } = [];
    public long IncomeToday { get; set; }
    public long IncomeYesterday { get; set; }
    public long SpentToday { get; set; }
    public long SpentYesterday { get; set; }
    public long BudgetToday { get; set; }
    /// <summary>Residents too young to work; Adults = Population − Children − Elders.</summary>
    public long Children { get; set; }
    public long Elders { get; set; }
    public long[] LifeCarry { get; set; } = [];
    public Vitals Vitals { get; set; } = new();
    /// <summary>Household groups in FamilyGroup order; their money and stocks add up to the city's.</summary>
    public Family[] Families { get; set; } = [];
    /// <summary>Homes (places for one resident) rented out by the state and by private capital.</summary>
    public long StateHomes { get; set; }
    public long PrivateHomes { get; set; }
    /// <summary>Rent per resident and day, milli-credits.</summary>
    public long RentPerDay { get; set; }
    public long RentPaidYesterday { get; set; }
    public long Teachers { get; set; }
    public long Medics { get; set; }
    public long Police { get; set; }
    /// <summary>Share of the public staff's wages the treasury really paid yesterday.</summary>
    public int PublicPaidPermille { get; set; } = 1000;
    public int SkillPermille { get; set; }
    public int HealthPermille { get; set; }
    public int OrderPermille { get; set; }
    /// <summary>Mood of each social category (0..1000) and what it still remembers of past decisions.</summary>
    public int[] Mood { get; set; } = [];
    public int[] Memory { get; set; } = [];
    public int[] AngryDays { get; set; } = [];
    public int CalmDays { get; set; }
    /// <summary>First hour at which a situation of each kind may arise again.</summary>
    public long[] NextSituation { get; set; } = [];
    public long EpidemicUntil { get; set; }
    public long QuarantineUntil { get; set; }
    public long DriveUntil { get; set; }
}

public sealed class Enterprise
{
    public List<StockLot> Lots { get; set; } = [];
    public int ConditionPermille { get; set; } = 1000;
    public long WearCarry { get; set; }
    public long RenewableGrams { get; set; }
    public long RenewableCapacity { get; set; }
    public long WorkCostCarry { get; set; }
    public long ProductionCostToday { get; set; }
    public long ProductionCostYesterday { get; set; }
    public long SoldCostToday { get; set; }
    public long SoldCostYesterday { get; set; }
    public long IdleCostToday { get; set; }
    public long IdleCostYesterday { get; set; }
    public long MaintenanceToday { get; set; }
    public long MaintenanceYesterday { get; set; }
    public long WasteToday { get; set; }
    public long WasteYesterday { get; set; }
    public long SpoilageCostToday { get; set; }
    public long SpoilageCostYesterday { get; set; }
    public int UnfundedDays { get; set; }
    public bool OwnerCoveredToday { get; set; }
    public ProductionRun? LastBatch { get; set; }
    public bool Suspended { get; set; }
    /// <summary>The state is pulling it down: it never works again, sells what it holds and disappears.</summary>
    public bool Closing { get; set; }
    /// <summary>Last hour of the sale after the building is down; 0 before that.</summary>
    public long SaleEnds { get; set; }
    public long Id { get; set; }
    public string Type { get; set; } = "";
    public Owner Owner { get; set; }
    public long CityId { get; set; }
    public Dir Position { get; set; }
    /// <summary>Basin plot a mine stands on; null for enterprises near a city.</summary>
    public int? Cell { get; set; }
    /// <summary>Expansion level: each level adds the type's worker places (and so output at full staff).</summary>
    public int Level { get; set; } = 1;
    public long Workers { get; set; }
    public long Wage { get; set; }
    /// <summary>Unused worker-hours; for a service firm, the service it can still sell this hour.</summary>
    public long WorkCarry { get; set; }
    public EnterpriseStatus Status { get; set; }
    public long[] Stock { get; set; } = [];
    public long[] InTransit { get; set; } = [];
    /// <summary>Asking price per kg (milli-credits) for each output good; zero for goods it does not sell.</summary>
    public long[] Price { get; set; } = [];
    public long[] LastInputPrice { get; set; } = [];
    /// <summary>Grams buyers wanted from this seller today but could not get (it was their cheapest source).</summary>
    public long[] UnmetToday { get; set; } = [];
    public long[] UnmetYesterday { get; set; } = [];
    public long[] SoldToday { get; set; } = [];
    /// <summary>Its share of what plants and building sites had ordered but not received by the end of the day.</summary>
    public long[] Orders { get; set; } = [];
    /// <summary>Usual sales per day by good: the average its managers plan staff by.</summary>
    public long[] UsualSales { get; set; } = [];
    public long ProducedToday { get; set; }
    public long ProducedYesterday { get; set; }
    public long RevenueToday { get; set; }
    public long RevenueYesterday { get; set; }
    public long CostsToday { get; set; }
    public long CostsYesterday { get; set; }
    public long TaxYesterday { get; set; }
    public long DividendYesterday { get; set; }
}

public sealed class Project
{
    public LineDesign? Line { get; set; }
    public long RepairRoadId { get; set; }
    public int Bridges { get; set; }
    public double RoadWorkKm { get; set; }
    public GoodsOrder? Order { get; set; }
    public List<StockLot> Lots { get; set; } = [];
    public long Id { get; set; }
    public ProjectKind Kind { get; set; }
    public string Type { get; set; } = "";
    public string Name { get; set; } = "";
    public Owner Owner { get; set; }
    public Dir Position { get; set; }
    public Dir End { get; set; }
    public int? Cell { get; set; }
    /// <summary>Enterprise being expanded, for upgrade projects.</summary>
    public long? EnterpriseId { get; set; }
    public long CityId { get; set; }
    public long SteelRequired { get; set; }
    public long SteelDelivered { get; set; }
    public long SteelInTransit { get; set; }
    public int HoursLeft { get; set; }
    public int HoursTotal { get; set; }
    /// <summary>Price of the whole work; the builders get it hour by hour, so the unpaid rest is still on the site's account.</summary>
    public long WorkCost { get; set; }
    public long WorkPaid { get; set; }
    /// <summary>The owner gave the project up: the site is taken apart and its steel sold.</summary>
    public bool Cancelled { get; set; }
    public long SalePrice { get; set; }
    public long SaleEnds { get; set; }
}

public sealed class RoadNode
{
    public long Id { get; set; }
    public Dir Position { get; set; }
}

public sealed class Road
{
    public bool Damaged { get; set; }
    public bool Closed { get; set; }
    public long WearGrams { get; set; }
    public int Bridges { get; set; }
    public double WorkKm { get; set; }
    public long Id { get; set; }
    public long A { get; set; }
    public long B { get; set; }
    public double LengthKm { get; set; }
    public SortedDictionary<long,long> Entries { get; set; } = new();
    public long FlowYesterday { get; set; }
    public long FlowToday { get; set; }
}

public sealed record JourneyLeg(Dir From, Dir To, double Start, double End, long Road);

public sealed record Shipment
{
    public long? DivertAt { get; set; }
    public Dir SafeNode { get; set; }
    public long TripId { get; set; }
    public int Need { get; set; }
    public long LineId { get; set; }
    public long FeederIn { get; set; }
    public long FeederOut { get; set; }
    public long CarrierAccount { get; set; }
    public long OrderId { get; set; }
    public long[] FamilyShares { get; set; } = [];
    public int OrderLine { get; set; }
    public List<StockLot> Lots { get; set; } = [];
    public long Id { get; set; }
    public int Good { get; set; }
    public long Grams { get; set; }
    public BuyerKind BuyerKind { get; set; }
    public long BuyerId { get; set; }
    public long DepartHour { get; set; }
    public JourneyLeg[] Path { get; set; } = [];
    public long ArriveHour { get; set; }
    public Dir From { get; set; }
    public Dir To { get; set; }
    public bool ViaRoad { get; set; }
    public bool Galactic { get; set; }
}

public sealed record ColonyEvent(long Hour, string Text);

/// <summary>Complete mutable world state; serialized as-is for saves and state hashes.</summary>
public sealed class ColonyState
{
    public OilLedger Oil { get; set; } = new();
    public const int CurrentSchemaVersion = 15;
    public FluidFrame? Environment { get; set; }
    public bool NaturalLandscape { get; set; }
    public int SchemaVersion { get; set; } = CurrentSchemaVersion;
    /// <summary>Zero identifies older saves written before the reference catalog was introduced.</summary>
    public int CatalogVersion { get; set; }
    public long NextOrderId { get; set; } = 1;
    public List<GoodsOrder> Orders { get; set; } = [];
    public long[] Reclassified { get; set; } = [];
    public long NextLotId { get; set; } = 1;
    public long[] Spoiled { get; set; } = [];
    /// <summary>Unmet demand per good that buyers could pay for, grams per day.</summary>
    public long[] Shortage { get; set; } = [];
    /// <summary>How far the colony's purchases have pushed outside prices above their opening level, permille.</summary>
    public long[] GalacticPressure { get; set; } = [];
    /// <summary>What the best project open to private capital costs; 0 when nothing is worth building.</summary>
    public long CapitalGoal { get; set; }
    /// <summary>Money issued to keep the living minimum paid when the treasury was empty; it cheapens the colony's credit abroad.</summary>
    public long Emitted { get; set; }
    public string[] GoodIds { get; set; } = [];
    public ulong Seed { get; set; }
    public long Hour { get; set; }
    public long NextId { get; set; } = 1;
    public Ledger Ledger { get; set; } = new();
    public List<Basin> Basins { get; set; } = [];
    public List<Region> Regions { get; set; } = [];
    public List<Neighbor> Neighbors { get; set; } = [];
    public List<City> Cities { get; set; } = [];
    public List<Enterprise> Enterprises { get; set; } = [];
    public List<Project> Projects { get; set; } = [];
    public List<RoadNode> RoadNodes { get; set; } = [];
    public List<TransportLine> Lines { get; set; } = [];
    public List<Road> Roads { get; set; } = [];
    public List<Shipment> Shipments { get; set; } = [];
    public ConstructionFleet? Fleet { get; set; }
    /// <summary>Average traded price per kg seen across the market (milli-credits), per good.</summary>
    public long[] MarketPrice { get; set; } = [];
    public long[] TradedToday { get; set; } = [];
    public long[] TradedValueToday { get; set; } = [];
    public long[] TradedYesterday { get; set; } = [];
    public long[] ImportedToday { get; set; } = [];
    public long[] ImportedYesterday { get; set; } = [];
    public long ImportSpendToday { get; set; }
    public long ImportSpendYesterday { get; set; }
    public long StateIncomeToday { get; set; }
    public long StateIncomeYesterday { get; set; }
    public long StateSpendingYesterday { get; set; }
    public long SubsidiesToday { get; set; }
    public long SubsidiesYesterday { get; set; }
    /// <summary>State income of the last closed days (ring of InfluenceWindowDays), for the administration channel.</summary>
    public long[] StateIncomeLog { get; set; } = [];
    /// <summary>Current level of every policy, in PolicyKind order, and the hour it was last changed (-1: never).</summary>
    public int[] Policies { get; set; } = [];
    public long[] PolicyHour { get; set; } = [];
    public List<Situation> Situations { get; set; } = [];
    /// <summary>No private building until this hour: the price of forbidding capital to leave.</summary>
    public long CapitalFrozenUntil { get; set; }
    /// <summary>After a purge nobody steals from the treasury until this hour.</summary>
    public long CleanUntil { get; set; }
    public long CorruptionYesterday { get; set; }
    public long HiredToday { get; set; }
    public long StabilizedToday { get; set; }
    public long LostStableToday { get; set; }
    /// <summary>Daily society records: every day of the last HistoryDays, every 30th day before that.</summary>
    public List<SocietyDay> SocietyHistory { get; set; } = [];
    /// <summary>Goods that entered the system from outside (start stocks, colonist packs, galactic imports), in grams.</summary>
    public long[] ExternalInflow { get; set; } = [];
    /// <summary>Goods that left the economy by consumption, construction or wear, in grams.</summary>
    public long[] Consumed { get; set; } = [];
    public long[] Produced { get; set; } = [];
    public List<ColonyEvent> Events { get; set; } = [];
    /// <summary>Money journal of the open day: transfers summed by accounts, reason and good (docs/rules/finance.md).</summary>
    public List<JournalLine> JournalToday { get; set; } = [];
    /// <summary>Closed journal days, the last FinanceRules.JournalDays of them.</summary>
    public List<JournalDay> Journal { get; set; } = [];
    /// <summary>Money of each sector just before the oldest kept journal day.</summary>
    public long[] JournalBase { get; set; } = [];
    /// <summary>Account checkpoint immediately before the oldest retained journal day; null in older saves.</summary>
    public SortedDictionary<long, long>? JournalAccountBase { get; set; }
    public long OpenJournalDay { get; set; }
    public CashHistory? PaymentHistory { get; set; }
    /// <summary>Every account's money at the start of the open day.</summary>
    public SortedDictionary<long, long> DayOpening { get; set; } = new();
}
