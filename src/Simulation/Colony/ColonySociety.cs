using System;
using System.Collections.Generic;
using System.Linq;

namespace Ultfront.Simulation.Colony;

/// <summary>Primary social category of a person; stable ids, localized names live in the client. See docs/rules/society.md.</summary>
public enum SocialCategory { Elite, Bourgeoisie, CreativeClass, Proletariat, Precariat, SocialClass, SecurityApparatus, Army }
/// <summary>Where household money came from: earned by work, by owning capital, by state office, or given by the state.</summary>
public enum IncomeSource { Labor, Capital, Salary, Transfer }
/// <summary>Real mechanisms that give a category weight in the colony; each is measured in its own unit and normalized separately.</summary>
public enum InfluenceChannel { Income, Property, Administration }

/// <summary>One closed day of the society: people per category, influence share per category (permille), and job transitions.</summary>
public sealed record SocietyDay(long Day, long[] Population, int[] InfluencePermille, long Hired, long Stabilized, long LostStable)
{
    /// <summary>Mood per category and support of the government, permille; empty and zero in records of older saves.</summary>
    public int[] Mood { get; init; } = [];
    public int Support { get; init; }
    public long Born { get; init; }
    public long Died { get; init; }
    public long Arrived { get; init; }
    public long Left { get; init; }
}

/// <summary>
/// Society of the whole colony measured from the current state. Channels[channel][category] are the raw channel values in
/// milli-credits: own income over the window, value of controlled enterprises, state income over the window. Shares are permille
/// and sum to exactly 1000 when the measured total is positive. CityPopulation is parallel to the state's city list.
/// </summary>
public sealed record SocietyMeasure(long[] Population, int[] PopulationPermille, long[][] Channels, long[] ChannelTotals,
    int[] InfluencePermille, long[] IncomeBySource, long[][] CityPopulation);

public sealed partial class ColonyWorld
{
    public const int CategoryCount = 8, SourceCount = 4, ChannelCount = 3;
    private static int Slot(SocialCategory category, IncomeSource source) => (int)category * SourceCount + (int)source;

    private void InitSociety(City city)
    {
        var rules = Config.Society;
        city.RecentByDay = new long[rules.StableAfterDays];
        city.CategoryIncomeToday = new long[CategoryCount * SourceCount];
        city.IncomeLog = new long[rules.InfluenceWindowDays * CategoryCount * SourceCount];
    }

    // ---------- Who stands where ----------

    /// <summary>Colony leadership in the capital, a city administration elsewhere, plus directors of the city's state enterprises.</summary>
    private long DesiredLeaders(City city)
    {
        var rules = Config.Society;
        long directors = State.Enterprises.Count(e => e.CityId == city.Id && e.Owner == Owner.State);
        return checked((city.Id == Capital.Id ? rules.CapitalLeaders : rules.CityLeaders) + rules.StateEnterpriseDirectors * directors);
    }

    /// <summary>Owners and managers grow with the size (levels) of the private enterprises tied to the city.</summary>
    private long DesiredOwners(City city) =>
        State.Enterprises.Where(e => e.CityId == city.Id && e.Owner == Owner.Private)
            .Sum(e => checked((types[e.Type].OwnersPerLevel ?? Config.Society.OwnersPerPrivateLevel) * e.Level));

    private static long Recent(City city) => city.RecentByDay.Sum();
    private static long Unemployed(City city) => city.LaborForce - city.Leaders - city.Owners - PublicStaff(city) - city.Employed;

    /// <summary>
    /// Brings the stable/recent split in line with the new number of employed: new jobs start recent; lost jobs go
    /// from the most recently hired first, and only then from stable workers.
    /// </summary>
    private void SetEmployment(City city, long employed)
    {
        long delta = employed - (city.StableWorkers + Recent(city));
        if (delta > 0)
        {
            city.RecentByDay[0] = checked(city.RecentByDay[0] + delta);
            State.HiredToday = checked(State.HiredToday + delta);
        }
        for (int i = 0; delta < 0 && i < city.RecentByDay.Length; i++)
        {
            long take = Math.Min(-delta, city.RecentByDay[i]);
            city.RecentByDay[i] -= take; delta += take;
        }
        if (delta < 0)
        {
            long take = Math.Min(-delta, city.StableWorkers);
            city.StableWorkers -= take;
            State.LostStableToday = checked(State.LostStableToday + take);
        }
        city.Employed = employed;
    }

