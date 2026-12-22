using System.IO.Compression;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using CoreGraphics;
using Foundation;
using Microsoft.Xna.Framework;
using SharpCompress.Archives;
using SharpCompress.Common;
using StardewMobile.AndroidShim;
using UIKit;
using UniformTypeIdentifiers;

namespace StardewMobileHost.iOS;

[Register("AppDelegate")]
public class Program : UIApplicationDelegate
{
    internal const string HostVersion = "0.8.0";
    internal const string BundledSmapiVersion = "4.5.2-ios.6";
    internal const string AutoLaunchPrefKey = "smapi_pref_autolaunch_v6";

    public override UIWindow? Window { get; set; }
    private static Game? _runningGame;
    private bool _isJit;

    public static void Main(string[] args)
    {
        UIApplication.Main(args, null, typeof(Program));
    }

    public override bool FinishedLaunching(UIApplication application, NSDictionary? launchOptions)
    {
        HostLogger.Init();
        var (jit, flags, rc) = JitProbe.Detect();
        _isJit = jit;
        HostLogger.Log($"Device   : {UIDevice.CurrentDevice.Model} / iOS {UIDevice.CurrentDevice.SystemVersion}");
        HostLogger.Log($"Runtime  : {RuntimeInformation.FrameworkDescription} ({RuntimeInformation.ProcessArchitecture})");
        HostLogger.Log($"JIT Mode : {(jit ? "ARM64 JIT (CS_DEBUGGED=1)" : "0% JIT (Mono Interpreter)")} [rc={rc}, flags=0x{flags:X8}]");
        HarmonyNativeBridge.InitializeAndSelfTest();
        EnsureBundledSmapiInstalled();

        Window = new UIWindow(UIScreen.MainScreen.Bounds);

        bool readyForAutoLaunch = IsGameReady(out bool hasSmapi, out _) && hasSmapi && GetAutoLaunchEnabled();
        if (readyForAutoLaunch)
        {
            Window.RootViewController = new AutoLaunchSplashViewController(
                onAutoLaunch: onError => LaunchNativeMobileGame(useSmapi: true, onError),
                onOpenSettings: initialError => TransitionToHub(initialError));
        }
        else
        {
            Window.RootViewController = CreateHubNavigationController();
        }

        Window.MakeKeyAndVisible();
        return true;
    }

    internal static void EnsureBundledSmapiInstalled()
    {
        try
        {
            string gameDataDir = Path.Combine(HostLogger.DocumentsDir, "GameData");
            string smapiDll = Path.Combine(gameDataDir, "StardewModdingAPI.dll");
            string markerPath = Path.Combine(gameDataDir, "smapi-internal", ".smapi-bundle-version");

            if (File.Exists(smapiDll) && File.Exists(markerPath) &&
                string.Equals(File.ReadAllText(markerPath).Trim(), BundledSmapiVersion, StringComparison.Ordinal))
            {
                return;
            }

            string? bundleZip = NSBundle.MainBundle.PathForResource("SMAPI-iOS", "zip")
                ?? NSBundle.MainBundle.PathForResource("Resources/SMAPI-iOS", "zip");
            if (string.IsNullOrEmpty(bundleZip) || !File.Exists(bundleZip))
            {
                HostLogger.Log("[SMAPI] Bundled SMAPI-iOS.zip resource not found in app bundle.");
                return;
            }

            Directory.CreateDirectory(gameDataDir);
            using (var archive = ZipFile.OpenRead(bundleZip))
            {
                foreach (var entry in archive.Entries)
                {
                    string norm = entry.FullName.Replace('\\', '/').TrimStart('/');
                    if (string.IsNullOrEmpty(norm) || norm.EndsWith('/')) continue;
                    string destPath = Path.Combine(gameDataDir, norm);
                    Directory.CreateDirectory(Path.GetDirectoryName(destPath)!);
                    entry.ExtractToFile(destPath, overwrite: true);
                }
            }

            Directory.CreateDirectory(Path.GetDirectoryName(markerPath)!);
            File.WriteAllText(markerPath, BundledSmapiVersion);

            // Clear SMAPI rewrite-cache on SMAPI upgrade so previously skipped mods (e.g. SVE) are cleanly rewritten
            string rewriteCacheDir = Path.Combine(HostLogger.DocumentsDir, ".smapi", "rewrite-cache");
            if (Directory.Exists(rewriteCacheDir))
            {
                try { Directory.Delete(rewriteCacheDir, recursive: true); } catch { }
            }

            HostLogger.Log($"[SMAPI] Auto-installed bundled SMAPI {BundledSmapiVersion} into Documents/GameData/.");
        }
        catch (Exception ex)
        {
            HostLogger.Log($"[SMAPI] EnsureBundledSmapiInstalled error: {ex.Message}");
        }
    }

    internal static bool GetAutoLaunchEnabled()
    {
        var ud = NSUserDefaults.StandardUserDefaults;
        if (ud.ValueForKey(new NSString(AutoLaunchPrefKey)) == null)
            return true; // Default ON after initial setup
        return ud.BoolForKey(AutoLaunchPrefKey);
    }

    internal static void SetAutoLaunchEnabled(bool enabled)
    {
        var ud = NSUserDefaults.StandardUserDefaults;
        ud.SetBool(enabled, AutoLaunchPrefKey);
        ud.Synchronize();
    }

    internal static bool IsGameReady(out bool hasSmapi, out int xnbCount)
    {
        string gameDataDir = Path.Combine(HostLogger.DocumentsDir, "GameData");
        string contentDir = Path.Combine(gameDataDir, "Content");
        string gameDll = Path.Combine(gameDataDir, "StardewValley.Mobile.iOS.dll");
        string smapiDll = Path.Combine(gameDataDir, "StardewModdingAPI.dll");

        hasSmapi = File.Exists(smapiDll);
        xnbCount = Directory.Exists(contentDir)
            ? Directory.EnumerateFiles(contentDir, "*.xnb", SearchOption.AllDirectories).Count()
            : 0;
        return File.Exists(gameDll) && xnbCount > 0;
    }

    private UINavigationController CreateHubNavigationController(string? initialError = null)
    {
        var hub = new NativeLauncherViewController(_isJit, LaunchNativeMobileGame, initialError);
        var nav = new UINavigationController(hub);
        nav.NavigationBar.PrefersLargeTitles = true;
        return nav;
    }

    private void TransitionToHub(string? initialError = null)
    {
        if (Window == null) return;
        var nav = CreateHubNavigationController(initialError);
        UIView.Transition(Window, 0.25, UIViewAnimationOptions.TransitionCrossDissolve, () =>
        {
            Window.RootViewController = nav;
        }, () => { });
    }

