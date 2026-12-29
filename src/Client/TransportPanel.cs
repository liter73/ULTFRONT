using Godot;
using System;
using System.Linq;
using Ultfront.Simulation.Colony;

namespace Ultfront.Client;

public sealed partial class ColonyView
{
    private static string RoadText(RoadEstimate q) => q.Error.Length > 0 ? q.Error :
        $"{q.Km:0.#} км · мостов {q.Bridges} · {q.Hours} ч работ\n" +
        $"Работы {Cr(q.Work)} · сталь {N(q.SteelKg)} кг, около {Cr(q.Steel)} · ремонт {Cr(q.Service)} без стали\n" +
        $"Поездка {q.OldHours?.ToString() ?? "нет пути"} → {q.NewHours} ч · {q.PerTonne / 1000m:0.00} кр/т\n" +
        $"Базовая провозная плата за {N(q.ServedKg)} кг в сутки {Cr(q.Before)} → {Cr(q.After)}" +
        (q.ExcessKg > 0 ? $"\nСверх пропускной способности {N(q.ExcessKg)} кг/сут." : "");

    private void TransportPlanner(VBoxContainer page, ColonySnapshot world)
    {
        foreach (var l in world.Lines)
        {
            string name = l.Kind == LineKind.Monorail ? "Монорельс" : "Переправа";
            var rules = l.Kind == LineKind.Monorail ? Config.Transport.Monorail : Config.Transport.Ferry;
            var info = Text();
            page.AddChild(info);
            var button = MakeButton("", () =>
            {
                var current = Latest.World.Lines.Single(x => x.Id == l.Id);
                Run(w => w.SetLineOpen(l.Id, current.Closed));
            });
            page.AddChild(button);
            _liveActions.Add(s =>
            {
                var x = s.Lines.Single(y => y.Id == l.Id);
                info.Text = $"{name} №{x.Id} · {rules.CapacityKg / 1000m:0.#} т · интервал {rules.PeriodHours} ч\n" +
                    $"Очередь {x.Queue} партий · {N(x.WaitingKg)} кг · свободен через {Math.Max(0, x.Free - s.Hour)} ч\n" +
                    $"Перевезено {N(x.MovedKg)} кг · израсходовано {N(x.FuelKg)} кг топлива";
                button.Text = x.Closed ? "Открыть терминалы" : "Остановить приём";
            });
        }
        var starts = world.Cities.Select(c => (c.Id, c.Name, c.Position)).ToArray();
        var ends = starts.Concat(world.Projects.Where(p => !p.Cancelled && p.Kind == ProjectKind.City)
            .Select(p => (p.Id, p.Name, p.Position))).ToArray();
        if (ends.Length < 2)
        {
            page.AddChild(Text("Чтобы сравнить маршруты, заложите второй город и снова откройте атлас. Подойдёт и стройка."));
            return;
        }
        page.AddChild(Text("Смета между городами · отправление и назначение"));
        var from = new OptionButton();
        var to = new OptionButton();
        foreach (var a in starts) from.AddItem(a.Name);
        foreach (var b in ends) to.AddItem(b.Name);
        to.Selected = 1;
        page.AddChild(from);
        page.AddChild(to);
        var flow = new SpinBox { MinValue = 1, MaxValue = 100000, Value = 10, Step = 1, Suffix = "т/сут." };
        page.AddChild(flow);
        var result = Text();
        int request = 0;
        bool canBuild = false;
        async void Estimate()
        {
            int generation = ++request;
            canBuild = false;
            var a = starts[from.Selected];
            var b = ends[to.Selected];
            int tonnes = (int)flow.Value;
            try
            {
                var q = await _host.Ask(w => w.EstimateRoad(a.Position, b.Position, tonnes));
                if (generation == request && GodotObject.IsInstanceValid(result) && result.IsInsideTree())
                {
                    canBuild = q.Error.Length == 0;
                    result.Text = RoadText(q) + (canBuild ? "\nОценка до очередей, субсидий и подачи машины." : "");
                }
            }
            catch (Exception ex) { Notice(ex.Message); }
        }
        from.ItemSelected += _ => Estimate();
        to.ItemSelected += _ => Estimate();
        flow.ValueChanged += _ => Estimate();
        page.AddChild(result);
        page.AddChild(MakeButton("Пересчитать смету", Estimate));
        page.AddChild(Confirmed(_ => canBuild ? "Построить магистраль" : null, "Заказать строительство", () =>
        {
            var a = starts[from.Selected].Position;
            var b = ends[to.Selected].Position;
            Run(w => w.BuildRoad(a, b));
        }, "В момент заказа рельеф, мосты и доступность проверяются снова."));
        foreach (var kind in Enum.GetValues<LineKind>())
        {
            var r = kind == LineKind.Monorail ? Config.Transport.Monorail : Config.Transport.Ferry;
            string name = kind == LineKind.Monorail ? "Монорельс" : "Переправа";
            page.AddChild(Confirmed(_ =>
            {
                double km = starts[from.Selected].Position.AngleTo(ends[to.Selected].Position) * Config.PlanetRadiusKm;
                return $"{name} · {N(2 * r.TerminalCost + (long)Math.Ceiling(km * r.CostPerKm))} кр + {N((long)Math.Ceiling(km * r.SteelKgPerKm))} кг стали";
            }, "Заказать линию", () =>
            {
                long first = starts[from.Selected].Id, last = ends[to.Selected].Id;
                Run(w => w.BuildLine(first, last, kind));
            }, $"{r.Kmh} км/ч · {r.CapacityKg} кг · отправление каждые {r.PeriodHours} ч при свободном составе."));
        }
        Estimate();
    }

