using Godot;
using System;
using System.Linq;
using Ultfront.Simulation.Colony;

namespace Ultfront.Client;

public partial class ColonyView
{
    private int layer;
    private static readonly string[] Layers = ["Ресурсы", "Рельеф", "Границы", "Грузы"];
    private Button layerButton = null!;
    private bool ShowMinerals => layer == 0 || Tool == ColonyTool.Enterprise;
    public void SetLayer(int index)
    {
        layer = index;
        layerButton.Text = Layers[layer] + " ▾";
        _app.Globe.Sync(Latest.World,layer==2);
        _models.Minerals = ShowMinerals;
        QueueRedraw();
    }

    private void BuildAtlasButtons(HBoxContainer row)
    {
        layerButton = MakeButton("Ресурсы ▾", () => SetLayer((layer+1)%4), "По очереди показать ресурсы, рельеф, границы и перевозки");
        row.AddChild(layerButton);
        row.AddChild(MakeButton("Регионы", OpenAtlas,"Управление областями и внешняя торговля"));
    }

    public void OpenAtlas()
    {
        CancelPlacement();
        _statePanel.Visible = false;
        SetLayer(2);
        Select(ColonyPick.Atlas,0);
    }

    private void FocusArea(Dir center)
    {
        _app.Orbit.Focus(ToGodot(center));
        _app.Orbit.Zoom(5,1,false,GetViewportRect().Size);
    }

    private void FreightTab(long id)
    {
        HubView Hub(ColonySnapshot s) => s.Hubs.First(h => h.CityId == id);
        AccessView Access(ColonySnapshot s) => s.Access.Single(a => a.CityId == id);
        var page = Tab("Грузы", s =>
        {
            var h = Hub(s);
            var cfg = Config.Transport.Fleet;
            string store = h.Bin < 0 ? "Склад не построен" : $"{s.Goods[h.Bin].Name} на складе {N(h.StoredKg)} из {N(cfg.WarehouseKg)} кг";
            var a = Access(s);
            return $"Подъезды ур. {a.Level} · кварталов {a.Blocks} · найм до {a.ReachKm:0.#} км · скорость {a.SpeedPermille / 10.0:0}%\n" +
                $"Местная служба · {h.Busy} из {h.Trucks} в рейсе · {h.Repair} в ремонте\n" +
                $"Водителей {h.Drivers} · топливо {N(h.FuelKg)} кг, в пути {N(h.IncomingKg)} кг\n" +
                $"Рампа {h.RampKg} из {N(cfg.RampKgPerHour)} кг/ч · ремонт {Cr(h.ServiceCost)}\n{store}\n" +
                string.Join("\n", h.Trips.Take(5).Select(t => $"№{t.Id} · {N(t.Kg)} кг · возврат через {t.Free - s.Hour} ч"));
        });
        page.AddChild(Confirmed(s => Access(s).Level >= Config.Tiers.Length ? null :
            $"Улучшить подъезды за {N((Access(s).Level + 1L) * Config.Transport.StreetCost)} кр",
            "Оплатить работы", () => Run(w => w.ImproveStreets(id)),
            "Жильё, работа и городские службы определяют охват. Подъезды ускоряют доставку по городу."));
        var options = new OptionButton();
        var goods = Latest.World.Goods;
        for (int i = 0; i < goods.Length; i++)
            if (goods[i].Kind != GoodKind.Service && goods[i].Id != "fuel" && goods[i].Id != "steel") options.AddItem(goods[i].Name, i);
        page.AddChild(options);
        page.AddChild(Confirmed(s => Hub(s).Bin < 0 ? $"Купить склад за {N(Config.Transport.Fleet.WarehouseCost)} кр" : null,
            "Подтвердить установку склада", () =>
            {
                int g = options.GetSelectedId();
                Run(w => w.BuildWarehouse(id, g));
            }, "Служба закупает выбранный товар заранее и продаёт его в городе по средней себестоимости."));
        page.AddChild(Text("Субсидировать подвоз из города"));
        var origin = new OptionButton();
        var cities = Latest.World.Cities.Where(c => c.Id != id).ToArray();
        origin.AddItem("Без субсидии");
        foreach (var city in cities) origin.AddItem(city.Name);
        origin.Selected = 1 + Array.FindIndex(cities, c => c.Id == Hub(Latest.World).SubsidyFrom);
        origin.ItemSelected += i =>
        {
            long from = i == 0 ? 0 : cities[i - 1].Id;
            Run(w => w.SubsidizeRoute(from, id));
        };
        page.AddChild(origin);
    }

