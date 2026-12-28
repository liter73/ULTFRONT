using System;
using System.Collections.Generic;
using System.Linq;

namespace Ultfront.Simulation.Colony;

/// <summary>Households of a city by what they live on: owners and officials, people with a lasting job, people without one.</summary>
public enum FamilyGroup { Wealthy, Working, Poor }

/// <summary>
/// One group of households: its own money, larder and purchases. Together the three groups hold exactly the city's household
/// account and stock; children and the elderly live with the families of working age.
/// </summary>
public sealed class Family
{
    public long People { get; set; }
    public long Cash { get; set; }
    public long IncomeToday { get; set; }
    public long IncomeYesterday { get; set; }
    public int WellbeingPermille { get; set; } = 1000;
    /// <summary>The living standard these families have grown used to; falling below it hurts, rising above it pleases.</summary>
    public int HabitPermille { get; set; } = 1000;
    /// <summary>How much of food, heating and other necessities they really had yesterday.</summary>
    public int BasicPermille { get; set; } = 1000;
    public long[] Stock { get; set; } = [];
    /// <summary>Paid for and on the way.</summary>
    public long[] Ordered { get; set; } = [];
    public long[] Planned { get; set; } = [];
    public long[] ConsumeCarry { get; set; } = [];
    public long[] RequiredToday { get; set; } = [];
    public long[] ConsumedToday { get; set; } = [];
}

public sealed partial class ColonyWorld
{
    public const int FamilyCount = 3;
    private Family[] NewFamilies() => Enumerable.Range(0, FamilyCount).Select(_ => new Family
    {
        Stock = Goods(), Ordered = Goods(), Planned = Goods(), ConsumeCarry = Goods(), RequiredToday = Goods(), ConsumedToday = Goods()
    }).ToArray();

    /// <summary>People of each family group: earners of the group and their share of children and pensioners.</summary>
    private static long[] FamilyPeople(City city)
    {
        long[] earners = [city.Leaders + city.Owners, city.StableWorkers + PublicStaff(city), Recent(city) + Unemployed(city)];
        long dependants = city.Population - city.LaborForce;
        if (earners.Sum() == 0) return [0, 0, dependants];
        long[] kin = Split(dependants, earners);
        for (int i = 0; i < FamilyCount; i++) kin[i] += earners[i];
        return kin;
    }

    private static int NeedTier(ColonyConfig config, City city, int family) =>
        family == (int)FamilyGroup.Wealthy ? Math.Min(city.Tier + 1, config.Tiers.Length - 1) : city.Tier;

    private long NeedPerDay(City city, int family, int need) =>
        checked(city.Families[family].People * Config.Needs[need].GramsPerCapitaDay[NeedTier(Config, city, family)]);

    /// <summary>
    /// Brings what the groups hold in line with a total that something else changed (a migrant's savings, spoilage, a loan to
    /// private capital): a surplus is shared by the given weights, a loss is taken in proportion to what each holds.
    /// </summary>
    private static void Fit(long total, long[] held, long[] weights)
    {
        long sum = held.Sum();
        if (sum == total) return;
        if (sum < total)
        {
            long[] extra = Split(total - sum, weights.Any(w => w > 0) ? weights : [0, 1, 0]);
            for (int i = 0; i < held.Length; i++) held[i] += extra[i];
            return;
        }
        long[] loss = Split(sum - total, held);
        for (int i = 0; i < held.Length; i++) held[i] -= loss[i];
    }

    private static void FitGoods(long[] total, Family[] families, Func<Family, long[]> of, int g, long[] people)
    {
        long sum = 0;
        foreach (var f in families) sum += of(f)[g];
        if (sum == total[g]) return;
        long[] held = families.Select(f => of(f)[g]).ToArray();
        Fit(total[g], held, people);
        for (int i = 0; i < held.Length; i++) of(families[i])[g] = held[i];
    }

