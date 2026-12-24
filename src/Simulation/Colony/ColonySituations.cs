using System;
using System.Collections.Generic;
using System.Linq;

namespace Ultfront.Simulation.Colony;

/// <summary>Trouble or opportunity that grew out of how people live. Saves store the number: append new kinds at the end.</summary>
public enum SituationKind { Strike, Riot, CapitalFlight, Intrigue, Epidemic, MigrantShip, BrainDrain, Upswing }

/// <summary>An open situation in a city. It ends by the player's decision or, left alone, at its deadline.</summary>
public sealed class Situation
{
    public long Id { get; set; }
    public SituationKind Kind { get; set; }
    public long CityId { get; set; }
    public long StartHour { get; set; }
    public long Deadline { get; set; }
    /// <summary>People aboard, for a migrant ship.</summary>
    public long People { get; set; }
    /// <summary>The player chose to wait: it is no longer shown as a question but runs its course.</summary>
    public bool LeftAlone { get; set; }
}

/// <summary>One possible answer: what it does in plain words, what it costs and why it is not available now (null if it is).</summary>
public sealed record ChoiceView(string Label, string Effect, long Cost, string? Blocked);
public sealed record SituationView(long Id, SituationKind Kind, long CityId, string CityName, string Title, string Text, long HoursLeft, bool LeftAlone, ChoiceView[] Choices);

public sealed partial class ColonyWorld
{
    public const int SituationKinds = 8;
    private sealed record Choice(string Label, string Effect, long Cost, string? Blocked, Action Apply);

    private bool HasSituation(SituationKind kind, long cityId)
    {
        foreach (var s in State.Situations) if (s.Kind == kind && s.CityId == cityId) return true;
        return false;
    }
    private bool Sick(City city) => Hour < city.EpidemicUntil || HasSituation(SituationKind.Epidemic, city.Id);

    /// <summary>Strikers stop industry, but not food and heating for their own families.</summary>
    private bool OnStrike(City city, EnterpriseType type) => HasSituation(SituationKind.Strike, city.Id) && type.Site != EnterpriseSite.InCity &&
        !type.Outputs.Any(o => Config.Goods[Config.GoodIndex(o.Good)].Kind == GoodKind.Food || (o.Good != "steel" && Config.Needs.Any(n => n.Basic && n.Good == o.Good)));

    // ---------- How situations arise ----------

    private void Open(City city, SituationKind kind, int days, string news, long people = 0)
    {
        State.Situations.Add(new Situation { Id = NextId(), Kind = kind, CityId = city.Id, StartHour = Hour, Deadline = Hour + days * HoursPerDay, People = people });
        city.NextSituation[(int)kind] = Hour + (days + Rules.Situations.CooldownDays) * HoursPerDay;
        Log(news);
    }

