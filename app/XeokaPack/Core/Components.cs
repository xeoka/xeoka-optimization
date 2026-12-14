using System.IO;
using System.Text.Json;
using Microsoft.Win32;

namespace XeokaPack.Core;

public sealed record SvcDef(string Name, int DefaultStart);
/// <summary>Значение реестра, которое пишется при отключении. EnabledFallback = null значит «удалить значение».</summary>
public sealed record CompReg(string Hive, string Sub, string Name, int DisabledValue, int? EnabledFallback = null);

/// <summary>Необязательный компонент Windows, который можно отключить и потом вернуть.
/// Ни один из них не нужен античитам (Vanguard, FACEIT, EAC, BattlEye): службы защиты, Defender,
/// Secure Boot, TPM и драйверы античитов здесь не трогаются.</summary>
public sealed class CompDef
{
    public required string Id { get; init; }
    public required string TitleRu { get; init; }
    public required string TitleEn { get; init; }
    public required string DescRu { get; init; }
    public required string DescEn { get; init; }
    public string Risk { get; init; } = "ok";            // ok | warn
    public bool NeedsReboot { get; init; }
    public List<SvcDef> Svcs { get; init; } = new();
    public List<CompReg> Regs { get; init; } = new();
    public string Icon { get; init; } = "layers";
    public string Title => Loc.L(TitleRu, TitleEn);
    public string Desc => Loc.L(DescRu, DescEn);
}

public static class Components
{
    const string HKLM = "HKEY_LOCAL_MACHINE", HKCU = "HKEY_CURRENT_USER";
    const string SvcRoot = @"SYSTEM\CurrentControlSet\Services\";