    [ThreadStatic]
    private static bool _inFirstChance;
    private static int _firstChanceCount;

    private void LaunchNativeMobileGame(bool useSmapi, Action<string> onStatusError)
    {
        string gameDataDir = Path.Combine(HostLogger.DocumentsDir, "GameData");
        string gameDll = Path.Combine(gameDataDir, "StardewValley.Mobile.iOS.dll");
        string smapiDll = Path.Combine(gameDataDir, "StardewModdingAPI.dll");
        string contentDir = Path.Combine(gameDataDir, "Content");

        if (!File.Exists(gameDll))
        {
            onStatusError(L10n.T(
                "StardewValley.Mobile.iOS.dll not found. Please import your Stardew Valley Android file (.apk / .apks).",
                "Не найден StardewValley.Mobile.iOS.dll. Импортируйте файл игры Stardew Valley (.apk / .apks)."));
            return;
        }
        if (!Directory.Exists(contentDir) || !Directory.EnumerateFiles(contentDir, "*.xnb", SearchOption.AllDirectories).Any())
        {
            onStatusError(L10n.T(
                "Content/*.xnb assets are missing. Please import your Stardew Valley Android file (.apk / .apks).",
                "Отсутствуют файлы Content/*.xnb. Импортируйте файл игры Stardew Valley (.apk / .apks)."));
            return;
        }

        bool bootSmapi = useSmapi && File.Exists(smapiDll);

        try
        {
            HostLogger.Log($"=== Starting Native Mobile StardewValley Boot Sequence (v{HostVersion}, Mode={(bootSmapi ? "SMAPI" : "Vanilla")}, Harmony={HarmonyNativeBridge.StatusSummary}) ===");
            _ = typeof(SkiaSharp.SKBitmap).Assembly;
            XactMusicStreaming.Install();

            AppDomain.CurrentDomain.UnhandledException += (_, e) =>
                HostLogger.Log($"[UNHANDLED] {e.ExceptionObject}");
            TaskScheduler.UnobservedTaskException += (_, e) =>
                HostLogger.Log($"[UNOBSERVED TASK] {e.Exception}");
            AppDomain.CurrentDomain.FirstChanceException += (_, e) =>
            {
                if (_inFirstChance || _firstChanceCount >= 150) return;
                _inFirstChance = true;
                try
                {
                    var ex = e.Exception;
                    if (ex is FileNotFoundException fnf && (fnf.Message.Contains(".ru-RU") || fnf.Message.Contains(".en-US") || fnf.Message.Contains("XmlSerializers")))
                        return;
                    if (Interlocked.Increment(ref _firstChanceCount) <= 150)
                        HostLogger.Log($"[1stChance] {ex.GetType().Name}: {ex.Message}");
                }
                finally { _inFirstChance = false; }
            };

            MobileTexture2DReader.Register();
            HostLogger.Log("Registered MobileTexture2DReader for packed mobile XNB textures.");

            MonoGameCompatShim.OnAddExiting = (g, handler) =>
            {
                if (g is Game game)
                    game.Exiting += (s, _) => handler(s, EventArgs.Empty);
            };
            MonoGameCompatShim.OnAudioEngineUpdate = e =>
            {
                if (e is Microsoft.Xna.Framework.Audio.AudioEngine ae) ae.Update();
            };
            MonoGameCompatShim.OnCuePlay = c =>
            {
                if (c is Microsoft.Xna.Framework.Audio.Cue cue) cue.Play();
            };
            MonoGameCompatShim.OnSoundBankPlayCue = (sb, name) =>
            {
                if (sb is Microsoft.Xna.Framework.Audio.SoundBank bank) bank.PlayCue(name);
            };

            System.Runtime.CompilerServices.RuntimeHelpers.RunClassConstructor(typeof(TitleContainer).TypeHandle);
            var locField = typeof(TitleContainer).GetField("<Location>k__BackingField", BindingFlags.NonPublic | BindingFlags.Static);
            var locProp = typeof(TitleContainer).GetProperty("Location", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
            if (locProp?.SetMethod != null)
                locProp.SetMethod.Invoke(null, new object[] { gameDataDir });
            else
                locField?.SetValue(null, gameDataDir);
            HostLogger.Log($"TitleContainer.Location redirected -> {locProp?.GetValue(null)}");

            Directory.SetCurrentDirectory(gameDataDir);
            MobileGameLoadContext.EnsureRuntimeCompatPatches(gameDll, gameDataDir);
            if (bootSmapi)
                MobileGameLoadContext.EnsureHarmonyPatched(gameDataDir);

            var sdvAsm = MobileGameLoadContext.LoadIntoDefaultContext(gameDll, gameDataDir);
            HostLogger.Log($"Loaded assembly into Default ALC: {sdvAsm.FullName}");

            var mainActivityType = sdvAsm.GetType("StardewValley.MainActivity", throwOnError: true)!;
            var mainActivity = Activator.CreateInstance(mainActivityType)!;
            mainActivityType.GetField("instance", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)?.SetValue(null, mainActivity);
            Android.App.Activity.CurrentHost = mainActivity as Android.App.Activity;
            HostLogger.Log("MainActivity instance bound to Android.App.Activity.CurrentHost.");

            var mobileDisplayType = sdvAsm.GetType("StardewValley.Mobile.MobileDisplay", throwOnError: false);
            mobileDisplayType?.GetMethod("SetupDisplaySettings", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)?.Invoke(null, null);
            mainActivityType.GetMethod("SetPaddingForMenus", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)?.Invoke(mainActivity, null);
            HostLogger.Log("MobileDisplay & menu padding initialized.");

            if (bootSmapi)
            {
                HostLogger.Log($"Loading SMAPI assembly from {smapiDll}...");
                var smapiAsm = AssemblyLoadContext.Default.LoadFromAssemblyPath(smapiDll);
                HostLogger.Log($"Loaded SMAPI: {smapiAsm.FullName}");

                var smapiProgram = smapiAsm.GetType("StardewModdingAPI.Program", throwOnError: true)!;
                var mainMethod = smapiProgram.GetMethod("Main", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)!;
                HostLogger.Log("Invoking StardewModdingAPI.Program.Main()...");
                Task.Delay(1500).ContinueWith(_ => VirtualHotkeyOverlay.Install());
                mainMethod.Invoke(null, new object[] { Array.Empty<string>() });
                return;
            }

            var runnerType = sdvAsm.GetType("StardewValley.GameRunner", throwOnError: true)!;
            var runner = (Game)Activator.CreateInstance(runnerType)!;
            runnerType.GetField("instance", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)?.SetValue(null, runner);

            var gamePtr = runnerType.GetField("gamePtr", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)?.GetValue(runner);
            mainActivityType.GetField("_game1", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)?.SetValue(mainActivity, gamePtr);

            runner.Content.RootDirectory = "Content";
            _runningGame = runner;

            HostLogger.Log("Calling GameRunner.Run() with Content.RootDirectory=Content");
            runner.Run();
        }
        catch (Exception ex)
        {
            var root = ex is TargetInvocationException tie && tie.InnerException != null ? tie.InnerException : ex;
            string err = $"{L10n.T("Launch error", "Ошибка запуска")}: {root.GetType().Name}: {root.Message}";
            HostLogger.Log($"{err}\n{root.InnerException?.Message}\n{root.StackTrace}");
            onStatusError(err);
        }
    }

    public override void ReceiveMemoryWarning(UIApplication application)
    {
        HostLogger.Log("WARN: iOS ReceiveMemoryWarning triggered -> forcing GC");
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Optimized, blocking: false);
    }
}

