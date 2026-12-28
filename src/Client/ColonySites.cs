using System;
using System.Linq;
using Godot;
using Ultfront.Simulation.Colony;
using SimOwner = Ultfront.Simulation.Colony.Owner;

namespace Ultfront.Client;

/// <summary>Panels and buttons of construction sites: progress, giving a site up, pulling an enterprise down.</summary>
public sealed partial class ColonyView
{
    /// <summary>The button that cancels the selected site or expansion, or pulls the selected enterprise down; scene checks press it.</summary>
    public Button? GiveUpButton { get; private set; }

    /// <summary>A button for a step that cannot be taken back: the first press asks, the second one acts. Leaving the button forgets the question.</summary>
    private Button Confirmed(Func<ColonySnapshot, string?> text, string question, Action act, string tooltip)
    {
        bool asked = false;
        Button button = null!;
        void Show(ColonySnapshot s)
        {
            string? label = text(s);
            button.Visible = label is not null;
            button.Text = asked ? question : label ?? "";
        }
        button = MakeButton("", () =>
        {
            asked = !asked;
            if (!asked) act();
            Show(Latest.World);
        }, tooltip, wrap: true);
        button.MouseExited += () => { asked = false; Show(Latest.World); };
        _liveActions.Add(Show);
        return button;
    }

    private static bool CanGiveUp(ProjectView p) => p.Owner == SimOwner.State && !p.Cancelled && p.Kind != ProjectKind.Demolition;

    private Button CancelButton(string what, Func<ColonySnapshot, ProjectView?> find) => Confirmed(
        s => find(s) is { } p ? $"Отменить {what}: вернётся до {Cr(p.Cash)}" : null, "Точно отменить? Нажмите ещё раз",
        () => { if (find(Latest.World) is { } p) Run(w => w.CancelProject(p.Id)); },
        $"Неистраченные деньги вернутся в казну сразу. Сталь продаётся с площадки, пока не разойдётся, но не дольше {Config.Demolition.SaleDays} сут. " +
        $"Из уже построенного уцелеет {Config.Demolition.SteelRecoveryPermille / 10}% стали, оплаченная работа пропадёт.");

    private static string DaysLeft(ColonySnapshot s, long until) => $"{Math.Max(1, (until - s.Hour + 23) / 24)} сут";

