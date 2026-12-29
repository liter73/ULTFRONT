using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Godot;
using Ultfront.Simulation.Application;
using Ultfront.Simulation.Colony;
using SimOwner = Ultfront.Simulation.Colony.Owner;

namespace Ultfront.Client;

public enum ColonyPick { None, City, Enterprise, Plot, Project, Road, Atlas, Area, Terrain }
public enum ColonyTool { None, City, Road, Enterprise }

/// <summary>
/// Colony interface: a top bar (time, speed, treasury), a build bar, a state panel and a selection panel with tabs,
/// icons over the planet and simple 3D models. It only reads published snapshots and sends commands;
/// the simulation decides whether a command is possible.
/// </summary>
public partial class ColonyView : Control
{
    public const string ConfigPath = "res://config/colony.json";
    private const float CityPick = 18, ObjectPick = 13, RoadPick = 7, Lift = 0.3f;
    private static readonly Dictionary<string, string> Glyphs = new()
    {
        ["farm"] = "Ф", ["coal-mine"] = "У", ["iron-mine"] = "Ж", ["oil-well"] = "Н", ["copper-mine"] = "М", ["gold-mine"] = "З",
        ["tungsten-mine"] = "В", ["steel-mill"] = "С", ["refinery"] = "Т", ["goods-factory"] = "П", ["luxury-workshop"] = "Р"
    };
    private static readonly Theme UiTheme = new() { DefaultFontSize = 13 };

    private Bootstrap _app = null!;
    private ColonyHost _host = null!;
    private ColonyModels _models = null!;
    private ColonyHostSnapshot? _shown;
    private double _refreshTimer;
    private string _feedback = "";
    private double _feedbackTime;
    private PanelContainer _top = null!, _build = null!, _statePanel = null!, _selection = null!, _hintPanel = null!;
    private Label _clock = null!, _treasury = null!, _population = null!, _hint = null!, _events = null!, _selectionTitle = null!;
    private readonly List<(Button Button, int Speed)> _speedButtons = new();
    private TabContainer _selectionTabs = null!;
    private readonly List<(Label Label, Func<ColonySnapshot, string?> Text)> _live = new();
    private readonly List<(Label Label, Func<ColonySnapshot, string> Text)> _stateLive = new();
    private readonly List<Action<ColonySnapshot>> _liveActions = new();
    private readonly List<Action<ColonySnapshot>> _stateActions = new();
    private SocietyBars _societyBars = null!;
    private SocietyHistory _societyHistory = null!;
    private Label _financeHeader = null!, _financeDetail = null!, _financePayments = null!;
    private readonly Button[] _financeRows = new Button[ColonyWorld.SectorCount];
    private readonly Label[,] _financeCells = new Label[ColonyWorld.SectorCount, 3];
    private Button _financeYesterday = null!, _financeWindow = null!;
    private int _financeSector;
    private Label _societyDetail = null!, _societyNote = null!;
    private Dir? _clickedSite;
    private Dir[] _outline = [];
    private PlanetGrid? _grid;
    private BasinView[]? _indexedBasins;
    private readonly Dictionary<int, BasinView> _cellBasin = new();
    private (int Cell, long Hour, PlotQuote? Quote) _quote = (-1, -1, null);
    private bool _quoteBusy;
    private VBoxContainer? _cityEnterprises;
    private string _cityEnterprisesKey = "";
    private Dir? _roadStart;

    public ColonyPick SelectedKind { get; private set; }
    public long SelectedId { get; private set; } = -1;
    public ColonyTool Tool { get; private set; }
    public string? ToolType { get; private set; }
    public ColonyHost Host => _host;
    public ColonyHostSnapshot Latest => _host.Latest;
    public bool Placing => Tool != ColonyTool.None;
    public string Feedback => _feedback;
    public int SelectionTabCount => _selection.Visible ? _selectionTabs.GetTabCount() : 0;
    public int ModelCount => _models.Count;
    public bool StatePanelOpen => _statePanel.Visible;
    public SocietyBars SocietyBars => _societyBars;
    public SocietyHistory SocietyHistory => _societyHistory;
    public string SocietyDetailText => _societyDetail.Text;
    public Button FinanceRow(MoneySector sector) => _financeRows[(int)sector];
    public Button FinanceWindowButton => _financeWindow;
    public int FinanceSector => _financeSector;
    public string FinanceDetailText => _financeDetail.Text;
    public string FinancePaymentsText => _financePayments.Text;
    public string FinanceCell(MoneySector sector, int column) => _financeCells[(int)sector, column].Text;
    // The capital (or the first city) is the camera's home: the "focus" key returns here.
    public Vector3 HomeDirection => ToGodot((Latest.World.Cities.FirstOrDefault(c => c.Capital) ?? Latest.World.Cities[0]).Position);

    public static Vector3 ToGodot(Dir d) => new((float)d.X, (float)d.Y, (float)d.Z);
    public static Dir ToDir(Vector3 v) => new Dir(v.X, v.Y, v.Z).Normalized();
    private ColonyConfig Config => _host.Config;

    public void Build(Bootstrap app, ColonyHost host, SaveShelf shelf)
    {
        _app = app;
        _host = host;
        _shelf = shelf;
        Name = "Colony";
        SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        MouseFilter = MouseFilterEnum.Ignore;
        _models = new ColonyModels(app, app.Config.Radius);
        BuildTopBar();
        BuildBuildBar();
        BuildStatePanel();
        BuildSelectionPanel();
        BuildSituationCard();
        BuildSaves();
        _hintPanel = Panel("Hint", LayoutPreset.TopWide, 351, 48, -328, 82);
        _hintPanel.MouseFilter = MouseFilterEnum.Ignore;
        _hint = new Label { HorizontalAlignment = HorizontalAlignment.Center, AutowrapMode = TextServer.AutowrapMode.WordSmart, MouseFilter = MouseFilterEnum.Ignore };
        _hintPanel.AddChild(_hint);
        _events = new Label { Name = "Events", Theme = new Theme { DefaultFontSize = 11 }, MouseFilter = MouseFilterEnum.Ignore, VerticalAlignment = VerticalAlignment.Bottom };
        _events.AddThemeConstantOverride("outline_size", 4);
        _events.AddThemeColorOverride("font_outline_color", new Color(0, 0, 0, 0.85f));
        AddChild(_events);
        _events.SetAnchorsAndOffsetsPreset(LayoutPreset.BottomLeft);
        _events.OffsetLeft = 10; _events.OffsetRight = 560; _events.OffsetTop = -145; _events.OffsetBottom = -76;
        _events.ClipText = true;
        Refresh(host.Latest);
    }

    // ---------- Layout ----------

    private PanelContainer Panel(string name, LayoutPreset preset, float left, float top, float right, float bottom)
    {
        var panel = new PanelContainer { Name = name, Theme = UiTheme };
        panel.AddThemeStyleboxOverride("panel", new StyleBoxFlat
        {
            BgColor = new Color(0.05f, 0.08f, 0.11f, 0.92f), CornerRadiusTopLeft = 7, CornerRadiusTopRight = 7,
            CornerRadiusBottomLeft = 7, CornerRadiusBottomRight = 7, ContentMarginLeft = 8, ContentMarginRight = 8,
            ContentMarginTop = 5, ContentMarginBottom = 5
        });
        AddChild(panel);
        panel.SetAnchorsPreset(preset);
        panel.OffsetLeft = left; panel.OffsetTop = top; panel.OffsetRight = right; panel.OffsetBottom = bottom;
        return panel;
    }

    // Long panel actions wrap instead of widening the panel past the screen edge.
    private static Button MakeButton(string text, Action pressed, string? tooltip = null, bool wrap = false)
    {
        var button = new Button { Text = text, FocusMode = FocusModeEnum.None, TooltipText = tooltip ?? "" };
        if (wrap) button.AutowrapMode = TextServer.AutowrapMode.WordSmart;
        button.Pressed += pressed;
        return button;
    }

    private static Label Text(string text = "") => new() { Text = text, AutowrapMode = TextServer.AutowrapMode.WordSmart, SizeFlagsHorizontal = SizeFlags.ExpandFill };

    private void BuildTopBar()
    {
        _top = Panel("ColonyTopBar", LayoutPreset.TopWide, 8, 6, -146, 40);
        var row = new HBoxContainer();
        row.AddThemeConstantOverride("separation", 4);
        _top.AddChild(row);
        _clock = new Label { CustomMinimumSize = new Vector2(104, 0) };
        row.AddChild(_clock);
        foreach (int speed in Config.Speeds)
        {
            var button = MakeButton(speed == 0 ? "II" : $"×{speed}", () => _host.SetSpeed(speed), speed == 0 ? "Пауза" : $"{speed} игровых часов в секунду");
            button.ToggleMode = true;
            button.CustomMinimumSize = new Vector2(34, 0);
            _speedButtons.Add((button, speed));
            row.AddChild(button);
        }
        row.AddChild(MakeButton("+1ч", StepHour, "Шаг на один час (только на паузе)"));
        row.AddChild(new Control { SizeFlagsHorizontal = SizeFlags.ExpandFill });
        _treasury = new Label { TooltipText = "Казна государства", MouseFilter = MouseFilterEnum.Pass };
        row.AddChild(_treasury);
        _population = new Label { TooltipText = "Население всех городов и настроение жителей", MouseFilter = MouseFilterEnum.Pass };
        row.AddChild(_population);
        row.AddChild(MakeButton("Государство", ToggleStatePanel));
        row.AddChild(MakeButton("Партии", ToggleSaves, "Сохранить игру или загрузить другую"));
    }