    private void BuildOverview()
    {
        var world = Latest.World;
        Title(_ => "Атлас планеты");
        var list = Tab("Регионы",s => $"Регионов {s.Atlas.Regions.Length}   ·   Городов {s.Cities.Length}\nБирюзовая линия — граница страны. Золотая — граница между регионами. Выберите область на карте или город ниже.");
        list.AddChild(MakeButton("Дорога к нефти", () => _selectionTabs.CurrentTab = 4));
        list.AddChild(MakeButton("Маршруты и линии", () => _selectionTabs.CurrentTab = 3));
        foreach (var city in world.Cities)
        {
            var reg = world.Atlas.Regions.First(r=>r.Cities.Contains(city.Id));
            var button = MakeButton($"{city.Name}  ·  {reg.Name}", () => { FocusArea(city.Position); Select(ColonyPick.Area,city.Id); },wrap:true);
            button.AddThemeColorOverride("font_color",Globe.RegionColor(reg.Id).Lightened(.28f));
            list.AddChild(button);
        }
        var env = Tab("Природа",_=>"Смените слой кнопкой внизу карты. Щелчок по свободной земле показывает высоту, климат и условия строительства. Чтобы пересечь открытую воду, постройте переправу между терминалами.");
        foreach(var b in Enum.GetValues<Biome>())
        {
            if (!_app.Globe.Examples.TryGetValue(b,out var location)) continue;
            env.AddChild(MakeButton(Globe.Names[(int)b],()=>{ SetLayer(1); FocusArea(location); }));
        }
        var foreign = Tab("Соседи",_=>"Соседи покупают излишки сверх суточного запаса предприятий: сталь, топливо, товары, сырьё. Берут то, что с доставкой дешевле их собственных затрат, в пределах дневного бюджета. Магистраль в сторону соседа удешевляет доставку и открывает новые товары.");
        for(int i=0;i<world.Atlas.Neighbors.Length;i++)
        {
            int index=i;
            var n=world.Atlas.Neighbors[i];
            foreign.AddChild(MakeButton(n.Name,()=>FocusArea(n.Center)));
            var info=Text();
            foreign.AddChild(info);
            var trade=MakeButton("",()=>Run(w=>w.SetTrade(index,!w.State.Neighbors[index].Trade)));
            foreign.AddChild(trade);
            void Update(ColonySnapshot s)
            {
                if (index >= s.Atlas.Neighbors.Length) return;
                var neighbor=s.Atlas.Neighbors[index];
                info.Text=$"{N(neighbor.Population)} чел. · район {neighbor.Radius:0} км\nВчера потратили {Cr(neighbor.PaidYesterday)} из {Cr(neighbor.DailyBudget)} с доставкой\n" + (neighbor.ImportedKg == 0 ? "Пока ничего не получили." :
                    "Получено: " + string.Join(", ", neighbor.ImportedByGoodKg.Select((kg,g)=>(kg,g)).Where(x=>x.kg>0).OrderByDescending(x=>x.kg).Select(x=>$"{s.Goods[x.g].Name.ToLowerInvariant()} {Mass(x.kg*1000)}")));
                trade.Text=neighbor.Trade ? "Остановить экспорт" : "Открыть экспорт";
            }
            Update(world);
            _liveActions.Add(Update);
        }
        var roads = Tab("Дороги", s =>
        {
            int waiting = s.Projects.Count(p => !p.Cancelled && p.Supply?.Wait is SupplyWait.Capacity or
                SupplyWait.Truck or SupplyWait.Driver or SupplyWait.Fuel or SupplyWait.Terminal or SupplyWait.Crossing or
                SupplyWait.Ramp or SupplyWait.Workshop);
            return $"Местные машины {s.Hubs.Sum(h => h.Busy)} из {s.Hubs.Sum(h => h.Trucks)} · ремонт {s.Hubs.Sum(h => h.Repair)}\n" +
                $"Машин в рейсе {s.Fleet.Busy} из {s.Fleet.Trucks} · ждут перевозки {waiting} строек\n" +
                $"Открыто участков {s.Roads.Count(r => !r.Access.Closed)} из {s.Roads.Length}\n" +
                string.Join("\n", s.Roads.Select(r => $"№{r.Id} · {(r.Access.Closed ? "закрыт" : "открыт")} · вчера {N(r.FlowYesterdayKg)} кг " +
                    $"({100.0 * r.FlowYesterdayKg / r.CapacityKgPerHour / ColonyWorld.HoursPerDay:0.0}%) · бронь {N(r.Access.BookedKg)} кг"));
        });
        TransportPlanner(roads, world);
        OilTab();
        foreach (var road in world.Roads)
            roads.AddChild(MakeButton($"Участок №{road.Id} · {road.LengthKm:0} км", () => Select(ColonyPick.Road, road.Id)));
    }

