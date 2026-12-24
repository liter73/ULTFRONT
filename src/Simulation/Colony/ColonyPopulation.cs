using System;
using System.Collections.Generic;
using System.Linq;
using Ultfront.Simulation.Core;

namespace Ultfront.Simulation.Colony;

/// <summary>Yesterday's movement of people in a city.</summary>
public sealed class Vitals
{
    public long Born { get; set; }
    public long Died { get; set; }
    public long Arrived { get; set; }
    public long Left { get; set; }
}

public sealed partial class ColonyWorld
{
    private PopulationRules Rules => Config.Population;
    private const int PerMillion = 1_000_000;
    // Slots of City.LifeCarry: fractions of people that have not become a whole person yet.
    private const int BirthCarry = 0, GrowUpCarry = 1, RetireCarry = 2, DeathCarry = 3, ArriveCarry = 4, LeaveCarry = 5, LifeCarries = 6;

    private void InitPopulation(City city, long children, long elders)
    {
        city.Children = children; city.Elders = elders;
        city.LifeCarry = new long[LifeCarries];
        city.Families = NewFamilies();
        city.Mood = Enumerable.Repeat(500, CategoryCount).ToArray();
        city.Memory = new int[CategoryCount];
        city.AngryDays = new int[CategoryCount];
        city.NextSituation = new long[SituationKinds];
        city.SkillPermille = Rules.SkillByLevel[Rules.Policies[(int)PolicyKind.Education].Default];
        city.HealthPermille = Rules.HealthByLevel[Rules.Policies[(int)PolicyKind.Health].Default];
        city.OrderPermille = Rules.OrderByLevel[Rules.Policies[(int)PolicyKind.Order].Default];
        city.StateHomes = city.Population * Rules.Housing.StartPlacesPermille / 1000;
        city.RentPerDay = Rules.Housing.StartRentPerDay;
    }

    /// <summary>Ages of a settled town: everybody outside the working ages is a child or a pensioner.</summary>
    private (long Children, long Elders) SettledAges(long population)
    {
        long dependants = population - population * Config.City.LaborSharePermille / 1000;
        long children = Math.Min(dependants, population * Rules.ChildrenPermille / 1000);
        return (children, dependants - children);
    }

    public static long Adults(City city) => Math.Max(0, city.Population - city.Children - city.Elders);
    private static long Homes(City city) => city.StateHomes + city.PrivateHomes;
    /// <summary>Residents without a home of their own, per thousand.</summary>
    private static int CrowdedPermille(City city) => city.Population == 0 ? 0 : (int)(Math.Max(0, city.Population - Homes(city)) * 1000 / city.Population);
    private static int UnemployedPermille(City city) => city.LaborForce == 0 ? 0 : (int)(Unemployed(city) * 1000 / city.LaborForce);

    private static long Flow(City city, int slot, long people, long perMillion)
    {
        long sum = checked(people * perMillion + city.LifeCarry[slot]);
        city.LifeCarry[slot] = sum % PerMillion;
        return sum / PerMillion;
    }

    // ---------- Births, ageing, deaths ----------

    /// <summary>
    /// A day of life: births depend on how well families live and whether they have homes, children grow up, adults retire,
    /// and people die of age, sooner where health is poor and quickly where there is nothing to eat or an epidemic rages.
    /// </summary>
    private void LiveOneDay(City city)
    {
        // Tests and old saves may set the population alone; the other ages then give way.
        if (city.Children + city.Elders > city.Population) (city.Children, city.Elders) = SettledAges(city.Population);
        long pace = Rules.LifePacePermille;
        int crowded = CrowdedPermille(city);
        long wish = Math.Clamp(city.WellbeingPermille, 400, 1200) * (1000 - Math.Min(500, crowded)) / 1000;
        long adults = Adults(city);
        // At a decent living standard births replace the people who grow old.
        long birthRate = PerMillion / Rules.AdultDays * wish / 950 * pace / 1000;
        long born = Flow(city, BirthCarry, adults, birthRate);
        long grown = Math.Min(city.Children, Flow(city, GrowUpCarry, city.Children, PerMillion / Rules.ChildDays * pace / 1000));
        long retired = Math.Min(adults, Flow(city, RetireCarry, adults, PerMillion / Rules.AdultDays * pace / 1000));
        // Health 550 is what basic clinics give: it is the level the length of life is stated for.
        long ageRate = (long)PerMillion / Rules.ElderDays * (1550 - city.HealthPermille) / 1000 * pace / 1000;
        long aged = Math.Min(city.Elders, Flow(city, DeathCarry, city.Elders, ageRate));
        long hunger = 0;
        foreach (var f in city.Families) hunger += f.People * Math.Max(0, 700 - f.BasicPermille) / 700;
        long early = hunger * Config.City.MaxDeclineBpPerDay / 2 / 10_000;
        if (Sick(city)) early += city.Population * (1200 - city.HealthPermille) / 1000 / 500;
        early = Math.Min(early, city.Population);

        city.Children += born - grown;
        city.Elders += retired - aged;
        city.Population += born - aged;
        RemovePeople(city, early);
        city.Vitals = new Vitals { Born = born, Died = aged + early };
    }