    private void BuildBuildBar()
    {
        _build = Panel("ColonyBuildBar", LayoutPreset.BottomRight, -488, -44, -8, -8);
        var row = new HBoxContainer();
        _build.AddChild(row);
        BuildAtlasButtons(row);
        var city = Config.City;
        row.AddChild(MakeButton("Город", () => StartTool(ColonyTool.City),
            $"Основать колонию: {city.FoundCost:N0} кр, {city.FoundSteelKg / 1000} т стали, {city.FoundBuildHours} ч; прибудут {city.Colonists} колонистов."));
        var t = Config.Transport;
        row.AddChild(MakeButton("Магистраль", () => StartTool(ColonyTool.Road),
            $"Магистраль: {t.RoadCostPerKm} кр и {t.RoadSteelKgPerKm} кг стали за км; перевозка в {t.OffroadPerTonneKm / t.RoadPerTonneKm} раз дешевле бездорожья."));
        var menu = new MenuButton { Text = "Предприятие ▾", FocusMode = FocusModeEnum.None, Flat = false };
        var popup = menu.GetPopup();
        for (int i = 0; i < Config.Enterprises.Length; i++)
        {
            var type = Config.Enterprises[i];
            if (type.Site == EnterpriseSite.InCity) continue; // opened by private capital only
            popup.AddItem($"{type.Name} — {type.BuildCost:N0} кр{(type.Site == EnterpriseSite.Basin ? " (на участке бассейна)" : "")}", i);
        }
        popup.IdPressed += id => StartTool(ColonyTool.Enterprise, Config.Enterprises[id].Id);
        row.AddChild(menu);
    }

    private void BuildStatePanel()
    {
        _statePanel = Panel("ColonyStatePanel", LayoutPreset.LeftWide, 8, 48, 344, -136);
        _statePanel.Visible = false;
        var column = new VBoxContainer();
        _statePanel.AddChild(column);
        var header = new HBoxContainer();
        column.AddChild(header);
        header.AddChild(new Label { Text = "ГОСУДАРСТВО", SizeFlagsHorizontal = SizeFlags.ExpandFill });
        header.AddChild(MakeButton("✕", () => _statePanel.Visible = false));
        var tabs = new TabContainer { SizeFlagsVertical = SizeFlags.ExpandFill };
        column.AddChild(tabs);
        BuildFinanceTab(tabs);
        AddStateTab(tabs, "Рынок", s => string.Join("\n", s.Goods.Select(g =>
            $"{g.Name}: {Price(g, g.MarketPrice)} · продано {(g.Kind == GoodKind.Service ? N(g.TradedYesterdayKg) + " ч" : N(g.TradedYesterdayKg / 1000) + " т")}" +
            (g.GalacticPrice is long gp ? $" · галактика {gp} кр/т" + (g.ImportedYesterdayKg > 0 ? $", ввезено {N(g.ImportedYesterdayKg / 1000)} т" : "") : ""))) +
            "\n\nЦены — средние по вчерашним сделкам. Галактика продаёт сырьё только тем, у кого оно на исходе; доставка " +
            $"{Config.Galactic.DeliveryHours / 24} сут.\n\nУслуги меряются часами работы, их нельзя ввезти или запасти. Активных товаров: {Config.Goods.Count(g => g.Kind != GoodKind.Service)}, услуг: {Config.Goods.Count(g => g.Kind == GoodKind.Service)}. " +
            $"Справочник будущих цепочек: {Config.Catalog.Goods.Length} товаров, {Config.Catalog.Services.Length} услуг.");
        AddStateTab(tabs, "Земля", s =>
        {
            int total = s.Basins.Sum(b => b.Cells.Length), sold = s.Plots.Count(p => p.Owner != SimOwner.State);
            return $"Бассейнов на планете: {s.Basins.Length}, участков в них: {N(total)}.\nПродано частному капиталу: {sold}.\n" +
                $"Свободные деньги частного капитала: {Cr(s.InvestorsCash)}\n\n" +
                "Государство распоряжается участками в своих границах. Выбери свободный участок и продай его: частники платят " +
                "столько, сколько, по их расчёту, принесёт шахта, затем сами строят её и расширяют. Добытое уходит на общий рынок, " +
                "прибыль — владельцам, казне — налог на прибыль.";
        });
        BuildSocietyTab(tabs);
        BuildPeopleTabs(tabs);
    }

    /// <summary>Opens or closes the state panel; an opened panel is filled at once, even while the game is paused.</summary>
    public void ToggleStatePanel()
    {
        _statePanel.Visible = !_statePanel.Visible;
        if (_statePanel.Visible) RefreshState(Latest.World);
    }

    private void RefreshState(ColonySnapshot s)
    {
        foreach (var (label, text) in _stateLive) label.Text = text(s);
        foreach (var action in _stateActions) action(s);
    }

    private static readonly string[] SectorShort = ["Жители", "Госпредприятия", "Частн. предпр.", "Казна", "Частн. капитал", "Внешний мир"];
    private static readonly string[] SectorFull =
        ["Жители городов", "Государственные предприятия", "Частные предприятия", "Казна", "Частный капитал", "Внешний мир (соседи и галактика)"];

    private static string ReasonName(MoneyReason reason) => reason switch
    {
        MoneyReason.Endowment => "стартовые средства",
        MoneyReason.ColonistSavings => "сбережения колонистов",
        MoneyReason.Sale => "товары",
        MoneyReason.Import => "импорт",
        MoneyReason.Haulage => "перевозка",
        MoneyReason.Wages => "зарплата",
        MoneyReason.RegionalAid => "региональная помощь",
        MoneyReason.Export => "экспорт",
        MoneyReason.IncomeTax => "подоходный налог",
        MoneyReason.ProfitTax => "налог на прибыль",
        MoneyReason.StateProfit => "перечисления госпредприятий",
        MoneyReason.OwnerIncome => "доход владельцев",
        MoneyReason.CapitalIncome => "перечисления частному капиталу",
        MoneyReason.PublicSpending => "выплаты казны городам",
        MoneyReason.UnemploymentBenefit => "пособия безработным",
        MoneyReason.Emission => "выпуск новых денег",
        MoneyReason.LeaderSalary => "жалованье руководства",
        MoneyReason.Subsidy => "дотация на зарплату",
        MoneyReason.CapitalInjection => "вложение владельца в зарплату",
        MoneyReason.LandSale => "земля",
        MoneyReason.ConstructionWork => "строительные работы",
        MoneyReason.ColonyFounding => "набор и доставка колонистов",
        MoneyReason.Rent => "аренда жилья",
        MoneyReason.PublicSalary => "зарплата учителей, врачей и полиции",
        MoneyReason.SpecialGrant => "особые выплаты казны",
        MoneyReason.Corruption => "украдено чиновниками",
        MoneyReason.MigrantSavings => "сбережения уехавших",
        MoneyReason.CapitalFlight => "вывоз капитала",
        MoneyReason.Medicine => "лекарства",
        MoneyReason.VehicleService => "техническое обслуживание",
        MoneyReason.Warehouse => "склад",
        MoneyReason.TransitLine => "транспортная линия",
        MoneyReason.VehiclePurchase => "покупка грузовика",
        MoneyReason.WorkingCapital => "оборотные средства нового предприятия",
        _ => "резерв стройки"
    };

    /// <summary>Compact money for the narrow table: credits, thousands or millions.</summary>
    private static string Short(long milli)
    {
        double cr = milli / (double)ColonyConfig.MilliPerCredit, a = Math.Abs(cr);
        string text = a >= 1_000_000 ? $"{cr / 1_000_000:0.0} млн" : a >= 10_000 ? $"{cr / 1000:0} тыс" : a >= 1000 ? $"{cr / 1000:0.0} тыс" : $"{Math.Truncate(cr):0}";
        return text.Replace('.', ',').Replace('-', '−');
    }

    /// <summary>"Finance" tab: money received and paid by each sector, yesterday or over the kept journal; a sector in detail.</summary>
    private void BuildFinanceTab(TabContainer tabs)
    {
        var scroll = new ScrollContainer { Name = "Финансы", HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled };
        tabs.AddChild(scroll);
        var column = new VBoxContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        column.AddThemeConstantOverride("separation", 6);
        scroll.AddChild(column);
        _financeHeader = Text();
        column.AddChild(_financeHeader);
        var period = new HBoxContainer();
        var group = new ButtonGroup();
        _financeYesterday = MakeButton("Вчера", () => ShowFinance(Latest.World));
        _financeWindow = MakeButton($"{Config.Finance.JournalDays} сут", () => ShowFinance(Latest.World));
        foreach (var b in new[] { _financeYesterday, _financeWindow })
        {
            b.ToggleMode = true; b.ButtonGroup = group; b.SizeFlagsHorizontal = SizeFlags.ExpandFill;
            period.AddChild(b);
        }
        _financeYesterday.ButtonPressed = true;
        column.AddChild(period);
        var table = new GridContainer { Name = "FinanceTable", Columns = 4 };
        table.AddThemeConstantOverride("h_separation", 4);
        column.AddChild(table);
        foreach (string title in new[] { "Сектор", "Приход", "Расход", "Итог" })
            table.AddChild(new Label { Text = title, HorizontalAlignment = title == "Сектор" ? HorizontalAlignment.Left : HorizontalAlignment.Right,
                Modulate = new Color(1, 1, 1, 0.65f) });
        var rows = new ButtonGroup();
        for (int s = 0; s < ColonyWorld.SectorCount; s++)
        {
            int sector = s;
            var row = MakeButton(SectorShort[s], () => { _financeSector = sector; ShowFinance(Latest.World); });
            row.ToggleMode = true; row.ButtonGroup = rows; row.Alignment = HorizontalAlignment.Left;
            row.SizeFlagsHorizontal = SizeFlags.ExpandFill;
            _financeRows[s] = row;
            table.AddChild(row);
            for (int c = 0; c < 3; c++)
            {
                _financeCells[s, c] = new Label { HorizontalAlignment = HorizontalAlignment.Right, CustomMinimumSize = new Vector2(50, 0) };
                table.AddChild(_financeCells[s, c]);
            }
        }
        _financeRows[0].ButtonPressed = true;
        _financeDetail = Text();
        column.AddChild(_financeDetail);
        _financePayments = Text();
        column.AddChild(_financePayments);
        var note = Text("Суммы в кредитах. Перемещения между владельцем и его стройкой (резерв, доплата, возврат остатка) — " +
            "деньги того же владельца, в таблице не показаны. Внешний мир объединяет галактику и соседей. Его остаток отражает встречные потоки денег.");
        note.Theme = new Theme { DefaultFontSize = 11 };
        column.AddChild(note);
        _stateActions.Add(ShowFinance);
    }