    private void BuildArea(long cityId)
    {
        RegionView Find(ColonySnapshot s) => s.Atlas.Regions.First(r=>r.Cities.Contains(cityId));
        var world = Latest.World;
        var city = world.Cities.First(c=>c.Id==cityId);
        var region = Find(world);
        Title(s=>Find(s).Name);
        var page=Tab("Управление",s=>{
            var r=Find(s);
            return $"Центр области · {city.Name}\nГородов {r.Cities.Length}   ·   Жителей {N(r.Population)}\nЗаняты на предприятиях {N(r.Jobs)}\nПредприятий {r.Firms}   ·   Благополучие {r.Wellbeing/10.0:0.#}%\nСредства жителей {Cr(r.Cash)}\nПомощь вчера {Cr(r.PaidYesterday)}";
        });
        var name=new LineEdit { Text=region.Name, MaxLength=32, PlaceholderText="Название региона" };
        page.AddChild(name);
        page.AddChild(Text("Первыми получают работников"));
        var priority=new OptionButton();
        foreach(string value in new[]{"По зарплате","Фермы","Добыча","Заводы"}) priority.AddItem(value);
        priority.Selected=(int)region.Priority;
        page.AddChild(priority);
        page.AddChild(Text("Помощь жителям из казны, кр/сут"));
        var aid=new SpinBox { MinValue=0, MaxValue=1000, Value=region.DailyAid, Step=1 };
        page.AddChild(aid);
        page.AddChild(MakeButton("Применить",()=>{
            string title=name.Text;
            var policy=(Priority)priority.Selected;
            int amount=(int)aid.Value;
            Run(w=>w.Govern(region.Id,policy,amount,title),ok=>{if(ok) Select(ColonyPick.Area,cityId);});
        }));
        page.AddChild(MakeButton("Все регионы",OpenAtlas));
        MarketView Market(ColonySnapshot s) => s.Markets.First(m => m.Region == Find(s).Id);
        var market = Tab("Рынок", s => "Цена товара + доставка, кр/т · нехватка в кг\n" +
            string.Join("\n", Market(s).Quotes.Select(q => $"{s.Goods[q.Good].Name} · {q.Price} + {q.Freight} · " +
                (q.Age is long age ? $"{age} ч назад" : "оценка") + (q.Shortage > 0 ? $" · нет {q.Shortage / 1000m:0.##}" : ""))));
        var purchase = new OptionButton();
        foreach (var label in new[] { "Цена с доставкой", "Только свой регион", "Быстрая доставка", "Разрешить аналоги", "Нефть только извне", "Срочный рейс", "Только местная нефть" })
            purchase.AddItem(label);
        purchase.Selected = (int)Market(world).Policy;
        purchase.ItemSelected += i => Run(w => w.SetProcurement(region.Id, (Procurement)i));
        market.AddChild(purchase);
        market.MoveChild(purchase, 0);
        var borders=Tab("Границы",s=>$"Состав региона\n{string.Join(", ",s.Cities.Where(c=>Find(s).Cities.Contains(c.Id)).Select(c=>c.Name))}\n\nПеревести «{city.Name}» в другой регион. Если последний город уходит, прежний регион упраздняется.");
        void Transfer(long target) => Run(w=>w.MoveCity(cityId,target),ok=>{if(ok) Select(ColonyPick.Area,cityId);});
        foreach(var r in world.Atlas.Regions.Where(r=>r.Id!=region.Id))
            borders.AddChild(MakeButton("В регион «"+r.Name+"»",()=>Transfer(r.Id),wrap:true));
        if(region.Cities.Length>1) borders.AddChild(MakeButton("Выделить отдельный регион",()=>Transfer(0)));
        if(world.Cities.Length==1) borders.AddChild(Text("Основав второй город, вы сможете объединить их в один регион."));
        borders.AddChild(MakeButton("Все регионы",OpenAtlas));
    }