    private void BuildProjectTabs(long id)
    {
        ProjectView? Find(ColonySnapshot s) => s.Projects.FirstOrDefault(p => p.Id == id);
        Title(s => Find(s) is { } p ? p.Cancelled ? $"Отменено: {p.Name}" : p.Kind == ProjectKind.Demolition ? p.Name : $"Стройка: {p.Name}" : null);
        var overview = Tab("Обзор", s =>
        {
            if (Find(s) is not { } p) return null;
            string stage = p.Kind == ProjectKind.Demolition || (p.Cancelled && p.HoursLeft > 0) ? $"разбирают, осталось {p.HoursLeft} ч"
                : p.SaleEnds > 0 ? $"сталь распродаётся, осталось не больше {DaysLeft(s, p.SaleEnds)}"
                : p.Cancelled ? "ждёт сталь, которая уже в пути"
                : p.SteelDeliveredKg < p.SteelRequiredKg ? "закупает сталь" : $"строится, осталось {p.HoursLeft} ч";
            string steel = p.Kind == ProjectKind.Demolition ? "" : p.Cancelled ? $"\nСталь на площадке: {N(p.SteelDeliveredKg)} кг" : $"\nСталь: {N(p.SteelDeliveredKg)} из {N(p.SteelRequiredKg)} кг";
            if (p.Supply is { } supply)
            {
                steel += $"\nВ пути {N(supply.TransitKg)} кг";
                if (supply.NextArrival is { } eta) steel += $" · ближайшая поставка через {eta - s.Hour} ч";
                if (!p.Cancelled)
                {
                    steel += $"\nЗабронировано {N(supply.ReservedKg)} кг на {Cr(supply.Locked)} · осталось купить {N(supply.MissingKg)} кг";
                    steel += $"\nОплачено за перевозку {Cr(supply.Freight)}";
                    steel += supply.Wait switch
                    {
                        SupplyWait.Quality => "\nПартии ниже требуемого качества",
                        SupplyWait.Expiry => "\nСрок хранения истечёт до приёмки",
                        SupplyWait.Policy => "\nНет предложений по условиям закупки",
                        SupplyWait.Deadline => "\nНет доставки в срок. Измените условия.",
                        SupplyWait.Ramp => "\nРампа занята",
                        SupplyWait.Terminal => "\nОчередь на терминале",
                        SupplyWait.Crossing => "\nПереправа занята или не построена",
                        SupplyWait.Workshop => "\nТранспорт в ремонте",
                        SupplyWait.Access => "\nНет доступного подъезда",
                        SupplyWait.Held => "\nОтгрузка приостановлена заказчиком",
                        SupplyWait.Stock => "\nУ поставщиков нет свободной стали",
                        SupplyWait.Money => "\nНа закупку и доставку не хватает средств",
                        SupplyWait.Capacity => "\nОжидание свободной дороги",
                        SupplyWait.Truck => "\nНет свободных машин",
                        SupplyWait.Driver => "\nВ депо не хватает водителей",
                        SupplyWait.Fuel => "\nВ депо не хватает топлива на рейс и возврат",
                        SupplyWait.Loading => "\nПодача машины и погрузка",
                        _ => ""
                    };
                }
            }
            return $"Заказчик: {(p.Owner == SimOwner.State ? "государство" : "частный капитал")}\nЭтап: {stage}{steel}\n" +
                $"Работа: оплачено {Cr(p.WorkPaid)} из {Cr(p.WorkCost)}\nНа счёте стройки: {Cr(p.Cash)}";
        });
        var hold = MakeButton("", () =>
        {
            if (Find(Latest.World)?.Supply is { } supply) Run(w => w.HoldSteel(id, !supply.Hold));
        }, "При паузе завод резервирует сталь. Деньги списываются при отправке.");
        _liveActions.Add(s =>
        {
            var p = Find(s);
            hold.Visible = p is { Supply: not null } && CanGiveUp(p) && p.SteelDeliveredKg < p.SteelRequiredKg;
            hold.Text = p?.Supply?.Hold == true ? "Разрешить отгрузку" : "Только резервировать";
        });
        overview.AddChild(hold);
        overview.AddChild(GiveUpButton = CancelButton("стройку", s => Find(s) is { } p && CanGiveUp(p) ? p : null));
        if (Find(Latest.World) is { Owner: SimOwner.State, Supply: { } initial })
        {
            var terms = Tab("Заказ", s =>
            {
                if (Find(s)?.Supply is not { } o) return null;
                long h = o.Deadline - s.Hour;
                return $"Заказ №{o.OrderId} · качество от {o.MinQuality / 10.0:0.#}%\n" +
                    (o.Strict ? $"Срок через {h} ч" : "Срок гибкий") + "\n" +
                    string.Join("\n", o.Sellers.Select(e => $"№{e.Id} · {N(e.AvailableKg)} кг · {e.Quality / 10.0:0.#}%\n" +
                    $"{e.Price} кр/т + доставка {e.Fee / 1000m:0.00} кр/т · в пути {e.Hours} ч"));
            });
            var suppliers = new OptionButton();
            suppliers.AddItem("Автовыбор поставщика");
            foreach (var e in initial.Sellers) suppliers.AddItem($"№{e.Id} · {e.Name}");
            suppliers.Selected = 1 + Array.FindIndex(initial.Sellers, e => e.Id == initial.Supplier);
            terms.AddChild(suppliers);
            terms.AddChild(Text("Срок в часах от сейчас · 0 без ограничения"));
            var hours = new SpinBox { MaxValue = 8760, Value = initial.Strict ? Math.Max(0, initial.Deadline - Latest.World.Hour) : 0 };
            terms.AddChild(hours);
            terms.AddChild(Text("Минимальное качество, %"));
            var quality = new SpinBox { MaxValue = 100, Value = initial.MinQuality / 10.0 };
            terms.AddChild(quality);
            terms.AddChild(MakeButton("Пересчитать резерв", () =>
            {
                long seller = suppliers.Selected == 0 ? 0 : initial.Sellers[suppliers.Selected - 1].Id;
                long window = (long)hours.Value;
                int minimum = (int)(10 * quality.Value);
                Run(w => w.SetSteelTerms(id, seller, window == 0 ? 0 : w.Hour + window, minimum));
            }));
            BuildDepotTab();
        }
    }