/// <summary>
/// Minimal native iOS auto-launch screen shown briefly when GameData + SMAPI are already installed.
/// Launches Stardew Valley automatically after 1.5s unless the user taps "Моды и настройки".
/// </summary>
internal sealed class AutoLaunchSplashViewController : UIViewController
{
    private readonly Action<Action<string>> _onAutoLaunch;
    private readonly Action<string?> _onOpenSettings;
    private NSTimer? _timer;
    private bool _handled;
    private UIButton _settingsBtn = null!;
    private UILabel _statusLbl = null!;

    public AutoLaunchSplashViewController(Action<Action<string>> onAutoLaunch, Action<string?> onOpenSettings)
    {
        _onAutoLaunch = onAutoLaunch;
        _onOpenSettings = onOpenSettings;
    }

    public override void ViewDidLoad()
    {
        base.ViewDidLoad();
        View!.BackgroundColor = UIColor.SystemBackground;

        var centerStack = new UIStackView
        {
            Axis = UILayoutConstraintAxis.Vertical,
            Spacing = 10,
            Alignment = UIStackViewAlignment.Center,
            TranslatesAutoresizingMaskIntoConstraints = false
        };

        var titleLbl = new UILabel
        {
            Text = "Stardew Valley",
            TextColor = UIColor.Label,
            Font = UIFont.SystemFontOfSize(28, UIFontWeight.Semibold)
        };

        _statusLbl = new UILabel
        {
            Text = L10n.T("Starting SMAPI…", "Запуск SMAPI…"),
            TextColor = UIColor.SecondaryLabel,
            Font = UIFont.SystemFontOfSize(14, UIFontWeight.Regular)
        };

        var spinner = new UIActivityIndicatorView(UIActivityIndicatorViewStyle.Medium);
        spinner.StartAnimating();

        centerStack.AddArrangedSubview(titleLbl);
        centerStack.AddArrangedSubview(_statusLbl);
        centerStack.AddArrangedSubview(spinner);

        _settingsBtn = UIButton.FromType(UIButtonType.System);
        _settingsBtn.SetTitle(L10n.T("  Mods & Settings", "  Моды и настройки"), UIControlState.Normal);
        var symCfg = UIImageSymbolConfiguration.Create(14, UIImageSymbolWeight.Medium);
        _settingsBtn.SetImage(UIImage.GetSystemImage("slider.horizontal.3", symCfg), UIControlState.Normal);
        _settingsBtn.TintColor = UIColor.Label;
        _settingsBtn.TitleLabel!.Font = UIFont.SystemFontOfSize(15, UIFontWeight.Medium);
        _settingsBtn.BackgroundColor = UIColor.SecondarySystemFill;
        _settingsBtn.Layer.CornerRadius = 22;
        _settingsBtn.ContentEdgeInsets = new UIEdgeInsets(0, 20, 0, 20);
        _settingsBtn.TranslatesAutoresizingMaskIntoConstraints = false;
        _settingsBtn.TouchUpInside += (_, _) =>
        {
            if (_handled) return;
            _handled = true;
            _timer?.Invalidate();
            _timer = null;
            _onOpenSettings(null);
        };

        View.AddSubview(centerStack);
        View.AddSubview(_settingsBtn);

        NSLayoutConstraint.ActivateConstraints(new[]
        {
            centerStack.CenterXAnchor.ConstraintEqualTo(View.CenterXAnchor),
            centerStack.CenterYAnchor.ConstraintEqualTo(View.CenterYAnchor, -16),

            _settingsBtn.CenterXAnchor.ConstraintEqualTo(View.CenterXAnchor),
            _settingsBtn.BottomAnchor.ConstraintEqualTo(View.SafeAreaLayoutGuide.BottomAnchor, -28),
            _settingsBtn.HeightAnchor.ConstraintEqualTo(44)
        });
    }

    public override void ViewDidAppear(bool animated)
    {
        base.ViewDidAppear(animated);
        if (_handled || _timer != null) return;

        _timer = NSTimer.CreateScheduledTimer(1.5, _ =>
        {
            if (_handled) return;
            _handled = true;
            _settingsBtn.Hidden = true;
            _statusLbl.Text = L10n.T("Loading game…", "Загрузка игры…");
            _onAutoLaunch(err =>
            {
                InvokeOnMainThread(() => _onOpenSettings(err));
            });
        });
    }
}

/// <summary>
/// Clean native Apple iOS InsetGrouped Hub (Setup + Mod Manager + Settings).
/// Follows iOS Settings HIG: semantic colors, SF Symbols, native switches, swipe-to-delete, zero clutter.
/// </summary>
internal sealed class NativeLauncherViewController : UITableViewController, IUIDocumentPickerDelegate
{
    private readonly bool _isJit;
    private readonly Action<bool, Action<string>> _launchAction;
    private string? _initialError;

    private List<InstalledModEntry> _mods = new();
    private bool _hasGameData;
    private bool _hasSmapi;
    private int _xnbCount;
    private bool _busy;

    public NativeLauncherViewController(bool isJit, Action<bool, Action<string>> launchAction, string? initialError = null)
        : base(UITableViewStyle.InsetGrouped)
    {
        _isJit = isJit;
        _launchAction = launchAction;
        _initialError = initialError;
        Title = "Stardew Valley";
    }

