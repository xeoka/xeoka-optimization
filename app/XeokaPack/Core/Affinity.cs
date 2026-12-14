using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace XeokaPack.Core;

/// <summary>Одно физическое ядро: какие у него потоки, к какому классу и кэшу оно относится и как быстро работает.</summary>
public sealed class CoreInfo
{
    public int Index { get; set; }
    public List<int> Lps { get; set; } = new();
    public int Eff { get; set; }
    public int Llc { get; set; }
    public double Score { get; set; }
}

/// <summary>Результат определения ядер этого ПК. Кэшируется на диске, пока процессор не поменялся.</summary>
public sealed class CoreScan
{
    public string CpuName { get; set; } = "";
    public int Threads { get; set; }
    public bool MultiGroup { get; set; }
    public List<CoreInfo> Cores { get; set; } = new();
    /// <summary>Размер L3 в байтах по индексу кэша (на двухкристальных X3D у кристалла с 3D V-Cache он больше).</summary>
    public Dictionary<int, long> L3 { get; set; } = new();
}

public sealed class AffTarget
{
    public string InstanceId { get; set; } = "";
    public string Name { get; set; } = "";
    /// <summary>usb | gpu | net | audio</summary>
    public string Kind { get; set; } = "";
    public ulong Mask { get; set; }
    public int CoreIndex { get; set; }
}

public sealed class AffinityPlan
{
    public string Cpu { get; set; } = "";
    public bool Skip { get; set; }
    public string SkipReason { get; set; } = "";
    /// <summary>hybrid | ccd | single</summary>
    public string Layout { get; set; } = "";
    public List<CoreInfo> Cores { get; set; } = new();
    public List<int> GameLps { get; set; } = new();
    public List<int> ServiceLps { get; set; } = new();
    public List<int> ServiceCores { get; set; } = new();
    public List<AffTarget> Targets { get; set; } = new();
    public string Why { get; set; } = "";
}

/// <summary>Привязка прерываний устройств к отдельным ядрам, чтобы сильные ядра целиком оставались игре.
/// Процесс игры не трогается (античиты этого не любят): меняется только политика прерываний устройств в реестре Windows,
/// то же самое делает штатная утилита Microsoft Interrupt Affinity Policy Tool. Всё возвращается переключателем.</summary>
public static class Affinity
{
    const string HKLM = "HKEY_LOCAL_MACHINE";

    /// <summary>Привязка имеет смысл на настольном ПК с 8+ ядрами и не больше чем 64 потоками. Ноутбуки пропускаем: питание важнее.</summary>
    public static bool Eligible(HwProfile hw) => !hw.Laptop && hw.Cores >= 8 && hw.Threads <= 64;

    // ------------------------------------------------------------------ топология Windows

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool GetSystemCpuSetInformation(IntPtr info, uint len, out uint returned, IntPtr process, uint flags);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool GetLogicalProcessorInformationEx(int relationship, IntPtr buffer, ref uint returnLength);

    [DllImport("kernel32.dll")] static extern IntPtr GetCurrentThread();
    [DllImport("kernel32.dll")] static extern UIntPtr SetThreadAffinityMask(IntPtr thread, UIntPtr mask);

    sealed record CpuSet(int Group, int Lp, int Core, int Llc, int Eff);

    static List<CpuSet> ReadCpuSets()
    {
        var res = new List<CpuSet>();
        try
        {
            GetSystemCpuSetInformation(IntPtr.Zero, 0, out var need, IntPtr.Zero, 0);
            if (need == 0) return res;
            var buf = Marshal.AllocHGlobal((int)need);
            try
            {
                if (!GetSystemCpuSetInformation(buf, need, out var got, IntPtr.Zero, 0)) return res;
                var bytes = new byte[got];
                Marshal.Copy(buf, bytes, 0, (int)got);
                int off = 0;
                while (off + 24 <= got)
                {
                    int size = BitConverter.ToInt32(bytes, off);
                    int type = BitConverter.ToInt32(bytes, off + 4);
                    if (size <= 0) break;
                    if (type == 0 && off + 24 <= got)
                        res.Add(new CpuSet(BitConverter.ToUInt16(bytes, off + 12), bytes[off + 14], bytes[off + 15], bytes[off + 16], bytes[off + 18]));
                    off += size;
                }
            }
            finally { Marshal.FreeHGlobal(buf); }
        }
        catch { }
        return res;
    }

