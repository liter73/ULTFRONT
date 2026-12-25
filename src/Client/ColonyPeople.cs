using System;
using System.Collections.Generic;
using System.Linq;
using Godot;
using Ultfront.Simulation.Colony;

namespace Ultfront.Client;

/// <summary>Everything about people in the colony interface: residents, laws, reasons behind moods and the card of an open situation.</summary>
public partial class ColonyView
{
    private static readonly string[] FamilyNames = ["Обеспеченные", "Работающие", "Бедные"];
    private static readonly Color Good = new("6fc27a"), Neutral = new("d9c36a"), Bad = new("e05a4a");
    private PanelContainer _situation = null!;
    private Label _situationTitle = null!, _situationText = null!;
    private VBoxContainer _situationChoices = null!;
    private string _situationKey = "";
    private readonly List<(PolicyKind Kind, Button[] Levels, Label Note)> _policyRows = new();

    public bool SituationShown => _situation.Visible;
    public string SituationTitle => _situationTitle.Text;
    public Button SituationChoice(int index) => _situationChoices.GetChild<Button>(2 * index);
    public Button PolicyButton(PolicyKind kind, int level) => _policyRows[(int)kind].Levels[level];

    public Button BuildHomes { get; private set; } = null!;

    private static Label SmallText()
    {
        var label = Text();
        label.AddThemeFontSizeOverride("font_size", 11);
        return label;
    }

    public static Color MoodColor(int mood) => mood >= 550 ? Good : mood >= 400 ? Neutral : Bad;
    private static string Percent(int permille) => $"{permille / 10}%";
    private static string Signed(int permille) => permille >= 0 ? $"+{Math.Max(1, permille / 10)}" : $"−{Math.Max(1, -permille / 10)}";

    private static string FactorName(MoodFactor factor) => factor switch
    {
        MoodFactor.Living => "уровень жизни",
        MoodFactor.Habit => "по сравнению с привычным",
        MoodFactor.Work => "работа",
        MoodFactor.Homes => "нехватка жилья",
        MoodFactor.Health => "здоровье",
        MoodFactor.Order => "порядок",
        MoodFactor.Inequality => "неравенство",
        MoodFactor.Business => "прибыль предприятий",
        MoodFactor.Laws => "законы и службы",
        _ => "память о ваших решениях"
    };

    private static (string Name, string About) PolicyText(PolicyKind kind) => kind switch
    {
        PolicyKind.IncomeTax => ("Подоходный налог", "Доля зарплаты, которая уходит в казну."),
        PolicyKind.ProfitTax => ("Налог на прибыль", "Доля прибыли частных предприятий."),
        PolicyKind.SocialSpending => ("Социальный бюджет", "Доля доходов казны: сначала зарплаты учителей, врачей и полиции, остальное — выплаты жителям."),
        PolicyKind.Benefits => ("Пособия", "До какой доли прожиточного минимума казна доплачивает бедным семьям."),
        PolicyKind.MinimumWage => ("Минимальная зарплата", "Доля от стоимости жизни семьи работника. Высокая зарплата удорожает товары."),
        PolicyKind.WorkDay => ("Рабочий день", "Длинный день даёт больше продукции, но портит здоровье и настроение."),
        PolicyKind.Migration => ("Приезжие", "Сколько людей могут приехать извне. За набор переселенцев платит казна."),
        PolicyKind.Education => ("Школы", "Учителей на 1000 жителей. Знания растут годами и повышают выработку."),
        PolicyKind.Health => ("Больницы", "Врачей и медсестёр на 1000 жителей. Здоровые живут дольше и реже болеют."),
        PolicyKind.Order => ("Полиция", "Полицейских на 1000 жителей. С 3 на тысячу можно подавлять забастовки и беспорядки."),
        _ => ("Рост госпредприятий", "Могут ли директора расширять завод на его прибыль, если продукции не хватает и вложения окупятся за год. Пока копят, казна эту прибыль не получает.")
    };