    private void BuildDepotTab()
    {
        var rules = Config.Transport.Fleet;
        var column = Tab("Депо", s =>
        {
            var f = s.Fleet;
            if (f.Trucks == 0)
                return $"Сейчас сталь везут наёмные перевозчики. После покупки первой машины все государственные стройки перейдут на парк столицы. " +
                    $"Для каждой машины нужен водитель. В комплекте {N(rules.FuelBatchKg)} кг топлива и {N(rules.WorkingCapital)} кр. на счёте депо.";
            string next = f.FreeAt is long free ? $" · возврат через {free - s.Hour} ч" : "";
            return $"Столица · занято {f.Busy} из {f.Trucks} машин{next}\nВодители {f.Drivers} · грузоподъёмность {N(rules.PayloadKg)} кг\n" +
                $"Топливо {N(f.StockKg)} кг, из них на рейсы {N(f.CommittedKg)} кг\nПо пути в депо {N(f.IncomingKg)} кг · израсходовано {N(f.UsedKg)} кг\n" +
                $"Счёт депо {Cr(f.Cash)}\nТопливо с местного НПЗ закупается автоматически. Внешняя поставка займёт {Config.Galactic.DeliveryHours + 1} ч.";
        });
        column.AddChild(Confirmed(s => $"Купить грузовик с топливом за {Cr(s.Fleet.PurchasePrice)}",
            "Подтвердить покупку для парка столицы", () => Run(w => w.BuyTruck()),
            "Покупка переводит все государственные стройки на собственный транспорт. Неотправленные брони пересчитываются."));
        column.AddChild(Confirmed(s => s.Fleet.Trucks == 0 ? null : $"Импортировать {N(rules.FuelBatchKg)} кг за {Cr(s.Fleet.RefillPrice)}",
            "Подтвердить заказ топлива", () => Run(w => w.ImportDepotFuel()),
            "Платит депо. Недостающую сумму выделяет казна. Машина для получения в столице не нужна."));
    }

    /// <summary>For an enterprise panel: cancel the running expansion, or pull the whole enterprise down.</summary>
    private void AddDemolition(VBoxContainer column, long id)
    {
        EnterpriseView? Find(ColonySnapshot s) => s.Enterprises.FirstOrDefault(e => e.Id == id && e.Owner == SimOwner.State && !e.Closing);
        column.AddChild(CancelButton("расширение", s => s.Projects.FirstOrDefault(p => p.Kind == ProjectKind.Upgrade && p.EnterpriseId == id && CanGiveUp(p))));
        column.AddChild(GiveUpButton = Confirmed(s =>
        {
            if (Find(s) is not { Upgrading: false } e) return null;
            var (cost, steel, hours) = Config.DemolitionOf(Config.EnterpriseTypeById(e.Type), e.Level);
            return $"Снести: {N(cost)} кр, {hours} ч, вернётся {N(steel)} кг стали";
        }, "Точно снести? Нажмите ещё раз", () => Run(w => w.Demolish(id)),
            $"Рабочие уходят сразу. Склад и уцелевшая сталь продаются по снижающейся цене не дольше {Config.Demolition.SaleDays} сут, деньги идут в казну. Потом площадка свободна."));
    }

    private static string ClosingText(ColonySnapshot s, EnterpriseView e) => e.SaleEnds > 0
        ? $"\n\nЗдание разобрано, остатки распродаются. Площадка освободится не позже чем через {DaysLeft(s, e.SaleEnds)}."
        : "\n\nЗдание разбирают, склад распродаётся.";
}
