using System.Diagnostics;

namespace XeokaPack.Core;

/// <summary>Временное исключение Защитника Windows для папки, куда распаковывается пак.
/// Без него Защитник может удалять или блокировать файлы чужих инструментов из пака (переключатель Defender,
/// блокировщик обновлений и др.), и программа потом пишет «файл не найден». Исключение добавляется только для
/// одной папки, только с согласия пользователя и снимается при закрытии программы.</summary>
public static class DefenderExclusion
{
    /// <summary>true, если исключение добавили мы (значит, мы же его и снимаем).</summary>
    public static bool Active { get; private set; }

    static bool? _available;

    static (int Code, string Out) Ps(string script, int timeoutMs = 20000)
    {
        try
        {
            var psi = new ProcessStartInfo("powershell.exe")
            {
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true,
                WindowStyle = ProcessWindowStyle.Hidden,
            };
            psi.ArgumentList.Add("-NoProfile");
            psi.ArgumentList.Add("-NonInteractive");
            psi.ArgumentList.Add("-ExecutionPolicy");
            psi.ArgumentList.Add("Bypass");
            psi.ArgumentList.Add("-Command");
            psi.ArgumentList.Add(script);
            using var p = Process.Start(psi)!;
            var o = p.StandardOutput.ReadToEndAsync();
            _ = p.StandardError.ReadToEndAsync();
            if (!p.WaitForExit(timeoutMs)) { try { p.Kill(true); } catch { } return (-1, ""); }
            return (p.ExitCode, o.GetAwaiter().GetResult().Trim());
        }
        catch { return (-1, ""); }
    }

    static string Q(string path) => "'" + path.Replace("'", "''") + "'";

    /// <summary>Защитник Windows запущен (иначе исключение ни к чему: он выключен или стоит другой антивирус).</summary>
    public static bool Available
    {
        get
        {
            _available ??= Ps("$s = Get-Service WinDefend -ErrorAction SilentlyContinue; if ($s -and $s.Status -eq 'Running' -and (Get-Command Add-MpPreference -ErrorAction SilentlyContinue)) { 'yes' }").Out == "yes";
            return _available.Value;
        }
    }

    public static bool Has(string path) => Ps($"if ((Get-MpPreference).ExclusionPath -contains {Q(path)}) {{ 'yes' }}").Out == "yes";

    public static bool Add(string path)
    {
        if (Has(path)) { Active = false; return true; } // уже было до нас: не трогаем и не снимаем
        Ps("Add-MpPreference -ExclusionPath " + Q(path));
        if (Has(path)) { Active = true; return true; }
        return false;
    }

    /// <summary>Снимает исключение, если его добавили мы. force: убрать остаток после аварийного закрытия.</summary>
    public static void Remove(string path, bool force = false)
    {
        if (!Active && !force) return;
        Ps("Remove-MpPreference -ExclusionPath " + Q(path));
        Active = false;
    }
}