    private void RunSituations()
    {
        var r = Rules.Situations;
        foreach (var s in State.Situations.ToArray())
        {
            if (CityById(s.CityId) is not { } home) { State.Situations.Remove(s); continue; }
            if (Hour >= s.Deadline) { Finish(s, Choices(s)[^1]); continue; }
            if (s.Kind == SituationKind.CapitalFlight)
                PayUpTo(Ledger.Investors, Ledger.Galaxy, State.Ledger.Balance(Ledger.Investors) * 3 / 100, MoneyReason.CapitalFlight);
            if (s.Kind == SituationKind.BrainDrain) home.SkillPermille = Math.Max(0, home.SkillPermille - 3);
        }
        if (Hour < r.QuietDays * HoursPerDay) return;
        foreach (var city in State.Cities)
        {
            bool May(SituationKind kind) => Hour >= city.NextSituation[(int)kind] && !HasSituation(kind, city.Id);
            bool Angry(SocialCategory category) => city.AngryDays[(int)category] >= r.AngryDays && Categories(city)[(int)category] > 0;
            if (May(SituationKind.Strike) && Angry(SocialCategory.Proletariat))
                Open(city, SituationKind.Strike, r.StrikeDays, $"Забастовка в городе «{city.Name}»: рабочие остановили промышленность.");
            if (May(SituationKind.Riot) && Angry(SocialCategory.Precariat) && Categories(city)[(int)SocialCategory.Precariat] * 20 > city.Population)
                Open(city, SituationKind.Riot, r.RiotDays, $"Беспорядки в городе «{city.Name}»: люди без работы вышли на улицы.");
            if (city == Capital && May(SituationKind.CapitalFlight) && Angry(SocialCategory.Bourgeoisie) && State.Ledger.Balance(Ledger.Investors) > 0)
                Open(city, SituationKind.CapitalFlight, r.FlightDays, "Владельцы предприятий выводят деньги за границу.");
            if (city == Capital && May(SituationKind.Intrigue) && Angry(SocialCategory.Elite))
                Open(city, SituationKind.Intrigue, r.IntrigueDays, "Чиновники недовольны и саботируют решения правительства.");
            if (May(SituationKind.BrainDrain) && Angry(SocialCategory.CreativeClass))
                Open(city, SituationKind.BrainDrain, r.BrainDrainDays, $"Учителя и врачи города «{city.Name}» собираются уезжать.");
            int risk = Math.Max(0, 700 - city.HealthPermille) / 60 + CrowdedPermille(city) / 40;
            if (May(SituationKind.Epidemic) && Hour >= city.EpidemicUntil && Roll(city, (int)SituationKind.Epidemic, 1000) < risk)
                Open(city, SituationKind.Epidemic, r.EpidemicDays, $"В городе «{city.Name}» началась эпидемия.");
            if (city == Capital && May(SituationKind.MigrantShip) && PolicyValue(PolicyKind.Migration) > 0 && Roll(city, (int)SituationKind.MigrantShip, 1000) < r.ShipChancePermille)
            {
                long people = Math.Max(50, city.Population * (40 + Roll(city, 100, 60)) / 1000);
                Open(city, SituationKind.MigrantShip, r.ShipDays, $"На орбите корабль с переселенцами: {people} человек просят принять их.", people);
            }
            city.CalmDays = PeopleMood(city) >= r.UpswingPermille && State.Situations.All(s => s.CityId != city.Id) ? city.CalmDays + 1 : 0;
            if (May(SituationKind.Upswing) && city.CalmDays >= 20)
            {
                city.CalmDays = 0;
                Open(city, SituationKind.Upswing, r.UpswingDays, $"Общественный подъём в городе «{city.Name}»: люди готовы сделать больше обычного.");
            }
        }
    }

    // ---------- What can be done about them ----------

    private void Finish(Situation s, Choice choice)
    {
        choice.Apply();
        State.Situations.Remove(s);
    }

    /// <summary>Player command: answer an open situation. The last choice always means letting it run its course.</summary>
    public CommandResult Decide(long situationId, int index)
    {
        var s = State.Situations.Find(x => x.Id == situationId);
        if (s is null) return CommandResult.Fail("Это событие уже закончилось.");
        var choices = Choices(s);
        if (index < 0 || index >= choices.Count) return CommandResult.Fail("Нет такого решения.");
        var choice = choices[index];
        if (choice.Blocked is not null) return CommandResult.Fail(choice.Blocked);
        if (index == choices.Count - 1 && s.Kind is not (SituationKind.MigrantShip or SituationKind.Upswing))
        {
            s.LeftAlone = true;
            return new(true, "Событие пойдёт своим чередом.");
        }
        Finish(s, choice);
        Log($"{Title(s.Kind)}, «{CityById(s.CityId)!.Name}»: {char.ToLowerInvariant(choice.Label[0])}{choice.Label[1..]}.");
        return new(true, choice.Label + ".");
    }

    public static string Title(SituationKind kind) => kind switch
    {
        SituationKind.Strike => "Забастовка",
        SituationKind.Riot => "Беспорядки",
        SituationKind.CapitalFlight => "Бегство капитала",
        SituationKind.Intrigue => "Саботаж чиновников",
        SituationKind.Epidemic => "Эпидемия",
        SituationKind.MigrantShip => "Корабль с переселенцами",
        SituationKind.BrainDrain => "Отъезд специалистов",
        _ => "Общественный подъём"
    };

