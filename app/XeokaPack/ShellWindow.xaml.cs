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

    public ShellWindow()
    {
        Loc.Set(_settings.Lang);
        PackVault.CleanStale();
        SoundFx.Enabled = _settings.Sound;
        InitializeComponent();
        _log.Entry += (text, level) => Push(new JsonObject { ["ev"] = "log", ["text"] = text, ["level"] = level.ToString().ToLowerInvariant() });
        Closed += (_, _) => PackVault.Cleanup(_extracted);
        StateChanged += (_, _) => Push(new JsonObject { ["ev"] = "win", ["max"] = WindowState == WindowState.Maximized });
        Loaded += (_, _) => { StartSpinner(); _ = StartAsync(); };
        // запасной выход: если страница не сообщила о готовности, всё равно показываем окно
        var t = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(8) };
        t.Tick += (_, _) => { t.Stop(); Reveal(); };
        t.Start();
    }

    void SetLoadingText(string ru, string en) => Dispatcher.BeginInvoke(() => LoadingStatus.Text = Loc.L(ru, en));

    void StartSpinner()
    {
        var anim = new DoubleAnimation(0, 360, TimeSpan.FromSeconds(1.05)) { RepeatBehavior = RepeatBehavior.Forever };
        SpinnerRotate.BeginAnimation(RotateTransform.AngleProperty, anim);
    }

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
        _revealed = true;
        WindowState = WindowState.Maximized;
        Activate();
        LoadingOverlay.IsHitTestVisible = false;
        var fade = new DoubleAnimation(LoadingOverlay.Opacity, 0, TimeSpan.FromMilliseconds(420))
        { EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseIn } };
        fade.Completed += (_, _) =>
        {
            LoadingOverlay.Visibility = Visibility.Collapsed;
            SpinnerRotate.BeginAnimation(RotateTransform.AngleProperty, null);
        };
        LoadingOverlay.BeginAnimation(OpacityProperty, fade);
    }

    // ------------------------------------------------------------ запуск WebView2
    static string WebDir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "XEOKA-Pack", "web");

    static void ExtractWeb()
    {
        var asm = Assembly.GetExecutingAssembly();
        var dir = WebDir;
        Directory.CreateDirectory(dir);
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
    }

    async Task StartAsync()
    {
        try
        {
            SetLoadingText("Подготовка...", "Preparing...");
            ExtractWeb();
            var data = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "XEOKA-Pack", "webview");
            Directory.CreateDirectory(data);
            SetLoadingText("Инициализация движка...", "Initializing the engine...");
            var env = await CoreWebView2Environment.CreateAsync(null, data, new CoreWebView2EnvironmentOptions { AdditionalBrowserArguments = "--autoplay-policy=no-user-gesture-required" });
            await Web.EnsureCoreWebView2Async(env);
            SetLoadingText("Загрузка интерфейса...", "Loading interface...");
        }
        catch (Exception ex)
        {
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
                    settings = new { theme = _settings.UiTheme, anim = _settings.Anim, sound = _settings.Sound, music = _settings.Music, vol = _settings.Volume, saver = _settings.Saver, saverMin = _settings.SaverMin },
                    quiz = _settings.Quiz,
                    tweaks = Tweaks.All.Select(t => (object)new { id = t.Id, g = GroupOf(t.Id), i = IconOf(t.Id), n = t.Title, d = t.Desc, r = RiskOf(t.Id), on = t.Default, hasCheck = t.Check != null, comp = false, reboot = false })
                        .Concat(Components.All.Where(c => Components.Available(c, null)).Select(c => (object)new { id = "c:" + c.Id, g = "comp", i = c.Icon, n = c.Title, d = c.Desc, r = c.Risk, on = false, hasCheck = true, comp = true, reboot = c.NeedsReboot }))
                        .Concat(new[] { (object)new { id = "c:affinity", g = "cpu", i = "cpu", n = Loc.L("Прерывания устройств по ядрам", "Device interrupts per core"), d = Loc.L("Сильные ядра целиком игре, мышь, клавиатура, видеокарта, сеть и звук на слабых. Ядра определяются замером. Игра и античиты не затрагиваются. Нужна перезагрузка, возвращается тумблером.", "The strong cores belong to the game while mouse, keyboard, GPU, network and audio use the weak ones. Cores are found by measurement. The game and anti-cheats are not touched. A restart is needed, switch it off to undo."), r = "warn", on = false, hasCheck = true, comp = true, reboot = true } }),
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
            case "hw":
            {
                var hw = await GetHw();
                var un = Components.All.Where(c => !Components.Available(c, hw)).Select(c => "c:" + c.Id).ToList();
                if (!Affinity.Eligible(hw)) un.Add("c:affinity");
                return new { hw, summary = hw.Summary(), unavailable = un };
            }
            case "affplan":
            {
                var hw = await GetHw();
                var plan = await Task.Run(() => Affinity.Prepare(hw.CpuName, p => Push(new JsonObject { ["ev"] = "scan", ["p"] = p }), m["force"]?.GetValue<bool>() ?? false));
                return new { lines = Affinity.Report(plan), skip = plan.Skip };
            }
            case "plan":
            {
                var hw = await GetHw();
                var q = m["a"];
                var a = new Answers
                {
                    Usage = q?["usage"]?.GetValue<string>() ?? "comp",
                    Print = q?["print"]?.GetValue<bool>() ?? false,
                    Bluetooth = q?["bluetooth"]?.GetValue<bool>() ?? false,
                    Wifi = q?["wifi"]?.GetValue<bool>() ?? false,
                    Xbox = q?["xbox"]?.GetValue<bool>() ?? false,
                    Widgets = q?["widgets"]?.GetValue<bool>() ?? false,
                    GameBar = q?["gameBar"]?.GetValue<bool>() ?? false,
                    Vbs = q?["vbs"]?.GetValue<string>() ?? "keep",
                };
                return new { items = Planner.Build(hw, a) };
            }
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
                else if (k == "saverMin") _settings.SaverMin = Math.Clamp(m["v"]?.GetValue<int>() ?? 5, 1, 60);
                else if (k == "quiz") _settings.Quiz = m["v"]?.GetValue<string>() ?? "";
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

    HwProfile? _hw;
    readonly SemaphoreSlim _hwLock = new(1, 1);

    /// <summary>Железо определяется один раз за запуск (PowerShell-запрос занимает пару секунд).</summary>
    async Task<HwProfile> GetHw()
    {
        await _hwLock.WaitAsync();
        try { return _hw ??= await Task.Run(HwProfile.Detect); }
        finally { _hwLock.Release(); }
    }

    List<StateRow> StatesNow()
    {
        var ctx = new TweakContext { Log = new Logger(), Pack = _pack, State = new RunState() };
        var rows = Tweaks.All.Select(t =>
        {
            TweakState s;
            try { s = t.Check == null ? TweakState.Unknown : t.Check(ctx); } catch { s = TweakState.Unknown; }
            return new StateRow(t.Id, s.ToString());
        }).ToList();
        foreach (var c in Components.All)
        {
            bool off;
            try { off = Components.IsDisabled(c); } catch { off = false; }
            rows.Add(new StateRow("c:" + c.Id, off ? "Applied" : "NotApplied"));
        }
        bool aff;
        try { aff = Affinity.IsApplied(); } catch { aff = false; }
        rows.Add(new StateRow("c:affinity", aff ? "Applied" : "NotApplied"));
        return rows;
    }

    async Task<object?> ApplyAsync(JsonNode m)
    {
        if (_busy) throw new InvalidOperationException(Loc.L("Уже выполняется операция.", "Another operation is running."));
        if (!Licensed) throw new InvalidOperationException(Loc.L("Нужен ключ активации.", "An activation key is required."));
        if (!await Task.Run(EnsurePack)) throw new InvalidOperationException(PackMessage());
        var ids = (m["ids"] as JsonArray)?.Select(x => x?.GetValue<string>() ?? "").ToHashSet() ?? new HashSet<string>();
        var sel = Tweaks.All.Where(t => ids.Contains(t.Id)).ToList();

        // Компоненты Windows: приводим систему к тому, что выбрано в интерфейсе (отключаем выбранные, возвращаем снятые).
        var compOps = new List<(CompDef? Def, bool Disable)>();
        foreach (var x in (m["comps"] as JsonArray) ?? new JsonArray())
        {
            var cid = (x?["id"]?.GetValue<string>() ?? "").Replace("c:", "");
            bool want = x?["on"]?.GetValue<bool>() ?? false;
            if (cid == "affinity")
            {
                bool nowA = Affinity.IsApplied();
                if (want && !nowA) compOps.Add((null, true));
                else if (!want && nowA) compOps.Add((null, false));
                continue;
            }
            var def = Components.Find(cid);
            if (def == null) continue;
            bool now = Components.IsDisabled(def);
            if (want && !now) compOps.Add((def, true));
            else if (!want && now) compOps.Add((def, false));
        }

        if (sel.Count == 0 && compOps.Count == 0) throw new InvalidOperationException(Loc.L("Ничего не выбрано.", "Nothing selected."));
        _busy = true;
        try
        {
            var before = await Task.Run(() => Snapshot.Take(AppliedCount(), Tweaks.All.Count));
            int ok = 0, fail = 0;
            if (sel.Count > 0)
            {
                var res = await Task.Run(() => Operations.Apply(sel, _log, _pack,
                    p => Push(new JsonObject { ["ev"] = "progress", ["p"] = p }),
                    (n, total, title) => Push(new JsonObject { ["ev"] = "step", ["n"] = n, ["total"] = total, ["title"] = title })));
                ok += res.Ok; fail += res.Fail;
            }
            if (compOps.Count > 0)
            {
                await Task.Run(() =>
                {
                    if (sel.Count == 0) Operations.CreateRestorePoint(_log);
                    int i = 0;
                    foreach (var (def, disable) in compOps)
                    {
                        i++;
                        var title = def?.Title ?? Loc.L("Прерывания устройств по ядрам", "Device interrupts per core");
                        Push(new JsonObject { ["ev"] = "step", ["n"] = i, ["total"] = compOps.Count, ["title"] = title });
                        _log.Head((disable ? "> " + Loc.L("Включаю: ", "Enabling: ") : "> " + Loc.L("Возвращаю: ", "Restoring: ")) + title);
                        try
                        {
                            if (def == null)
                            {
                                if (disable)
                                {
                                    var hwp = GetHw().GetAwaiter().GetResult();
                                    _log.Dim("  " + Loc.L("замеряю скорость ядер, это займёт несколько секунд", "measuring core speed, this takes a few seconds"));
                                    var plan = Affinity.Prepare(hwp.CpuName);
                                    foreach (var line in Affinity.Report(plan)) _log.Dim("  " + line);
                                    if (plan.Skip) _log.Warn("  " + Loc.L("привязка не выполнена", "binding was not applied"));
                                    else Affinity.Apply(plan, _log);
                                }
                                else Affinity.Revert(_log);
                            }
                            else if (disable) Components.Disable(def, _log); else Components.Enable(def, _log);
                            _log.Ok(Loc.L("  готово", "  done")); ok++;
                        }
                        catch (Exception e) { _log.Err(Loc.L("  ошибка: ", "  error: ") + e.Message); fail++; }
                        Push(new JsonObject { ["ev"] = "progress", ["p"] = (double)i / compOps.Count });
                    }
                });
            }
            if (fail == 0) SoundFx.Chime();
            await Task.Delay(1500);
            var after = await Task.Run(() => Snapshot.Take(AppliedCount(), Tweaks.All.Count));
            var cmp = new Cmp(before, after);
            Snapshot.Save(cmp);
            return new { ok, fail, cmp };
        }
        finally { _busy = false; }
    }

    int AppliedCount() => StatesNow().Count(x => x.st == "Applied" && !x.id.StartsWith("c:"));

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