    /// <summary>Размеры L3 по индексу кэша. Если прочитать не удалось, словарь пустой, и это не ошибка.</summary>
    static Dictionary<int, long> ReadL3(List<CpuSet> sets)
    {
        var res = new Dictionary<int, long>();
        try
        {
            uint len = 0;
            GetLogicalProcessorInformationEx(2, IntPtr.Zero, ref len);
            if (len == 0) return res;
            var buf = Marshal.AllocHGlobal((int)len);
            try
            {
                if (!GetLogicalProcessorInformationEx(2, buf, ref len)) return res;
                var bytes = new byte[len];
                Marshal.Copy(buf, bytes, 0, (int)len);
                int off = 0;
                while (off + 8 <= len)
                {
                    int rel = BitConverter.ToInt32(bytes, off);
                    int size = BitConverter.ToInt32(bytes, off + 4);
                    if (size <= 0) break;
                    if (rel == 2 && off + 50 <= len)
                    {
                        int level = bytes[off + 8];
                        long cacheSize = BitConverter.ToUInt32(bytes, off + 12);
                        int type = BitConverter.ToInt32(bytes, off + 16);
                        int group = BitConverter.ToUInt16(bytes, off + 48);
                        ulong mask = BitConverter.ToUInt64(bytes, off + 40);
                        if (level == 3 && type == 0 && group == 0 && mask != 0 && cacheSize >= (1L << 20) && cacheSize <= (1L << 30))
                        {
                            var set = sets.FirstOrDefault(s => s.Group == 0 && s.Lp < 64 && (mask & (1UL << s.Lp)) != 0);
                            if (set != null) res[set.Llc] = cacheSize;
                        }
                    }
                    off += size;
                }
            }
            finally { Marshal.FreeHGlobal(buf); }
        }
        catch { }
        return res;
    }

    // ------------------------------------------------------------------ замер скорости ядер

    static long _sink;

    /// <summary>Скорость одного логического процессора: последовательная целочисленная нагрузка, результат пропорционален частоте, которую ядро реально держит.</summary>
    static double Bench(int lp, int ms, int reps)
    {
        double best = 0;
        var t = new Thread(() =>
        {
            try { SetThreadAffinityMask(GetCurrentThread(), (UIntPtr)(1UL << lp)); } catch { }
            Thread.CurrentThread.Priority = ThreadPriority.Highest;
            Thread.Sleep(15);
            for (int r = 0; r < reps; r++)
            {
                var sw = Stopwatch.StartNew();
                ulong x = 88172645463325252UL;
                long n = 0;
                while (sw.ElapsedMilliseconds < ms)
                {
                    for (int i = 0; i < 20000; i++) { x ^= x << 13; x ^= x >> 7; x ^= x << 17; }
                    n += 20000;
                }
                Volatile.Write(ref _sink, (long)x);
                best = Math.Max(best, n / sw.Elapsed.TotalMilliseconds);
            }
        }) { IsBackground = true };
        t.Start();
        t.Join();
        return best;
    }

    static string CachePath => Path.Combine(Paths.DataDir, "corescan.json");