    /// <summary>People of all ages leave the city's rolls in proportion.</summary>
    private static void RemovePeople(City city, long people)
    {
        if (people <= 0) return;
        long[] parts = Split(people, [city.Children, Adults(city), city.Elders]);
        city.Children -= parts[0]; city.Elders -= parts[2];
        city.Population -= people;
    }

    // ---------- Migration ----------

    /// <summary>
    /// How strongly a city draws people, 0..about 1300: living standard above the threshold, jobs, affordable necessities, order and the mood of its people.
    /// </summary>
    private int Appeal(City city)
    {
        int threshold = Config.City.GrowthThresholdPermille;
        long living = Math.Clamp((city.WellbeingPermille - threshold) * 1000L / Math.Max(1, 1000 - threshold), 0, 1000);
        // Every twentieth person idle is normal; with a fifth of the workforce idle nobody comes for work.
        long jobs = Math.Clamp(1333 - UnemployedPermille(city) * 20L / 3, 0, 1000);
        // Dear bread keeps people away before the shelves are empty: at twice the usual cost of necessities nobody comes.
        long cheap = Math.Clamp(2000 - CostOfLivingPermille(city), 0, 1000);
        long mood = Math.Clamp(PeopleMood(city) * 2L, 400, 1300);
        long order = Math.Clamp(400 + city.OrderPermille, 400, 1000);
        return (int)(living * jobs / 1000 * cheap / 1000 * mood / 1000 * order / 1000);
    }

    /// <summary>What necessities cost now compared with the cost of supplying them, 1000 being equal.</summary>
    private int CostOfLivingPermille(City city)
    {
        long now = 0, usual = 0;
        for (int n = 0; n < Config.Needs.Length; n++)
        {
            if (!Config.Needs[n].Basic) continue;
            long grams = Config.Needs[n].GramsPerCapitaDay[city.Tier];
            now += grams * city.LastPrice[needGood[n]]; usual += grams * EntryPrice(needGood[n]);
        }
        return usual == 0 ? 1000 : (int)Math.Min(100_000, now * 1000 / usual);
    }

    /// <summary>
    /// People come from outside while there is work, supplies and a home for them, and leave when life is hard. Migrants bring
    /// a little money of their own; those who leave take their savings away.
    /// </summary>
    private void Migrate(City city)
    {
        var rules = Config.City;
        long free = Math.Max(0, Homes(city) - city.Population);
        long rate = checked(rules.MaxGrowthBpPerDay * 100L * Appeal(city) / 1000 * PolicyValue(PolicyKind.Migration) / 1000);
        long arrived = HasSituation(SituationKind.Riot, city.Id) || Sick(city) ? 0 : Math.Min(free, Flow(city, ArriveCarry, city.Population, rate));
        if (arrived > 0)
        {
            Admit(city, arrived, arrived / 5, Rules.MigrantCash);
            // A state that recruits pays for the passage.
            if (PolicyValue(PolicyKind.Migration) > 1000)
                PayUpTo(Ledger.Treasury, Ledger.Galaxy, Credits(arrived * rules.ColonistCash), MoneyReason.ColonyFounding);
        }
        int threshold = rules.GrowthThresholdPermille;
        long hardship = Math.Max(0, threshold - city.WellbeingPermille) * 1000L / threshold;
        long idle = Math.Max(0, UnemployedPermille(city) - 200) / 4, anger = Math.Max(0, 350 - PeopleMood(city)) / 2;
        long leaving = checked(rules.MaxDeclineBpPerDay * 100L * Math.Min(1000, hardship + idle + anger) / 1000);
        if (HasSituation(SituationKind.Riot, city.Id)) leaving *= 2;
        long left = Math.Min(city.Population, Flow(city, LeaveCarry, city.Population, leaving));
        Depart(city, left);
        city.Vitals.Arrived += arrived; city.Vitals.Left += left;
    }

