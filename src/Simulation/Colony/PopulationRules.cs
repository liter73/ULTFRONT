using System;
using System.Linq;

namespace Ultfront.Simulation.Colony;

/// <summary>What the government decides about people. Saves store the number: new kinds are appended at the end.</summary>
public enum PolicyKind { IncomeTax, ProfitTax, SocialSpending, Benefits, MinimumWage, WorkDay, Migration, Education, Health, Order, StateInvestment }

/// <summary>
/// One law or public service with its possible levels. Values are permille, for Education, Health and Order they are staff
/// per 1000 residents. Mood[level] is what each social category (in SocialCategory order) thinks of that level, in permille of mood.
/// </summary>
public sealed record PolicyDefinition(PolicyKind Kind, int Default, int[] Values, int[][] Mood);

/// <summary>Homes: a quarter built at once, its price, the opening rent per resident and day (milli-credits) and how rent moves.</summary>
public sealed record HousingRules(long Places, long BuildCost, long BuildSteelKg, int BuildHours, int StartPlacesPermille,
    long StartRentPerDay, long MinRentPerDay, int RentStepPermille, int MaxRentPermilleOfIncome);

/// <summary>When discontent breaks out and how long each kind of trouble lasts, in days.</summary>
public sealed record SituationRules(int AngryPermille, int AngryDays, int CooldownDays, int StrikeDays, int RiotDays, int FlightDays,
    int IntrigueDays, int EpidemicDays, int ShipDays, int BrainDrainDays, int UpswingDays, int UpswingPermille, int ShipChancePermille, int QuietDays);

/// <summary>
/// People: ages, births and deaths, homes, public services, laws and moods (docs/rules/population.md).
/// Life runs faster than the calendar: ChildDays, AdultDays and ElderDays are how long each age lasts in game days.
/// </summary>
public sealed record PopulationRules(int ChildrenPermille, int ChildDays, int AdultDays, int ElderDays, int LifePacePermille,
    long MigrantCash, HousingRules Housing, int[] SkillByLevel, int[] HealthByLevel, int[] OrderByLevel,
    int PolicyCooldownDays, PolicyDefinition[] Policies, SituationRules Situations)
{
    internal string? Problem()
    {
        var h = Housing; var s = Situations;
        if (ChildrenPermille is < 0 or > 1000 || ChildDays < 1 || AdultDays < 1 || ElderDays < 1 || LifePacePermille is < 0 or > 10_000 || MigrantCash < 0)
            return "ages are out of range";
        if (h.Places < 1 || h.BuildCost < 0 || h.BuildSteelKg < 0 || h.BuildHours < 1 || h.StartPlacesPermille < 0 || h.MinRentPerDay < 1 ||
            h.StartRentPerDay < h.MinRentPerDay || h.RentStepPermille is < 0 or > 500 || h.MaxRentPermilleOfIncome is < 0 or > 1000) return "housing is out of range";
        if (s.AngryPermille is < 0 or > 1000 || s.UpswingPermille is < 0 or > 1000 || s.ShipChancePermille is < 0 or > 1000 || s.QuietDays < 0 ||
            new[] { s.AngryDays, s.CooldownDays, s.StrikeDays, s.RiotDays, s.FlightDays, s.IntrigueDays, s.EpidemicDays, s.ShipDays, s.BrainDrainDays, s.UpswingDays }.Any(d => d < 1))
            return "situations are out of range";
        if (PolicyCooldownDays < 0 || Policies.Length != Enum.GetValues<PolicyKind>().Length) return "every policy must be described";
        for (int i = 0; i < Policies.Length; i++)
        {
            var p = Policies[i];
            if ((int)p.Kind != i || p.Values.Length == 0 || p.Default < 0 || p.Default >= p.Values.Length || p.Values.Any(v => v is < 0 or > 5000) ||
                p.Mood.Length != p.Values.Length || p.Mood.Any(m => m.Length != ColonyWorld.CategoryCount || m.Any(v => v is < -1000 or > 1000)))
                return $"policy {p.Kind} is inconsistent";
        }
        bool Levels(int[] a, PolicyKind kind) => a.Length == Policies[(int)kind].Values.Length && a.All(v => v is >= 0 and <= 1000);
        return Levels(SkillByLevel, PolicyKind.Education) && Levels(HealthByLevel, PolicyKind.Health) && Levels(OrderByLevel, PolicyKind.Order)
            ? null : "every service level needs its effect";
    }
}