    /// <summary>Определяет ядра этого ПК: топология Windows плюс замер скорости каждого ядра. Результат кэшируется.</summary>
    public static CoreScan Scan(string cpuName, Action<double>? progress = null, bool force = false)
    {
        var sets = ReadCpuSets();
        int threads = sets.Count > 0 ? sets.Count : Environment.ProcessorCount;
        if (!force)
        {
            try
            {
                if (File.Exists(CachePath))
                {
                    var c = JsonSerializer.Deserialize<CoreScan>(File.ReadAllText(CachePath));
                    if (c != null && c.CpuName == cpuName && c.Threads == threads && c.Cores.Count > 0) { progress?.Invoke(1); return c; }
                }
            }
            catch { }
        }

        var scan = new CoreScan { CpuName = cpuName, Threads = threads, MultiGroup = sets.Any(s => s.Group != 0) };
        foreach (var g in sets.Where(s => s.Group == 0 && s.Lp < 64).GroupBy(s => s.Core).OrderBy(g => g.Key))
        {
            var first = g.First();
            scan.Cores.Add(new CoreInfo { Index = g.Key, Lps = g.Select(s => s.Lp).OrderBy(x => x).ToList(), Eff = first.Eff, Llc = first.Llc });
        }
        scan.L3 = ReadL3(sets);

        if (scan.Cores.Count > 0 && !scan.MultiGroup)
        {
            Process? me = null;
            ProcessPriorityClass? old = null;
            try { me = Process.GetCurrentProcess(); old = me.PriorityClass; me.PriorityClass = ProcessPriorityClass.High; } catch { }
            try
            {
                int i = 0;
                foreach (var c in scan.Cores)
                {
                    c.Score = Math.Round(Bench(c.Lps[0], 90, 3), 1);
                    progress?.Invoke((double)(++i) / scan.Cores.Count);
                }
            }
            finally { try { if (me != null && old != null) me.PriorityClass = old.Value; me?.Dispose(); } catch { } }
        }

        try { File.WriteAllText(CachePath, JsonSerializer.Serialize(scan)); } catch { }
        return scan;
    }

    // ------------------------------------------------------------------ выбор ядер

    /// <summary>Решает, какие ядра отдать игре, а какие устройствам. Работает по данным ПК, а не по списку моделей.</summary>
    public static AffinityPlan BuildPlan(CoreScan scan)
    {
        var plan = new AffinityPlan { Cpu = scan.CpuName, Cores = scan.Cores };
        void Skip(string ru, string en) { plan.Skip = true; plan.SkipReason = Loc.L(ru, en); }

        var cores = scan.Cores;
        if (scan.MultiGroup) { Skip("Больше 64 потоков: привязка по ядрам здесь не поддерживается.", "More than 64 threads: core binding is not supported here."); return plan; }
        if (cores.Count == 0) { Skip("Не удалось прочитать список ядер.", "Could not read the core list."); return plan; }

        var effs = cores.Select(c => c.Eff).Distinct().OrderBy(x => x).ToList();
        var llcs = cores.Select(c => c.Llc).Distinct().ToList();
        double max = Math.Max(1, cores.Max(c => c.Score));
        List<CoreInfo> service;
        List<CoreInfo> game;

        if (effs.Count >= 2)
        {
            plan.Layout = "hybrid";
            int top = effs.Max();
            var perf = cores.Where(c => c.Eff == top).ToList();
            var low = cores.Where(c => c.Eff < top).ToList();
            // Если классов три, самый нижний (энергоэффективные ядра в чипсете) слабее обычных E-ядер: берём их только когда других нет.
            if (effs.Count >= 3) { var mid = low.Where(c => c.Eff > effs.Min()).ToList(); if (mid.Count >= 2) low = mid; }
            if (perf.Count < 4 || low.Count < 2) { Skip("Мало ядер разных классов: привязка не даст выигрыша.", "Too few cores of different classes: binding would not help."); return plan; }
            service = low.OrderByDescending(c => c.Score).Take(Math.Min(4, low.Count)).ToList();
            game = perf;
            plan.Why = Loc.L("Гибридный процессор: быстрые ядра остаются игре, прерывания устройств уходят на энергоэффективные.",
                             "Hybrid CPU: the fast cores stay with the game, device interrupts go to the efficiency cores.");
        }
        else if (llcs.Count >= 2)
        {
            plan.Layout = "ccd";
            var groups = llcs.Select(l => new { Llc = l, Cores = cores.Where(c => c.Llc == l).ToList(), L3 = scan.L3.TryGetValue(l, out var b) ? b : 0L }).ToList();
            bool bigCache = groups.All(g => g.L3 > 0) && groups.Max(g => g.L3) >= groups.Min(g => g.L3) * 12 / 10;
            var gameGroup = bigCache
                ? groups.OrderByDescending(g => g.L3).First()
                : groups.OrderByDescending(g => g.Cores.Average(c => c.Score)).First();
            // На X3D кристалл с 3D V-Cache медленнее по частоте, поэтому выбор по скорости дал бы обратный результат.
            // Если размеры кэша прочитать не удалось, лучше ничего не трогать.
            if (!bigCache && scan.CpuName.Contains("X3D", StringComparison.OrdinalIgnoreCase))
            { Skip("Не удалось определить, на каком кристалле 3D V-Cache. Привязка пропущена, чтобы не повредить играм.", "Could not tell which chiplet has the 3D V-Cache. Binding is skipped so it does not hurt games."); return plan; }
            game = gameGroup.Cores;
            var pool = cores.Where(c => c.Llc != gameGroup.Llc).ToList();
            if (game.Count < 4 || pool.Count < 2) { Skip("Кристаллы слишком маленькие: привязка не даст выигрыша.", "The chiplets are too small: binding would not help."); return plan; }
            service = pool.OrderByDescending(c => c.Score).Take(2).ToList();
            plan.Why = bigCache
                ? Loc.L("Два кристалла: игра остаётся на кристалле с большим кэшем (3D V-Cache), устройства работают на втором.", "Two chiplets: the game stays on the big-cache chiplet (3D V-Cache), devices run on the other.")
                : Loc.L("Два кристалла: игра остаётся на более быстром, устройства работают на втором.", "Two chiplets: the game stays on the faster one, devices run on the other.");
        }
        else
        {
            plan.Layout = "single";
            if (cores.Count < 8) { Skip("Меньше 8 ядер: отдавать ядро устройствам невыгодно, игре оно нужнее.", "Fewer than 8 cores: giving one to devices costs the game more than it gains."); return plan; }
            int k = cores.Count >= 12 ? 2 : 1;
            // Ядра с разницей в скорости до 2% считаем одинаковыми и берём с большим номером: младшие обычно лучше отобраны.
            service = cores.OrderBy(c => Math.Round(c.Score / max * 50)).ThenByDescending(c => c.Index).Take(k).ToList();
            game = cores.Where(c => !service.Contains(c)).ToList();
            plan.Why = Loc.L("Один кристалл: самые слабые по замеру ядра берут на себя устройства, остальные целиком отданы игре.",
                             "A single chiplet: the weakest cores by measurement take the devices, the rest belong to the game.");
        }

        plan.ServiceCores = service.Select(c => c.Index).ToList();
        plan.ServiceLps = service.SelectMany(c => c.Lps).OrderBy(x => x).ToList();
        plan.GameLps = game.SelectMany(c => c.Lps).OrderBy(x => x).ToList();
        return plan;
    }

