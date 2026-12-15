namespace XeokaPack.Core;

/// <summary>Ответы пользователя в анкете.</summary>
public sealed class Answers
{
    /// <summary>comp (соревновательные игры) | aaa (игры с тяжёлой графикой) | mixed (игры и работа) | work (в основном работа)</summary>
    public string Usage { get; set; } = "comp";
    public bool Print { get; set; }
    public bool Bluetooth { get; set; }
    public bool Wifi { get; set; }
    public bool Xbox { get; set; }
    public bool Widgets { get; set; }
    /// <summary>Записывает игры через Xbox Game Bar (Win+G).</summary>
    public bool GameBar { get; set; }
    /// <summary>off — отключить VBS, keep — оставить.</summary>
    public string Vbs { get; set; } = "keep";
}

/// <summary>Один пункт плана: твик или компонент Windows, включён ли он и почему.</summary>
public sealed record PlanItem(string Id, string Kind, bool On, string Reason);

/// <summary>Подбирает настройки по железу и ответам. Замена пресетов: у каждого решения есть причина, видная в интерфейсе.</summary>
public static class Planner
{
    public static List<PlanItem> Build(HwProfile hw, Answers a)
    {
        var plan = new List<PlanItem>();
        void T(string id, bool on, string ru, string en) => plan.Add(new PlanItem(id, "tweak", on, Loc.L(ru, en)));
        void C(string id, bool on, string ru, string en) => plan.Add(new PlanItem("c:" + id, "comp", on, Loc.L(ru, en)));

        bool work = a.Usage == "work";
        bool comp = a.Usage == "comp";

        // ---- питание
        if (hw.Laptop) T("power", false, "Ноутбук: схема «максимум» быстро садит батарею и греет корпус.", "Laptop: a max-performance plan drains the battery and heats the chassis.");
        else if (work) T("power", false, "Вы в основном работаете: экономия энергии не мешает.", "You mostly work: power saving does not get in the way.");
        else T("power", true, "Настольный ПК и игры: процессор не должен снижать частоты в паузах.", "Desktop and games: the CPU should not drop clocks between loads.");

        T("devpow", !hw.Laptop, hw.Laptop ? "Ноутбук: устройства должны экономить энергию." : "Настольный ПК: усыпление USB и сетевой карты даёт микрозадержки.",
                                hw.Laptop ? "Laptop: devices should save power." : "Desktop: USB and NIC sleep add micro-stutters.");

        // ---- процессор и таймер
        T("prio", !work, work ? "Для работы стандартные приоритеты подходят." : "Длинные фиксированные кванты без буста активного окна: меньше переключений потоков, ровнее время кадра. Эффект зависит от системы.",
                         work ? "Default priorities are fine for work." : "Long fixed time slices without a foreground boost: fewer thread switches, steadier frame time. Effect depends on the system.");
        T("timer", !work && (comp || a.Usage == "aaa"), comp || a.Usage == "aaa" ? "Ровнее frametime в играх." : "Для смешанного использования и работы не нужен.",
                                                          comp || a.Usage == "aaa" ? "Smoother frametime in games." : "Not needed for mixed use or work.");
        T("mmcss", true, "Приоритеты звука и сети подбираются по типу драйвера сетевой карты.", "Audio and network priorities are chosen by the NIC driver type.");

        // ---- прерывания устройств по ядрам (какие именно ядра, решает Affinity по замеру на этом ПК)
        if (Affinity.Eligible(hw))
            C("affinity", !work, work ? "Для работы не нужно: игре не нужны выделенные ядра." : "Сильные ядра остаются игре, а мышь, клавиатура, видеокарта и сеть обслуживаются слабыми. Какие ядра сильные, определяется замером на этом ПК.",
                                 work ? "Not needed for work: no dedicated game cores required." : "The strong cores stay with the game while mouse, keyboard, GPU and network are served by the weak ones. Which cores are strong is measured on this PC.");

        // ---- сеть
        if (hw.Ethernet) T("net", true, "Основное подключение по Ethernet: настраиваем сетевую карту.", "Primary connection is Ethernet: tuning the network card.");
        else T("net", false, "Основное подключение не Ethernet: Wi-Fi не трогаем.", "Primary connection is not Ethernet: Wi-Fi is left alone.");

        // ---- Game Bar и игровой режим
        bool keepBar = hw.DualCcdX3D || a.GameBar;
        if (hw.DualCcdX3D) T("gamebar", false, "Два кристалла с 3D V-Cache: драйвер AMD определяет игру через Game Bar, поэтому он и игровой режим остаются включёнными.", "Dual-CCD 3D V-Cache chip: the AMD driver detects games through Game Bar, so it and Game Mode stay on.");
        else if (a.GameBar) T("gamebar", false, "Вы записываете игры через Game Bar.", "You record games with Game Bar.");
        else T("gamebar", true, "Запись и оверлей Game Bar не нужны: меньше фоновых процессов.", "Capture and the Game Bar overlay are not needed: fewer background processes.");

        // ---- полноэкранный режим
        if (work) { T("fse", false, "Для работы не нужно.", "Not needed for work."); T("fso", false, "Для работы не нужно.", "Not needed for work."); }
        else if (comp) { T("fse", true, "В соревновательных играх эксклюзивный полный экран даёт минимальную задержку.", "In competitive games exclusive fullscreen gives the lowest latency."); T("fso", false, "Выбран эксклюзивный режим (FSE).", "Exclusive mode (FSE) is chosen."); }
        else { T("fse", false, "Выбран режим FSO.", "FSO mode is chosen."); T("fso", true, "В современных играх оптимизации полного экрана дают ровную картинку и быстрое переключение окон.", "In modern games fullscreen optimizations give a steady picture and fast alt-tab."); }

        // ---- компоненты Windows (каждый с тумблером «вернуть»)
        foreach (var c in Components.All)
        {
            if (!Components.Available(c, hw)) continue;
            switch (c.Id)
            {
                case "print":
                    C("print", !a.Print, a.Print ? "Вы печатаете: служба печати нужна." : (hw.Printers > 0 ? "Вы не печатаете, хотя принтер установлен: служба печати отключается." : "Принтеров нет и вы не печатаете."),
                                         a.Print ? "You print: the print service is needed." : (hw.Printers > 0 ? "You do not print although a printer is installed: the print service is turned off." : "No printers and you do not print."));
                    break;
                case "xbox":
                    if (hw.DualCcdX3D) C("xbox", false, "Остаётся включённым вместе с Game Bar для драйвера AMD.", "Stays on together with Game Bar for the AMD driver.");
                    else if (keepBar) C("xbox", false, "Вы используете Game Bar.", "You use Game Bar.");
                    else C("xbox", !a.Xbox, a.Xbox ? "Вы используете Xbox app, Game Pass или игры из Microsoft Store." : "Xbox app и Game Pass не нужны: службы Xbox отключаются.",
                                            a.Xbox ? "You use the Xbox app, Game Pass or Microsoft Store games." : "No Xbox app or Game Pass: Xbox services are turned off.");
                    break;
                case "telemetry":
                    C("telemetry", !a.Widgets, a.Widgets ? "Вы пользуетесь виджетами, новостями или Copilot." : "Виджеты, новости и Copilot не нужны: меньше фоновой нагрузки.",
                                               a.Widgets ? "You use widgets, news or Copilot." : "Widgets, news and Copilot are not needed: less background load.");
                    break;
                case "bt":
                    C("bt", !a.Bluetooth, a.Bluetooth ? "Вы используете Bluetooth-устройства." : "Bluetooth не используется: службы отключаются.",
                                          a.Bluetooth ? "You use Bluetooth devices." : "Bluetooth is not used: its services are turned off.");
                    break;
                case "wifi":
                    if (!hw.Ethernet) C("wifi", false, "Основное подключение не Ethernet: Wi-Fi нужен.", "The primary connection is not Ethernet: Wi-Fi is needed.");
                    else C("wifi", !a.Wifi, a.Wifi ? "Вы используете Wi-Fi или хот-спот." : "Вы подключены по Ethernet и Wi-Fi не нужен.",
                                            a.Wifi ? "You use Wi-Fi or the hotspot." : "You are on Ethernet and do not need Wi-Fi.");
                    break;
                case "vbs":
                    if (!hw.VbsOn) C("vbs", false, "VBS в системе уже не работает.", "VBS is not running on this system.");
                    else C("vbs", a.Vbs == "off", a.Vbs == "off" ? "По вашему выбору: VBS отключается ради FPS. TPM и Secure Boot остаются." : "VBS остаётся включённым, как вы выбрали.",
                                                           a.Vbs == "off" ? "Your choice: VBS is turned off for FPS. TPM and Secure Boot stay." : "VBS stays on, as you chose.");
                    break;
            }
        }
        return plan;
    }
}