    private static string Story(Situation s) => s.Kind switch
    {
        SituationKind.Strike => "Рабочие недовольны жизнью и остановили промышленность. Хлеб и уголь для города они дают по-прежнему. Зарплата за время забастовки не идёт.",
        SituationKind.Riot => "Люди без постоянной работы вышли на улицы. Магазины и мастерские закрыты, новые жители не едут, а чем дольше беспорядки, тем больше погромов.",
        SituationKind.CapitalFlight => "Владельцы не верят правительству. Каждый день из страны уходит 3% свободных денег частного капитала.",
        SituationKind.Intrigue => "Чиновники и директора считают, что о них забыли. Они тянут с решениями и присматриваются к казне.",
        SituationKind.Epidemic => "Болезнь быстро расходится по городу. Люди умирают, на работу выходят не все, въезд закрыт.",
        SituationKind.MigrantShip => $"{s.People} человек просят принять их. Почти все они бедны, а каждому пятому нет шестнадцати.",
        SituationKind.BrainDrain => "Учителя и врачи не видят здесь будущего. Каждый день город теряет знания и опыт.",
        _ => "Люди довольны жизнью и верят в завтрашний день. Такое настроение можно направить на общее дело."
    };

    private static readonly SocialCategory[] Masses = [SocialCategory.Proletariat, SocialCategory.Precariat, SocialCategory.SocialClass];