    private void ShowFinance(ColonySnapshot s)
    {
        int state = s.Enterprises.Count(e => e.Owner == SimOwner.State), privateCount = s.Enterprises.Length - state;
        _financeHeader.Text = $"Казна: {Cr(s.Treasury)} · частный капитал: {Cr(s.InvestorsCash)}\n" +
            $"Города: {s.Cities.Length} · предприятия: {state} гос., {privateCount} частн. · стройки: {s.Projects.Length}";
        ShowPayments(s);
        var period = _financeWindow.ButtonPressed ? s.Finance.Window : s.Finance.Yesterday;
        for (int k = 0; k < ColonyWorld.SectorCount; k++)
        {
            var row = period?.Sectors[k];
            _financeCells[k, 0].Text = row is null ? "—" : Short(row.In);
            _financeCells[k, 1].Text = row is null ? "—" : Short(row.Out);
            _financeCells[k, 2].Text = row is null ? "—" : (row.In > row.Out ? "+" : "") + Short(row.In - row.Out);
        }
        if (period is null)
        {
            _financeDetail.Text = "Журнал денег заполнится после первых суток игры.";
            return;
        }
        var v = period.Sectors[_financeSector];
        string Flow(MoneyFlowView f, string arrow) =>
            $"  • {ReasonName(f.Reason)}{(f.Good >= 0 ? $" ({Config.Goods[f.Good].Name.ToLowerInvariant()}, {Amount(Config.Goods[f.Good], f.Grams)})" : "")} " +
            $"{arrow} {SectorShort[(int)f.Counterpart]}: {Cr(f.Amount)}";
        string List(MoneyFlowView[] flows, string arrow)
        {
            const int Shown = 8;
            var lines = flows.Take(Shown).Select(f => Flow(f, arrow)).ToList();
            if (flows.Length > Shown) lines.Add($"  • прочее: {Cr(flows.Skip(Shown).Sum(f => f.Amount))}");
            return lines.Count == 0 ? "  —" : string.Join("\n", lines);
        }
        string days = period.FirstDay == period.LastDay ? $"сутки {period.LastDay}" : $"сутки {period.FirstDay}–{period.LastDay}";
        _financeDetail.Text = $"{SectorFull[_financeSector].ToUpperInvariant()} ({days})\n" +
            $"На начало: {Cr(v.Opening)} · на конец: {Cr(v.Closing)}\n\nПриход {Cr(v.In)}:\n{List(v.Incoming, "от")}\n\n" +
            $"Расход {Cr(v.Out)}:\n{List(v.Outgoing, "→")}";
    }

    private void ShowPayments(ColonySnapshot snapshot)
    {
        var history = snapshot.Finance.Payments;
        var payments = history.BySector[_financeSector];
        string Account(long account)
        {
            long id = Ledger.Entity(account);
            return account switch
            {
                Ledger.Galaxy => "Внешний мир",
                Ledger.Treasury => "Казна",
                Ledger.Investors => "Частный капитал",
                Ledger.Transit => "Грузовая служба",
                Ledger.Carrier => "Строительное депо",
                _ when Ledger.Kind(account) == 0 => snapshot.Cities.FirstOrDefault(c => c.Id == id) is { } city
                    ? $"Жители «{city.Name}» #{id}" : $"Жители #{id}",
                _ when Ledger.Kind(account) == 1 => snapshot.Enterprises.FirstOrDefault(e => e.Id == id) is { } enterprise
                    ? $"{enterprise.Name} #{id}" : $"Предприятие #{id}",
                _ => snapshot.Projects.FirstOrDefault(p => p.Id == id) is { } project
                    ? $"Стройка «{project.Name}» #{id}" : $"Стройка #{id}"
            };
        }
        string Exact(decimal value) => value.ToString("0.###", CultureInfo.GetCultureInfo("ru-RU"));
        string Line(CashPayment payment)
        {
            string goods = Config.Goods.FirstOrDefault(g => g.Id == payment.GoodId) is { } good
                ? $" · {good.Name}, {Exact(payment.Grams / 1000m)} {(good.Kind == GoodKind.Service ? "ч" : "кг")}" : "";
            return $"#{payment.Id} · {payment.Hour} ч · {ReasonName(payment.Reason)}\n" +
                $"{Account(payment.From)} → {Account(payment.To)}\n{Exact(payment.Amount / 1000m)} кр{goods}";
        }
        _financePayments.Text = $"ПОСЛЕДНИЕ ОПЕРАЦИИ · журнал хранит {history.RetainedCount} переводов\n" +
            (payments.Length == 0 ? "Переводов по этому сектору пока нет." : string.Join("\n\n", payments.Select(Line)));
    }

    private static readonly string[] SourceNames = ["труд", "капитал", "должность", "выплаты казны"];
    private static readonly string[] ChannelNames = ["доход", "собственность", "управление"];

    private string CategoryText(SocialCategory category) => category switch
    {
        SocialCategory.Elite => "Руководство колонии и городов, директора государственных предприятий.",
        SocialCategory.Bourgeoisie => "Владельцы и управляющие частных предприятий.",
        SocialCategory.CreativeClass => "Учителя и врачи. Их число вы задаёте на вкладке «Законы».",
        SocialCategory.Proletariat => $"Рабочие, которые держатся на работе не меньше {Config.Society.StableAfterDays} суток.",
        SocialCategory.Precariat => "Недавно нанятые и безработные.",
        SocialCategory.SocialClass => "Не работающие: дети, пожилые, иждивенцы.",
        SocialCategory.SecurityApparatus => "Полиция. Её численность вы задаёте на вкладке «Законы».",
        _ => "Военнослужащие. Появится, когда войска будут связаны с колониями."
    };

    /// <summary>"Society" tab: shares of the eight categories, the selected category in detail, its history over a year.</summary>
    private void BuildSocietyTab(TabContainer tabs)
    {
        var scroll = new ScrollContainer { Name = "Общество", HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled };
        tabs.AddChild(scroll);
        var column = new VBoxContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        column.AddThemeConstantOverride("separation", 6);
        scroll.AddChild(column);
        var legend = new HBoxContainer();
        foreach (var (color, title) in new[] { (SocietyBars.PopulationColor, "доля населения"), (SocietyBars.InfluenceColor, "доля влияния") })
        {
            legend.AddChild(new ColorRect { Color = color, CustomMinimumSize = new Vector2(10, 10), SizeFlagsVertical = SizeFlags.ShrinkCenter });
            legend.AddChild(new Label { Text = title + "   " });
        }
        column.AddChild(legend);
        _societyBars = new SocietyBars { Name = "SocietyBars" };
        column.AddChild(_societyBars);
        _societyDetail = Text();
        column.AddChild(_societyDetail);
        column.AddChild(new Label { Text = "За последний год:" });
        _societyHistory = new SocietyHistory { Name = "SocietyHistory" };
        column.AddChild(_societyHistory);
        _societyNote = Text();
        _societyNote.Theme = new Theme { DefaultFontSize = 11 };
        column.AddChild(_societyNote);
        _societyBars.SelectedChanged += _ => ShowSociety(Latest.World);
        _stateActions.Add(ShowSociety);
    }

    private void ShowSociety(ColonySnapshot s)
    {
        var view = s.Society;
        int k = _societyBars.Selected;
        var c = view.Categories[k];
        _societyBars.Show(view, s.People.CategoryMood);
        _societyHistory.Show(view, k);
        long change = c.Population - c.PopulationWindowAgo;
        string cities = string.Join(" · ", s.Cities.Select((city, i) => $"{city.Name} {N(c.ByCity[i])}"));
        string income = string.Join(" · ", c.IncomeBySource.Select((v, i) => $"{SourceNames[i]} {Cr(v)}"));
        string channels = string.Join(" · ", c.Channels.Select((v, i) =>
            $"{ChannelNames[i]} {(view.ChannelTotals[i] > 0 ? SocietyBars.Pct((int)((Int128)v * 1000 / view.ChannelTotals[i])) : "—")}"));
        _societyDetail.Text = $"{SocietyBars.Names[k].ToUpperInvariant()}\n{CategoryText(c.Category)}\n\n{(c.Population > 0 ? ReasonsText(s, k) + "\n\n" : "")}" +
            $"Численность: {N(c.Population)} ({SocietyBars.Pct(c.PopulationPermille)}), за {view.WindowDays} сут " +
            (change == 0 ? "без изменений" : change > 0 ? $"+{N(change)}" : $"−{N(-change)}") + $"\nПо городам: {cities}\n" +
            $"Доходы семей за {view.WindowDays} сут: {income}\nВлияние {SocietyBars.Pct(c.InfluencePermille)}; доля в каналах: {channels}";
        _societyNote.Text = $"За {view.WindowDays} сут: нанято {N(view.Hired)}, стали постоянными {N(view.Stabilized)}, " +
            $"потеряли постоянную работу {N(view.LostStable)}.\n\nВлияние — среднее трёх каналов с весами " +
            $"{view.ChannelWeights[0]}:{view.ChannelWeights[1]}:{view.ChannelWeights[2]}: собственный заработок за {view.WindowDays} сут, " +
            $"стоимость контролируемых предприятий, доходы казны за {view.WindowDays} сут (ими распоряжается элита). Числа пробные.";
    }