    public override void ViewDidLoad()
    {
        base.ViewDidLoad();
        NavigationItem.LargeTitleDisplayMode = UINavigationItemLargeTitleDisplayMode.Always;
        TableView.RowHeight = UITableView.AutomaticDimension;
        TableView.EstimatedRowHeight = 52;

        ReloadAll();
    }

    public override void ViewDidAppear(bool animated)
    {
        base.ViewDidAppear(animated);
        if (!string.IsNullOrEmpty(_initialError))
        {
            string err = _initialError;
            _initialError = null;
            ShowAlert(L10n.T("Unable to Launch Game", "Не удалось запустить игру"), err);
        }
    }

    private void ReloadAll()
    {
        _hasGameData = Program.IsGameReady(out _hasSmapi, out _xnbCount);
        _mods = ModDirectoryService.ScanMods();
        UpdateNavButtons();
        TableView.ReloadData();
    }

    private void UpdateNavButtons()
    {
        if (_hasGameData && _hasSmapi)
        {
            var playItem = new UIBarButtonItem(L10n.T("Play", "Играть"), UIBarButtonItemStyle.Done, (_, _) => TriggerLaunch(useSmapi: true))
            {
                Enabled = !_busy
            };
            NavigationItem.RightBarButtonItem = playItem;
        }
        else
        {
            NavigationItem.RightBarButtonItem = null;
        }
    }

    private bool IsFullyReady => _hasGameData && _hasSmapi;

    public override nint NumberOfSections(UITableView tableView) => 3;

    public override nint RowsInSection(UITableView tableView, nint section)
    {
        return section switch
        {
            0 => IsFullyReady ? 2 : 3, // Ready: Play + AutoLaunch | Setup: GameData status + SMAPI status + Import
            1 => _mods.Count + 1,      // Mods list + Add mod (.zip/.7z/.rar)
            2 => _hasGameData ? 4 : 3, // Tools: [Vanilla], Floating Hotkeys toggle, Import archive, Logs
            _ => 0
        };
    }

    public override string? TitleForHeader(UITableView tableView, nint section)
    {
        return section switch
        {
            0 => IsFullyReady ? null : L10n.T("Initial Setup", "Первая настройка"),
            1 => _mods.Count > 0 ? L10n.T($"Mods ({_mods.Count})", $"Моды ({_mods.Count})") : L10n.T("Mods", "Моды"),
            2 => L10n.T("Settings & Tools", "Дополнительно"),
            _ => null
        };
    }

    public override string? TitleForFooter(UITableView tableView, nint section)
    {
        if (section == 0)
        {
            return IsFullyReady
                ? L10n.T(
                    "With Auto-Launch enabled, the game starts automatically. Tap “Mods & Settings” on the splash screen to return here.",
                    "При включённом автозапуске игра открывается сразу. Чтобы вернуться в это меню, нажмите «Моды и настройки» на экране запуска.")
                : L10n.T(
                    "Select your Android Stardew Valley package (.apk / .apks / .xapk) — the app will extract game assets and configure SMAPI directly on your iPhone.",
                    "Выберите Android-файл Stardew Valley (.apk / .apks / .xapk) — приложение само распакует игру и настроит SMAPI прямо на iPhone.");
        }
        if (section == 1)
        {
            return L10n.T(
                "Toggle mods before launching. Tap a mod to edit config.json, or swipe left to delete.",
                "Переключайте моды перед запуском игры. Нажмите на мод, чтобы изменить config.json, или смахните влево для удаления.");
        }
        if (section == 2)
        {
            string jitText = _isJit ? "ARM64 JIT" : "0% JIT";
            string gestureHint = L10n.T(
                "In-game: tap anywhere with 3 fingers to open or close mod hotkeys.",
                "В игре: коснитесь экрана тремя пальцами, чтобы открыть или закрыть панель клавиш модов.");
            return $"{gestureHint}\nv{Program.HostVersion} · {jitText} · Harmony: {HarmonyNativeBridge.StatusSummary} · XNB: {_xnbCount}";
        }
        return null;
    }