    private void Reconcile(City city)
    {
        var f = city.Families;
        long[] people = f.Select(x => x.People).ToArray();
        long balance = State.Ledger.Balance(Ledger.CityAccount(city.Id));
        if (f.Sum(x => x.Cash) != balance)
        {
            long[] cash = f.Select(x => x.Cash).ToArray();
            Fit(balance, cash, people);
            for (int i = 0; i < FamilyCount; i++) f[i].Cash = cash[i];
        }
        for (int g = 0; g < goodCount; g++)
        {
            FitGoods(city.Stock, f, x => x.Stock, g, people);
            FitGoods(city.InTransit, f, x => x.Ordered, g, people);
            FitGoods(city.Planned, f, x => x.Planned, g, people);
        }
    }

    /// <summary>People change groups when they find or lose work, and take their share of money and supplies along.</summary>
    private void Regroup(City city)
    {
        Reconcile(city);
        long[] now = FamilyPeople(city), before = city.Families.Select(f => f.People).ToArray();
        long[] joined = now.Zip(before, (n, b) => Math.Max(0, n - b)).ToArray();
        long[] weights = joined.Any(j => j > 0) ? joined : now;
        void Move(Func<Family, long> read, Action<Family, long> write)
        {
            long pool = 0;
            for (int i = 0; i < FamilyCount; i++)
            {
                if (now[i] >= before[i]) continue;
                long have = read(city.Families[i]), leave = (long)((Int128)have * (before[i] - now[i]) / before[i]);
                write(city.Families[i], have - leave); pool += leave;
            }
            if (pool == 0) return;
            long[] parts = Split(pool, weights);
            for (int i = 0; i < FamilyCount; i++) write(city.Families[i], read(city.Families[i]) + parts[i]);
        }
        Move(f => f.Cash, (f, v) => f.Cash = v);
        for (int g = 0; g < goodCount; g++)
        {
            int good = g;
            Move(f => f.Stock[good], (f, v) => f.Stock[good] = v);
            Move(f => f.Ordered[good], (f, v) => f.Ordered[good] = v);
        }
        for (int i = 0; i < FamilyCount; i++) city.Families[i].People = now[i];
    }

    /// <summary>Money attributed to categories lands with the families of those categories.</summary>
    private static void Credit(City city, long[] byCategory)
    {
        long[] share = Split(byCategory[(int)SocialCategory.SocialClass], city.Families.Any(f => f.People > 0) ? city.Families.Select(f => f.People).ToArray() : [0, 1, 0]);
        share[(int)FamilyGroup.Wealthy] += byCategory[(int)SocialCategory.Elite] + byCategory[(int)SocialCategory.Bourgeoisie];
        share[(int)FamilyGroup.Working] += byCategory[(int)SocialCategory.Proletariat] + byCategory[(int)SocialCategory.CreativeClass] +
            byCategory[(int)SocialCategory.SecurityApparatus] + byCategory[(int)SocialCategory.Army];
        share[(int)FamilyGroup.Poor] += byCategory[(int)SocialCategory.Precariat];
        for (int i = 0; i < FamilyCount; i++) { city.Families[i].Cash += share[i]; city.Families[i].IncomeToday += share[i]; }
    }

    /// <summary>Who among the families bought these grams: by their plans, each paying for its own part.</summary>
    private long[] Charge(City city, int g, long grams, long cost)
    {
        long[] planned = city.Families.Select(f => f.Planned[g]).ToArray();
        long[] parts = Split(grams, planned.Any(p => p > 0) ? planned : [0, 1, 0]), pay = Split(cost, parts);
        for (int i = 0; i < FamilyCount; i++)
        {
            var f = city.Families[i];
            f.Planned[g] = Math.Max(0, f.Planned[g] - parts[i]);
            f.Cash -= pay[i];
        }
        // A price above the planned one can cost a family more than it has; the others in town lend it the difference.
        long debt = 0;
        foreach (var f in city.Families) if (f.Cash < 0) { debt -= f.Cash; f.Cash = 0; }
        if (debt > 0)
        {
            long[] loan = Split(debt, city.Families.Select(f => f.Cash).ToArray());
            for (int i = 0; i < FamilyCount; i++) city.Families[i].Cash = Math.Max(0, city.Families[i].Cash - loan[i]);
        }
        return parts;
    }