    private void Admit(City city, long people, long children, long cashEach)
    {
        city.Population = checked(city.Population + people);
        city.Children += children;
        Pay(Ledger.Galaxy, Ledger.CityAccount(city.Id), Credits(checked(people * cashEach)), MoneyReason.ColonistSavings);
    }

    /// <summary>Those who leave are mostly people without a lasting place; they take an average poor or working family's savings.</summary>
    private void Depart(City city, long people)
    {
        if (people <= 0) return;
        Reconcile(city);
        long cash = 0;
        var poor = city.Families[(int)FamilyGroup.Poor]; var working = city.Families[(int)FamilyGroup.Working];
        long pool = poor.People + working.People;
        if (pool > 0) cash = (long)((Int128)(poor.Cash + working.Cash) * Math.Min(people, pool) / pool);
        RemovePeople(city, people);
        long[] taken = Split(PayUpTo(Ledger.CityAccount(city.Id), Ledger.Galaxy, cash, MoneyReason.MigrantSavings), [poor.Cash, working.Cash]);
        poor.Cash -= taken[0]; working.Cash -= taken[1];
    }

    /// <summary>Within the state people move to the city that offers a clearly better life and has a home for them.</summary>
    private void MoveBetweenCities()
    {
        if (State.Cities.Count < 2 || Config.City.MaxGrowthBpPerDay == 0) return;
        var target = State.Cities.Where(c => Homes(c) > c.Population).OrderByDescending(Appeal).ThenBy(c => c.Id).FirstOrDefault();
        if (target is null) return;
        int best = Appeal(target);
        foreach (var from in State.Cities)
        {
            int gap = best - Appeal(from);
            if (from == target || gap < 200) continue;
            long people = Math.Min(Homes(target) - target.Population, from.Population * gap / 1000 / 400);
            if (people <= 0) continue;
            Reconcile(from);
            long cash = (long)((Int128)State.Ledger.Balance(Ledger.CityAccount(from.Id)) * people / from.Population);
            long children = from.Children * people / from.Population;
            Pay(Ledger.CityAccount(from.Id), Ledger.CityAccount(target.Id), cash, MoneyReason.MigrantSavings);
            from.Population -= people; from.Children -= children;
            target.Population += people; target.Children += children;
            from.Vitals.Left += people; target.Vitals.Arrived += people;
        }
    }

    // ---------- Homes and rent ----------

    /// <summary>
    /// Residents pay rent for the homes they live in: to the treasury for state homes, to private capital for private ones.
    /// The rent rises while hardly anything stands empty and falls when much does; nobody pays more than a set share of income.
    /// </summary>
    private void CollectRent(City city)
    {
        var h = Rules.Housing;
        long homes = Homes(city), housed = Math.Min(homes, city.Population);
        city.RentPaidYesterday = 0;
        if (housed == 0) return;
        Reconcile(city);
        long account = Ledger.CityAccount(city.Id), due = 0;
        foreach (var f in city.Families)
        {
            long rent = Math.Min(f.Cash, Math.Min((long)((Int128)f.People * housed / city.Population * city.RentPerDay), f.IncomeToday * h.MaxRentPermilleOfIncome / 1000));
            f.Cash -= rent; due += rent;
        }
        long toState = (long)((Int128)due * city.StateHomes / homes);
        Pay(account, Ledger.Treasury, toState, MoneyReason.Rent);
        State.StateIncomeToday += toState;
        Pay(account, Ledger.Investors, due - toState, MoneyReason.Rent);
        // Landlords live on part of the rent; what capital does not need for new projects they spend at home too.
        long fund = Math.Max(0, Credits(Config.Investors.StartCapital) - State.Ledger.Balance(Ledger.Investors));
        long toOwners = Math.Max((due - toState) * Config.Fiscal.OwnerConsumptionPermille / 1000, due - toState - fund);
        Pay(Ledger.Investors, account, toOwners, MoneyReason.OwnerIncome);
        city.IncomeToday += toOwners;
        Attribute(city, IncomeSource.Capital, toOwners);
        city.RentPaidYesterday = due;
        city.SpentToday += due;
        long occupied = city.Population * 1000 / homes, step = Math.Max(1, city.RentPerDay * h.RentStepPermille / 1000);
        if (occupied > 970) city.RentPerDay += step;
        else if (occupied < 900) city.RentPerDay = Math.Max(h.MinRentPerDay, city.RentPerDay - step);
    }