    private void AddStateTab(TabContainer tabs, string title, Func<ColonySnapshot, string> text)
    {
        var scroll = new ScrollContainer { Name = title, HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled };
        tabs.AddChild(scroll);
        var label = Text();
        scroll.AddChild(label);
        _stateLive.Add((label, text));
    }

    private void BuildSelectionPanel()
    {
        _selection = Panel("ColonySelection", LayoutPreset.RightWide, -320, 48, -8, -56);
        _selection.Visible = false;
        var column = new VBoxContainer();
        _selection.AddChild(column);
        var header = new HBoxContainer();
        column.AddChild(header);
        _selectionTitle = new Label { SizeFlagsHorizontal = SizeFlags.ExpandFill, ClipText = true };
        header.AddChild(_selectionTitle);
        header.AddChild(MakeButton("✕", ClearSelection));
        _selectionTabs = new TabContainer { SizeFlagsVertical = SizeFlags.ExpandFill };
        column.AddChild(_selectionTabs);
    }

    public bool BlocksPointer(Vector2 point)
    {
        foreach (var panel in new[] { _top, _build, _statePanel, _selection, _situation, _savesPanel })
            if (panel.Visible && panel.GetGlobalRect().HasPoint(point)) return true;
        return false;
    }

    // ---------- Selection ----------

    public void ClearSelection() => Select(ColonyPick.None, -1);

    public void Select(ColonyPick kind, long id)
    {
        SelectedKind = kind;
        SelectedId = id;
        _live.Clear();
        _liveActions.Clear();
        _cityEnterprises = null;
        _cityEnterprisesKey = "";
        foreach (Node child in _selectionTabs.GetChildren()) { _selectionTabs.RemoveChild(child); child.QueueFree(); }
        _selection.Visible = kind != ColonyPick.None;
        if (kind == ColonyPick.None) return;
        switch (kind)
        {
            case ColonyPick.Atlas: BuildOverview(); break;
            case ColonyPick.Area: BuildArea(id); break;
            case ColonyPick.Terrain: Inspect((int)id); break;
            case ColonyPick.City: BuildCityTabs(id); break;
            case ColonyPick.Enterprise: BuildEnterpriseTabs(id); break;
            case ColonyPick.Plot:
                _outline = _grid!.ParcelOutline((int)id);
                BuildPlotTabs((int)id);
                break;
            case ColonyPick.Project: BuildProjectTabs(id); break;
            case ColonyPick.Road: BuildRoadTabs(id); break;
        }
        RefreshSelection(Latest.World);
    }

    private VBoxContainer Tab(string title, Func<ColonySnapshot, string?> text)
    {
        var scroll = new ScrollContainer { Name = title, HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled };
        _selectionTabs.AddChild(scroll);
        var column = new VBoxContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        scroll.AddChild(column);
        var label = Text();
        column.AddChild(label);
        _live.Add((label, text));
        return column;
    }

    private void Title(Func<ColonySnapshot, string?> text) => _live.Add((_selectionTitle, text));

    private void BuildCityTabs(long id)
    {
        Title(s => s.Cities.FirstOrDefault(c => c.Id == id) is { } c ? $"{c.Name} · {c.TierName}" : null);
        Tab("Обзор", s =>
        {
            if (s.Cities.FirstOrDefault(c => c.Id == id) is not { } c) return null;
            string next = c.Tier + 1 < Config.Tiers.Length
                ? $"\n\nСледующий уровень «{Config.Tiers[c.Tier + 1].Name}»: население от {N(Config.Tiers[c.Tier + 1].MinPopulation)} и благополучие от {Config.Tiers[c.Tier + 1].MinWellbeingPermille / 10}%."
                : "";
            string trend = c.WellbeingPermille >= Config.City.GrowthThresholdPermille ? "растёт" : "сокращается";
            return $"Население: {N(c.Population)} ({trend})\nБлагополучие: {c.WellbeingPermille / 10}%\nРаботают: {N(c.Employed)} из {N(c.LaborForce)}, из них в услугах {N(s.Enterprises.Where(e => e.CityId == id && e.InCity).Sum(e => e.Workers))}\n" +
                $"Деньги жителей: {Cr(c.Cash)}\nВчера доходы {Cr(c.IncomeYesterday)}, расходы {Cr(c.SpentYesterday)}{next}";
        });
        Tab("Нужды", s =>
        {
            if (s.Cities.FirstOrDefault(c => c.Id == id) is not { } c) return null;
            return string.Join("\n\n", c.Needs.Select(n =>
                $"{s.Goods[n.Good].Name}{(n.Basic ? " (базовое)" : "")}: {Math.Min(100, n.SatisfactionPermille / 10)}%\n" +
                (s.Goods[n.Good].Kind == GoodKind.Service
                    ? $"  нужно {N(n.RequiredKg)} ч/сут · оказано {N(n.ConsumedKg)} ч · {Price(s.Goods[n.Good], n.PriceMilli)}"
                    : $"  нужно {N(n.RequiredKg)} кг/сут · запас {N(n.StockKg)} кг · {n.PriceMilli} кр/т"))) +
                "\n\nЖители сами покупают товары у предприятий, выбирая самое дешёвое предложение с учётом доставки.";
        });
        AddCitizensTab(id);
        if (Latest.World.Cities[0].Id == id) BuildDepotTab();
        FreightTab(id);
        var overview = _selectionTabs.GetChild<ScrollContainer>(0).GetChild<VBoxContainer>(0);
        overview.AddChild(MakeButton("Управление регионом",()=>{SetLayer(2); Select(ColonyPick.Area,id);}));
        _cityEnterprises = Tab("Предприятия", s => s.Cities.Any(c => c.Id == id)
            ? (s.Enterprises.Any(e => e.CityId == id) ? "Работники приезжают из этого города:" : "Рядом с городом пока нет предприятий.") : null);
    }

    private void RefreshCityEnterprises(ColonySnapshot s)
    {
        if (_cityEnterprises is null) return;
        var list = s.Enterprises.Where(e => e.CityId == SelectedId).ToArray();
        string key = string.Join(",", list.Select(e => e.Id));
        if (key != _cityEnterprisesKey)
        {
            _cityEnterprisesKey = key;
            foreach (Node child in _cityEnterprises.GetChildren().Skip(1)) { _cityEnterprises.RemoveChild(child); child.QueueFree(); }
            foreach (var e in list)
            {
                long id = e.Id;
                var button = MakeButton("", () => Select(ColonyPick.Enterprise, id));
                button.Alignment = HorizontalAlignment.Left;
                button.ClipText = true;
                _cityEnterprises.AddChild(button);
            }
        }
        var buttons = _cityEnterprises.GetChildren().OfType<Button>().ToArray();
        for (int i = 0; i < buttons.Length && i < list.Length; i++)
            buttons[i].Text = $"{list[i].Name}{(list[i].Owner == SimOwner.Private ? " (частн.)" : "")} · {StatusText(list[i].Status)}";
    }

