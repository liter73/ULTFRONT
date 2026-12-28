using System;
using System.Collections.Generic;
using System.Linq;

namespace Ultfront.Simulation.Colony;

/// <summary>Why a category feels the way it does; the interface shows every part.</summary>
public enum MoodFactor { Living, Habit, Work, Homes, Health, Order, Inequality, Business, Laws, Memory }
public sealed record MoodPart(MoodFactor Factor, int Value);

public sealed partial class ColonyWorld
{
    // ---------- Laws and services ----------

    private PolicyDefinition Law(PolicyKind kind) => Rules.Policies[(int)kind];
    public int PolicyLevel(PolicyKind kind) => State.Policies[(int)kind];
    public int PolicyValue(PolicyKind kind) => Law(kind).Values[PolicyLevel(kind)];

    private void InitPolicies()
    {
        State.Policies = Rules.Policies.Select(p => p.Default).ToArray();
        State.PolicyHour = Enumerable.Repeat(-1L, Rules.Policies.Length).ToArray();
    }

    /// <summary>Player command: sets a law or the funding of a public service. A changed law must stand for a while.</summary>
    public CommandResult SetPolicy(PolicyKind kind, int level)
    {
        if (!Enum.IsDefined(kind) || level < 0 || level >= Law(kind).Values.Length) return CommandResult.Fail("Нет такого закона.");
        if (level == PolicyLevel(kind)) return new(true, "Закон уже действует.");
        long wait = PolicyWait(kind);
        if (wait > 0) return CommandResult.Fail($"Закон меняли недавно: следующее решение через {(wait + HoursPerDay - 1) / HoursPerDay} сут.");
        ApplyPolicy(kind, level);
        return new(true, "Решение принято.");
    }

    private void ApplyPolicy(PolicyKind kind, int level)
    {
        State.Policies[(int)kind] = level;
        State.PolicyHour[(int)kind] = Hour;
        foreach (var city in State.Cities) AllocateLabor(city);
    }

    private long PolicyWait(PolicyKind kind) => State.PolicyHour[(int)kind] < 0 ? 0 :
        Math.Max(0, State.PolicyHour[(int)kind] + Rules.PolicyCooldownDays * HoursPerDay - Hour);

    private static long PublicStaff(City city) => city.Teachers + city.Medics + city.Police;

    /// <summary>Teachers, medics and police are hired from the workforce of the city, as many as the funding level asks for.</summary>
    private void HirePublicStaff(City city)
    {
        long left = city.LaborForce - city.Leaders - city.Owners;
        long Hire(PolicyKind kind)
        {
            long staff = Math.Min(left, (city.Population * PolicyValue(kind) + 999) / 1000);
            left -= staff;
            return staff;
        }
        city.Teachers = Hire(PolicyKind.Education);
        city.Medics = Hire(PolicyKind.Health);
        city.Police = Hire(PolicyKind.Order);
    }

    /// <summary>Public staff earn the city's going wage from the treasury; an empty treasury means they work half-heartedly.</summary>
    private long PayPublicStaff()
    {
        long total = 0;
        foreach (var city in State.Cities)
        {
            long due = checked(PublicStaff(city) * CityWage(city) * HoursPerDay);
            long paid = PayUpTo(Ledger.Treasury, Ledger.CityAccount(city.Id), due, MoneyReason.PublicSalary);
            city.PublicPaidPermille = due == 0 ? 1000 : (int)((Int128)paid * 1000 / due);
            if (paid == 0) continue;
            long[] parts = Split(paid, [city.Teachers + city.Medics, city.Police]);
            var by = new long[CategoryCount];
            by[(int)SocialCategory.CreativeClass] = parts[0]; by[(int)SocialCategory.SecurityApparatus] = parts[1];
            Receive(city, IncomeSource.Labor, by);
            total += paid;
        }
        return total;
    }

    /// <summary>Income given to named categories: the city's total, the statistics and the families' money move together.</summary>
    private static void Receive(City city, IncomeSource source, long[] byCategory)
    {
        for (int k = 0; k < CategoryCount; k++)
            city.CategoryIncomeToday[k * SourceCount + (int)source] = checked(city.CategoryIncomeToday[k * SourceCount + (int)source] + byCategory[k]);
        city.IncomeToday += byCategory.Sum();
        Credit(city, byCategory);
    }

    /// <summary>A payment of the treasury to one category of a city.</summary>
    private long Grant(City city, SocialCategory category, long amount)
    {
        long paid = PayUpTo(Ledger.Treasury, Ledger.CityAccount(city.Id), amount, MoneyReason.SpecialGrant);
        if (paid == 0) return 0;
        var by = new long[CategoryCount];
        by[(int)category] = paid;
        Receive(city, IncomeSource.Transfer, by);
        return paid;
    }