    private static string OilReport(ColonySnapshot s)
    {
        var o = s.Oil;
        static string Flow(string title, OilStream flow)
        {
            string hours = flow.Hours is double h ? $"{h:0.#} ч" : "нет приёмки";
            return $"{title} · получено {flow.Received / 1000000m:0.##} т из {flow.Ordered / 1000000m:0.##} т · {hours}\n" +
                $"Нефть {Cr(flow.Product)} · перевозка {Cr(flow.Freight)}";
        }
        string mode = s.Markets.All(m => m.Policy == Procurement.DomesticOil) ? "своя нефть" :
            s.Markets.All(m => m.Policy == Procurement.ImportOnly) ? "импорт" : "по правилам регионов";
        return $"ДОРОГА К НЕФТИ   /   {mode}\n" +
            $"Работников скважин {N(o.Workers)} · выпуск НПЗ {o.TotalFuel / 1000m:0.#} кг\n" +
            $"Из местной нефти {o.Refined / 1000m:0.#} кг → в депо {o.ToDepot / 1000m:0.#} → сожжено {o.Burned / 1000m:0.#} кг\n\n" +
            Flow("Своя добыча", o.Local) + "\n" + Flow("Импорт", o.Import) + "\n" +
            $"Выручка скважин {Cr(o.WellSales)} · продажи топлива {Cr(o.FuelSales)}\nЗарплаты скважин и НПЗ {Cr(o.Wages)}\n" +
            "С начала партии. Время взвешено по принятой массе. Закупки включают грузы в пути.\n\n" +
            "Внутренние продажи скважин входят в расходы НПЗ. Суммы не показывают чистую прибыль.";
    }

    private void OilTab()
    {
        var page = Tab("Нефть", s => s.Oil.Site is { } site
            ? $"ДОРОГА К НЕФТИ   /   №{site.Cell}\n{RoadText(site.Road)}\nИсходная смета · 10 т/сут."
            : "ДОРОГА К НЕФТИ\nНайдите участок, заложите город и проведите дорогу. После заселения закажите скважину и НПЗ.");
        var summary = page.GetChild<Label>(0);
        var actions = new VBoxContainer();
        var report = Text();
        report.Visible = false;
        var switcher = new HBoxContainer();
        void Show(bool details)
        {
            actions.Visible = !details;
            report.Visible = details;
            summary.Visible = !details;
        }
        switcher.AddChild(MakeButton("Стройка", () => Show(false)));
        switcher.AddChild(MakeButton("Отчёт по нефти", () => Show(true)));
        page.AddChild(switcher);
        page.MoveChild(switcher, 0);
        page.AddChild(actions);
        page.AddChild(report);
        _liveActions.Add(s => report.Text = OilReport(s));
        actions.AddChild(MakeButton("Подобрать участок", () => Run(w => w.SurveyOilRoute()),
            "Поиск свободного участка с сухопутной трассой. Приоритет у трассы через реку."));
        var focus = MakeButton("Показать участок на карте", () =>
        {
            if (Latest.World.Oil.Site is { } site) { SetLayer(0); FocusArea(site.Well); }
        });
        actions.AddChild(focus);
        _liveActions.Add(s => focus.Visible = s.Oil.Site != null);
        void Step(string label, Func<ColonyWorld, OilSite, CommandResult> command)
        {
            actions.AddChild(Confirmed(s => s.Oil.Site == null ? null : label, "Подтвердить заказ", () =>
            {
                if (Latest.World.Oil.Site is { } site) Run(w => command(w, site));
            }, "Обычная стройка из казны. Сталь и доставка оплачиваются по фактической цене."));
        }
        Step("1. Заложить Нефтяной", (w, site) => w.FoundCity(site.Town, "Нефтяной"));
        Step("2. Провести дорогу из столицы", (w, site) => w.BuildRoad(w.Capital.Position, site.Town));
        Step("3. Построить скважину", (w, site) => w.BuildEnterprise("oil-well", site.Well));
        Step("4. Построить НПЗ у столицы", (w, site) => w.BuildEnterprise("refinery", site.Refinery));
        actions.AddChild(Confirmed(s => $"Купить машину для депо за {Cr(s.Fleet.PurchasePrice)}", "Подтвердить покупку",
            () => Run(w => w.BuyTruck()), "Управление запасом топлива находится в столице на вкладке депо."));
        actions.AddChild(Text("Сравнение заменит правила закупок во всех существующих регионах. Сохраните партию перед выбором и сравните одинаковый срок. В пути остаются уже оплаченные партии."));
        foreach (var (policy, label) in new[] { (Procurement.DomesticOil, "Своя нефть"), (Procurement.ImportOnly, "Импорт нефти"),
                     (Procurement.DeliveredPrice, "Выбор по цене с доставкой") })
            actions.AddChild(Confirmed(_ => label, "Применить во всех регионах", () => Run(w => w.SetOilSource(policy)), "Остальные товары будут выбираться по полной цене."));
        actions.AddChild(Text("Когда появятся рейсы, выберите дорогу на карте или в атласе. Аварийно закройте участок с мостом, сравните объезд и закажите ремонт."));
    }
}