    private static string LevelText(PolicyKind kind, int level, int value) => kind switch
    {
        PolicyKind.MinimumWage when value == 0 => "Нет",
        PolicyKind.WorkDay => new[] { "Короткий", "Обычный", "Длинный" }[Math.Min(level, 2)],
        PolicyKind.Migration => new[] { "Закрыто", "Отбор", "Открыто", "Набор" }[Math.Min(level, 3)],
        PolicyKind.Education or PolicyKind.Health or PolicyKind.Order => value.ToString(),
        PolicyKind.StateInvestment => value == 0 ? "По приказу" : "Сами",
        _ => Percent(value)
    };

    // ---------- State panel: residents and laws ----------

    private void BuildPeopleTabs(TabContainer tabs)
    {
        AddStateTab(tabs, "Жители", ResidentsText);
        var scroll = new ScrollContainer { Name = "Законы", HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled };
        tabs.AddChild(scroll);
        var column = new VBoxContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        scroll.AddChild(column);
        var intro = Text();
        column.AddChild(intro);
        _stateLive.Add((intro, s => $"Поддержка власти {Percent(s.People.Support)}, настроение жителей {Percent(s.People.Mood)}. " +
            $"Принятый закон нельзя менять {Config.Population.PolicyCooldownDays} сут."));
        foreach (var law in Config.Population.Policies)
        {
            var (name, about) = PolicyText(law.Kind);
            column.AddChild(new HSeparator());
            column.AddChild(new Label { Text = name, TooltipText = about, MouseFilter = MouseFilterEnum.Pass });
            var row = new HBoxContainer();
            row.AddThemeConstantOverride("separation", 3);
            column.AddChild(row);
            var buttons = new Button[law.Values.Length];
            for (int i = 0; i < buttons.Length; i++)
            {
                int level = i;
                var kind = law.Kind;
                buttons[i] = MakeButton(LevelText(kind, i, law.Values[i]), () => Run(w => w.SetPolicy(kind, level)), Opinion(law.Mood[i]));
                buttons[i].ToggleMode = true;
                buttons[i].SizeFlagsHorizontal = SizeFlags.ExpandFill;
                buttons[i].ClipText = true;
                row.AddChild(buttons[i]);
            }
            var note = SmallText();
            column.AddChild(note);
            _policyRows.Add((law.Kind, buttons, note));
        }
        _stateActions.Add(ShowPolicies);
    }

    /// <summary>Who gains and who loses from a level of a law, strongest feelings first.</summary>
    private static string Opinion(int[] mood)
    {
        string List(IEnumerable<int> who) => string.Join(", ", who.Select(k => $"{SocietyBars.Names[k].ToLowerInvariant()} {Signed(mood[k])}"));
        var groups = Enumerable.Range(0, mood.Length).Where(k => k != (int)SocialCategory.Army);
        var pro = groups.Where(k => mood[k] > 0).OrderByDescending(k => mood[k]).ToArray();
        var contra = groups.Where(k => mood[k] < 0).OrderBy(k => mood[k]).ToArray();
        if (pro.Length + contra.Length == 0) return "Все привыкли к этому.";
        return string.Join("\n", new[] { pro.Length > 0 ? "За: " + List(pro) : "", contra.Length > 0 ? "Против: " + List(contra) : "" }.Where(t => t.Length > 0));
    }

    private void ShowPolicies(ColonySnapshot s)
    {
        foreach (var (kind, buttons, note) in _policyRows)
        {
            var policy = s.People.Policies[(int)kind];
            for (int i = 0; i < buttons.Length; i++)
            {
                buttons[i].SetPressedNoSignal(i == policy.Level);
                buttons[i].Disabled = policy.WaitHours > 0 && i != policy.Level;
            }
            note.Text = PolicyText(kind).About + "\n" + Opinion(Config.Population.Policies[(int)kind].Mood[policy.Level]) +
                (policy.WaitHours > 0 ? $"\nМожно изменить через {(policy.WaitHours + 23) / 24} сут." : "");
        }
    }