    private void BuildEnterpriseTabs(long id)
    {
        EnterpriseView? Find(ColonySnapshot s) => s.Enterprises.FirstOrDefault(e => e.Id == id);
        Title(s => Find(s) is { } e ? e.Name : null);
        var overview = Tab("Обзор", s =>
        {
            if (Find(s) is not { } e) return null;
            string city = s.Cities.FirstOrDefault(c => c.Id == e.CityId)?.Name ?? "—";
            string plot = e.Cell is int cell && s.Plot(cell) is { } p
                ? $"\nЗапас участка: {N(p.RemainingTonnes)} из {N(p.InitialTonnes)} т" : "";
            if (e.InCity)
                return $"Владелец: частный капитал\nСостояние: {StatusText(e.Status)}\nРаботники: {N(e.Workers)}, мест {N(e.RequiredWorkers)} (город «{city}»)\n" +
                    $"Зарплата: {e.Wage * ColonyWorld.HoursPerDay / 1000.0:0.00} кр в сутки\n\nНанимает столько людей, сколько нужно вчерашним покупателям. Открывает и закрывает её частный капитал.";
            string level = e.MaxLevel > 1 ? $"\nУровень: {e.Level} из {e.MaxLevel}{(e.Upgrading ? " (идёт расширение)" : "")}" : "";
            return $"Владелец: {(e.Owner == SimOwner.State ? "государство" : "частный капитал")}\nСостояние: {StatusText(e.Status)}{level}\n" +
                $"Рабочие: {N(e.Workers)}, мест {N(e.RequiredWorkers)}, для нынешних продаж нужно {N(e.WantedWorkers)} (город «{city}»)\nЗарплата: {e.Wage * ColonyWorld.HoursPerDay / 1000.0:0.00} кр в сутки{plot}\n" +
                $"Оборудование: {e.ConditionPermille / 10.0:0.0}% · цикл {e.CycleHours} ч" +
                (e.RenewableCapacityKg > 0 ? $"\nВозобновляемый запас: {N(e.RenewableKg)} / {N(e.RenewableCapacityKg)} кг" : "") + (e.Closing ? ClosingText(s, e) : "");
        });
        var type = Config.Enterprises.First(t => t.Id == Find(Latest.World)!.Type);
        var activity = MakeButton("", () => Run(w => w.SetEnterpriseActive(id, Find(Latest.World)!.Suspended)));
        overview.AddChild(activity);
        _liveActions.Add(s =>
        {
            if (Find(s) is not { } e) return;
            activity.Visible = e.Owner == SimOwner.State && !e.Closing;
            activity.Text = e.Suspended ? "Возобновить производство" : "Приостановить производство";
        });
        if (type.MaxLevel > 1)
        {
            long cost = type.BuildCost * Config.Land.UpgradeCostPermille / 1000, steelKg = type.BuildSteelKg * Config.Land.UpgradeCostPermille / 1000;
            var upgrade = MakeButton("", () => Run(w => w.UpgradeEnterprise(id)),
                $"Ещё {type.Workers} рабочих мест: выработка растёт, если найдутся рабочие. {N(cost)} кр и {N(steelKg)} кг стали, {type.BuildHours} ч.", wrap: true);
            overview.AddChild(upgrade);
            _liveActions.Add(s =>
            {
                if (Find(s) is not { } e) return;
                upgrade.Visible = e.Owner == SimOwner.State && !e.Closing && e.Level < e.MaxLevel;
                upgrade.Disabled = e.Upgrading;
                upgrade.Text = e.Upgrading ? "Расширение идёт…" : $"Расширить до уровня {e.Level + 1} — {N(cost)} кр";
            });
        }
        AddDemolition(overview, id);
        Tab("Финансы", s =>
        {
            if (Find(s) is not { } e) return null;
            var type = Config.EnterpriseTypeById(e.Type);
            long salary = (e.InCity ? e.Workers : type.Workers*e.Level)*e.Wage*24*Config.Fiscal.ReserveDays;
            long net = e.RevenueYesterday-e.CostsYesterday-e.TaxYesterday;
            string payout = e.Owner == SimOwner.State ? "в казну" : "владельцам";
            return $"Касса: {Cr(e.Cash)}\n\nВчера:\n  выручка {Cr(e.RevenueYesterday)}\n  затраты {Cr(e.CostsYesterday)}\n" +
                $"  себестоимость выпуска {Cr(e.ProductionCostYesterday)}\n  себестоимость продаж {Cr(e.SoldCostYesterday)}\n  простой {Cr(e.IdleCostYesterday)} · обслуживание {Cr(e.MaintenanceYesterday)}\n" +
                $"  порча запасов {Cr(e.SpoilageCostYesterday)}\n  операционный результат {Cr(e.RevenueYesterday - e.SoldCostYesterday - e.IdleCostYesterday - e.MaintenanceYesterday - e.SpoilageCostYesterday)}\n" +
                $"  налог на прибыль {Cr(e.TaxYesterday)}\n  поток после налога {Cr(net)}\n  перечислено {payout} {Cr(e.DividendYesterday)}\n\nЦель резерва зарплат {Cr(salary)}." +
                (e.GrowthFund > 0 ? $"\nДиректор копит прибыль на расширение: {Cr(e.GrowthFund)} сверх резерва." : "");
        });
        Tab("Товары", s =>
        {
            if (Find(s) is not { } e) return null;
            if (e.InCity)
                return string.Join("\n", e.Outputs.Select(g => $"{s.Goods[g].Name}: {Price(s.Goods[g], e.Price[g])}, вчера оказано {N(e.ProducedYesterdayKg)} ч")
                    .Concat(e.Inputs.Select(g => $"Материалы: {s.Goods[g].Name}, на складе {N(e.StockKg[g])} кг")));
            if (e.Closing)
                return "Распродажа, цены снижаются каждый день:\n" + string.Join("\n", s.Goods.Select((good, g) => (good, g)).Where(x => e.StockKg[x.g] > 0)
                    .Select(x => $"{x.good.Name} — {N(e.StockKg[x.g])} кг, цена {e.Price[x.g]} кр/т").DefaultIfEmpty("Склад пуст."));
            var lines = e.Outputs.Select(g => $"Выпуск: {s.Goods[g].Name} — цена {e.Price[g]} кр/т, на складе {N(e.StockKg[g])} кг")
                .Concat(e.Inputs.Select(g => $"Сырьё: {s.Goods[g].Name} — на складе {N(e.StockKg[g])} кг"));
            string batch = e.LastBatch is { } run
                ? $"\n\nПоследний цикл (час {run.Hour})\n" + string.Join("\n", run.Outputs.Select(l =>
                    $"#{l.Id} · {Config.Goods.First(g => g.Id == l.GoodId).Name} · {Mass(l.Grams)}")) +
                  $"\nМатериалы {Cr(run.Materials)} · труд {Cr(run.Labor)} · износ {Cr(run.Depreciation)}"
                : "";
            return string.Join("\n", lines) + $"\n\nПартии на складе: {N(e.LotCount)} · {Cr(e.InventoryValue)}\n" +
                string.Join("\n", e.Inputs.Concat(e.Outputs).Distinct().Where(g => e.StockKg[g] > 0).Select(g =>
                    $"{s.Goods[g].Name}: качество {e.StockQuality[g] / 10.0:0.0}%")) +
                $"\nВчера произведено: {N(e.ProducedYesterdayKg)} кг · отходы {N(e.WasteYesterdayKg)} кг{batch}";
        });
    }

    private void BuildPlotTabs(int cell)
    {
        Dir site = _clickedSite is Dir click && _grid!.ParcelAt(click)==cell ? click : _grid!.Survey(cell);
        Title(s => s.Plot(cell) is { } p ? $"Участок: {s.Goods[p.Good].Name}" : null);
        var column = Tab("Обзор", s =>
        {
            if (s.Plot(cell) is not { } p || s.Basins.FirstOrDefault(b => b.Id == p.BasinId) is not { } basin) return null;
            Dir at = site;
            var city = s.Cities.OrderBy(c => c.Position.AngleTo(at)).First();
            double km = city.Position.AngleTo(at) * s.PlanetRadiusKm;
            string group = s.Goods[p.Good].Group switch { ResourceGroup.Basic => "базовый", ResourceGroup.Moderate => "умеренный", _ => "редкий" };
            string use = p.EnterpriseId is long eid && s.Enterprises.FirstOrDefault(e => e.Id == eid) is { } ent ? $"{ent.Name}, уровень {ent.Level}"
                : p.ProjectId is not null ? "идёт стройка" : "свободен";
            var holder = p.Owner == SimOwner.Private ? "частный капитал" : Territory(s,at);
            return $"Ресурс: {s.Goods[p.Good].Name} ({group})\nТерритория: {holder}\n" +
                $"Запас участка: {N(p.RemainingTonnes)} т\nНа участке: {use}\n\n" +
                $"Бассейн: около {basin.SizeKm:0} км, {basin.Cells.Length} участков, запас {N(basin.TotalInitialTonnes)} т\n" +
                $"Ближайший город: «{city.Name}», {km:0} км (рабочие ездят не дальше {Config.City.CommuteKm:0} км)";
        });
        var plot = Latest.World.Plot(cell);
        if (plot is null) return;
        string good = Latest.World.Goods[plot.Good].Id;
        if (Config.Enterprises.FirstOrDefault(t => t.Site == EnterpriseSite.Basin && t.Resource == good) is { } type)
        {
            var build = MakeButton($"Построить: {type.Name} — {N(type.BuildCost)} кр", () =>
                Run(w => w.BuildEnterprise(type.Id, site), ok => { if (ok) Select(ColonyPick.Plot, cell); }),
                $"{type.Workers} рабочих мест на уровень, до {type.MaxLevel} уровней.", wrap: true);
            var sell = MakeButton("", () => Run(w => w.SellPlot(cell), ok => { if (ok) Select(ColonyPick.Plot, cell); }),
                "Частный капитал платит казне за землю и сам строит на ней шахту; государство получает налог на прибыль.", wrap: true);
            var open = MakeButton("Открыть предприятие", () => { if (Latest.World.Plot(cell)?.EnterpriseId is long eid) Select(ColonyPick.Enterprise, eid); });
            column.AddChild(build);
            column.AddChild(sell);
            column.AddChild(open);
            _liveActions.Add(s =>
            {
                if (s.Plot(cell) is not { } p) return;
                bool free = Territory(s,site) == "государство" && p.Owner == SimOwner.State && p.EnterpriseId is null && p.ProjectId is null && p.RemainingTonnes > 0;
                build.Visible = free;
                sell.Visible = free;
                open.Visible = p.EnterpriseId is not null;
                if (!free) return;
                RequestQuote(cell, s.Hour);
                var quote = _quote.Cell == cell ? _quote.Quote : null;
                sell.Disabled = quote is null || quote.Offer == 0;
                sell.Text = quote is null ? "Продать частникам: оценка…" : quote.Offer > 0 ? $"Продать частникам за {Cr(quote.Offer)}" : "Не продать: " + quote.Reason;
            });
        }
    }

    /// <summary>Investors' price for the selected plot, refreshed every game day.</summary>
    private async void RequestQuote(int cell, long hour)
    {
        if (_quoteBusy || (_quote.Cell == cell && _quote.Hour / ColonyWorld.HoursPerDay == hour / ColonyWorld.HoursPerDay && _quote.Quote is not null)) return;
        _quoteBusy = true;
        try
        {
            var quote = await _host.Ask(w => w.QuotePlot(cell));
            _quote = (cell, hour, quote);
            if (SelectedKind == ColonyPick.Plot && SelectedId == cell) RefreshSelection(Latest.World);
        }
        catch (Exception e) { Notice("Ошибка: " + e.Message); }
        finally { _quoteBusy = false; }
    }