    private long QuarterOutlay => checked(Credits(Rules.Housing.BuildCost) + Value(Kg(Rules.Housing.BuildSteelKg), State.MarketPrice[steel]) * 3 / 2);
    private long PlacesUnderConstruction(City city) => State.Projects.Count(p => p.Kind == ProjectKind.Housing && p.CityId == city.Id) * Rules.Housing.Places;

    /// <summary>Player command: a state housing quarter in a city.</summary>
    public CommandResult BuildHousing(long cityId) =>
        CityById(cityId) is { } city ? BuildHousing(city, Owner.State) : CommandResult.Fail("Город не найден.");

    private CommandResult BuildHousing(City city, Owner owner)
    {
        var h = Rules.Housing;
        if (State.Projects.Count(p => p.Kind == ProjectKind.Housing && p.CityId == city.Id && p.Owner == owner) >= 4)
            return CommandResult.Fail("Строители заняты: в городе уже строятся четыре квартала.");
        var result = StartProject(ProjectKind.Housing, "housing", $"Жилой квартал · {city.Name}", owner, city.Position, city.Position, null,
            Credits(h.BuildCost), Ledger.CityAccount(city.Id), Kg(h.BuildSteelKg), h.BuildHours, 0);
        if (result.Ok)
        {
            State.Projects[^1].CityId = city.Id;
            if (owner == Owner.State) Log($"Государство строит жилой квартал в городе «{city.Name}».");
        }
        return result;
    }

    /// <summary>Private capital builds homes for rent where nearly all are taken and the rent pays them back in time.</summary>
    private void InvestInHousing()
    {
        if (Hour < State.CapitalFrozenUntil) return;
        foreach (var city in State.Cities)
        {
            long places = Homes(city) + PlacesUnderConstruction(city);
            if (city.Population == 0 || city.WellbeingPermille < Config.City.GrowthThresholdPermille || city.Population * 1000 < places * 930) continue;
            if (State.Projects.Any(p => p.Kind == ProjectKind.Housing && p.CityId == city.Id && p.Owner == Owner.Private)) continue;
            long outlay = QuarterOutlay, income = Rules.Housing.Places * city.RentPerDay;
            if (outlay / Math.Max(1, income) >= Config.Investors.MaxPaybackDays) continue;
            // Homes are built from what production does not need: half of the opening capital stays free for farms and plants.
            long lacking = outlay + Credits(Config.Investors.StartCapital) / 2 - State.Ledger.Balance(Ledger.Investors), savings = Ledger.CityAccount(city.Id);
            if (lacking > 0)
            {
                lacking = Math.Min(lacking, outlay);
                if (State.Ledger.Balance(savings) / 10 < lacking) continue;
                Pay(savings, Ledger.Investors, lacking, MoneyReason.CapitalInjection);
            }
            BuildHousing(city, Owner.Private);
        }
    }

    // ---------- Chance ----------

    /// <summary>A repeatable roll for one city, day and subject: the same world always gives the same luck, and saves need no extra state.</summary>
    private int Roll(City city, int subject, int sides)
    {
        ulong mix = unchecked(State.Seed * 0x9E3779B97F4A7C15UL ^ (ulong)(Hour / HoursPerDay) * 0xC2B2AE3D27D4EB4FUL ^ (ulong)city.Id * 0x165667B19E3779F9UL ^ (ulong)(subject + 1) * 0x27D4EB2F165667C5UL);
        return new DeterministicRandom(mix).NextInt(sides);
    }
}
