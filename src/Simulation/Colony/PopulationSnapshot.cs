using System;
using System.Collections.Generic;
using System.Linq;

namespace Ultfront.Simulation.Colony;

public sealed record PolicyView(PolicyKind Kind, int Level, int[] Values, long WaitHours);
/// <summary>A group of households; money in milli-credits, living standard and supply of necessities in permille.</summary>
public sealed record FamilyView(FamilyGroup Group, long People, long Cash, long IncomeYesterday, int WellbeingPermille, int BasicPermille);
/// <summary>People of one city: ages, yesterday's movement, homes, public staff and what it achieves, moods and their reasons.</summary>
public sealed record CitizensView(long CityId, long Children, long Adults, long Elders, long Born, long Died, long Arrived, long Left,
    long StateHomes, long PrivateHomes, long PlacesUnderConstruction, long RentPerDay, long Unemployed, long Teachers, long Medics, long Police,
    int SkillPermille, int HealthPermille, int OrderPermille, int CostOfLivingPermille, long ProductivityPermille, int Mood, bool Epidemic, FamilyView[] Families);
/// <summary>The government's side: laws, open situations, support, and per category the mood and the reasons behind it.</summary>
public sealed record PopulationView(PolicyView[] Policies, SituationView[] Situations, int Mood, int Support, int[] CategoryMood, MoodPart[][] Reasons,
    long CorruptionYesterday, long QuarterCost, CitizensView[] Cities);

public sealed partial class ColonyWorld
{
    /// <summary>Reasons of a category over all cities, weighted by its people there.</summary>
    private MoodPart[] ColonyReasons(SocialCategory category)
    {
        long people = 0;
        var sums = new SortedDictionary<MoodFactor, long>();
        foreach (var city in State.Cities)
        {
            long n = Categories(city)[(int)category];
            if (n == 0) continue;
            people += n;
            foreach (var part in MoodParts(city, category)) sums[part.Factor] = sums.GetValueOrDefault(part.Factor) + part.Value * n;
        }
        return people == 0 ? [] : sums.Select(x => new MoodPart(x.Key, (int)(x.Value / people))).Where(x => x.Value != 0).ToArray();
    }

    private PopulationView PopulationPicture()
    {
        var cities = State.Cities.Select(c => new CitizensView(c.Id, c.Children, Adults(c), c.Elders, c.Vitals.Born, c.Vitals.Died, c.Vitals.Arrived, c.Vitals.Left,
            c.StateHomes, c.PrivateHomes, PlacesUnderConstruction(c), c.RentPerDay, Unemployed(c), c.Teachers, c.Medics, c.Police,
            c.SkillPermille, c.HealthPermille, c.OrderPermille, CostOfLivingPermille(c), Productivity(c), PeopleMood(c), Sick(c),
            c.Families.Select((f, i) => new FamilyView((FamilyGroup)i, f.People, f.Cash, f.IncomeYesterday, f.WellbeingPermille, f.BasicPermille)).ToArray())).ToArray();
        long people = Math.Max(1, State.Cities.Sum(c => c.Population));
        return new PopulationView(Rules.Policies.Select(p => new PolicyView(p.Kind, PolicyLevel(p.Kind), p.Values, PolicyWait(p.Kind))).ToArray(), SituationViews(),
            (int)(State.Cities.Sum(c => c.Population * PeopleMood(c)) / people), Support(), Enumerable.Range(0, CategoryCount).Select(CategoryMood).ToArray(),
            Everyone.Select(ColonyReasons).ToArray(), State.CorruptionYesterday, QuarterOutlay, cities);
    }
}