    /// <summary>People per category in a city; they always add up to its population.</summary>
    public long[] Categories(City city)
    {
        var p = new long[CategoryCount];
        p[(int)SocialCategory.Elite] = city.Leaders;
        p[(int)SocialCategory.Bourgeoisie] = city.Owners;
        p[(int)SocialCategory.CreativeClass] = city.Teachers + city.Medics;
        p[(int)SocialCategory.SecurityApparatus] = city.Police;
        p[(int)SocialCategory.Proletariat] = city.StableWorkers;
        p[(int)SocialCategory.Precariat] = Recent(city) + Unemployed(city);
        p[(int)SocialCategory.SocialClass] = city.Population - city.LaborForce;
        return p;
    }

    // ---------- Income attribution (statistics and the families' own money; the account in the ledger is the city's) ----------

    private void Attribute(City city, IncomeSource source, long amount)
    {
        if (amount <= 0) return;
        var weights = new long[CategoryCount];
        switch (source)
        {
            case IncomeSource.Capital: weights[(int)SocialCategory.Bourgeoisie] = 1; break;
            case IncomeSource.Salary: weights[(int)SocialCategory.Elite] = 1; break;
            case IncomeSource.Labor:
                // Wages, construction and haulage pay go to wage earners; with nobody employed, to the unemployed doing day labour.
                weights[(int)SocialCategory.Proletariat] = city.StableWorkers;
                weights[(int)SocialCategory.Precariat] = Recent(city);
                if (weights.Sum() == 0) weights[(int)SocialCategory.Precariat] = Math.Max(0, Unemployed(city));
                break;
        }
        if (source == IncomeSource.Transfer || weights.Sum() == 0) weights = Categories(city);
        long[] parts = Split(amount, weights);
        for (int k = 0; k < CategoryCount; k++)
            city.CategoryIncomeToday[k * SourceCount + (int)source] = checked(city.CategoryIncomeToday[k * SourceCount + (int)source] + parts[k]);
        Credit(city, parts);
    }

    /// <summary>Divides a nonnegative amount by nonnegative weights exactly (largest remainder, lower index first on ties).
    /// All-zero weights give everything to the first slot.</summary>
    public static long[] Split(long amount, long[] weights)
    {
        var parts = new long[weights.Length];
        long total = weights.Sum();
        if (total <= 0) { parts[0] = amount; return parts; }
        var remainders = new Int128[weights.Length];
        long given = 0;
        for (int i = 0; i < weights.Length; i++)
        {
            Int128 scaled = (Int128)amount * weights[i];
            parts[i] = (long)(scaled / total);
            remainders[i] = scaled % total;
            given += parts[i];
        }
        foreach (int i in Enumerable.Range(0, weights.Length).OrderByDescending(i => remainders[i]).ThenBy(i => i).Take((int)(amount - given))) parts[i]++;
        return parts;
    }

    /// <summary>Permille shares that add up to exactly 1000 (largest remainder); all zeros when the total is not positive.</summary>
    public static int[] Permille(long[] values)
    {
        var shares = new int[values.Length];
        Int128 total = 0;
        foreach (long v in values) total += Math.Max(0, v);
        if (total <= 0) return shares;
        var remainders = new Int128[values.Length];
        int given = 0;
        for (int i = 0; i < values.Length; i++)
        {
            Int128 scaled = (Int128)Math.Max(0, values[i]) * 1000;
            shares[i] = (int)(scaled / total);
            remainders[i] = scaled % total;
            given += shares[i];
        }
        foreach (int i in Enumerable.Range(0, values.Length).OrderByDescending(i => remainders[i]).ThenBy(i => i).Take(1000 - given)) shares[i]++;
        return shares;
    }

