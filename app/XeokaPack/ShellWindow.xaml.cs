using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using Microsoft.Web.WebView2.Core;
using XeokaPack.Core;

namespace XeokaPack;

/// <summary>Окно-оболочка: рисует интерфейс из встроенного HTML (WebView2), а всю логику держит в Core.</summary>
public partial class ShellWindow : Window
{
    const string Host = "xeoka.app";
    const string TgUrl = "https://t.me/CMEPT0HOCHbIU";

    readonly PackLocator _pack = new();
    readonly Settings _settings = Settings.Load();
    readonly Logger _log = new();
    bool _busy;
    string? _extracted;
    string _packErr = "";
    readonly object _packLock = new();

    const string VaultUrl = "https://github.com/xeoka/xeoka-optimization/releases/download/pack-data/pack.xkp";

    /// <summary>Голый exe без pack.xkp: докачивает зашифрованный пак из релиза (без лицензии он бесполезен).</summary>
    void TryDownloadVault()
    {
        try
        {
            var dest = System.IO.Path.Combine(Paths.DataDir, "pack.xkp");
            var tmp = dest + ".part";
            using var http = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromMinutes(10) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("xeoka-tech");
            using (var r = http.GetAsync(VaultUrl, System.Net.Http.HttpCompletionOption.ResponseHeadersRead).GetAwaiter().GetResult())
            {
                r.EnsureSuccessStatusCode();
                using var fs = System.IO.File.Create(tmp);
                r.Content.CopyToAsync(fs).GetAwaiter().GetResult();
            }
            System.IO.File.Move(tmp, dest, true);
            _pack.SetVault(dest);
        }
        catch { }
    }

    Task? _staleExcl;
    volatile bool _promptOpen; // пока открыт вопрос про исключение, заставку не убираем: иначе окно с вопросом закроется вместе с ней