    /// <summary>
    /// Skill, health and order drift towards what the services give: schools work for years, clinics for months, police for weeks.
    /// Overcrowding and hunger undo the work of clinics, idleness and poverty that of the police.
    /// </summary>
    private void RunPublicServices(City city)
    {
        int Funded(int[] byLevel, PolicyKind kind)
        {
            int none = byLevel[0], full = byLevel[PolicyLevel(kind)];
            return none + (full - none) * city.PublicPaidPermille / 1000;
        }
        var poor = city.Families[(int)FamilyGroup.Poor];
        int crowded = Math.Min(500, CrowdedPermille(city)), poorShare = city.Population == 0 ? 0 : (int)(poor.People * 1000 / city.Population);
        long hungry = city.Families.Sum(f => f.People * (1000 - f.BasicPermille)) / Math.Max(1, city.Population);
        int health = Funded(Rules.HealthByLevel, PolicyKind.Health) - crowded / 2 - (int)hungry / 2;
        if (PolicyValue(PolicyKind.WorkDay) > 1000) health -= 60; else if (PolicyValue(PolicyKind.WorkDay) < 1000) health += 40;
        int misery = Math.Max(0, 900 - poor.WellbeingPermille) * poorShare / 1000;
        int order = Funded(Rules.OrderByLevel, PolicyKind.Order) - UnemployedPermille(city) / 3 - misery;
        if (HasSituation(SituationKind.Riot, city.Id)) order -= 300;
        city.SkillPermille = Step(city.SkillPermille, Funded(Rules.SkillByLevel, PolicyKind.Education), 250);
        city.HealthPermille = Step(city.HealthPermille, Math.Clamp(health, 0, 1000), 45);
        city.OrderPermille = Step(city.OrderPermille, Math.Clamp(order, 0, 1000), 20);
    }

    /// <summary>
    /// Output of an hour of work, 1000 being the norm: skilled people make more, a longer day adds hours, willing people work
    /// better; an epidemic, a quarantine or a labour drive change it for a time.
    /// </summary>
    private long Productivity(City city)
    {
        int basic = Rules.SkillByLevel[Law(PolicyKind.Education).Default];
        long p = 1000 + (city.SkillPermille - basic) / 2;
        p = p * PolicyValue(PolicyKind.WorkDay) / 1000;
        p = p * (1000 + (city.Mood[(int)SocialCategory.Proletariat] - 500) / 5) / 1000;
        if (Sick(city)) p = p * 850 / 1000;
        if (Hour < city.QuarantineUntil) p = p * 700 / 1000;
        if (Hour < city.DriveUntil) p = p * 1120 / 1000;
        return Math.Max(100, p);
    }

    /// <summary>What the necessities (and separately the services) of the living minimum cost these people a day, at the cost of supply.</summary>
    private (long Basics, long Services) LivingBasket(City city, long people)
    {
        long basics = 0, services = 0;
        for (int n = 0; n < Config.Needs.Length; n++)
        {
            var need = Config.Needs[n];
            if (!need.Basic && !need.LivingMinimum) continue;
            // A shortage price does not raise the minimum, which would only raise the price again.
            int g = needGood[n];
            var market = RegionOf(city).Markets.FirstOrDefault(m => m.Good == g);
            long freight = market is { Volume: > 0 } ? (long)((Int128)market.Freight * 1000 / market.Volume) : 0;
            long cost = Value(checked(people * need.GramsPerCapitaDay[city.Tier]), Math.Min(city.LastPrice[g], EntryPrice(g) + freight));
            if (need.Basic) basics = checked(basics + cost); else services = checked(services + cost);
        }
        return (basics, services);
    }

    /// <summary>The legal wage floor: a share of what an earner needs to feed the family; zero level leaves only the market.</summary>
    private long LegalWage(City city)
    {
        long floor = Config.Market.MinWagePerHour;
        if (PolicyValue(PolicyKind.MinimumWage) == 0 || city.LaborForce == 0) return floor;
        var (basics, services) = LivingBasket(city, city.Population);
        return Math.Max(floor, (long)((Int128)(basics + services) * PolicyValue(PolicyKind.MinimumWage) / 1000 / city.LaborForce / HoursPerDay));
    }

    // ---------- Moods ----------

    private static FamilyGroup GroupOf(SocialCategory category) => category switch
    {
        SocialCategory.Elite or SocialCategory.Bourgeoisie => FamilyGroup.Wealthy,
        SocialCategory.Precariat => FamilyGroup.Poor,
        _ => FamilyGroup.Working
    };