    public override UITableViewCell GetCell(UITableView tableView, NSIndexPath indexPath)
    {
        int sec = (int)indexPath.Section;
        int row = (int)indexPath.Row;

        // Section 0: Launch / First-time Setup
        if (sec == 0)
        {
            if (!IsFullyReady)
            {
                if (row == 0 || row == 1)
                {
                    var cell = DequeueCell(tableView, "setupStatus", UITableViewCellStyle.Value1);
                    bool ok = row == 0 ? _hasGameData : _hasSmapi;
                    cell.SelectionStyle = UITableViewCellSelectionStyle.None;
                    cell.Accessory = UITableViewCellAccessory.None;
                    cell.AccessoryView = null;
                    cell.ImageView.Image = UIImage.GetSystemImage(ok ? "checkmark.circle.fill" : "circle");
                    cell.ImageView.TintColor = ok ? UIColor.SystemGreen : UIColor.TertiaryLabel;
                    cell.TextLabel.Text = row == 0
                        ? L10n.T("Game Files (.apk / .apks)", "Файлы игры (.apk / .apks)")
                        : L10n.T("Mod Loader (SMAPI 4.5.2)", "Модлоудер (SMAPI 4.5.2)");
                    cell.TextLabel.TextColor = UIColor.Label;
                    cell.DetailTextLabel.Text = ok
                        ? (row == 1 ? L10n.T("Built-in", "Встроен") : L10n.T("Installed", "Установлено"))
                        : L10n.T("Not selected", "Не выбрано");
                    cell.DetailTextLabel.TextColor = ok ? UIColor.SecondaryLabel : UIColor.SystemOrange;
                    return cell;
                }
                else
                {
                    return MakeActionCell(tableView, L10n.T("Select Game File (.apk / .apks)", "Выбрать файл игры (.apk / .apks)"), "square.and.arrow.down", UIColor.SystemBlue);
                }
            }
            else
            {
                if (row == 0)
                {
                    var cell = DequeueCell(tableView, "playRow", UITableViewCellStyle.Subtitle);
                    int activeMods = _mods.Count(m => m.IsEnabled);
                    cell.SelectionStyle = UITableViewCellSelectionStyle.Default;
                    cell.Accessory = UITableViewCellAccessory.None;
                    cell.AccessoryView = null;
                    cell.ImageView.Image = UIImage.GetSystemImage("play.fill");
                    cell.ImageView.TintColor = UIColor.SystemBlue;
                    cell.TextLabel.Text = _busy ? L10n.T("Launching…", "Запуск…") : L10n.T("Play with SMAPI", "Играть с SMAPI");
                    cell.TextLabel.TextColor = UIColor.SystemBlue;
                    cell.TextLabel.Font = UIFont.SystemFontOfSize(17, UIFontWeight.Semibold);
                    cell.DetailTextLabel.Text = activeMods > 0
                        ? L10n.T($"Active mods: {activeMods}", $"Активных модов: {activeMods}")
                        : L10n.T("No mods enabled", "Моды не включены");
                    cell.DetailTextLabel.TextColor = UIColor.SecondaryLabel;
                    return cell;
                }
                else
                {
                    var cell = DequeueCell(tableView, "autoLaunchRow", UITableViewCellStyle.Default);
                    cell.SelectionStyle = UITableViewCellSelectionStyle.None;
                    cell.ImageView.Image = UIImage.GetSystemImage("bolt");
                    cell.ImageView.TintColor = UIColor.SecondaryLabel;
                    cell.TextLabel.Text = L10n.T("Auto-Launch", "Автозапуск");
                    cell.TextLabel.TextColor = UIColor.Label;
                    var sw = new UISwitch { On = Program.GetAutoLaunchEnabled() };
                    sw.ValueChanged += (_, _) => Program.SetAutoLaunchEnabled(sw.On);
                    cell.AccessoryView = sw;
                    return cell;
                }
            }
        }

        // Section 1: Installed Mods + Add Mod
        if (sec == 1)
        {
            if (row == _mods.Count)
            {
                return MakeActionCell(tableView, L10n.T("Add Mod (.zip / .7z / .rar)", "Добавить мод (.zip / .7z / .rar)"), "plus.circle.fill", UIColor.SystemBlue);
            }

            var mod = _mods[row];
            var cell = DequeueCell(tableView, "modRow", UITableViewCellStyle.Subtitle);
            cell.SelectionStyle = mod.ConfigPath != null ? UITableViewCellSelectionStyle.Default : UITableViewCellSelectionStyle.None;
            cell.ImageView.Image = UIImage.GetSystemImage("puzzlepiece.extension");
            cell.ImageView.TintColor = mod.IsEnabled ? UIColor.SystemBlue : UIColor.TertiaryLabel;
            cell.TextLabel.Text = mod.DisplayName;
            cell.TextLabel.TextColor = mod.IsEnabled ? UIColor.Label : UIColor.SecondaryLabel;
            cell.TextLabel.Font = UIFont.SystemFontOfSize(16, UIFontWeight.Regular);

            var metaParts = new List<string>();
            if (!string.IsNullOrEmpty(mod.Version)) metaParts.Add($"v{mod.Version}");
            if (!string.IsNullOrEmpty(mod.Author)) metaParts.Add(mod.Author);
            if (mod.SubModCount > 1) metaParts.Add(L10n.T($"{mod.SubModCount} packs", $"{mod.SubModCount} комп."));
            if (mod.ConfigPath != null) metaParts.Add("config.json");
            cell.DetailTextLabel.Text = string.Join(" · ", metaParts);
            cell.DetailTextLabel.TextColor = UIColor.SecondaryLabel;

            var sw = new UISwitch { On = mod.IsEnabled };
            sw.ValueChanged += (_, _) =>
            {
                if (ModDirectoryService.ToggleMod(mod, sw.On))
                    ReloadAll();
                else
                    sw.SetState(mod.IsEnabled, animated: true);
            };
            cell.AccessoryView = sw;
            return cell;
        }

        // Section 2: Settings & Tools
        int toolIdx = _hasGameData ? row : row + 1;
        if (toolIdx == 1)
        {
            var cell = DequeueCell(tableView, "floatingHotkeyRow", UITableViewCellStyle.Default);
            cell.SelectionStyle = UITableViewCellSelectionStyle.None;
            cell.ImageView.Image = UIImage.GetSystemImage("keyboard");
            cell.ImageView.TintColor = UIColor.SecondaryLabel;
            cell.TextLabel.Text = L10n.T("Floating Hotkeys Button", "Кнопка клавиш на экране");
            cell.TextLabel.TextColor = UIColor.Label;
            var sw = new UISwitch { On = VirtualHotkeyOverlay.GetFloatingButtonEnabled() };
            sw.ValueChanged += (_, _) => VirtualHotkeyOverlay.SetFloatingButtonEnabled(sw.On);
            cell.AccessoryView = sw;
            return cell;
        }

        return toolIdx switch
        {
            0 => MakeToolCell(tableView, L10n.T("Launch without Mods (Vanilla)", "Запустить без модов (Vanilla)"), "gamecontroller", disclosure: false),
            2 => MakeToolCell(tableView, L10n.T("Import File (.apk / .zip)", "Импортировать файл (.apk / .zip)"), "square.and.arrow.down", disclosure: false),
            _ => MakeToolCell(tableView, L10n.T("SMAPI Logs", "Журнал SMAPI"), "doc.text", disclosure: true)
        };
    }

    private static UITableViewCell DequeueCell(UITableView tv, string id, UITableViewCellStyle style)
    {
        return tv.DequeueReusableCell(id) ?? new UITableViewCell(style, id);
    }

    private static UITableViewCell MakeActionCell(UITableView tv, string title, string symbol, UIColor tint)
    {
        var cell = DequeueCell(tv, "actionCell", UITableViewCellStyle.Default);
        cell.SelectionStyle = UITableViewCellSelectionStyle.Default;
        cell.Accessory = UITableViewCellAccessory.None;
        cell.AccessoryView = null;
        cell.ImageView.Image = UIImage.GetSystemImage(symbol);
        cell.ImageView.TintColor = tint;
        cell.TextLabel.Text = title;
        cell.TextLabel.TextColor = tint;
        cell.TextLabel.Font = UIFont.SystemFontOfSize(16, UIFontWeight.Regular);
        return cell;
    }

    private static UITableViewCell MakeToolCell(UITableView tv, string title, string symbol, bool disclosure)
    {
        var cell = DequeueCell(tv, "toolCell", UITableViewCellStyle.Default);
        cell.SelectionStyle = UITableViewCellSelectionStyle.Default;
        cell.Accessory = disclosure ? UITableViewCellAccessory.DisclosureIndicator : UITableViewCellAccessory.None;
        cell.AccessoryView = null;
        cell.ImageView.Image = UIImage.GetSystemImage(symbol);
        cell.ImageView.TintColor = UIColor.SecondaryLabel;
        cell.TextLabel.Text = title;
        cell.TextLabel.TextColor = UIColor.Label;
        cell.TextLabel.Font = UIFont.SystemFontOfSize(16, UIFontWeight.Regular);
        return cell;
    }