    /// <summary>Перед распаковкой пака (один раз спрашивает согласие) добавляет временное исключение Защитника для папки распаковки.</summary>
    void PrepareExclusion()
    {
        try
        {
            _staleExcl?.Wait(15000);
            if (_settings.ExclMode == "no" || DefenderExclusion.Active) return;
            if (!DefenderExclusion.Available) return;
            if (_settings.ExclMode == "ask")
            {
                _promptOpen = true;
                var yes = Dispatcher.Invoke(() =>
                {
                    Window owner = _splash != null && _splash.IsVisible ? _splash : this;
                    return MessageBox.Show(owner,
                        Loc.L("Защитник Windows может удалять или блокировать файлы инструментов из пака (например, переключатель Defender и блокировщик обновлений), и тогда они «не находятся» или не запускаются.\n\nДобавить в исключения Защитника только временную папку программы?\n" + PackVault.TmpBasePath + "\n\nИсключение снимается при закрытии программы. Включить или выключить его можно в Настройках.",
                              "Windows Defender can delete or block tool files from the pack (for example the Defender switch and the update blocker), and then they are \"not found\" or fail to start.\n\nAdd only the program's temporary folder to the Defender exclusions?\n" + PackVault.TmpBasePath + "\n\nThe exclusion is removed when the program closes. You can turn it on or off in Settings."),
                        "xeoka tech", MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes;
                });
                _promptOpen = false;
                _settings.ExclMode = yes ? "yes" : "no";
                _settings.Save();
                Push(new JsonObject { ["ev"] = "excl", ["v"] = yes });
                if (!yes) return;
            }
            if (DefenderExclusion.Add(PackVault.TmpBasePath) && DefenderExclusion.Active) { _settings.ExclAdded = true; _settings.Save(); }
        }
        catch { _promptOpen = false; }
    }

    void DropExclusion()
    {
        try
        {
            DefenderExclusion.Remove(PackVault.TmpBasePath);
            if (_settings.ExclAdded) { _settings.ExclAdded = false; _settings.Save(); }
        }
        catch { }
    }

    /// <summary>Готовит пак к работе: обычная папка или расшифровка pack.xkp ключом из лицензии.</summary>
    bool EnsurePack()
    {
        lock (_packLock)
        {
            if (_pack.IsPack) return true;
            if (_pack.VaultPath == null) TryDownloadVault();
            if (_pack.VaultPath == null) { _packErr = "nopack"; return false; }
            var key = License.PackKey();
            if (key == null) { _packErr = "nokey"; return false; }
            PrepareExclusion();
            try
            {
                PackVault.Cleanup(_extracted);
                _extracted = PackVault.Extract(_pack.VaultPath, key);
                _pack.UseExtracted(_extracted);
                _packErr = "";
                return true;
            }
            catch { _packErr = "badvault"; return false; }
        }
    }

    string PackMessage() => _packErr switch
    {
        "nokey" => Loc.L("Ваш ключ выдан в старом формате и не открывает пак. Напишите автору в Telegram: вам выдадут новый ключ.", "Your key uses the old format and cannot open the pack. Message the author on Telegram for a new key."),
        "badvault" => Loc.L("Файл пака повреждён или не подходит к вашему ключу. Скачайте архив заново.", "The pack file is damaged or does not match your key. Download the archive again."),
        _ => Loc.L("Пак не найден: положите программу рядом с файлом pack.xkp или укажите его в настройках.", "Pack not found: put the program next to pack.xkp or pick the file in Settings."),
    };

    [DllImport("user32.dll")] static extern bool ReleaseCapture();
    [DllImport("user32.dll")] static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

    // При повторном запуске WebView2 переиспользует уже готовое окружение и кэш (LocalAppData\XEOKA-Pack\webview),
    // поэтому страница может сообщить "ready" почти мгновенно — экран загрузки мелькнёт и пропадёт, как будто
    // его не было вовсе. Поэтому держим его видимым минимум MinSplash, даже если всё готово раньше.
    static readonly TimeSpan MinSplash = TimeSpan.FromMilliseconds(900);
    readonly DateTime _loadStart = DateTime.UtcNow;

    SplashWindow? _splash;

    public ShellWindow()
    {
        Loc.Set(_settings.Lang);
        // Заставка — отдельное окно поверх главного: WPF-элементы внутри окна с WebView2 всегда рисуются под ним
        // и закрыть недогруженную страницу не могут.
        try { _splash = new SplashWindow(); _splash.Show(); } catch { _splash = null; }
        PackVault.CleanStale();
        SoundFx.Enabled = _settings.Sound;
        // Прошлый запуск закрылся аварийно и не снял исключение Защитника — снимаем его сейчас.
        if (_settings.ExclAdded)
        {
            _settings.ExclAdded = false; _settings.Save();
            _staleExcl = Task.Run(() => DefenderExclusion.Remove(PackVault.TmpBasePath, true));
        }
        InitializeComponent();
        _log.Entry += (text, level) => Push(new JsonObject { ["ev"] = "log", ["text"] = text, ["level"] = level.ToString().ToLowerInvariant() });
        Closed += (_, _) => { PackVault.Cleanup(_extracted); DropExclusion(); try { _splash?.Close(); } catch { } };
        StateChanged += (_, _) => Push(new JsonObject { ["ev"] = "win", ["max"] = WindowState == WindowState.Maximized });
        Loaded += (_, _) => { _ = StartAsync(); };
        // запасной выход: если страница не сообщила о готовности, всё равно убираем заставку
        var t = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(30) };
        t.Tick += (_, _) => { t.Stop(); Reveal(); };
        t.Start();
    }

    void Step(double percent, string ru, string en) => _splash?.Set(percent, Loc.L(ru, en));

    bool _revealed;

    /// <summary>То же самое, что Reveal(), но сперва ждёт, если страница сообщила "ready" слишком быстро
    /// (например, при тёплом повторном запуске) — чтобы экран загрузки не мелькал незаметно для глаза.</summary>
    async void RevealWhenReady()
    {
        var wait = MinSplash - (DateTime.UtcNow - _loadStart);
        if (wait > TimeSpan.Zero) await Task.Delay(wait);
        Reveal();
    }