    // ------------------------------------------------------------------ устройства

    static string KindName(string kind) => kind switch
    {
        "usb" => Loc.L("USB-контроллер (мышь, клавиатура, донглы)", "USB controller (mouse, keyboard, dongles)"),
        "gpu" => Loc.L("Видеокарта", "Graphics card"),
        "net" => Loc.L("Сетевая карта", "Network card"),
        "audio" => Loc.L("Звуковой контроллер", "Audio controller"),
        _ => kind,
    };

    /// <summary>Находит PCI-устройства по типам и раздаёт им ядра для прерываний.</summary>
    public static void AssignDevices(AffinityPlan plan, CoreScan scan)
    {
        if (plan.Skip) return;
        var devs = new List<(string Cls, string Id, string Name)>();
        try
        {
            var r = Sys.PowerShell("$ErrorActionPreference='SilentlyContinue'; Get-PnpDevice -PresentOnly | Where-Object { $_.InstanceId -like 'PCI\\*' } | ForEach-Object { \"$($_.Class)|$($_.InstanceId)|$($_.FriendlyName)\" }", 60000);
            foreach (var line in r.Output.Split('\n'))
            {
                var p = line.Trim().Split('|');
                if (p.Length >= 2 && p[1].StartsWith("PCI\\", StringComparison.OrdinalIgnoreCase)) devs.Add((p[0], p[1], p.Length > 2 ? p[2] : ""));
            }
        }
        catch { }

        string Ven(string id) { var m = Regex.Match(id, @"VEN_([0-9A-Fa-f]{4})"); return m.Success ? m.Groups[1].Value.ToUpperInvariant() : ""; }
        var gpuVens = devs.Where(d => d.Cls.Equals("Display", StringComparison.OrdinalIgnoreCase)).Select(d => Ven(d.Id)).ToHashSet();

        var found = new List<(string Kind, string Id, string Name)>();
        foreach (var d in devs)
        {
            if (d.Cls.Equals("Display", StringComparison.OrdinalIgnoreCase)) found.Add(("gpu", d.Id, d.Name));
            else if (d.Cls.Equals("Net", StringComparison.OrdinalIgnoreCase)) found.Add(("net", d.Id, d.Name));
            else if (d.Cls.Equals("USB", StringComparison.OrdinalIgnoreCase) && Regex.IsMatch(d.Name, "xHCI|Extensible|Host Controller", RegexOptions.IgnoreCase)) found.Add(("usb", d.Id, d.Name));
            else if (Regex.IsMatch(d.Name, "Audio", RegexOptions.IgnoreCase) && !Regex.IsMatch(d.Name, "USB", RegexOptions.IgnoreCase))
                found.Add((gpuVens.Contains(Ven(d.Id)) ? "gpu" : "audio", d.Id, d.Name));   // звук видеокарты (HDMI) живёт на ядре видеокарты
        }

        var order = new[] { "usb", "gpu", "net", "audio" };
        var svc = plan.ServiceCores.Select(i => scan.Cores.First(c => c.Index == i)).ToList();
        if (svc.Count == 0) return;
        foreach (var f in found)
        {
            int slot = Array.IndexOf(order, f.Kind);
            var core = svc[slot % svc.Count];
            ulong mask = 0;
            foreach (var lp in core.Lps) mask |= 1UL << lp;
            plan.Targets.Add(new AffTarget { InstanceId = f.Id, Name = f.Name, Kind = f.Kind, Mask = mask, CoreIndex = core.Index });
        }
    }