    public override void RowSelected(UITableView tableView, NSIndexPath indexPath)
    {
        tableView.DeselectRow(indexPath, animated: true);
        if (_busy) return;

        int sec = (int)indexPath.Section;
        int row = (int)indexPath.Row;

        if (sec == 0)
        {
            if (!IsFullyReady && row == 2)
                OpenZipPicker();
            else if (IsFullyReady && row == 0)
                TriggerLaunch(useSmapi: true);
            return;
        }

        if (sec == 1)
        {
            if (row == _mods.Count)
            {
                OpenZipPicker();
                return;
            }

            var mod = _mods[row];
            if (mod.ConfigPath != null)
            {
                var editor = new ModConfigEditorViewController(mod.DisplayName, mod.ConfigPath, onSaved: ReloadAll);
                NavigationController?.PushViewController(editor, animated: true);
            }
            return;
        }

        if (sec == 2)
        {
            int toolIdx = _hasGameData ? row : row + 1;
            switch (toolIdx)
            {
                case 0:
                    TriggerLaunch(useSmapi: false);
                    break;
                case 2:
                    OpenZipPicker();
                    break;
                case 3:
                    NavigationController?.PushViewController(new LogViewerViewController(), animated: true);
                    break;
            }
        }
    }

    public override UISwipeActionsConfiguration? GetTrailingSwipeActionsConfiguration(UITableView tableView, NSIndexPath indexPath)
    {
        if (indexPath.Section != 1 || indexPath.Row >= _mods.Count)
            return null;

        var mod = _mods[indexPath.Row];
        var deleteAction = UIContextualAction.FromContextualActionStyle(
            UIContextualActionStyle.Destructive,
            L10n.T("Delete", "Удалить"),
            (_, _, completion) =>
            {
                var confirm = UIAlertController.Create(
                    L10n.T($"Delete “{mod.DisplayName}”?", $"Удалить «{mod.DisplayName}»?"),
                    L10n.T("The mod folder will be permanently removed.", "Папка мода будет удалена без возможности восстановления."),
                    UIAlertControllerStyle.ActionSheet);
                confirm.AddAction(UIAlertAction.Create(L10n.T("Delete", "Удалить"), UIAlertActionStyle.Destructive, _ =>
                {
                    ModDirectoryService.DeleteMod(mod);
                    ReloadAll();
                }));
                confirm.AddAction(UIAlertAction.Create(L10n.T("Cancel", "Отмена"), UIAlertActionStyle.Cancel, null));

                if (confirm.PopoverPresentationController != null && tableView.CellAt(indexPath) is UIView anchor)
                {
                    confirm.PopoverPresentationController.SourceView = anchor;
                    confirm.PopoverPresentationController.SourceRect = anchor.Bounds;
                }
                PresentViewController(confirm, true, null);
                completion(true);
            });
        return UISwipeActionsConfiguration.FromActions(new[] { deleteAction });
    }

    private void TriggerLaunch(bool useSmapi)
    {
        _busy = true;
        UpdateNavButtons();
        TableView.ReloadSections(NSIndexSet.FromIndex(0), UITableViewRowAnimation.None);

        _launchAction(useSmapi, err =>
        {
            InvokeOnMainThread(() =>
            {
                _busy = false;
                ReloadAll();
                ShowAlert(L10n.T("Launch Error", "Ошибка запуска"), err);
            });
        });
    }

    private void OpenZipPicker()
    {
        // UTTypes.Item allows selecting .apk, .apks, .xapk, .apkm, and .zip in iOS Files
        var picker = new UIDocumentPickerViewController(new[] { UTTypes.Item }, asCopy: true);
        picker.Delegate = this;
        PresentViewController(picker, true, null);
    }

    [Export("documentPicker:didPickDocumentsAtURLs:")]
    public void DidPickDocument(UIDocumentPickerViewController controller, NSUrl[] urls)
    {
        if (urls.Length == 0 || string.IsNullOrEmpty(urls[0].Path)) return;
        string zipPath = urls[0].Path!;
        string zipName = Path.GetFileName(zipPath);

        _busy = true;
        var progressAlert = UIAlertController.Create(
            L10n.T("Importing File", "Импорт файла"),
            L10n.T($"Preparing {zipName}…", $"Подготовка {zipName}…"),
            UIAlertControllerStyle.Alert);
        PresentViewController(progressAlert, true, null);

        Task.Run(() =>
        {
            try
            {
                string summary = ImportArchiveSmart(zipPath, zipName, msg =>
                {
                    InvokeOnMainThread(() => progressAlert.Message = msg);
                });
                Program.EnsureBundledSmapiInstalled();
                HostLogger.Log(summary);
                InvokeOnMainThread(() =>
                {
                    _busy = false;
                    progressAlert.DismissViewController(true, () =>
                    {
                        ReloadAll();
                        ShowAlert(L10n.T("Done", "Готово"), summary);
                    });
                });
            }
            catch (Exception ex)
            {
                HostLogger.Log($"Import failed: {ex}");
                InvokeOnMainThread(() =>
                {
                    _busy = false;
                    progressAlert.DismissViewController(true, () =>
                    {
                        ReloadAll();
                        ShowAlert(L10n.T("Import Error", "Ошибка импорта"), ex.Message);
                    });
                });
            }
        });
    }

    private void ShowAlert(string title, string message)
    {
        var alert = UIAlertController.Create(title, message, UIAlertControllerStyle.Alert);
        alert.AddAction(UIAlertAction.Create("OK", UIAlertActionStyle.Default, null));
        PresentViewController(alert, true, null);
    }