    private void BuildRoadTabs(long id)
    {
        RoadView? Find(ColonySnapshot s) => s.Roads.FirstOrDefault(r => r.Id == id);
        Title(s => s.Roads.FirstOrDefault(r => r.Id == id) is { } r ? $"Магистраль {r.LengthKm:0} км" : null);
        var page = Tab("Обзор", s =>
        {
            if (Find(s) is not { } r) return null;
            long perDay = r.CapacityKgPerHour * ColonyWorld.HoursPerDay;
            var a = r.Access;
            string status = a.RepairId != null ? "идёт ремонт" : !a.Closed ? "открыта" :
                a.ClearAt > s.Hour ? $"закрыта для новых рейсов · освобождение через {a.ClearAt - s.Hour} ч" : "закрыта";
            string detour = a.DetourFee is long fee ? $"\nОбъезд между узлами {a.DetourHours} ч · {fee / 1000m:0.00} кр/т" : "";
            return $"Участок №{id} · {status} · мостов {a.Bridges}\n{(a.Damaged ? "Авария. Нужен ремонт. " : "")}Остаток ресурса {a.ConditionPermille / 10.0:0.0}%\n" +
                $"Вчера {N(r.FlowYesterdayKg)} кг · забронировано {N(a.BookedKg)} кг\nПредел {N(perDay / 1000)} т в сутки\n" +
                $"Напрямую {a.DirectHours} ч · {a.DirectFee / 1000m:0.00} кр/т{detour}\n" +
                $"Ремонт потребует {N(a.Repair.SteelKg)} кг стали и {a.Repair.Hours} ч работ. Резерв со сталью {Cr(a.Repair.Escrow)}.";
        });
        var toggle = MakeButton("", () =>
        {
            if (Find(Latest.World) is { } r) Run(w => w.SetRoadOpen(id, r.Access.Closed));
        }, "Новые рейсы пойдут в объезд. Ранее согласованные смогут пройти.");
        var inspect = MakeButton("Перейти к ремонту", () =>
        {
            if (Find(Latest.World)?.Access.RepairId is long project) Select(ColonyPick.Project, project);
        });
        _liveActions.Add(s =>
        {
            if (Find(s) is not { } r) return;
            toggle.Visible = !r.Access.Damaged && r.Access.RepairId == null && (!r.Access.Closed || r.Access.ConditionPermille > 0);
            toggle.Text = r.Access.Closed ? "Открыть участок" : "Закрыть для новых рейсов";
            inspect.Visible = r.Access.RepairId != null;
        });
        page.AddChild(toggle);
        page.AddChild(Confirmed(s => Find(s)?.Access is { Closed: true, RepairId: null } a && a.ClearAt <= s.Hour
            ? $"Заказать ремонт за резерв {Cr(a.Repair.Escrow)}" : null, "Подтвердить ремонт", () => Run(w => w.RepairRoad(id)),
            "Стройка закупит сталь по рыночной цене. После ремонта участок откроется автоматически."));
        page.AddChild(Confirmed(s => Find(s)?.Access is { Closed: false } ? "Аварийно закрыть участок" : null,
            "Подтвердить аварийное закрытие", () => Run(w => w.EmergencyCloseRoad(id)),
            "Доехав до ближайшего безопасного узла, машина объедет участок или будет ждать. Для открытия нужен ремонт."));
        page.AddChild(Confirmed(s => Find(s)?.Access is { Closed: true, RepairId: null } a && a.ClearAt <= s.Hour
            ? "Разобрать участок" : null, "Подтвердить разборку", () => Run(w => w.RemoveRoad(id), ok => { if (ok) ClearSelection(); }),
            "Разобрать свободный участок без возврата строительных затрат."));
        page.AddChild(inspect);
    }

    private static string StatusText(EnterpriseStatus status) => status switch
    {
        EnterpriseStatus.Working => "работает",
        EnterpriseStatus.NoWorkers => "нет рабочих",
        EnterpriseStatus.NoInputs => "нет сырья",
        EnterpriseStatus.NoCash => "нечем платить зарплату",
        EnterpriseStatus.StorageFull => "склад полон",
        EnterpriseStatus.Depleted => "запас участка исчерпан",
        EnterpriseStatus.Overstocked => "простой: продукция не продаётся",
        EnterpriseStatus.Maintenance => "требуется ремонт",
        EnterpriseStatus.ResourceRecovering => "восстановление природного запаса",
        EnterpriseStatus.Suspended => "приостановлено владельцем",
        EnterpriseStatus.Strike => "забастовка",
        EnterpriseStatus.Closing => "сносится",
        _ => status.ToString()
    };

    // ---------- Building ----------

    public void StartTool(ColonyTool tool, string? type = null)
    {
        Tool = tool;
        ToolType = type;
        _roadStart = null;
    }

    public void CancelPlacement() { Tool = ColonyTool.None; ToolType = null; _roadStart = null; }

    public void PlaceAt(Vector2 point)
    {
        var s = Latest.World;
        Dir? surface = _app.SurfaceAt(point) is { } v ? new Dir(v.X, v.Y, v.Z).Normalized() : null;
        switch (Tool)
        {
            case ColonyTool.City:
                if (surface is not Dir at) { Notice("Укажи место на видимой поверхности."); return; }
                Run(w => w.FoundCity(at, ""), ok => { if (ok) CancelPlacement(); });
                break;
            case ColonyTool.Road:
                Dir? end = SnapPoint(s, point) ?? surface;
                if (end is not Dir e) { Notice("Укажи точку на видимой поверхности."); return; }
                if (_roadStart is not Dir start) { _roadStart = e; return; }
                Run(w => w.BuildRoad(start, e), ok => { if (ok) CancelPlacement(); });
                break;
            case ColonyTool.Enterprise:
                var type = Config.Enterprises.First(t => t.Id == ToolType);
                if (type.Site == EnterpriseSite.Basin)
                {
                    if (surface is not Dir site || PlotAt(site) is not { } plot || s.Goods[plot.Good].Id != type.Resource)
                    { Notice($"{type.Name} ставится на свободный участок бассейна: {Config.Goods[Config.GoodIndex(type.Resource!)].Name}."); return; }
                    Run(w => w.BuildEnterprise(type.Id, site), ok => { if (ok) CancelPlacement(); });
                }
                else
                {
                    if (surface is not Dir site) { Notice("Укажи место на видимой поверхности."); return; }
                    Run(w => w.BuildEnterprise(type.Id, site), ok => { if (ok) CancelPlacement(); });
                }
                break;
        }
    }

    /// <summary>Road ends snap to a city, enterprise or road end under the cursor.</summary>
    private Dir? SnapPoint(ColonySnapshot s, Vector2 point)
    {
        var candidates = s.Cities.Select(c => (c.Position, Radius: CityPick))
            .Concat(s.Enterprises.Where(e => !e.InCity).Select(e => (e.Position, Radius: ObjectPick)))
            .Concat(s.Roads.SelectMany(r => new[] { (r.A, Radius: ObjectPick), (r.B, Radius: ObjectPick) }));
        Dir? best = null;
        float bestDistance = float.MaxValue;
        foreach (var (at, radius) in candidates)
            if (Point(at) is Vector2 p && p.DistanceTo(point) <= radius && p.DistanceTo(point) < bestDistance) { best = at; bestDistance = p.DistanceTo(point); }
        return best;
    }

    private string ToolHint()
    {
        switch (Tool)
        {
            case ColonyTool.City: return $"Новая колония: ЛКМ — место (не ближе {Config.City.MinDistanceKm:0} км к другим городам). ПКМ или Esc — отмена.";
            case ColonyTool.Road: return _roadStart is null ? "Магистраль: ЛКМ — начало (город, предприятие или точка). ПКМ или Esc — отмена." : "Магистраль: ЛКМ — конец. ПКМ или Esc — отмена.";
            case ColonyTool.Enterprise:
                var type = Config.Enterprises.First(t => t.Id == ToolType);
                return type.Site == EnterpriseSite.Basin
                    ? $"{type.Name}: ЛКМ по своему участку подсвеченного бассейна в кругу города. ПКМ или Esc — отмена."
                    : $"{type.Name}: ЛКМ — место в кругу города ({Config.City.CommuteKm:0} км). ПКМ или Esc — отмена.";
            default: return "";
        }
    }

    // ---------- Commands ----------

    public void Notice(string message) { _feedback = message; _feedbackTime = 5; }

    private async void Run(Func<ColonyWorld, CommandResult> command, Action<bool>? done = null)
    {
        try
        {
            var result = await _host.Send(command);
            Notice(result.Message);
            done?.Invoke(result.Ok);
        }
        catch (Exception e) { Notice("Ошибка: " + e.Message); }
    }

    private async void StepHour()
    {
        try { await _host.Step(); }
        catch (Exception e) { Notice(e.Message.Contains("pause", StringComparison.OrdinalIgnoreCase) ? "Шаг доступен только на паузе." : "Ошибка: " + e.Message); }
    }

    // ---------- Refresh ----------

    public override void _Process(double delta)
    {
        if (_host is null || _app.Hud == null) return;
        _feedbackTime -= delta;
        _refreshTimer -= delta;
        var latest = _host.Latest;
        if (!ReferenceEquals(latest, _shown) && _refreshTimer <= 0) { _refreshTimer = 0.15; Refresh(latest); }
        _models.Minerals = ShowMinerals;
        string hint = Placing ? ToolHint() : layer==3 ? $"В пути {latest.World.ShipmentCount} · дорога — бирюзовый, вне дорог — жёлтый, импорт — сиреневый" : "";
        if (latest.Error is { } error) hint = error;
        if (_feedbackTime > 0) hint = hint.Length > 0 ? hint + "\n" + _feedback : _feedback;
        _events.Visible = !_statePanel.Visible && !_savesPanel.Visible && !_app.Hud.MenuOpen;
        _hint.Text = hint;
        _hintPanel.Visible = hint.Length > 0;
        QueueRedraw();
    }