    private string ResidentsText(ColonySnapshot s)
    {
        var p = s.People;
        long born = p.Cities.Sum(c => c.Born), died = p.Cities.Sum(c => c.Died), arrived = p.Cities.Sum(c => c.Arrived), left = p.Cities.Sum(c => c.Left);
        var month = s.Society.History.TakeLast(30).ToArray();
        string text = $"Поддержка власти: {Percent(p.Support)}\nНастроение жителей: {Percent(p.Mood)}\n" +
            (p.CorruptionYesterday > 0 ? $"Чиновники украли вчера: {Cr(p.CorruptionYesterday)}\n" : "") +
            $"\nВчера родились {N(born)}, умерли {N(died)}, приехали {N(arrived)}, уехали {N(left)}.\n" +
            $"За {month.Length} сут: родились {N(month.Sum(d => d.Born))}, умерли {N(month.Sum(d => d.Died))}, приехали {N(month.Sum(d => d.Arrived))}, уехали {N(month.Sum(d => d.Left))}.\n";
        foreach (var c in p.Cities)
            text += $"\n{s.Cities.First(x => x.Id == c.CityId).Name.ToUpperInvariant()}\n" + CitizensText(c) + "\n";
        return text + "\nПоддержка — настроение групп с учётом их влияния: если она ниже 48%, чиновники начинают воровать из казны. " +
            "Жизнь людей идёт быстрее календаря: год игры — около двенадцати лет.";
    }

    private static string CitizensText(CitizensView c)
    {
        long population = c.Children + c.Adults + c.Elders, homes = c.StateHomes + c.PrivateHomes;
        string text = $"Дети {N(c.Children)} · взрослые {N(c.Adults)} · пожилые {N(c.Elders)}\n" +
            $"Без работы: {N(c.Unemployed)}\n" +
            $"Жильё: {N(homes)} мест, из них казённых {N(c.StateHomes)}" + (c.PlacesUnderConstruction > 0 ? $", строится {N(c.PlacesUnderConstruction)}" : "") +
            (population > homes ? $". Без своего жилья {N(population - homes)}" : $". Свободно {N(homes - population)}") +
            $"\nАренда: {c.RentPerDay / 1000.0:0.000} кр в сутки с человека\n" +
            $"Знания {Percent(c.SkillPermille)} · здоровье {Percent(c.HealthPermille)} · порядок {Percent(c.OrderPermille)}\n" +
            $"Учителей {N(c.Teachers)}, врачей и медсестёр {N(c.Medics)}, полицейских {N(c.Police)}\n" +
            $"Выработка: {Percent((int)c.ProductivityPermille)} от обычной" + (c.CostOfLivingPermille > 1300 ? $"\nНеобходимое подорожало в {c.CostOfLivingPermille / 1000.0:0.0} раза" : "") +
            (c.Epidemic ? "\nВ городе эпидемия" : "") + "\n";
        foreach (var f in c.Families)
            if (f.People > 0)
                text += $"\n{FamilyNames[(int)f.Group]}: {N(f.People)} чел., достаток {Percent(f.WellbeingPermille)}, доход {f.IncomeYesterday / (double)f.People / 1000:0.00} кр и сбережения {f.Cash / (double)f.People / 1000:0.0} кр на человека";
        return text;
    }

    private string ReasonsText(ColonySnapshot s, int category)
    {
        var reasons = s.People.Reasons[category];
        string list = string.Join("\n", reasons.OrderByDescending(r => Math.Abs(r.Value)).Select(r => $"  {Signed(r.Value)} {FactorName(r.Factor)}"));
        return $"Настроение: {Percent(s.People.CategoryMood[category])}" + (reasons.Length == 0 ? "" : $", движется к {Percent(Math.Clamp(500 + reasons.Sum(r => r.Value), 0, 1000))}\n  50 — исходное\n{list}");
    }