    public static readonly List<CompDef> All = new()
    {
        new CompDef
        {
            Id = "print", Icon = "plug", Risk = "warn",
            TitleRu = "Печать и факс", TitleEn = "Printing and fax",
            DescRu = "Службы печати (Spooler, PrintNotify) и факса. Без них не печатает ни один принтер, в том числе «Microsoft Print to PDF».",
            DescEn = "Print (Spooler, PrintNotify) and fax services. No printer works without them, including \"Microsoft Print to PDF\".",
            Svcs = { new("Spooler", 2), new("PrintNotify", 3), new("Fax", 3) },
        },
        new CompDef
        {
            Id = "xbox", Icon = "gamepad", Risk = "warn",
            TitleRu = "Xbox-службы и Game DVR", TitleEn = "Xbox services and Game DVR",
            DescRu = "Службы Xbox Live и запись игр. Перестанут работать вход в Xbox app, Game Pass и часть игр из Microsoft Store.",
            DescEn = "Xbox Live services and game capture. Xbox app sign-in, Game Pass and some Microsoft Store games will stop working.",
            Svcs = { new("XblAuthManager", 3), new("XblGameSave", 3), new("XboxGipSvc", 3), new("XboxNetApiSvc", 3) },
            Regs = { new(HKLM, @"SOFTWARE\Policies\Microsoft\Windows\GameDVR", "AllowGameDVR", 0) },
        },
        new CompDef
        {
            Id = "telemetry", Icon = "shield",
            TitleRu = "Телеметрия, виджеты, новости, Copilot", TitleEn = "Telemetry, widgets, news, Copilot",
            DescRu = "Служба сбора данных (DiagTrack), панель виджетов, новости на панели задач и Copilot. На игры и античиты не влияет.",
            DescEn = "Data collection service (DiagTrack), the widgets panel, taskbar news and Copilot. Does not affect games or anti-cheats.",
            Svcs = { new("DiagTrack", 2), new("dmwappushservice", 3) },
            Regs =
            {
                new(HKLM, @"SOFTWARE\Policies\Microsoft\Windows\DataCollection", "AllowTelemetry", 0),
                new(HKLM, @"SOFTWARE\Policies\Microsoft\Dsh", "AllowNewsAndInterests", 0),
                new(HKCU, @"Software\Policies\Microsoft\Windows\WindowsCopilot", "TurnOffWindowsCopilot", 1),
                new(HKCU, @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced", "TaskbarDa", 0, 1),
            },
        },
        new CompDef
        {
            Id = "bt", Icon = "net", Risk = "warn",
            TitleRu = "Bluetooth", TitleEn = "Bluetooth",
            DescRu = "Службы Bluetooth. Беспроводные наушники, мыши и клавиатуры по Bluetooth перестанут подключаться. Устройства на USB-донглах работают как раньше.",
            DescEn = "Bluetooth services. Bluetooth headphones, mice and keyboards will stop connecting. Devices on USB dongles keep working.",
            Svcs = { new("bthserv", 3), new("BTAGService", 3), new("BthAvctpSvc", 3), new("BluetoothUserService", 3) },
        },
        new CompDef
        {
            Id = "wifi", Icon = "net", Risk = "warn",
            TitleRu = "Wi-Fi", TitleEn = "Wi-Fi",
            DescRu = "Служба WLAN. Wi-Fi и мобильный хот-спот перестанут работать, Ethernet остаётся как есть.",
            DescEn = "The WLAN service. Wi-Fi and the mobile hotspot stop working, Ethernet stays as it is.",
            Svcs = { new("WlanSvc", 2) },
        },
        new CompDef
        {
            Id = "vbs", Icon = "cpu", Risk = "warn", NeedsReboot = true,
            TitleRu = "VBS и целостность памяти", TitleEn = "VBS and memory integrity",
            DescRu = "Отключает виртуализационную защиту ядра: даёт прирост FPS на части систем. TPM и Secure Boot не трогаются, Vanguard и FACEIT продолжают работать. Нужна перезагрузка.",
            DescEn = "Turns off virtualization-based kernel protection: gives an FPS gain on some systems. TPM and Secure Boot are untouched, Vanguard and FACEIT keep working. A restart is needed.",
            Regs =
            {
                new(HKLM, @"SYSTEM\CurrentControlSet\Control\DeviceGuard", "EnableVirtualizationBasedSecurity", 0),
                new(HKLM, @"SYSTEM\CurrentControlSet\Control\DeviceGuard\Scenarios\HypervisorEnforcedCodeIntegrity", "Enabled", 0),
            },
        },
    };

    public static CompDef? Find(string id) => All.FirstOrDefault(c => c.Id == id);

    // ---------------------------------------------------------------- состояние

    static bool SvcExists(string name)
    {
        try { using var k = Registry.LocalMachine.OpenSubKey(SvcRoot + name, false); return k != null; }
        catch { return false; }
    }

    static int? SvcStart(string name)
    {
        try
        {
            using var k = Registry.LocalMachine.OpenSubKey(SvcRoot + name, false);
            return k?.GetValue("Start") is int i ? i : null;
        }
        catch { return null; }
    }

    static RegOp DisableOp(CompReg r) => new() { Hive = r.Hive, Sub = r.Sub, Name = r.Name, Kind = RegKind.DWord, Value = r.DisabledValue };

    /// <summary>Есть ли в этом ПК то, что компонент отключает (например, нет Bluetooth-адаптера, значит и тумблер не нужен).</summary>
    public static bool Available(CompDef c, HwProfile? hw) => c.Id switch
    {
        "bt" => (hw?.BluetoothAdapter ?? true) && c.Svcs.Any(s => SvcExists(s.Name)),
        "wifi" => (hw?.WifiAdapter ?? true) && c.Svcs.Any(s => SvcExists(s.Name)),
        "vbs" => true,
        _ => c.Svcs.Count == 0 || c.Svcs.Any(s => SvcExists(s.Name)),
    };

    /// <summary>Компонент сейчас отключён: все его службы на «Отключена», а значения реестра совпадают.</summary>
    public static bool IsDisabled(CompDef c)
    {
        var svcs = c.Svcs.Where(s => SvcExists(s.Name)).ToList();
        if (svcs.Count == 0 && c.Regs.Count == 0) return false;
        foreach (var s in svcs) if (SvcStart(s.Name) != 4) return false;
        foreach (var r in c.Regs)
        {
            try { if (!RunState.Matches(DisableOp(r))) return false; } catch { return false; }
        }
        return true;
    }

    // ---------------------------------------------------------------- сохранённое «как было»

    static string SavedPath => Path.Combine(Paths.DataDir, "components.json");
    static readonly JsonSerializerOptions Opt = new() { WriteIndented = true };

    static Dictionary<string, List<RegRecord>> LoadSaved()
    {
        try
        {
            if (File.Exists(SavedPath))
                return JsonSerializer.Deserialize<Dictionary<string, List<RegRecord>>>(File.ReadAllText(SavedPath)) ?? new();
        }
        catch { }
        return new();
    }

    static void SaveSaved(Dictionary<string, List<RegRecord>> d)
    {
        try { File.WriteAllText(SavedPath, JsonSerializer.Serialize(d, Opt)); } catch { }
    }

    static void ScStop(string name)
    {
        try { Sys.Run(Path.Combine(Environment.SystemDirectory, "sc.exe"), "stop " + name, 30000); } catch { }
    }

    static void ScStart(string name)
    {
        try { Sys.Run(Path.Combine(Environment.SystemDirectory, "sc.exe"), "start " + name, 30000); } catch { }
    }

    // ---------------------------------------------------------------- отключить / вернуть

    public static void Disable(CompDef c, Logger log)
    {
        var saved = LoadSaved();
        var st = new RunState();
        foreach (var s in c.Svcs)
        {
            if (!SvcExists(s.Name)) continue;
            try
            {
                st.Apply(new RegOp { Hive = HKLM, Sub = SvcRoot + s.Name, Name = "Start", Kind = RegKind.DWord, Value = 4 });
                ScStop(s.Name);
                log.Dim("  " + Loc.L("служба ", "service ") + s.Name + Loc.L(": отключена", ": disabled"));
            }
            catch (Exception e) { log.Warn("  " + s.Name + ": " + e.Message); }
        }
        foreach (var r in c.Regs)
        {
            try { st.Apply(DisableOp(r)); }
            catch (Exception e) { log.Warn("  " + r.Name + ": " + e.Message); }
        }
        // Исходные значения запоминаются один раз: повторное отключение не должно затереть их уже изменёнными.
        if (!saved.ContainsKey(c.Id)) saved[c.Id] = st.Ops;
        SaveSaved(saved);
        if (c.NeedsReboot) log.Dim("  " + Loc.L("изменение вступит в силу после перезагрузки", "the change takes effect after a restart"));
    }

    public static void Enable(CompDef c, Logger log)
    {
        var saved = LoadSaved();
        saved.TryGetValue(c.Id, out var recs);
        var restored = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (recs != null)
        {
            for (int i = recs.Count - 1; i >= 0; i--)
            {
                var r = recs[i];
                try { RunState.Restore(r); restored.Add(r.Hive + "|" + r.Sub + "|" + r.Name); }
                catch (Exception e) { log.Warn("  " + r.Name + ": " + e.Message); }
            }
        }

        // То, чего нет в сохранённом (отключено не нами или запись потеряна): возвращаем значения Windows по умолчанию.
        foreach (var s in c.Svcs)
        {
            if (!SvcExists(s.Name) || restored.Contains(HKLM + "|" + SvcRoot + s.Name + "|Start")) continue;
            try { using var k = Registry.LocalMachine.OpenSubKey(SvcRoot + s.Name, true); k?.SetValue("Start", s.DefaultStart, RegistryValueKind.DWord); }
            catch (Exception e) { log.Warn("  " + s.Name + ": " + e.Message); }
        }
        foreach (var r in c.Regs)
        {
            if (restored.Contains(r.Hive + "|" + r.Sub + "|" + r.Name)) continue;
            try
            {
                var root = RunState.Root(r.Hive);
                using var key = root?.OpenSubKey(r.Sub, true);
                if (key == null) continue;
                if (r.EnabledFallback is int v) key.SetValue(r.Name, v, RegistryValueKind.DWord);
                else key.DeleteValue(r.Name, false);
            }
            catch (Exception e) { log.Warn("  " + r.Name + ": " + e.Message); }
        }

        foreach (var s in c.Svcs)
        {
            if (!SvcExists(s.Name)) continue;
            var start = SvcStart(s.Name);
            if (start == 2) ScStart(s.Name);
            log.Dim("  " + Loc.L("служба ", "service ") + s.Name + Loc.L(": возвращена", ": restored"));
        }
        saved.Remove(c.Id);
        SaveSaved(saved);
        if (c.NeedsReboot) log.Dim("  " + Loc.L("изменение вступит в силу после перезагрузки", "the change takes effect after a restart"));
    }
}