    private static string Territory(ColonySnapshot s,Dir at)
    {
        var atlas = s.Atlas;
        if (atlas.Terrain.At(at).Water) return "акватория";
        var neighbor = atlas.Neighbors.FirstOrDefault(n=>n.Center.AngleTo(at)*s.PlanetRadiusKm<=n.Radius);
        if (neighbor != null) return neighbor.Name;
        return Atlas.DistrictAt(atlas.Districts,at,s.PlanetRadiusKm)==null ? "вне границ" : "государство";
    }

    private void Inspect(int cell)
    {
        var p=_clickedSite ?? _grid!.Center(cell);
        var s=Latest.World;
        var land=s.Atlas.Terrain.At(p,s.Environment);
        var area=Atlas.DistrictAt(s.Atlas.Districts,p,s.PlanetRadiusKm);
        var foreign=s.Atlas.Neighbors.FirstOrDefault(n=>p.AngleTo(n.Center)*s.PlanetRadiusKm<=n.Radius);
        string owner=land.Water ? "Акватория" : foreign?.Name ?? s.Atlas.Regions.FirstOrDefault(r=>r.Id==area?.RegionId)?.Name ?? "Вне границ";
        Title(_=>Globe.Names[(int)land.Zone]);
        var page=Tab("Местность",snapshot=>{ var weather=snapshot.Atlas.Terrain.WeatherAt(p,snapshot.Environment,snapshot.Hour); var air=snapshot.Environment.Columns[PlanetFluid.Grid.CellOf(p)];
            var live=snapshot.Atlas.Terrain.At(p,snapshot.Environment);
            var net=snapshot.Atlas.Terrain.Waterways;
            int id=net.Grid.CellOf(p);
            var river=net.LiveChannel(id,snapshot.Hour,snapshot.Environment);
            string water=live.Water ? (live.Zone==Biome.Ocean ? $"Вода {air.Sea:0.0} °C · глубины {air.Abyss:0.0} °C · {air.Salt:0.0} ‰\nТечение {Math.Sqrt(air.CurrentE*air.CurrentE+air.CurrentN*air.CurrentN):0.00} м/с" : $"Глубина озера {net.LakeLevel(id,snapshot.Environment)-snapshot.Atlas.Terrain.Ground(p):0.0} м")
                : $"Подземный запас {net.Storage[id]:0} мм";
            if(!live.Water && river.Flow>0 && net.Mean[id]>=Drainage.MapThreshold)
                water+=$"\nРека в районе · {river.Flow:0} м³/с\nШирина {river.Width:0} м · глубина {river.Depth:0.0} м\nСкорость {river.Speed:0.0} м/с · берег {river.Bank:0.0} м";
            return $"{owner}\n{p.LatitudeDeg:0.00}° широты · {p.LongitudeDeg:0.00}° долготы\nВысота {land.Elevation} м\nСейчас {weather.Celsius:0.0} °C · {weather.PressureHpa:0} гПа\nОсадки {weather.RainMmHour:0.00} мм/ч · {weather.SolarWm2:0} Вт/м²\nЗа год {land.Celsius} °C · {land.AnnualRainMm:0} мм\nСток {land.RunoffMm:0} мм/год\nВетер {weather.WindMs:0.0} м/с\n{water}\nСтоимость пути ×{land.Travel:0.##}\n\n{(land.Arable && foreign == null ? "Рельеф подходит для поселения." : "Основание поселения недоступно.")}"; });
        if(!land.Water && area!=null) page.AddChild(MakeButton("Управление регионом",()=>Select(ColonyPick.Area,area.CityId)));
        page.AddChild(MakeButton("Атлас планеты",OpenAtlas));
    }
}