    /// <summary>Delivered cargo leaves the orders and fills the larders of those who paid for it; part of it may have spoiled.</summary>
    private static void Receive(City city, int g, long[] shares, long arrived)
    {
        long ordered = shares.Sum();
        long[] claims = city.Families.Select(f => f.Ordered[g]).ToArray();
        if (claims.Sum() < ordered) return; // Settled by the next reconciliation.
        long[] parts = shares.Zip(claims).All(x => x.First <= x.Second) ? shares : Split(ordered, claims), got = Split(arrived, parts);
        for (int i = 0; i < FamilyCount; i++) { city.Families[i].Ordered[g] -= parts[i]; city.Families[i].Stock[g] += got[i]; }
    }

    // ---------- Hourly household consumption ----------

    private void Consume()
    {
        int bufferHours = Config.Market.HouseholdBufferHours;
        foreach (var city in State.Cities)
        {
            Reconcile(city);
            for (int n = 0; n < Config.Needs.Length; n++)
            {
                var need = Config.Needs[n];
                int g = needGood[n];
                long eatenByAll = 0;
                for (int i = 0; i < FamilyCount; i++)
                {
                    var f = city.Families[i];
                    long perDay = NeedPerDay(city, i, n);
                    if (perDay == 0) continue;
                    long total = checked(perDay + f.ConsumeCarry[g]), required = total / HoursPerDay;
                    f.ConsumeCarry[g] = total % HoursPerDay;
                    f.RequiredToday[g] += required;
                    city.RequiredToday[g] += required;
                    if (IsService(g)) continue;
                    long want = required;
                    if (need.ComfortPermille > 0) want += Math.Max(0, f.Stock[g] - perDay * bufferHours / HoursPerDay) / HoursPerDay;
                    long eaten = Math.Min(want, f.Stock[g]);
                    f.Stock[g] -= eaten;
                    f.ConsumedToday[g] += eaten;
                    eatenByAll += eaten;
                }
                if (eatenByAll == 0) continue;
                TakeStock(city.Stock, city.Lots, g, eatenByAll);
                State.Consumed[g] = checked(State.Consumed[g] + eatenByAll);
                city.ConsumedToday[g] += eatenByAll;
            }
        }
    }

    // ---------- Daily plans and living standards ----------

    /// <summary>Living standard of each group from what it had of what it needed; the city's is the average over people.</summary>
    private void MeasureLiving(City city)
    {
        int serviceNeeds = Math.Max(1, needGood.Count(IsService));
        long sum = 0;
        foreach (var f in city.Families)
        {
            long weighted = 0, weights = 0, basic = 0, basics = 0;
            for (int n = 0; n < Config.Needs.Length; n++)
            {
                int g = needGood[n];
                long required = f.RequiredToday[g];
                if (required == 0) continue;
                int cap = Config.Needs[n].ComfortPermille > 0 ? 1500 : 1000;
                long satisfaction = Math.Min(cap, (long)((Int128)f.ConsumedToday[g] * 1000 / required));
                // All services together count as one comfort.
                int weight = IsService(g) ? 1 : (Config.Needs[n].Basic ? 2 : 1) * serviceNeeds;
                weighted += satisfaction * weight; weights += weight;
                if (Config.Needs[n].Basic) { basic += satisfaction; basics++; }
            }
            f.WellbeingPermille = weights == 0 ? 1000 : (int)(weighted / weights);
            f.BasicPermille = basics == 0 ? 1000 : (int)(basic / basics);
            f.HabitPermille = Step(f.HabitPermille, f.WellbeingPermille, 60);
            sum = checked(sum + f.People * f.WellbeingPermille);
            Array.Clear(f.RequiredToday); Array.Clear(f.ConsumedToday);
            f.IncomeYesterday = f.IncomeToday; f.IncomeToday = 0;
        }
        long people = city.Families.Sum(f => f.People);
        city.WellbeingPermille = people == 0 ? 1000 : (int)(sum / people);
    }