    private void Refresh(ColonyHostSnapshot latest)
    {
        _shown = latest;
        var s = latest.World;
        _clock.Text = $"День {s.Day}, {s.HourOfDay:00}:00";
        foreach (var (button, speed) in _speedButtons) button.SetPressedNoSignal(speed == latest.Speed);
        _treasury.Text = $"Казна {Cr(s.Treasury)}";
        _population.Text = $"  Нас. {N(s.Population)} · настр. {Percent(s.People.Mood)}  ";
        _population.Modulate = MoodColor(s.People.Mood);
        ShowSituation(s);
        IndexBasins(s);
        if (_statePanel.Visible) RefreshState(s);
        RefreshSelection(s);
        _events.Text = string.Join("\n", s.Events.TakeLast(3).Select(e => $"День {e.Hour / ColonyWorld.HoursPerDay + 1}: {e.Text}"));
        _app.Globe.Sync(s,layer==2);
        _models.Sync(s);
    }

    private void RefreshSelection(ColonySnapshot s)
    {
        if (SelectedKind == ColonyPick.None) return;
        foreach (var (label, text) in _live)
        {
            if (text(s) is not { } value) { ClearSelection(); return; }
            label.Text = value;
        }
        foreach (var action in _liveActions) action(s);
        RefreshCityEnterprises(s);
    }

    // ---------- Map icons and picking ----------

    public Vector2? Point(Dir at) => _app.ProjectVisible(_app.Globe.Position(at,Lift));

    public bool SelectAt(Vector2 point)
    {
        if (layer==2 && _app.SurfaceAt(point) is { } pos)
        {
            var s=Latest.World;
            Dir dir=new Dir(pos.X,pos.Y,pos.Z).Normalized();
            var district=Atlas.DistrictAt(s.Atlas.Districts,dir,s.PlanetRadiusKm);
            if (district!=null && !s.Atlas.Terrain.At(dir).Water)
            { Select(ColonyPick.Area,district.CityId); return true; }
        }
        _clickedSite = _app.SurfaceAt(point) is { } location ? new Dir(location.X,location.Y,location.Z).Normalized() : null;
        var (kind, id) = PickAt(point, true);
        if (kind==ColonyPick.None && _app.SurfaceAt(point) is { } v)
        { Select(ColonyPick.Terrain,_grid!.CellOf(new Dir(v.X,v.Y,v.Z))); return true; }
        Select(kind, id);
        return kind != ColonyPick.None;
    }

    public (ColonyPick Kind, long Id) PickAt(Vector2 point, bool roads)
    {
        var s = Latest.World;
        (ColonyPick, long) best = (ColonyPick.None, -1);
        float bestScore = float.MaxValue;
        void Try(ColonyPick kind, long id, Dir at, float radius, float priority)
        {
            if (Point(at) is not Vector2 p) return;
            float distance = p.DistanceTo(point);
            if (distance <= radius && distance + priority < bestScore) { bestScore = distance + priority; best = (kind, id); }
        }
        foreach (var c in s.Cities) Try(ColonyPick.City, c.Id, c.Position, CityPick, 0);
        foreach (var e in s.Enterprises) if (!e.InCity) Try(ColonyPick.Enterprise, e.Id, e.Position, ObjectPick, 2);
        foreach (var p in s.Projects) if (p.Kind is not (ProjectKind.Road or ProjectKind.Housing)) Try(ColonyPick.Project, p.Id, p.Position, ObjectPick, 2);
        if (best.Item1 != ColonyPick.None) return best;
        if (roads)
        {
            foreach (var r in s.Roads)
            {
                var line = Arc(r.A, r.B);
                for (int i = 1; i < line.Count; i++)
                    if (line[i - 1] is Vector2 a && line[i] is Vector2 b && Geometry2D.GetClosestPointToSegment(point, a, b).DistanceTo(point) <= RoadPick)
                        return (ColonyPick.Road, r.Id);
            }
            foreach (var p in s.Projects)
                if (p.Kind == ProjectKind.Road)
                {
                    var line = Arc(p.Position, p.End);
                    for (int i = 1; i < line.Count; i++)
                        if (line[i - 1] is Vector2 a && line[i] is Vector2 b && Geometry2D.GetClosestPointToSegment(point, a, b).DistanceTo(point) <= RoadPick)
                            return (ColonyPick.Project, p.Id);
                }
        }
        // Nothing else under the cursor: the basin plot there, if any.
        if (ShowMinerals && _app.SurfaceAt(point) is { } surface && PlotAt(new Dir(surface.X, surface.Y, surface.Z).Normalized()) is { } plot) return (ColonyPick.Plot, plot.Cell);
        return best;
    }

    /// <summary>Cell → basin lookup for picking, rebuilt when the world's basins change (new game or load).</summary>
    private void IndexBasins(ColonySnapshot s)
    {
        if (ReferenceEquals(_indexedBasins, s.Basins)) return;
        _indexedBasins = s.Basins;
        _quote = (-1,-1,null);
        _grid = new PlanetGrid(s.GridSize);
        _cellBasin.Clear();
        foreach (var b in s.Basins) foreach (int cell in b.Cells) _cellBasin[cell] = b;
    }

    private PlotView? PlotAt(Dir at) =>
        _grid is not null && _grid.ParcelAt(at) is int parcel && _cellBasin.ContainsKey(parcel) ? Latest.World.Plot(parcel) : null;

    private List<Vector2?> Arc(Dir from, Dir to)
    {
        Vector3 a = ToGodot(from), b = ToGodot(to);
        int samples = Math.Clamp((int)(a.AngleTo(b) * 180), 2, 64);
        var points = new List<Vector2?>(samples + 1);
        for (int i = 0; i <= samples; i++) points.Add(_app.ProjectVisible(_app.Globe.Position(ToDir(a.Slerp(b, i / (float)samples)),.10f)));
        return points;
    }

    private void DrawArc(Dir from, Dir to, Color color, float width)
    {
        var line = Arc(from, to);
        for (int i = 1; i < line.Count; i++)
            if (line[i - 1] is Vector2 a && line[i] is Vector2 b) DrawLine(a, b, color, width, true);
    }

    private void DrawRing(Dir center, double km, Color color)
    {
        Vector3 normal = ToGodot(center);
        Basis frame = PrototypeWorld.SurfaceBasis(normal);
        float angle = (float)(km / Latest.World.PlanetRadiusKm);
        Vector2? previous = null;
        for (int i = 0; i <= 48; i++)
        {
            float t = i * Mathf.Tau / 48;
            Vector3 p = normal * Mathf.Cos(angle) + (frame.X * Mathf.Cos(t) + frame.Z * Mathf.Sin(t)) * Mathf.Sin(angle);
            Vector2? point = _app.ProjectVisible(_app.Globe.Position(ToDir(p),.08f));
            if (previous is Vector2 a && point is Vector2 b) DrawLine(a, b, color, 1.5f, true);
            previous = point;
        }
    }