    internal static string ImportArchiveSmart(string zipPath, string zipName, Action<string>? onProgress = null)
    {
        string gameDataDir = Path.Combine(HostLogger.DocumentsDir, "GameData");
        string modsDir = Path.Combine(HostLogger.DocumentsDir, "Mods");
        Directory.CreateDirectory(gameDataDir);
        Directory.CreateDirectory(modsDir);

        var fi = new FileInfo(zipPath);
        if (!fi.Exists || fi.Length == 0)
            throw new InvalidOperationException(L10n.T(
                $"File “{zipName}” is empty (0 bytes). Wait for the download to finish and try again.",
                $"Файл «{zipName}» пустой (0 байт). Дождитесь завершения загрузки и попробуйте снова."));

        byte[] header = new byte[Math.Min(16, (int)fi.Length)];
        using (var fs = File.OpenRead(zipPath))
            fs.Read(header, 0, header.Length);

        bool isZip = header.Length >= 2 && header[0] == (byte)'P' && header[1] == (byte)'K';
        bool is7z = header.Length >= 6 && header[0] == 0x37 && header[1] == 0x7A && header[2] == 0xBC && header[3] == 0xAF && header[4] == 0x27 && header[5] == 0x1C;
        bool isRar = header.Length >= 4 && header[0] == (byte)'R' && header[1] == (byte)'a' && header[2] == (byte)'r' && header[3] == (byte)'!';
        string hdrText = System.Text.Encoding.ASCII.GetString(header).TrimStart();
        if (hdrText.StartsWith("<html", StringComparison.OrdinalIgnoreCase) ||
            hdrText.StartsWith("<!DOC", StringComparison.OrdinalIgnoreCase) ||
            hdrText.StartsWith("<?xml", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(L10n.T(
                $"File “{zipName}” is an HTML web page, not a mod archive. Please re-download it from Nexus Mods.",
                $"Файл «{zipName}» — это HTML-страница, а не архив мода. Скачайте файл заново с Nexus Mods."));
        }

        if (is7z || isRar || !isZip)
        {
            return ImportNonZipArchive(zipPath, zipName, modsDir, gameDataDir, is7z, isRar, onProgress);
        }

        bool isAndroidPkg;
        List<string> entries;
        try
        {
            using var probe = ZipFile.OpenRead(zipPath);
            isAndroidPkg = AndroidApkImporter.IsAndroidPackage(probe);
            entries = probe.Entries.Select(e => e.FullName.Replace('\\', '/')).ToList();
        }
        catch (InvalidDataException)
        {
            throw new InvalidOperationException(L10n.T(
                $"ZIP archive “{zipName}” is corrupted or incomplete ({fi.Length / 1024} KB). Please download it again.",
                $"ZIP-архив «{zipName}» повреждён или скачан не полностью ({fi.Length / 1024} КБ). Попробуйте скачать его заново."));
        }

        if (isAndroidPkg)
        {
            var res = AndroidApkImporter.ImportFromApkOrBundle(zipPath, gameDataDir, onProgress);
            return L10n.T(
                $"Game installed from “{zipName}”!\nAssets: {res.ContentFilesExtracted}, assemblies: {res.CompanionDllsExtracted + 1}.",
                $"Игра установлена из «{zipName}»!\nАссетов: {res.ContentFilesExtracted}, библиотек: {res.CompanionDllsExtracted + 1}.");
        }

        using var archive = ZipFile.OpenRead(zipPath);
        var cleanEntries = entries.Where(e => !IsJunkArchiveEntry(e)).ToList();

        bool hasSmapi = cleanEntries.Any(e => e.EndsWith("StardewModdingAPI.dll", StringComparison.OrdinalIgnoreCase));
        bool hasGameData = cleanEntries.Any(e =>
            e.StartsWith("Content/", StringComparison.OrdinalIgnoreCase) ||
            e.EndsWith("StardewValley.Mobile.iOS.dll", StringComparison.OrdinalIgnoreCase));
        bool hasManifest = cleanEntries.Any(e =>
            e.Equals("manifest.json", StringComparison.OrdinalIgnoreCase) ||
            e.EndsWith("/manifest.json", StringComparison.OrdinalIgnoreCase));

        if (hasSmapi)
        {
            foreach (var entry in archive.Entries)
            {
                string norm = entry.FullName.Replace('\\', '/').TrimStart('/');
                if (string.IsNullOrEmpty(norm) || norm.EndsWith('/') || IsJunkArchiveEntry(norm) || norm.Contains("..")) continue;

                string destPath = norm.StartsWith("Mods/", StringComparison.OrdinalIgnoreCase)
                    ? Path.Combine(modsDir, norm["Mods/".Length..])
                    : Path.Combine(gameDataDir, norm);

                Directory.CreateDirectory(Path.GetDirectoryName(destPath)!);
                entry.ExtractToFile(destPath, overwrite: true);
            }
            return L10n.T($"Installed SMAPI from “{zipName}”.", $"Установлен SMAPI из «{zipName}».");
        }

        if (hasGameData)
        {
            ExtractZipClean(archive, gameDataDir);
            return L10n.T($"Imported game files from “{zipName}”.", $"Импортированы файлы игры из «{zipName}».");
        }

        if (hasManifest)
        {
            bool rootManifest = cleanEntries.Any(e => e.Equals("manifest.json", StringComparison.OrdinalIgnoreCase));
            string targetDir = rootManifest
                ? Path.Combine(modsDir, Path.GetFileNameWithoutExtension(zipName))
                : modsDir;
            Directory.CreateDirectory(targetDir);
            ExtractZipClean(archive, targetDir);
            return L10n.T($"Installed mod from “{zipName}”.", $"Установлен мод из «{zipName}».");
        }

        throw new InvalidOperationException(L10n.T(
            $"“{zipName}” does not contain a SMAPI mod (manifest.json) or Android Stardew Valley package (.apk / .apks).",
            $"Архив «{zipName}» не содержит мод SMAPI (manifest.json) или файлы игры Stardew Valley (.apk / .apks)."));
    }

    private static bool IsJunkArchiveEntry(string normalizedPath)
    {
        string p = normalizedPath.TrimStart('/');
        if (p.StartsWith("__MACOSX/", StringComparison.OrdinalIgnoreCase)) return true;
        string fileName = Path.GetFileName(p);
        return fileName.StartsWith("._", StringComparison.Ordinal) ||
               fileName.Equals(".DS_Store", StringComparison.OrdinalIgnoreCase);
    }

    private static void ExtractZipClean(ZipArchive archive, string destRoot)
    {
        foreach (var entry in archive.Entries)
        {
            string norm = entry.FullName.Replace('\\', '/').TrimStart('/');
            if (string.IsNullOrEmpty(norm) || norm.EndsWith('/') || IsJunkArchiveEntry(norm) || norm.Contains(".."))
                continue;
            string destPath = Path.Combine(destRoot, norm.Replace('/', Path.DirectorySeparatorChar));
            string? dir = Path.GetDirectoryName(destPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            entry.ExtractToFile(destPath, overwrite: true);
        }
    }

    private static string ImportNonZipArchive(
        string archivePath,
        string archiveName,
        string modsDir,
        string gameDataDir,
        bool is7z,
        bool isRar,
        Action<string>? onProgress)
    {
        string fmt = is7z ? "7z" : isRar ? "RAR" : L10n.T("archive", "архива");
        onProgress?.Invoke(L10n.T($"Extracting {fmt} ({archiveName})…", $"Распаковка {fmt} ({archiveName})…"));

        try
        {
            using var archive = ArchiveFactory.Open(archivePath);
            var fileEntries = archive.Entries
                .Where(e => !e.IsDirectory && !string.IsNullOrEmpty(e.Key) && !IsJunkArchiveEntry(e.Key!.Replace('\\', '/')))
                .ToList();
            var names = fileEntries.Select(e => e.Key!.Replace('\\', '/').TrimStart('/')).ToList();

            bool hasManifest = names.Any(n =>
                n.Equals("manifest.json", StringComparison.OrdinalIgnoreCase) ||
                n.EndsWith("/manifest.json", StringComparison.OrdinalIgnoreCase));
            if (!hasManifest)
            {
                throw new InvalidOperationException(L10n.T(
                    $"“{archiveName}” does not contain a SMAPI mod (manifest.json).",
                    $"Архив «{archiveName}» не содержит мод SMAPI (manifest.json)."));
            }

            bool rootManifest = names.Any(n => n.Equals("manifest.json", StringComparison.OrdinalIgnoreCase));
            string baseDest = rootManifest
                ? Path.Combine(modsDir, Path.GetFileNameWithoutExtension(archiveName))
                : modsDir;
            Directory.CreateDirectory(baseDest);

            foreach (var entry in fileEntries)
            {
                string rel = entry.Key!.Replace('\\', '/').TrimStart('/');
                if (rel.Contains("..")) continue;
                string destPath = Path.Combine(baseDest, rel.Replace('/', Path.DirectorySeparatorChar));
                string? destDir = Path.GetDirectoryName(destPath);
                if (!string.IsNullOrEmpty(destDir)) Directory.CreateDirectory(destDir);
                entry.WriteToFile(destPath, new ExtractionOptions { Overwrite = true, ExtractFullPath = false });
            }

            return L10n.T(
                $"Installed mod from “{archiveName}” ({fmt.ToUpperInvariant()}).",
                $"Установлен мод из «{archiveName}» ({fmt.ToUpperInvariant()}).");
        }
        catch (InvalidOperationException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException(L10n.T(
                $"Could not open “{archiveName}” ({ex.Message}). Make sure it is a complete .zip / .7z / .rar archive.",
                $"Не удалось открыть «{archiveName}» ({ex.Message}). Убедитесь, что файл полностью скачан и является архивом .zip / .7z / .rar."));
        }
    }
}

internal static class JitProbe
{
    private const uint CS_OPS_STATUS = 0;
    private const uint CS_DEBUGGED = 0x10000000;

    [DllImport("/usr/lib/libSystem.B.dylib", EntryPoint = "csops")]
    private static extern int csops(int pid, uint ops, out uint useraddr, nuint usersize);

    [DllImport("/usr/lib/libSystem.B.dylib", EntryPoint = "getpid")]
    private static extern int getpid();

    public static (bool IsJitEnabled, uint Flags, int ReturnCode) Detect()
    {
        try
        {
            int pid = getpid();
            int rc = csops(pid, CS_OPS_STATUS, out uint flags, (nuint)sizeof(uint));
            return (rc == 0 && (flags & CS_DEBUGGED) != 0, flags, rc);
        }
        catch (Exception ex)
        {
            HostLogger.Log($"JitProbe exception: {ex.Message}");
            return (false, 0, -1);
        }
    }
}

internal static class HostLogger
{
    private static readonly object _lock = new();
    private static StreamWriter? _writer;
    public static string LogPath { get; private set; } = string.Empty;
    public static string PrevLogPath { get; private set; } = string.Empty;

    public static string DocumentsDir =>
        Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);

    public static void Init()
    {
        Directory.CreateDirectory(Path.Combine(DocumentsDir, "GameData", "Content"));
        Directory.CreateDirectory(Path.Combine(DocumentsDir, "GameData", "smapi-internal"));
        Directory.CreateDirectory(Path.Combine(DocumentsDir, "Mods"));
        Directory.CreateDirectory(Path.Combine(DocumentsDir, "Saves"));
        Directory.CreateDirectory(Path.Combine(DocumentsDir, ".config"));
        Directory.CreateDirectory(Path.Combine(DocumentsDir, ".config", "StardewValley", "Saves"));
        string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        if (!string.IsNullOrEmpty(appData)) Directory.CreateDirectory(appData);
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!string.IsNullOrEmpty(localAppData)) Directory.CreateDirectory(localAppData);
        string errDir = Path.Combine(DocumentsDir, "ErrorLogs");
        Directory.CreateDirectory(errDir);
        string hostLogDir = Path.Combine(DocumentsDir, "HostLogs");
        Directory.CreateDirectory(hostLogDir);
        LogPath = Path.Combine(hostLogDir, "SMAPI-iOS-boot.txt");
        PrevLogPath = Path.Combine(hostLogDir, "SMAPI-iOS-prev.txt");

        if (File.Exists(LogPath))
        {
            try { File.Copy(LogPath, PrevLogPath, overwrite: true); } catch { }
        }
        string stderrLog = LogPath + ".stderr.txt";
        string prevStderrLog = PrevLogPath + ".stderr.txt";
        if (File.Exists(stderrLog))
        {
            try { File.Copy(stderrLog, prevStderrLog, overwrite: true); } catch { }
        }

        _writer = new StreamWriter(new FileStream(LogPath, FileMode.Create, FileAccess.Write, FileShare.ReadWrite))
        {
            AutoFlush = true
        };
        _writer.WriteLine($"=== StardewMobileHost v{Program.HostVersion} Boot ({DateTime.UtcNow:O}) ===");

        Console.SetOut(new MirrorWriter(_writer));
        Console.SetError(new MirrorWriter(_writer));
    }

    public static void Log(string line)
    {
        string msg = $"[{DateTime.Now:HH:mm:ss}] {line}";
        lock (_lock)
        {
            try { _writer?.WriteLine(msg); } catch { }
        }
    }

    private sealed class MirrorWriter : TextWriter
    {
        private readonly StreamWriter _file;
        public MirrorWriter(StreamWriter file) => _file = file;
        public override System.Text.Encoding Encoding => System.Text.Encoding.UTF8;
        public override void WriteLine(string? value)
        {
            if (value == null) return;
            lock (_lock) { try { _file.WriteLine($"[CON] {value}"); } catch { } }
        }
        public override void Write(char value) { }
    }
}