    /// <summary>Вызывается, когда страница внутри WebView2 полностью прогрузилась (шрифты, данные, DOM)
    /// и сама сообщила об этом командой "ready" — либо по тайм-ауту, если что-то пошло не так.
    /// Плавно убирает экран загрузки и разворачивает окно на весь экран.</summary>
    void Reveal()
    {
        if (_revealed) return;
        if (_promptOpen) { _ = Task.Delay(250).ContinueWith(_ => Dispatcher.BeginInvoke(() => Reveal())); return; }
        _revealed = true;
        Activate();
        _splash?.Dismiss();
    }

    // ------------------------------------------------------------ запуск WebView2
    static string WebDir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "XEOKA-Pack", "web");

    static void ExtractWeb()
    {
        var asm = Assembly.GetExecutingAssembly();
        var dir = WebDir;
        Directory.CreateDirectory(dir);
        // Та же сборка уже распакована: не пишем 5 МБ на диск при каждом запуске.
        var stampFile = Path.Combine(dir, ".stamp");
        var stamp = asm.ManifestModule.ModuleVersionId.ToString();
        try { if (File.Exists(stampFile) && File.ReadAllText(stampFile) == stamp && File.Exists(Path.Combine(dir, "index.html"))) return; } catch { }
        foreach (var name in asm.GetManifestResourceNames())
        {
            const string prefix = "web/";
            if (!name.StartsWith(prefix, StringComparison.Ordinal)) continue;
            var rel = name.Substring(prefix.Length).Replace('\\', '/');
            var target = Path.Combine(dir, rel.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            using var s = asm.GetManifestResourceStream(name)!;
            using var f = File.Create(target);
            s.CopyTo(f);
        }
        try { File.WriteAllText(stampFile, stamp); } catch { }
    }

    async Task StartAsync()
    {
        try
        {
            Step(6, "Подготовка файлов", "Preparing files");
            await Task.Run(ExtractWeb);
            var data = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "XEOKA-Pack", "webview");
            Directory.CreateDirectory(data);
            Step(18, "Запуск движка интерфейса", "Starting the UI engine");
            var env = await CoreWebView2Environment.CreateAsync(null, data, new CoreWebView2EnvironmentOptions { AdditionalBrowserArguments = "--autoplay-policy=no-user-gesture-required --disable-features=CalculateNativeWinOcclusion" });
            await Web.EnsureCoreWebView2Async(env);
            Step(30, "Проверка ключа", "Checking the key");
        }
        catch (Exception ex)
        {
            try { _splash?.Close(); } catch { }
            MessageBox.Show("Не удалось запустить интерфейс: нужен Microsoft Edge WebView2 Runtime (в Windows 11 он есть по умолчанию).\n\nУстановить: https://go.microsoft.com/fwlink/p/?LinkId=2124703\n\n" + ex.Message,
                "xeoka tech", MessageBoxButton.OK, MessageBoxImage.Error);
            Application.Current.Shutdown();
            return;
        }

        var c = Web.CoreWebView2;
        c.Settings.AreDevToolsEnabled = false;
        c.Settings.AreDefaultContextMenusEnabled = false;
        c.Settings.IsStatusBarEnabled = false;
        c.Settings.IsZoomControlEnabled = false;
        c.Settings.IsPinchZoomEnabled = false;
        c.Settings.IsSwipeNavigationEnabled = false;
        c.Settings.AreBrowserAcceleratorKeysEnabled = false;
        c.Settings.AreDefaultScriptDialogsEnabled = false;
        c.SetVirtualHostNameToFolderMapping(Host, WebDir, CoreWebView2HostResourceAccessKind.Deny);
        c.NavigationStarting += (_, e) => { if (!e.Uri.StartsWith("https://" + Host + "/", StringComparison.OrdinalIgnoreCase)) e.Cancel = true; };
        c.NewWindowRequested += (_, e) => e.Handled = true;
        c.WebMessageReceived += OnMessage;
        c.Navigate("https://" + Host + "/index.html");
    }

    // ------------------------------------------------------------ обмен сообщениями
    static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    void Push(JsonObject o)
    {
        try
        {
            var txt = o.ToJsonString();
            Dispatcher.BeginInvoke(() => { try { Web.CoreWebView2?.PostWebMessageAsJson(txt); } catch { } });
        }
        catch { }
    }

    void Reply(int id, object? data = null, string? error = null)
    {
        var o = new JsonObject { ["id"] = id, ["ok"] = error == null };
        if (error != null) o["error"] = error;
        else if (data != null) o["data"] = JsonSerializer.SerializeToNode(data, Json);
        Push(o);
    }

    async void OnMessage(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        JsonNode? msg;
        try { msg = JsonNode.Parse(e.WebMessageAsJson); } catch { return; }
        if (msg == null) return;
        int id = msg["id"]?.GetValue<int>() ?? 0;
        string cmd = msg["cmd"]?.GetValue<string>() ?? "";
        try
        {
            var data = await Handle(cmd, msg);
            if (id != 0) Reply(id, data);
        }
        catch (Exception ex)
        {
            _log.Err(ex.Message);
            if (id != 0) Reply(id, error: ex.Message);
        }
    }

    bool Licensed => License.Check().Valid;

    static string S(JsonNode m, string k) => m[k]?.GetValue<string>() ?? "";

    async Task<object?> Handle(string cmd, JsonNode m)
    {
        switch (cmd)
        {
            case "init":
            {
                await Revocation.RefreshAsync();
                var lic = License.Check();
                _ = Task.Run(() => { _pack.AutoDetect(); if (lic.Valid) EnsurePack(); Push(PackEvent()); });
                return new
                {
                    lang = Loc.En ? "en" : "ru",
                    langSetting = _settings.Lang,
                    version = Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "",
                    licensed = lic.Valid,
                    licNote = lic.Note,
                    licReason = lic.Reason,
                    licExpires = lic.Expires?.ToString("dd.MM.yyyy"),
                    hwid = License.HardwareId(),
                    tg = TgUrl,
                    pack = new { found = _pack.IsPack, root = _pack.VaultPath ?? _pack.Root, error = _pack.IsPack ? null : (string.IsNullOrEmpty(_packErr) ? null : PackMessage()) },
                    settings = new { theme = _settings.UiTheme, anim = _settings.Anim, sound = _settings.Sound, music = _settings.Music, vol = _settings.Volume, saver = _settings.Saver, saverMin = _settings.SaverMin, excl = _settings.ExclMode == "yes" },
                    tweaks = Tweaks.All.Select(t => new { id = t.Id, g = GroupOf(t.Id), i = IconOf(t.Id), n = t.Title, d = t.Desc, r = RiskOf(t.Id), on = t.Default, hasCheck = t.Check != null }),
                    tools = ToolDefs.All.Select((t, i) => new { idx = i, g = ToolGroup(t), t = t.Title, d = t.Desc, r = ToolRisk(t), confirm = ToolConfirm(t) }),
                };
            }
            case "specs":
            {
                var (cards, line) = await Task.Run(() => Specs.Collect(_pack));
                return new { cards, line };
            }
            case "states":
                return await Task.Run(StatesNow);
            case "activate":
            {
                if (License.Activate(S(m, "key"), out var err)) { SoundFx.Chime(); _ = Task.Run(() => { EnsurePack(); Push(PackEvent()); }); return new { ok = true }; }
                return new { ok = false, error = err };
            }
            case "apply":
                return await ApplyAsync(m);
            case "revert":
                return await RevertAsync();
            case "tool":
                return await ToolAsync(m["idx"]?.GetValue<int>() ?? -1);
            case "cmp":
                return Snapshot.Load();
            case "measure":
            {
                var saved = Snapshot.Load();
                if (saved == null) throw new InvalidOperationException(Loc.L("Сначала примените оптимизацию: замеру не с чем сравнивать.", "Apply the optimization first: there is nothing to compare with."));
                var now = await Task.Run(() => Snapshot.Take(AppliedCount(), Tweaks.All.Count));
                var cmp = new Cmp(saved.Before, now);
                Snapshot.Save(cmp);
                return cmp;
            }
            case "progress":
                _splash?.Set(35 + (m["p"]?.GetValue<double>() ?? 0) * 0.65, S(m, "text")); return null;
            case "ready":
                RevealWhenReady(); return null;
            case "openTg":
                Sys.OpenUrl(TgUrl); return null;
            case "openFolder":
                if (S(m, "what") == "logs") Sys.OpenFolder(Paths.DataDir); else Sys.OpenFolder(_pack.VaultPath != null ? (Path.GetDirectoryName(_pack.VaultPath) ?? _pack.Root) : _pack.Root);
                return null;
            case "pickPack":
            {
                var dlg = new Microsoft.Win32.OpenFileDialog { Title = Loc.L("Выберите файл пака (pack.xkp)", "Pick the pack file (pack.xkp)"), Filter = "pack.xkp|*.xkp|*.*|*.*" };
                if (dlg.ShowDialog(this) != true) return new { picked = false };
                if (!dlg.FileName.EndsWith(".xkp", StringComparison.OrdinalIgnoreCase)) return new { picked = true, ok = false };
                _pack.SetVault(dlg.FileName);
                await Task.Run(EnsurePack);
                Push(PackEvent());
                return new { picked = true, ok = true, root = dlg.FileName };
            }
            case "support":
            {
                await Task.Run(EnsurePack);
                var sum = await Task.Run(() => SysInfo.Collect(_pack));
                var st = await Task.Run(StatesNow);
                var rows = Tweaks.All.Select(t => (t.Title, st.FirstOrDefault(x => x.id == t.Id)?.st ?? "Unknown")).ToList();
                var path = await Task.Run(() => Support.Build(_pack, sum, rows, _settings));
                try { Process.Start("explorer.exe", "/select,\"" + path + "\""); } catch { }
                return new { path };
            }
            case "set":
            {
                var k = S(m, "k");
                if (k == "theme") _settings.UiTheme = S(m, "v");
                else if (k == "anim") _settings.Anim = m["v"]?.GetValue<bool>() ?? true;
                else if (k == "music") _settings.Music = m["v"]?.GetValue<bool>() ?? false;
                else if (k == "vol") _settings.Volume = Math.Clamp(m["v"]?.GetValue<int>() ?? 40, 0, 100);
                else if (k == "saver") _settings.Saver = m["v"]?.GetValue<bool>() ?? true;
                else if (k == "excl")
                {
                    var on = m["v"]?.GetValue<bool>() ?? false;
                    _settings.ExclMode = on ? "yes" : "no";
                    _settings.Save();
                    _ = Task.Run(() => { if (on) PrepareExclusion(); else DropExclusion(); });
                }
                else if (k == "saverMin") _settings.SaverMin = Math.Clamp(m["v"]?.GetValue<int>() ?? 5, 1, 60);
                else if (k == "lang") { _settings.Lang = S(m, "v"); Loc.Set(_settings.Lang); }
                else if (k == "sound") { _settings.Sound = m["v"]?.GetValue<bool>() ?? true; SoundFx.Enabled = _settings.Sound; }
                _settings.Save();
                return null;
            }
            case "sfx":
            {
                var n = S(m, "name");
                if (n == "chime") SoundFx.Chime(); else if (n == "deep") SoundFx.Deep(); else SoundFx.Tap();
                return null;
            }
            case "reboot":
                try { Process.Start(new ProcessStartInfo("shutdown.exe", "/r /t 5 /c \"xeoka tech\"") { CreateNoWindow = true, UseShellExecute = false }); } catch { }
                return null;
            case "win":
                WindowOp(S(m, "op"));
                return null;
        }
        return null;
    }

    // "found" означает, что пак реально расшифрован и готов к работе (_pack.IsPack), а не просто что
    // где-то нашёлся файл pack.xkp — раньше проверялось по HasPack (= IsPack || VaultPath != null),
    // из-за чего статус показывал "найден", даже если расшифровать его не удалось (например, старый
    // формат ключа без встроенного ключа пака) — и реальная ошибка всплывала только при попытке
    // применить твик или запустить инструмент ("файл не найден").
    JsonObject PackEvent() => new()
    {
        ["ev"] = "pack",
        ["found"] = _pack.IsPack,
        ["root"] = _pack.VaultPath ?? _pack.Root,
        ["error"] = _pack.IsPack ? null : (string.IsNullOrEmpty(_packErr) ? null : PackMessage()),
    };

    // ------------------------------------------------------------ окно
    void WindowOp(string op)
    {
        var h = new WindowInteropHelper(this).Handle;
        switch (op)
        {
            case "min": WindowState = WindowState.Minimized; break;
            case "max": WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized; break;
            case "close": Close(); break;
            case "drag": NcDrag(h, 2); break;
            case "l": NcDrag(h, 10); break;
            case "r": NcDrag(h, 11); break;
            case "t": NcDrag(h, 12); break;
            case "tl": NcDrag(h, 13); break;
            case "tr": NcDrag(h, 14); break;
            case "b": NcDrag(h, 15); break;
            case "bl": NcDrag(h, 16); break;
            case "br": NcDrag(h, 17); break;
        }
    }

    static void NcDrag(IntPtr h, int hit)
    {
        ReleaseCapture();
        SendMessage(h, 0x00A1, (IntPtr)hit, IntPtr.Zero);
    }

    // ------------------------------------------------------------ твики
    static string GroupOf(string id) => id switch
    {
        "power" or "devpow" => "power",
        "prio" or "timer" or "mmcss" => "cpu",
        "net" => "net",
        _ => "game",
    };
    static string IconOf(string id) => id switch
    {
        "power" => "power", "devpow" => "plug", "prio" => "cpu", "timer" => "timer", "mmcss" => "layers",
        "net" => "net", _ => "gamepad",
    };
    static string RiskOf(string id) => id == "devpow" ? "warn" : "ok";

    record StateRow(string id, string st);

    List<StateRow> StatesNow()
    {
        var ctx = new TweakContext { Log = new Logger(), Pack = _pack, State = new RunState() };
        return Tweaks.All.Select(t =>
        {
            TweakState s;
            try { s = t.Check == null ? TweakState.Unknown : t.Check(ctx); } catch { s = TweakState.Unknown; }
            return new StateRow(t.Id, s.ToString());
        }).ToList();
    }

    async Task<object?> ApplyAsync(JsonNode m)
    {
        if (_busy) throw new InvalidOperationException(Loc.L("Уже выполняется операция.", "Another operation is running."));
        if (!Licensed) throw new InvalidOperationException(Loc.L("Нужен ключ активации.", "An activation key is required."));
        if (!await Task.Run(EnsurePack)) throw new InvalidOperationException(PackMessage());
        var ids = (m["ids"] as JsonArray)?.Select(x => x?.GetValue<string>() ?? "").ToHashSet() ?? new HashSet<string>();
        var sel = Tweaks.All.Where(t => ids.Contains(t.Id)).ToList();
        if (sel.Count == 0) throw new InvalidOperationException(Loc.L("Ничего не выбрано.", "Nothing selected."));
        _busy = true;
        try
        {
            var before = await Task.Run(() => Snapshot.Take(AppliedCount(), Tweaks.All.Count));
            var res = await Task.Run(() => Operations.Apply(sel, _log, _pack,
                p => Push(new JsonObject { ["ev"] = "progress", ["p"] = p }),
                (n, total, title) => Push(new JsonObject { ["ev"] = "step", ["n"] = n, ["total"] = total, ["title"] = title })));
            if (res.Fail == 0) SoundFx.Chime();
            await Task.Delay(1500);
            var after = await Task.Run(() => Snapshot.Take(AppliedCount(), Tweaks.All.Count));
            var cmp = new Cmp(before, after);
            Snapshot.Save(cmp);
            return new { ok = res.Ok, fail = res.Fail, cmp };
        }
        finally { _busy = false; }
    }

    int AppliedCount() => StatesNow().Count(x => x.st == "Applied");

    async Task<object?> RevertAsync()
    {
        if (_busy) throw new InvalidOperationException(Loc.L("Уже выполняется операция.", "Another operation is running."));
        if (!Licensed) throw new InvalidOperationException(Loc.L("Нужен ключ активации.", "An activation key is required."));
        _busy = true;
        try { await Task.Run(() => Operations.Revert(_log)); return new { ok = 1, fail = 0 }; }
        finally { _busy = false; }
    }

    // ------------------------------------------------------------ инструменты
    static string ToolGroup(ToolDef t)
    {
        if (t.Kind == ToolKind.BiosConfig || t.TitleRu.StartsWith("BIOS", StringComparison.Ordinal)) return "bios";
        if (t.Kind == ToolKind.Nvidia || System.Text.RegularExpressions.Regex.IsMatch(t.TitleRu, "DDU|NVCleanstall|CRU|драйвера сети|NVIDIA")) return "drv";
        return "sys";
    }
    static string ToolRisk(ToolDef t) =>
        t.Kind == ToolKind.Services ? "bad" : t.Risk ? "warn" : t.Kind is ToolKind.ActivateWindows or ToolKind.RemoveEdge ? "warn" : "ok";

    static string? ToolConfirm(ToolDef t) => Loc.En ? ToolConfirmEn(t) : ToolConfirmRu(t);

    static string? ToolConfirmEn(ToolDef t) => t.Kind switch
    {
        ToolKind.Services => "These services will be disabled: DPS, Themes, Spooler (printing), WSearch (search), LanmanWorkstation and Netlogon (network folders, domain), SessionEnv (remote desktop), edgeupdate, GameInputSvc and others.\n\nDisabling Themes can break the look of Windows, and without Spooler there is no printing. The revert button cannot undo this.",
        ToolKind.ActivateWindows => "This downloads and runs a third-party Windows activation script from get.activated.win (Microsoft Activation Scripts). It is not our code and we cannot be responsible for it. It runs in a hidden PowerShell window.",
        ToolKind.RemoveEdge => "Edge will be fully removed: its own hidden uninstaller, plus cleanup of shortcuts, leftover registry keys and the app folder. Auto-update is disabled. Every user's Edge profile data on this PC (history, cache, saved passwords, bookmarks) will be erased and this cannot be undone. Until you install another browser, some links and PDFs may not open right away. WebView2 (needed by other programs, including this one) is left untouched.",
        _ => null,
    };

    static string? ToolConfirmRu(ToolDef t) => t.Kind switch
    {
        ToolKind.Services => "Будут отключены службы: DPS, Themes, Spooler (печать), WSearch (поиск), LanmanWorkstation и Netlogon (сетевые папки, домен), SessionEnv (удалённый рабочий стол), edgeupdate, GameInputSvc и другие.\n\nОтключение Themes может испортить внешний вид Windows, без Spooler не будет печати. Откат кнопкой отката не поддерживается.",
        ToolKind.ActivateWindows => "Скачивается и запускается сторонний скрипт активации Windows с get.activated.win (Microsoft Activation Scripts). Это не наш код — мы не можем за него отвечать. Запускается со скрытым окном PowerShell.",
        ToolKind.RemoveEdge => "Edge будет полностью удалён: его же скрытый деинсталлятор, плюс зачистка ярлыков, остаточных ключей реестра и папки приложения. Автообновление отключится. Также будут стёрты профили Edge всех пользователей на этом ПК — история, кэш, сохранённые пароли и закладки, это необратимо. Пока не поставите другой браузер, часть ссылок и PDF может открываться не сразу. WebView2 (нужен другим программам, в том числе этой) не трогаем.",
        _ => null,
    };

    async Task<object?> ToolAsync(int idx)
    {
        if (!Licensed) throw new InvalidOperationException(Loc.L("Нужен ключ активации.", "An activation key is required."));
        if (idx < 0 || idx >= ToolDefs.All.Count) throw new InvalidOperationException(Loc.L("Нет такого инструмента.", "No such tool."));
        var def = ToolDefs.All[idx];
        if (!await Task.Run(EnsurePack)) throw new InvalidOperationException(PackMessage());
        if (ToolLauncher.Resolve(_pack, def) == null) return new { found = false, file = def.File };
        await Task.Run(() => ToolLauncher.Launch(_pack, def));
        return new { found = true };
    }
}
