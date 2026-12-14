using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace XeokaPack.Core;

/// <summary>Что за железо в этом ПК. От этого зависит, какие настройки подбираются автоматически.</summary>
public sealed class HwProfile
{
    public string CpuName { get; set; } = "";
    public string CpuVendor { get; set; } = "Other";   // AMD | Intel | Other
    public int Cores { get; set; }
    public int Threads { get; set; }
    public bool X3D { get; set; }
    /// <summary>Два кристалла (CCD), один из них с 3D V-Cache: 7900X3D, 7950X3D, 9900X3D, 9950X3D и т.п.</summary>
    public bool DualCcdX3D { get; set; }
    public bool Hybrid { get; set; }
    public int PCores { get; set; }
    public int ECores { get; set; }
    public string GpuName { get; set; } = "";
    public string GpuVendor { get; set; } = "Other";   // NVIDIA | AMD | Intel | Other
    public bool Laptop { get; set; }
    public double RamGb { get; set; }
    public bool Ethernet { get; set; }
    public bool WifiAdapter { get; set; }
    public bool BluetoothAdapter { get; set; }
    public int Printers { get; set; }
    public bool VbsOn { get; set; }
    public bool Win11 { get; set; }

    static readonly Regex DualCcd = new(@"(7900|7950|9900|9950)X3D|7945HX3D|9955HX3D", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    static string RegStr(string sub, string name)
    {
        try
        {
            using var b = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var k = b.OpenSubKey(sub);
            return k?.GetValue(name)?.ToString() ?? "";
        }
        catch { return ""; }
    }

    const string Script = @"
$ErrorActionPreference = 'SilentlyContinue'
$c = Get-CimInstance Win32_Processor | Select-Object -First 1
'cpu=' + $c.Name
'cores=' + (Get-CimInstance Win32_Processor | Measure-Object -Property NumberOfCores -Sum).Sum
'threads=' + (Get-CimInstance Win32_Processor | Measure-Object -Property NumberOfLogicalProcessors -Sum).Sum
'gpu=' + ((Get-CimInstance Win32_VideoController | ForEach-Object { $_.Name }) -join '|')
$ct = @((Get-CimInstance Win32_SystemEnclosure).ChassisTypes)
'laptop=' + [int](($ct | Where-Object { @(8,9,10,11,12,14,30,31,32) -contains $_ }).Count -gt 0)
'ram=' + (Get-CimInstance Win32_ComputerSystem).TotalPhysicalMemory
'wifi=' + @(Get-NetAdapter -Physical | Where-Object { $_.PhysicalMediaType -match '802.11|Wireless|Native' }).Count
'bt=' + @(Get-PnpDevice -Class Bluetooth -PresentOnly | Where-Object { $_.InstanceId -match '^(USB|PCI|ACPI)' }).Count
'printers=' + @(Get-Printer | Where-Object { $_.Name -notmatch 'PDF|XPS|OneNote|Fax|Writer' }).Count
'vbs=' + (Get-CimInstance -ClassName Win32_DeviceGuard -Namespace 'root\Microsoft\Windows\DeviceGuard').VirtualizationBasedSecurityStatus
";

    public static HwProfile Detect()
    {
        var p = new HwProfile();
        var kv = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var r = Sys.PowerShell(Script, 60000);
            foreach (var line in r.Output.Split('\n'))
            {
                var i = line.IndexOf('=');
                if (i <= 0) continue;
                kv[line.Substring(0, i).Trim()] = line.Substring(i + 1).Trim();
            }
        }
        catch { }

        string Get(string k) => kv.TryGetValue(k, out var v) ? v : "";
        int Int(string k) => int.TryParse(Get(k), out var n) ? n : 0;

        var cpu = Get("cpu");
        if (cpu == "") cpu = RegStr(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0", "ProcessorNameString");
        p.CpuName = Regex.Replace(cpu, @"\s+", " ").Trim();
        var vendor = RegStr(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0", "VendorIdentifier");
        p.CpuVendor = vendor.Contains("AMD", StringComparison.OrdinalIgnoreCase) ? "AMD"
            : vendor.Contains("Intel", StringComparison.OrdinalIgnoreCase) ? "Intel"
            : p.CpuName.Contains("AMD", StringComparison.OrdinalIgnoreCase) ? "AMD"
            : p.CpuName.Contains("Intel", StringComparison.OrdinalIgnoreCase) ? "Intel" : "Other";

        p.Threads = Int("threads"); if (p.Threads <= 0) p.Threads = Environment.ProcessorCount;
        p.Cores = Int("cores"); if (p.Cores <= 0) p.Cores = p.Threads;

        p.X3D = p.CpuName.Contains("X3D", StringComparison.OrdinalIgnoreCase);
        p.DualCcdX3D = p.X3D && DualCcd.IsMatch(p.CpuName);

        if (p.CpuVendor == "Intel")
        {
            // Гибридные Intel: потоков = 2*P + E, ядер = P + E.
            int pc = p.Threads - p.Cores, ec = 2 * p.Cores - p.Threads;
            if (pc > 0 && ec > 0) { p.Hybrid = true; p.PCores = pc; p.ECores = ec; }
            else if (p.CpuName.Contains("Ultra", StringComparison.OrdinalIgnoreCase) && p.Cores == p.Threads) p.Hybrid = true;
        }

        var gpus = Get("gpu").Split('|', StringSplitOptions.RemoveEmptyEntries).Select(s => s.Trim()).ToList();
        string best = gpus.FirstOrDefault(g => Regex.IsMatch(g, "NVIDIA|GeForce|RTX|GTX", RegexOptions.IgnoreCase))
            ?? gpus.FirstOrDefault(g => Regex.IsMatch(g, "Radeon RX|Radeon Pro|Radeon\\(TM\\) RX", RegexOptions.IgnoreCase))
            ?? gpus.FirstOrDefault(g => !Regex.IsMatch(g, "Basic|Microsoft|Virtual|Remote", RegexOptions.IgnoreCase))
            ?? "";
        p.GpuName = best;
        p.GpuVendor = Regex.IsMatch(best, "NVIDIA|GeForce|RTX|GTX", RegexOptions.IgnoreCase) ? "NVIDIA"
            : Regex.IsMatch(best, "AMD|Radeon", RegexOptions.IgnoreCase) ? "AMD"
            : Regex.IsMatch(best, "Intel|Arc", RegexOptions.IgnoreCase) ? "Intel" : "Other";

        p.Laptop = Int("laptop") == 1;
        if (double.TryParse(Get("ram"), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var ramB)) p.RamGb = Math.Round(ramB / 1073741824.0);
        p.WifiAdapter = Int("wifi") > 0;
        p.BluetoothAdapter = Int("bt") > 0;
        p.Printers = Int("printers");
        p.VbsOn = Int("vbs") == 2;

        try { var ad = NetInfo.Primary(); p.Ethernet = ad != null && ad.Ethernet; } catch { }
        try { p.Win11 = int.TryParse(RegStr(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion", "CurrentBuild"), out var b) && b >= 22000; } catch { }
        return p;
    }

    /// <summary>Короткая строка для интерфейса: «Ryzen 7 7800X3D · GeForce RTX 4070 · 32 GB · ПК».</summary>
    public string Summary()
    {
        var cpu = Regex.Replace(CpuName, @"\((R|TM)\)|\s+\d+-Core Processor|\s+CPU\b|\s+Processor\b|^AMD\s+|^Intel\s+", "", RegexOptions.IgnoreCase).Trim();
        var parts = new List<string> { cpu };
        if (GpuName != "") parts.Add(Regex.Replace(GpuName, @"^NVIDIA\s+", "", RegexOptions.IgnoreCase));
        if (RamGb > 0) parts.Add(RamGb + " GB");
        parts.Add(Laptop ? Loc.L("ноутбук", "laptop") : Loc.L("ПК", "desktop"));
        return string.Join(" · ", parts.Where(s => s != ""));
    }
}