    public override void _Draw()
    {
        if (_shown is null) return;
        var s = _shown.World;
        var font = ThemeDB.FallbackFont;
        Color outline = new(0.08f, 0.09f, 0.11f, 0.95f);
        if (Tool == ColonyTool.City) foreach (var c in s.Cities) DrawRing(c.Position, Config.City.MinDistanceKm, new Color(1, 0.45f, 0.35f, 0.8f));
        if (Tool == ColonyTool.Enterprise) foreach (var c in s.Cities) DrawRing(c.Position, Config.City.CommuteKm, new Color(0.45f, 0.9f, 0.7f, 0.8f));
        foreach (var line in s.Lines)
        {
            Color paint = new(line.Closed ? "a38987" : line.Kind == LineKind.Monorail ? "d3a6ff" : "6ad5ff");
            DrawArc(line.A, line.B, paint, 4.5f);
            foreach (var p in new[] { line.A, line.B })
                if (Point(p) is Vector2 at) base.DrawArc(at, 13, 0, Mathf.Tau, 24, paint, 2, true);
        }
        foreach (var r in s.Roads) DrawArc(r.A, r.B, r.Access.Closed ? new Color("ef735c") : new Color(0.95f, 0.92f, 0.8f, 0.85f), 2.5f);
        foreach (var p in s.Projects) if (p.Kind == ProjectKind.Road) DrawArc(p.Position, p.End, new Color(1, 0.65f, 0.25f, 0.8f), 2);
        if (Tool == ColonyTool.Road && _roadStart is Dir start && _app.SurfaceAt(GetViewport().GetMousePosition()) is { } mouse)
            DrawArc(start, new Dir(mouse.X, mouse.Y, mouse.Z), new Color(1, 0.85f, 0.4f, 0.9f), 2);

        if (layer==3)
        {
            foreach (var run in s.Hubs.SelectMany(h => h.Trips).Concat(s.Fleet.Runs))
            {
                if (Point(run.At) is not Vector2 pos || run.Start > s.Hour) continue;
                DrawRect(new Rect2(pos - new Vector2(4, 3), new Vector2(8, 6)), new Color("82dbfb"));
                if (pos.DistanceTo(GetLocalMousePosition()) < 11)
                    DrawString(font, pos + new Vector2(10, 15), $"Рейс №{run.Id} · свободен через {run.Free - s.Hour} ч",
                        HorizontalAlignment.Left, -1, 13, Colors.White);
            }
            foreach(var cargo in s.Shipments)
            {
                if (cargo.Waiting || Point(cargo.Position) is not Vector2 at) continue;
                Color color=cargo.Galactic ? new Color("cc98ff") : cargo.ViaRoad ? new Color("58f3cd") : new Color("ffce72");
                DrawCircle(at,5,outline);
                DrawCircle(at,3,color);
                if (at.DistanceTo(GetLocalMousePosition())<12)
                {
                    string text=$"{s.Goods[cargo.Good].Name} · {N(cargo.Kg)} кг · {cargo.HoursLeft} ч";
                    DrawStringOutline(font,at+new Vector2(9,-9),text,HorizontalAlignment.Left,-1,13,3,outline);
                    DrawString(font,at+new Vector2(9,-9),text,HorizontalAlignment.Left,-1,13,Colors.White);
                }
            }
            return;
        }
        // Up close the 3D models speak for themselves: only city labels and selection marks remain.
        bool close = _app.Orbit.Height < 30;
        string? wanted = Tool == ColonyTool.Enterprise ? Config.Enterprises.First(t => t.Id == ToolType).Resource : null;
        // Each basin carries its resource symbol at the centre; the 3D patch shows its outline and plots.
        foreach (var b in s.Basins)
        {
            if (!ShowMinerals || _app.Orbit.Height > 1000) break;
            if (Point(b.Center) is not Vector2 p) continue;
            string id = s.Goods[b.Good].Id;
            bool highlight = wanted == id;
            if (close && !highlight) continue;
            if (highlight) DrawCircle(p, 13, new Color(1, 0.9f, 0.4f, 0.35f));
            DrawResource(p, id, highlight ? 7 : 5.5f, outline);
            if (!close)
            {
                Vector2 textAt = p + new Vector2(11, 4);
                DrawString(font, textAt + new Vector2(1, 1), s.Goods[b.Good].Name, HorizontalAlignment.Left, -1, 11, outline);
                DrawString(font, textAt, s.Goods[b.Good].Name, HorizontalAlignment.Left, -1, 11, new Color(0.95f, 0.93f, 0.85f));
            }
        }
        if (SelectedKind == ColonyPick.Plot && _grid is not null)
        {
            var corners = _outline.Select(c => _app.ProjectVisible(_app.Globe.Position(c,.08f))).ToArray();
            if (corners.All(c => c.HasValue))
                for (int k = 0; k < corners.Length; k++) DrawLine(corners[k]!.Value, corners[(k + 1) % corners.Length]!.Value, new Color("ffe09a"), 2.5f, true);
        }
        foreach (var p in s.Projects)
        {
            if (_app.Orbit.Height > 500 || p.Kind is ProjectKind.Road or ProjectKind.Housing || Point(p.Position) is not Vector2 at) continue;
            if (close && !(SelectedKind == ColonyPick.Project && SelectedId == p.Id)) continue;
            float progress = p.SteelRequiredKg == 0 ? 1 : (float)p.SteelDeliveredKg / p.SteelRequiredKg;
            DrawCircle(at, 9, outline);
            DrawArc(at, 8, -Mathf.Pi / 2, -Mathf.Pi / 2 + Mathf.Tau * progress, 24, new Color("e7a04a"), 3, true);
            DrawString(font, at + new Vector2(-4, 4), p.Cancelled || p.Kind == ProjectKind.Demolition ? "×" : "+", HorizontalAlignment.Left, -1, 12, new Color("e7a04a"));
            if (SelectedKind == ColonyPick.Project && SelectedId == p.Id) DrawArc(at, 12, 0, Mathf.Tau, 24, new Color("ffe09a"), 2, true);
        }
        foreach (var e in s.Enterprises)
        {
            if (e.InCity || layer==2 || _app.Orbit.Height>460 || Point(e.Position) is not Vector2 at) continue;
            var rect = new Rect2(at - new Vector2(8, 8), new Vector2(16, 16));
            if (close) { if (SelectedKind == ColonyPick.Enterprise && SelectedId == e.Id) DrawRect(rect.Grow(4), new Color("ffe09a"), false, 2); continue; }
            DrawRect(rect.Grow(1.5f), outline);
            DrawRect(rect, ColonyModels.OwnerColor(e.Owner));
            if (e.Status != EnterpriseStatus.Working) DrawCircle(at + new Vector2(8, -8), 3.5f, new Color("e05a4a"));
            DrawString(font, at + new Vector2(-5, 5), Glyphs.GetValueOrDefault(e.Type, e.Name[..1]), HorizontalAlignment.Left, -1, 12, Colors.White);
            if (SelectedKind == ColonyPick.Enterprise && SelectedId == e.Id) DrawRect(rect.Grow(4), new Color("ffe09a"), false, 2);
        }
        var labelBoxes=new List<Rect2>();
        foreach (var c in s.Cities)
        {
            if (_app.Orbit.Height > 550 && !c.Capital && layer!=2) continue;
            if (Point(c.Position) is not Vector2 at) continue;
            if (!close)
            {
                DrawCircle(at, 11, outline);
                DrawCircle(at, 9, new Color(c.Capital ? "e0b35a" : "d8d2c4"));
                DrawRect(new Rect2(at + new Vector2(-4, -3), new Vector2(8, 7)), outline);
            }
            string label = layer == 2 ? s.Atlas.Regions.First(r=>r.Cities.Contains(c.Id)).Name : $"{c.Name} · {N(c.Population)}";
            float length = font.GetStringSize(label,HorizontalAlignment.Left,-1,13).X;
            Vector2 textAt = at + new Vector2(14,5);
            float limit = _selection.Visible ? _selection.GetGlobalRect().Position.X-5 : Size.X-5;
            if(textAt.X+length>limit) textAt.X=at.X-14-length;
            var bounds = new Rect2(textAt-new Vector2(0,14),new Vector2(length,18));
            if(labelBoxes.Any(b=>b.Intersects(bounds)) || (_statePanel.Visible && bounds.Intersects(_statePanel.GetGlobalRect()))) continue;
            labelBoxes.Add(bounds);
            DrawString(font, textAt + new Vector2(1, 1), label, HorizontalAlignment.Left, -1, 13, outline);
            DrawString(font, textAt, label, HorizontalAlignment.Left, -1, 13, Colors.White);
            if (SelectedKind == ColonyPick.City && SelectedId == c.Id) DrawArc(at, 15, 0, Mathf.Tau, 32, new Color("ffe09a"), 2, true);
        }
        if(layer==2) foreach(var n in s.Atlas.Neighbors)
        {
            if(Point(n.Center) is not Vector2 at) continue;
            DrawCircle(at,6,new Color("ffa589"));
            DrawStringOutline(font,at+new Vector2(10,4),n.Name,HorizontalAlignment.Left,-1,13,3,outline);
            DrawString(font,at+new Vector2(10,4),n.Name,HorizontalAlignment.Left,-1,13,Colors.White);
        }
    }

    /// <summary>Resource symbols follow the deposit legend: coal square, iron triangle, oil trapezoid, copper bar,
    /// gold half circle, tungsten hollow square.</summary>
    private void DrawResource(Vector2 p, string id, float r, Color outline)
    {
        Color color = new(ColonyModels.ResourceColors.GetValueOrDefault(id, "888888"));
        DrawCircle(p, r + 3, new Color(0.95f, 0.95f, 0.92f, 0.85f));
        switch (id)
        {
            case "coal": DrawRect(new Rect2(p - Vector2.One * r * 0.8f, Vector2.One * r * 1.6f), color); break;
            case "iron": DrawColoredPolygon([p + new Vector2(0, -r), p + new Vector2(r, r * 0.8f), p + new Vector2(-r, r * 0.8f)], color); break;
            case "oil": DrawColoredPolygon([p + new Vector2(-r * 0.5f, -r * 0.7f), p + new Vector2(r * 0.5f, -r * 0.7f), p + new Vector2(r, r * 0.7f), p + new Vector2(-r, r * 0.7f)], color); break;
            case "copper": DrawRect(new Rect2(p - new Vector2(r, r * 0.45f), new Vector2(r * 2, r * 0.9f)), color); break;
            case "gold":
                var half = new Vector2[13];
                for (int i = 0; i <= 12; i++) half[i] = p + new Vector2(Mathf.Cos(Mathf.Pi + i * Mathf.Pi / 12), Mathf.Sin(Mathf.Pi + i * Mathf.Pi / 12)) * r + new Vector2(0, r * 0.4f);
                DrawColoredPolygon(half, color); break;
            case "tungsten": DrawRect(new Rect2(p - Vector2.One * r * 0.8f, Vector2.One * r * 1.6f), color, false, 2); break;
            default: DrawCircle(p, r, color); break;
        }
    }

    // ---------- Formatting ----------

    // Digit groups and units are joined by no-break spaces, so a wrapped line never splits a number.
    private static string N(long value) => value.ToString("#,0", CultureInfo.InvariantCulture).Replace(',', ' ');
    private static string Cr(long milli) => N(milli / ColonyConfig.MilliPerCredit) + " кр";
    private static string Price(GoodView good, long price) => good.Kind == GoodKind.Service ? $"{price / 1000.0:0.000} кр/ч" : $"{price} кр/т";
    private static string Amount(GoodDefinition good, long grams) => good.Kind == GoodKind.Service ? N(grams / 1000) + " ч" : Mass(grams);
    private static string Mass(long grams) => grams >= 1_000_000 ? N(grams / 1_000_000) + " т" : N(grams / 1000) + " кг";
}