    /// <summary>Daily salary of the leadership, paid by the treasury into the city's household account. Returns what was paid.</summary>
    private long PayLeaders()
    {
        long paid = 0;
        foreach (var city in State.Cities)
        {
            long salary = checked(city.Leaders * Config.Society.LeaderWageMultiple * CityWage(city) * HoursPerDay);
            long moved = PayUpTo(Ledger.Treasury, Ledger.CityAccount(city.Id), salary, MoneyReason.LeaderSalary);
            city.IncomeToday += moved;
            Attribute(city, IncomeSource.Salary, moved);
            paid += moved;
        }
        return paid;
    }

    // ---------- Daily closing and measurement ----------

    private int WindowRow => (int)(State.Hour / HoursPerDay % Config.Society.InfluenceWindowDays);

    /// <summary>Today's attributed household income closes into the window ring, together with the city's IncomeToday.</summary>
    private void CloseCityIncome(City city)
    {
        int width = CategoryCount * SourceCount;
        Array.Copy(city.CategoryIncomeToday, 0, city.IncomeLog, WindowRow * width, width);
        Array.Clear(city.CategoryIncomeToday);
    }

    /// <summary>Recent hires get one day older (the oldest become stable); the state's income of the day closes into its ring.</summary>
    private void CloseSocietyDay()
    {
        foreach (var city in State.Cities)
        {
            var recent = city.RecentByDay;
            long stable = recent[^1];
            city.StableWorkers = checked(city.StableWorkers + stable);
            State.StabilizedToday = checked(State.StabilizedToday + stable);
            Array.Copy(recent, 0, recent, 1, recent.Length - 1);
            recent[0] = 0;
        }
        State.StateIncomeLog[WindowRow] = State.StateIncomeYesterday;
    }

    /// <summary>Appends today's record to the history (and thins out old records) and resets the daily transition counters.</summary>
    private void RecordSociety()
    {
        societyMeasure = null;
        var m = MeasureSociety();
        long day = State.Hour / HoursPerDay;
        State.SocietyHistory.Add(new SocietyDay(day, m.Population, m.InfluencePermille, State.HiredToday, State.StabilizedToday, State.LostStableToday)
        {
            Mood = Enumerable.Range(0, CategoryCount).Select(CategoryMood).ToArray(), Support = Support(),
            Born = State.Cities.Sum(c => c.Vitals.Born), Died = State.Cities.Sum(c => c.Vitals.Died),
            Arrived = State.Cities.Sum(c => c.Vitals.Arrived), Left = State.Cities.Sum(c => c.Vitals.Left)
        });
        long keepAllFrom = day - Config.Society.HistoryDays;
        State.SocietyHistory.RemoveAll(d => d.Day < keepAllFrom && d.Day % 30 != 0);
        State.HiredToday = 0; State.StabilizedToday = 0; State.LostStableToday = 0;
    }

    /// <summary>Cached measurement; cleared when people change groups (labor allocation) and at the daily record.</summary>
    private SocietyMeasure? societyMeasure;

    /// <summary>Replacement value of an enterprise (build cost and paid expansions), plus its cash and stock at its own prices.</summary>
    private long EnterpriseValue(Enterprise e)
    {
        var type = types[e.Type];
        long value = Credits(type.BuildCost) + Credits(type.BuildCost) * Config.Land.UpgradeCostPermille / 1000 * (e.Level - 1);
        value = checked(value + State.Ledger.Balance(Ledger.EnterpriseAccount(e.Id)));
        for (int g = 0; g < goodCount; g++)
            if (e.Stock[g] > 0) value = checked(value + Value(e.Stock[g], e.Price[g] > 0 ? e.Price[g] : e.LastInputPrice[g]));
        return value;
    }