    /// <summary>Полный план: определение ядер, выбор, раздача устройствам.</summary>
    public static AffinityPlan Prepare(string cpuName, Action<double>? progress = null, bool force = false)
    {
        var scan = Scan(cpuName, progress, force);
        var plan = BuildPlan(scan);
        AssignDevices(plan, scan);
        if (!plan.Skip && plan.Targets.Count == 0) { plan.Skip = true; plan.SkipReason = Loc.L("Не нашлось устройств для привязки.", "No devices to bind were found."); }
        return plan;
    }

    static string Lps(IEnumerable<int> l) => string.Join(", ", l);

    /// <summary>Что куда привязывается: строки для журнала и окна в программе.</summary>
    public static List<string> Report(AffinityPlan plan)
    {
        var o = new List<string>();
        int phys = plan.Cores.Count, thr = plan.Cores.Sum(c => c.Lps.Count);
        o.Add(Loc.L($"Процессор: {plan.Cpu}", $"CPU: {plan.Cpu}") + Loc.L($" · ядер {phys}, потоков {thr}", $" · {phys} cores, {thr} threads"));
        if (plan.Skip) { o.Add(plan.SkipReason); return o; }
        o.Add(plan.Why);
        if (plan.Layout == "hybrid")
        {
            var top = plan.Cores.Max(c => c.Eff);
            o.Add(Loc.L($"Быстрые ядра: {plan.Cores.Count(c => c.Eff == top)}, энергоэффективные: {plan.Cores.Count(c => c.Eff < top)}.", $"Fast cores: {plan.Cores.Count(c => c.Eff == top)}, efficiency cores: {plan.Cores.Count(c => c.Eff < top)}."));
        }
        o.Add(Loc.L("Скорость ядер по замеру (больше значит быстрее): ", "Core speed by measurement (higher is faster): ") + string.Join(", ", plan.Cores.OrderByDescending(c => c.Score).Select(c => $"{c.Index}={c.Score:0}")));
        o.Add(Loc.L($"Игре остаются потоки: {Lps(plan.GameLps)}", $"The game keeps threads: {Lps(plan.GameLps)}"));
        o.Add(Loc.L($"Для устройств: потоки {Lps(plan.ServiceLps)} (ядра {Lps(plan.ServiceCores)})", $"For devices: threads {Lps(plan.ServiceLps)} (cores {Lps(plan.ServiceCores)})"));
        foreach (var t in plan.Targets)
            o.Add($"  {KindName(t.Kind)}: {(string.IsNullOrWhiteSpace(t.Name) ? t.InstanceId : t.Name)} → " + Loc.L($"ядро {t.CoreIndex}", $"core {t.CoreIndex}"));
        return o;
    }