    private List<Choice> Choices(Situation s)
    {
        var city = CityById(s.CityId)!;
        long treasury = State.Ledger.Balance(Ledger.Treasury), day = HoursPerDay;
        var list = new List<Choice>();
        void Add(string label, string effect, Action apply, long cost = 0, string? blocked = null) =>
            list.Add(new(label, effect, cost, blocked ?? (cost > treasury ? "В казне не хватает денег." : null), apply));
        string? weakPolice = city.Police * 1000 < city.Population * 3 ? "Нужно больше полиции: не меньше 3 на тысячу жителей." : null;
        const SocialCategory Workers = SocialCategory.Proletariat, Poor = SocialCategory.Precariat, Rich = SocialCategory.Bourgeoisie,
            Elite = SocialCategory.Elite, Creative = SocialCategory.CreativeClass, Security = SocialCategory.SecurityApparatus;
        switch (s.Kind)
        {
            case SituationKind.Strike:
                long bonus = checked(city.Employed * CityWage(city) * day * 7);
                Add("Поднять зарплаты", "Все предприятия города платят на 15% больше. Рабочие довольны, владельцы нет.", () =>
                {
                    foreach (var e in State.Enterprises.Where(e => e.CityId == city.Id)) e.Wage += Math.Max(1, e.Wage * 15 / 100);
                    Remember(city, 150, Workers); Remember(city, -60, Rich);
                });
                Add("Выплатить премию из казны", "Рабочие получают недельный заработок и выходят на работу.", () =>
                {
                    Grant(city, Workers, bonus); Remember(city, 90, Workers);
                }, bonus);
                Add("Разогнать силой", "Забастовка кончится сегодня. Рабочие и бедные запомнят это надолго.", () =>
                {
                    Remember(city, -150, Workers); Remember(city, -80, Poor, Creative); Remember(city, 40, Rich, Elite);
                }, blocked: weakPolice);
                Add("Ждать", $"Через {DaysLeft(s)} сут рабочие вернутся сами, но ничего не простят.", () => Remember(city, -40, Workers));
                break;
            case SituationKind.Riot:
                var (basics, services) = LivingBasket(city, city.Families[(int)FamilyGroup.Poor].People);
                long works = checked((basics + services) * 20);
                Add("Начать общественные работы", $"Люди расчищают улицы и строят бараки на {city.Population / 50} мест, казна платит за 20 дней.", () =>
                {
                    Grant(city, Poor, works); city.StateHomes += city.Population / 50; Remember(city, 130, Poor);
                }, works);
                Add("Раздать помощь", "Бедные семьи получают деньги на 10 дней жизни. Улицы успокоятся.", () =>
                {
                    Grant(city, Poor, works / 2); Remember(city, 70, Poor); Remember(city, -20, Rich);
                }, works / 2);
                Add("Навести порядок силой", "Порядок вернётся сегодня. Бедные и рабочие запомнят это надолго.", () =>
                {
                    city.OrderPermille = Math.Min(1000, city.OrderPermille + 200);
                    Remember(city, -150, Poor); Remember(city, -60, Workers, Creative); Remember(city, 50, Rich, Elite, Security);
                }, blocked: weakPolice);
                Add("Не вмешиваться", $"Через {DaysLeft(s)} сут всё стихнет, но до того разграбят предприятие.", () => Loot(city));
                break;
            case SituationKind.CapitalFlight:
                int tax = PolicyLevel(PolicyKind.ProfitTax);
                Add("Снизить налог на прибыль", tax > 0 ? $"Налог станет {Law(PolicyKind.ProfitTax).Values[tax - 1] / 10}%. Владельцы довольны, казна получает меньше." : "Налога на прибыль и так нет.", () =>
                {
                    ApplyPolicy(PolicyKind.ProfitTax, tax - 1); Remember(city, 120, Rich);
                }, blocked: tax > 0 ? null : "Налог на прибыль уже нулевой.");
                long guarantee = treasury / 10;
                Add("Дать гарантии вложений", "Казна передаёт частному капиталу десятую часть своих денег на новые проекты.", () =>
                {
                    PayUpTo(Ledger.Treasury, Ledger.Investors, guarantee, MoneyReason.SpecialGrant); Remember(city, 100, Rich); Remember(city, -30, Workers, Poor);
                }, guarantee);
                Add("Запретить вывоз денег", "Деньги останутся, но 60 дней частники не будут ничего строить.", () =>
                {
                    State.CapitalFrozenUntil = Hour + 60 * day; Remember(city, -120, Rich); Remember(city, 40, Workers);
                });
                Add("Не мешать", $"Ещё {DaysLeft(s)} сут деньги будут уходить.", () => { });
                break;
            case SituationKind.Intrigue:
                long salary = checked(city.Leaders * Config.Society.LeaderWageMultiple * CityWage(city) * day * 60);
                Add("Выдать премии чиновникам", "Руководство получает жалованье за два месяца вперёд и успокаивается.", () =>
                {
                    Grant(city, Elite, salary); Remember(city, 150, Elite); Remember(city, -40, Masses);
                }, salary);
                Add("Провести чистку", "90 дней никто не ворует из казны, народ одобряет. Чиновники этого не забудут.", () =>
                {
                    State.CleanUntil = Hour + 90 * day; Remember(city, -120, Elite); Remember(city, 60, Masses);
                });
                Add("Не обращать внимания", "Через несколько дней из казны пропадёт двадцатая часть денег.", () =>
                {
                    Grant(city, Elite, treasury / 20); Remember(city, 60, Elite); Log("Из казны пропали деньги: следы ведут к чиновникам.");
                });
                break;
            case SituationKind.Epidemic:
                long medicine = checked(city.Population * 400);
                Add("Закупить лекарства", "Через 3 дня болезнь отступит.", () =>
                {
                    PayUpTo(Ledger.Treasury, Ledger.Galaxy, medicine, MoneyReason.Medicine); city.EpidemicUntil = Hour + 3 * day;
                    city.HealthPermille = Math.Min(1000, city.HealthPermille + 60); Remember(city, 40, Masses);
                }, medicine);
                Add("Объявить карантин", "Болезнь пройдёт за 8 дней, но 12 дней предприятия будут работать на 70%.", () =>
                {
                    city.EpidemicUntil = Hour + 8 * day; city.QuarantineUntil = Hour + 12 * day; Remember(city, -30, Rich, Workers);
                });
                Add("Переждать", $"Болезнь пройдёт сама через {DaysLeft(s)} сут. Умрёт больше всего людей.", () =>
                {
                    Remember(city, -60, Masses); city.HealthPermille = Math.Min(1000, city.HealthPermille + 80);
                });
                break;
            case SituationKind.MigrantShip:
                long help = checked(s.People * 10_000);
                Add("Принять всех", $"В городе станет на {s.People} человек больше, свободных мест сейчас {Math.Max(0, Homes(city) - city.Population)}.", () =>
                {
                    Welcome(city, s.People, s.People / 5, 1); Remember(city, -30, Workers);
                });
                Add("Принять и помочь", "То же, но казна даёт каждому 10 кр на первое время. Бедные и учителя одобряют.", () =>
                {
                    Welcome(city, s.People, s.People / 5, 1); Grant(city, Poor, help); Remember(city, 50, Poor, Creative);
                }, help);
                Add("Взять только специалистов", $"Приедут {s.People / 4} обученных взрослых, уровень знаний города вырастет.", () =>
                {
                    Welcome(city, s.People / 4, 0, 3); city.SkillPermille = Math.Min(1000, city.SkillPermille + 25); Remember(city, -20, Poor, Creative);
                });
                Add("Отказать", "Корабль уйдёт к соседям.", () => Remember(city, -20, Creative, SocialCategory.SocialClass));
                break;
            case SituationKind.BrainDrain:
                long grants = checked((city.Teachers + city.Medics) * CityWage(city) * day * 60);
                Add("Дать надбавки", "Учителя и врачи получают заработок за два месяца вперёд и остаются.", () =>
                {
                    Grant(city, Creative, grants); Remember(city, 150, Creative);
                }, grants);
                Add("Запретить выезд", "Они останутся, но будут работать без желания.", () =>
                {
                    Remember(city, -100, Creative); Remember(city, -30, Workers); city.HealthPermille = Math.Max(0, city.HealthPermille - 40);
                }, blocked: weakPolice);
                Add("Отпустить", $"За {DaysLeft(s)} сут город потеряет часть знаний и несколько семей.", () => Depart(city, (city.Teachers + city.Medics) / 3));
                break;
            default:
                Add("Построить жильё всем миром", $"Жители своими руками возводят дома на {city.Population / 20} мест.", () =>
                {
                    city.StateHomes += city.Population / 20; Remember(city, 20, Masses);
                });
                Add("Объявить трудовой рывок", "40 дней предприятия дают на 12% больше.", () =>
                {
                    city.DriveUntil = Hour + 40 * day; Remember(city, -20, Workers); Remember(city, 40, Rich);
                });
                Add("Устроить праздник", "Все долго будут вспоминать его добром.", () => Remember(city, 60, Everyone), checked(city.Population * 300));
                Add("Просто порадоваться", "Подъём пройдёт сам.", () => { });
                break;
        }
        return list;
    }