    /// <summary>
    /// Measures categories and influence from the current state. Income: what a category earned itself (work, capital, office)
    /// over the window — transfers are decided by others and do not count. Property: enterprises it controls (private ones by
    /// their owners, state ones by the leadership). Administration: the state's income over the window, disposed of by the leadership.
    /// A channel no category holds (total zero) drops out; the overall share is the weighted mean of the channel shares.
    /// </summary>
    public SocietyMeasure MeasureSociety()
    {
        if (societyMeasure is not null) return societyMeasure;
        var rules = Config.Society;
        var population = new long[CategoryCount];
        var cityPopulation = new long[State.Cities.Count][];
        var channels = new long[ChannelCount][];
        for (int c = 0; c < ChannelCount; c++) channels[c] = new long[CategoryCount];
        var bySource = new long[CategoryCount * SourceCount];
        for (int i = 0; i < State.Cities.Count; i++)
        {
            var city = State.Cities[i];
            cityPopulation[i] = Categories(city);
            for (int k = 0; k < CategoryCount; k++) population[k] += cityPopulation[i][k];
            for (int at = 0; at < city.IncomeLog.Length; at++) bySource[at % bySource.Length] = checked(bySource[at % bySource.Length] + city.IncomeLog[at]);
        }
        for (int k = 0; k < CategoryCount; k++)
            foreach (var source in new[] { IncomeSource.Labor, IncomeSource.Capital, IncomeSource.Salary })
                channels[(int)InfluenceChannel.Income][k] = checked(channels[(int)InfluenceChannel.Income][k] + bySource[k * SourceCount + (int)source]);
        foreach (var e in State.Enterprises)
        {
            var holder = e.Owner == Owner.State ? SocialCategory.Elite : SocialCategory.Bourgeoisie;
            if (population[(int)holder] > 0)
                channels[(int)InfluenceChannel.Property][(int)holder] = checked(channels[(int)InfluenceChannel.Property][(int)holder] + EnterpriseValue(e));
        }
        if (population[(int)SocialCategory.Elite] > 0)
            channels[(int)InfluenceChannel.Administration][(int)SocialCategory.Elite] = State.StateIncomeLog.Sum();
        var totals = channels.Select(c => c.Sum()).ToArray();
        int[] weights = [rules.InfluenceWeights.Income, rules.InfluenceWeights.Property, rules.InfluenceWeights.Administration];
        // Weighted mean of the channel shares, kept in exact integers (parts per million of the active weight).
        var mixed = new long[CategoryCount];
        for (int c = 0; c < ChannelCount; c++)
        {
            if (totals[c] <= 0 || weights[c] == 0) continue;
            for (int k = 0; k < CategoryCount; k++)
                mixed[k] = checked(mixed[k] + (long)((Int128)channels[c][k] * 1_000_000 / totals[c]) * weights[c]);
        }
        societyMeasure = new SocietyMeasure(population, Permille(population), channels, totals, Permille(mixed), bySource, cityPopulation);
        return societyMeasure;
    }

    /// <summary>Society bookkeeping must agree with the population and the incomes it is derived from.</summary>
    private void CheckSociety()
    {
        foreach (var city in State.Cities)
        {
            if (city.RecentByDay.Length != Config.Society.StableAfterDays || city.RecentByDay.Any(x => x < 0) || city.StableWorkers < 0 ||
                city.Leaders < 0 || city.Owners < 0 || Unemployed(city) < 0 || city.LaborForce > city.Population)
                throw new InvalidOperationException($"City {city.Name}: social groups out of range.");
            if (city.StableWorkers + Recent(city) != city.Employed)
                throw new InvalidOperationException($"City {city.Name}: stable and recent workers do not add up to the employed.");
            if (Categories(city).Sum() != city.Population)
                throw new InvalidOperationException($"City {city.Name}: social categories do not add up to the population.");
            if (city.CategoryIncomeToday.Sum() != city.IncomeToday)
                throw new InvalidOperationException($"City {city.Name}: attributed income differs from household income.");
            if (city.Children < 0 || city.Elders < 0 || city.StateHomes < 0 || city.PrivateHomes < 0 || city.Families.Length != FamilyCount ||
                city.Families.Any(f => f.People < 0 || f.Cash < 0 || f.Stock.Any(v => v < 0) || f.Ordered.Any(v => v < 0) || f.Planned.Any(v => v < 0)))
                throw new InvalidOperationException($"City {city.Name}: ages, homes or families out of range.");
        }
    }
}