    /// <summary>One day's move of a slow value towards its target: a fraction of the gap, but at least one unit.</summary>
    private static int Step(int value, int target, int days)
    {
        int gap = target - value;
        return gap == 0 ? value : value + Math.Sign(gap) * Math.Max(1, Math.Abs(gap) / days);
    }

    private void PlanHouseholds()
    {
        foreach (var city in State.Cities) PlanCity(city);
    }

    private void PlanCity(City city)
    {
        Reconcile(city);
        Array.Clear(city.Planned);
        city.BudgetToday = 0;
        for (int i = 0; i < FamilyCount; i++)
        {
            city.BudgetToday += PlanFamily(city, i);
            for (int g = 0; g < goodCount; g++) city.Planned[g] += city.Families[i].Planned[g];
        }
    }

    /// <summary>
    /// Linear expenditure system (Stone–Geary): a family group first budgets the subsistence quantities of every active
    /// need, then refills a small buffer, then splits what is left of the day's budget over comfort goods by fixed shares.
    /// </summary>
    private long PlanFamily(City city, int family)
    {
        var m = Config.Market;
        var f = city.Families[family];
        int tier = NeedTier(Config, city, family);
        long budget = Math.Min(f.Cash, f.IncomeYesterday + f.Cash / 10), left = budget;
        Array.Clear(f.Planned);
        // First what is used up today: necessities, the rest of the living minimum, everything else; only then reserves. Money must not wait for a reserve
        // of a scarce good while other goods stay on the shelves.
        bool Afford(int rank, bool reserve)
        {
            var want = new long[goodCount];
            long cost = 0;
            for (int n = 0; n < Config.Needs.Length; n++)
            {
                if ((Config.Needs[n].Basic ? 0 : Config.Needs[n].LivingMinimum ? 1 : 2) != rank) continue;
                int g = needGood[n];
                long perDay = NeedPerDay(city, family, n), have = f.Stock[g] + f.Ordered[g];
                // A day and a quarter: the last hours of today's stock must last until tomorrow's purchases arrive.
                long today = IsService(g) ? perDay : Math.Max(0, perDay * 5 / 4 - have);
                // Services cannot be bought ahead.
                want[g] = reserve && IsService(g) ? 0 : reserve ? Math.Max(0, perDay + perDay * m.HouseholdBufferHours / HoursPerDay - have - today) : today;
                cost = checked(cost + Value(want[g], city.LastPrice[g]));
            }
            for (int g = 0; g < goodCount; g++) f.Planned[g] += cost <= left ? want[g] : (long)((Int128)want[g] * left / cost);
            left = Math.Max(0, left - cost);
            return left > 0;
        }
        if (!Afford(0, false) || !Afford(1, false) || !Afford(2, false) || !Afford(0, true) || !Afford(1, true) || !Afford(2, true)) return budget;
        int shares = 0;
        foreach (var need in Config.Needs) if (need.GramsPerCapitaDay[tier] > 0) shares += need.ComfortPermille;
        if (shares == 0 || f.People == 0) return budget;
        for (int n = 0; n < Config.Needs.Length; n++)
        {
            var need = Config.Needs[n];
            if (need.ComfortPermille == 0 || need.GramsPerCapitaDay[tier] == 0) continue;
            int g = needGood[n];
            f.Planned[g] += (long)((Int128)(left * need.ComfortPermille / shares) * 1000 / Math.Max(1, city.LastPrice[g]));
        }
        return budget;
    }
}