    /// <summary>What a category thinks of its life, part by part; 500 plus the sum is where its mood is heading.</summary>
    public List<MoodPart> MoodParts(City city, SocialCategory category)
    {
        var parts = new List<MoodPart>();
        void Add(MoodFactor factor, long value) { if (value != 0) parts.Add(new(factor, (int)value)); }
        // Children and pensioners live in all kinds of families; they judge by the average one.
        var f = city.Families[(int)GroupOf(category)];
        bool dependant = category == SocialCategory.SocialClass;
        int living = dependant ? city.WellbeingPermille : f.WellbeingPermille;
        int habit = dependant ? (int)(city.Families.Sum(x => x.People * x.HabitPermille) / Math.Max(1, city.Families.Sum(x => x.People))) : f.HabitPermille;
        // The wealthy count on goods a young colony does not make yet, so less than everything already satisfies them.
        Add(MoodFactor.Living, Math.Clamp((living - (GroupOf(category) == FamilyGroup.Wealthy ? 760 : 880)) * 9 / 10, -350, 200));
        Add(MoodFactor.Habit, Math.Clamp(living - habit, -150, 150));
        int idle = UnemployedPermille(city);
        if (category is SocialCategory.Precariat) Add(MoodFactor.Work, -Math.Min(200, idle / 2));
        else if (category is SocialCategory.Proletariat) Add(MoodFactor.Work, Math.Clamp(40 - idle / 3, -100, 40));
        bool wealthy = GroupOf(category) == FamilyGroup.Wealthy;
        if (!wealthy) Add(MoodFactor.Homes, -Math.Min(200, CrowdedPermille(city)));
        Add(MoodFactor.Health, Math.Clamp((city.HealthPermille - 550) / (dependant ? 3 : 6), -120, 120));
        Add(MoodFactor.Order, Math.Clamp((city.OrderPermille - 500) / (wealthy ? 4 : 6), -120, 80));
        if (category is SocialCategory.Precariat or SocialCategory.Proletariat or SocialCategory.CreativeClass)
        {
            var rich = city.Families[(int)FamilyGroup.Wealthy];
            if (rich.People > 0 && f.People > 0)
            {
                long ratio = (rich.IncomeYesterday / rich.People + 1) * 10 / (f.IncomeYesterday / f.People + 1);
                Add(MoodFactor.Inequality, -Math.Clamp(ratio - 40, 0, 100));
            }
        }
        if (category is SocialCategory.Bourgeoisie)
        {
            var firms = State.Enterprises.Where(e => e.CityId == city.Id && e.Owner == Owner.Private).ToArray();
            if (firms.Length > 0)
                Add(MoodFactor.Business, (firms.Count(e => !e.Suspended && e.RevenueYesterday > e.CostsYesterday) * 200 - firms.Count(e => e.Suspended) * 200) / firms.Length);
        }
        Add(MoodFactor.Laws, Rules.Policies.Sum(p => p.Mood[PolicyLevel(p.Kind)][(int)category]));
        Add(MoodFactor.Memory, city.Memory[(int)category]);
        return parts;
    }

    private void UpdateMoods(City city)
    {
        for (int k = 0; k < CategoryCount; k++)
        {
            int target = Math.Clamp(500 + MoodParts(city, (SocialCategory)k).Sum(p => p.Value), 0, 1000);
            city.Mood[k] = Step(city.Mood[k], target, 12);
            city.Memory[k] = Step(city.Memory[k], 0, 40);
            city.AngryDays[k] = city.Mood[k] < Rules.Situations.AngryPermille ? city.AngryDays[k] + 1 : 0;
        }
    }

    /// <summary>Something people will remember for months; it fades by itself.</summary>
    private static void Remember(City city, int value, params SocialCategory[] categories)
    {
        foreach (var category in categories) city.Memory[(int)category] = Math.Clamp(city.Memory[(int)category] + value, -400, 400);
    }

    private static readonly SocialCategory[] Everyone = Enum.GetValues<SocialCategory>();

    /// <summary>Mood of the residents, everybody counting equally.</summary>
    private int PeopleMood(City city)
    {
        long[] people = Categories(city);
        long sum = 0, count = 0;
        for (int k = 0; k < CategoryCount; k++) { sum += people[k] * city.Mood[k]; count += people[k]; }
        return count == 0 ? 500 : (int)(sum / count);
    }

    /// <summary>Mood of a category over all cities, weighted by its people.</summary>
    private int CategoryMood(int category)
    {
        long sum = 0, count = 0;
        foreach (var city in State.Cities) { long n = Categories(city)[category]; sum += n * city.Mood[category]; count += n; }
        return count == 0 ? 500 : (int)(sum / count);
    }

    /// <summary>
    /// Support of the government: moods weighed by real influence instead of heads. When those who hold the levers are
    /// unhappy, part of the state's income sticks to their hands.
    /// </summary>
    public int Support()
    {
        var m = MeasureSociety();
        long sum = 0, count = 0;
        for (int k = 0; k < CategoryCount; k++) { sum += (long)m.InfluencePermille[k] * CategoryMood(k); count += m.InfluencePermille[k]; }
        return count == 0 ? 500 : (int)(sum / count);
    }

    private int CorruptionPermille() => Hour < State.CleanUntil ? 0 : Math.Clamp((480 - Support()) / 2, 0, 200);

    private long PayCorruption()
    {
        societyMeasure = null; // a measurement kept for the screen must not decide money
        long lost = State.StateIncomeToday * CorruptionPermille() / 1000;
        long taken = PayUpTo(Ledger.Treasury, Ledger.CityAccount(Capital.Id), lost, MoneyReason.Corruption);
        if (taken > 0)
        {
            var by = new long[CategoryCount];
            by[(int)SocialCategory.Elite] = taken;
            Receive(Capital, IncomeSource.Salary, by);
        }
        State.CorruptionYesterday = taken;
        return taken;
    }
}