    private long DaysLeft(Situation s) => Math.Max(1, (s.Deadline - Hour + HoursPerDay - 1) / HoursPerDay);

    private void Welcome(City city, long people, long children, long cashEach)
    {
        Admit(city, people, children, cashEach);
        city.Vitals.Arrived += people;
        AllocateLabor(city);
    }

    /// <summary>A riot left alone ends in the wreck of one plant, a private one if there is any.</summary>
    private void Loot(City city)
    {
        var victim = State.Enterprises.Where(e => e.CityId == city.Id && !InCity(e)).OrderBy(e => e.Owner == Owner.State).ThenByDescending(e => e.ConditionPermille).ThenBy(e => e.Id).FirstOrDefault();
        if (victim is null) return;
        victim.ConditionPermille = Math.Max(0, victim.ConditionPermille - 400);
        Remember(city, -60, SocialCategory.Bourgeoisie);
        Log($"Погром в городе «{city.Name}»: пострадало предприятие «{types[victim.Type].Name}».");
    }

    private SituationView[] SituationViews() => State.Situations.Select(s => new SituationView(s.Id, s.Kind, s.CityId, CityById(s.CityId)!.Name, Title(s.Kind), Story(s),
        Math.Max(0, s.Deadline - Hour), s.LeftAlone, Choices(s).Select(c => new ChoiceView(c.Label, c.Effect, c.Cost, c.Blocked)).ToArray())).ToArray();
}