    private void AddCitizensTab(long id)
    {
        var column = Tab("Жители", s => s.People.Cities.FirstOrDefault(c => c.CityId == id) is { } c ? $"Настроение: {Percent(c.Mood)}\n" + CitizensText(c) : null);
        var h = Config.Population.Housing;
        var build = MakeButton("Построить жилой квартал", () => Run(w => w.BuildHousing(id)), wrap: true);
        column.AddChild(build);
        BuildHomes = build;
        _liveActions.Add(s => build.Text = $"Построить жилой квартал: {h.Places} мест, около {Cr(s.People.QuarterCost)}, {h.BuildHours / 24} сут");
        // Quarters are built inside the city, so their sites have no icon of their own: the newest one is given up first.
        column.AddChild(CancelButton("стройку квартала", s => s.Cities.FirstOrDefault(c => c.Id == id) is { } city
            ? s.Projects.LastOrDefault(p => p.Kind == ProjectKind.Housing && p.Position == city.Position && CanGiveUp(p)) : null));
    }

    // ---------- The card of an open situation ----------

    private void BuildSituationCard()
    {
        // Between the state panel on the left and the selection panel on the right, under the hint line.
        _situation = Panel("Situation", LayoutPreset.CenterTop, -128, 100, 152, 100);
        _situation.CustomMinimumSize = new Vector2(280, 0);
        _situation.Visible = false;
        var column = new VBoxContainer();
        column.AddThemeConstantOverride("separation", 4);
        _situation.AddChild(column);
        _situationTitle = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart };
        _situationTitle.AddThemeFontSizeOverride("font_size", 15);
        column.AddChild(_situationTitle);
        _situationText = SmallText();
        column.AddChild(_situationText);
        _situationChoices = new VBoxContainer();
        column.AddChild(_situationChoices);
        var pause = new CheckBox { Text = "Пауза при новых событиях", ButtonPressed = true, FocusMode = FocusModeEnum.None };
        pause.Toggled += on => _host.PauseOnSituations(on);
        column.AddChild(pause);
        _host.PauseOnSituations(true);
        // Wrapped lines settle their height only after layout, so the card shrinks to its text afterwards.
        column.MinimumSizeChanged += () => _situation.CallDeferred(Control.MethodName.ResetSize);
    }

    /// <summary>Shows the oldest situation still waiting for an answer; the buttons are rebuilt only when the question changes.</summary>
    private void ShowSituation(ColonySnapshot s)
    {
        var open = s.People.Situations.Where(x => !x.LeftAlone).ToArray();
        _situation.Visible = open.Length > 0;
        if (open.Length == 0) { _situationKey = ""; return; }
        var now = open[0];
        _situationTitle.Text = now.Title;
        _situationText.Text = $"{now.CityName}. {now.Text}\nОсталось {(now.HoursLeft + 23) / 24} сут." + (open.Length > 1 ? $" Ждут решения ещё {open.Length - 1}." : "");
        string key = $"{now.Id}:{now.Choices.Length}";
        if (key != _situationKey)
        {
            _situationKey = key;
            foreach (Node child in _situationChoices.GetChildren()) { _situationChoices.RemoveChild(child); child.QueueFree(); }
            for (int i = 0; i < now.Choices.Length; i++)
            {
                int index = i;
                long id = now.Id;
                var button = MakeButton("", () => Run(w => w.Decide(id, index)), wrap: true);
                _situationChoices.AddChild(button);
                _situationChoices.AddChild(SmallText());
            }
        }
        for (int i = 0; i < now.Choices.Length; i++)
        {
            var choice = now.Choices[i];
            var button = SituationChoice(i);
            button.Text = choice.Label + (choice.Cost > 0 ? $" · {Cr(choice.Cost)}" : "");
            _situationChoices.GetChild<Label>(2 * i + 1).Text = choice.Blocked ?? choice.Effect;
            button.Disabled = choice.Blocked is not null;
        }
    }
}