    // ------------------------------------------------------------------ запись в реестр и откат

    sealed class AffState
    {
        public string Time { get; set; } = "";
        public List<RegRecord> Records { get; set; } = new();
        public List<AffTarget> Targets { get; set; } = new();
    }

    static string StatePath => Path.Combine(Paths.DataDir, "affinity.json");

    static AffState? LoadState()
    {
        try { return File.Exists(StatePath) ? JsonSerializer.Deserialize<AffState>(File.ReadAllText(StatePath)) : null; }
        catch { return null; }
    }

    static string PolicyKey(string instanceId) => @"SYSTEM\CurrentControlSet\Enum\" + instanceId + @"\Device Parameters\Interrupt Management\Affinity Policy";

    static RegRecord Capture(RegistryKey key, string sub, string name)
    {
        var rec = new RegRecord { Hive = HKLM, Sub = sub, Name = name };
        if (key.GetValueNames().Contains(name, StringComparer.OrdinalIgnoreCase))
        {
            rec.Existed = true;
            rec.Kind = key.GetValueKind(name).ToString();
            var old = key.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
            rec.Value = old switch
            {
                byte[] b => Convert.ToBase64String(b),
                null => null,
                _ => Convert.ToString(old, System.Globalization.CultureInfo.InvariantCulture)
            };
        }
        return rec;
    }

    /// <summary>Привязана ли политика прерываний (по сохранённому списку устройств).</summary>
    public static bool IsApplied()
    {
        var st = LoadState();
        if (st == null || st.Targets.Count == 0) return false;
        foreach (var t in st.Targets)
        {
            try
            {
                using var k = Registry.LocalMachine.OpenSubKey(PolicyKey(t.InstanceId), false);
                if (k?.GetValue("DevicePolicy") is not int p || p != 4) return false;
            }
            catch { return false; }
        }
        return true;
    }

    public static void Apply(AffinityPlan plan, Logger log)
    {
        if (plan.Skip) throw new InvalidOperationException(plan.SkipReason);
        if (IsApplied()) { log.Dim("  " + Loc.L("привязка уже выполнена", "binding is already in place")); return; }
        var st = new AffState { Time = DateTime.Now.ToString("s"), Targets = plan.Targets };
        foreach (var t in plan.Targets)
        {
            try
            {
                var sub = PolicyKey(t.InstanceId);
                using var key = Registry.LocalMachine.OpenSubKey(sub, true) ?? Registry.LocalMachine.CreateSubKey(sub, true);
                st.Records.Add(Capture(key, sub, "DevicePolicy"));
                st.Records.Add(Capture(key, sub, "AssignmentSetOverride"));
                key.SetValue("DevicePolicy", 4, RegistryValueKind.DWord);
                key.SetValue("AssignmentSetOverride", BitConverter.GetBytes(t.Mask), RegistryValueKind.Binary);
                log.Dim($"  {KindName(t.Kind)}: " + (string.IsNullOrWhiteSpace(t.Name) ? t.InstanceId : t.Name) + Loc.L($" → ядро {t.CoreIndex}", $" → core {t.CoreIndex}"));
            }
            catch (Exception e) { log.Warn("  " + t.InstanceId + ": " + e.Message); }
        }
        File.WriteAllText(StatePath, JsonSerializer.Serialize(st));
        log.Dim("  " + Loc.L("привязка вступит в силу после перезагрузки", "binding takes effect after a restart"));
    }

    public static void Revert(Logger log)
    {
        var st = LoadState();
        if (st == null) { log.Dim("  " + Loc.L("сохранённой привязки нет", "no saved binding")); return; }
        for (int i = st.Records.Count - 1; i >= 0; i--)
        {
            try { RunState.Restore(st.Records[i]); }
            catch (Exception e) { log.Warn("  " + st.Records[i].Name + ": " + e.Message); }
        }
        try { File.Delete(StatePath); } catch { }
        log.Dim("  " + Loc.L("привязка снята, нужна перезагрузка", "binding removed, a restart is needed"));
    }
}
