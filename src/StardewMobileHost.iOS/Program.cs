using System.IO.Compression;
using System.Reflection;
using System.Runtime.InteropServices;
using CoreGraphics;
using Foundation;
using Microsoft.Xna.Framework;
using StardewMobile.AndroidShim;
using UIKit;
using UniformTypeIdentifiers;

namespace StardewMobileHost.iOS;

[Register("AppDelegate")]
public class Program : UIApplicationDelegate
{
    public override UIWindow? Window { get; set; }
    private static Game? _runningGame;

    public static void Main(string[] args)
    {
        UIApplication.Main(args, null, typeof(Program));
    }

    public override bool FinishedLaunching(UIApplication application, NSDictionary? launchOptions)
    {
        HostLogger.Init();
        var (jit, flags, rc) = JitProbe.Detect();
        HostLogger.Log($"Device   : {UIDevice.CurrentDevice.Model} / iOS {UIDevice.CurrentDevice.SystemVersion}");
        HostLogger.Log($"Runtime  : {RuntimeInformation.FrameworkDescription} ({RuntimeInformation.ProcessArchitecture})");
        HostLogger.Log($"JIT Mode : {(jit ? "ARM64 JIT (CS_DEBUGGED=1)" : "0% JIT (Mono Interpreter)")} [rc={rc}, flags=0x{flags:X8}]");

        Window = new UIWindow(UIScreen.MainScreen.Bounds);
        Window.RootViewController = new LauncherViewController(jit, LaunchNativeMobileGame);
        Window.MakeKeyAndVisible();
        return true;
    }

    [ThreadStatic]
    private static bool _inFirstChance;

    private void LaunchNativeMobileGame(Action<string> onStatusError)
    {
        string gameDataDir = Path.Combine(HostLogger.DocumentsDir, "GameData");
        string gameDll = Path.Combine(gameDataDir, "StardewValley.Mobile.iOS.dll");
        string contentDir = Path.Combine(gameDataDir, "Content");

        if (!File.Exists(gameDll))
        {
            onStatusError("StardewValley.Mobile.iOS.dll not found in Documents/GameData/. Tap 'Import GameData.zip' first.");
            return;
        }
        if (!Directory.Exists(contentDir) || !Directory.EnumerateFiles(contentDir, "*.xnb", SearchOption.AllDirectories).Any())
        {
            onStatusError("Content/*.xnb files missing in Documents/GameData/Content/.");
            return;
        }

        try
        {
            HostLogger.Log("=== Starting Native Mobile StardewValley Boot Sequence (v0.2.10) ===");
            AppDomain.CurrentDomain.UnhandledException += (_, e) =>
                HostLogger.Log($"[UNHANDLED] {e.ExceptionObject}");
            TaskScheduler.UnobservedTaskException += (_, e) =>
                HostLogger.Log($"[UNOBSERVED TASK] {e.Exception}");
            AppDomain.CurrentDomain.FirstChanceException += (_, e) =>
            {
                if (_inFirstChance) return;
                _inFirstChance = true;
                try
                {
                    var ex = e.Exception;
                    if (ex is FileNotFoundException fnf && (fnf.Message.Contains(".ru-RU") || fnf.Message.Contains(".en-US")))
                        return;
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

            // Run TitleContainer static ctor first (so PlatformInit runs), then redirect Location -> Documents/GameData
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
            string err = $"Boot failed: {ex.GetType().Name}: {ex.Message}\n{ex.InnerException?.Message}\n{ex.StackTrace}";
            HostLogger.Log(err);
            onStatusError(err);
        }
    }

    public override void ReceiveMemoryWarning(UIApplication application)
    {
        HostLogger.Log("WARN: iOS ReceiveMemoryWarning triggered -> forcing GC");
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Optimized, blocking: false);
    }
}

internal sealed class LauncherViewController : UIViewController, IUIDocumentPickerDelegate
{
    private readonly bool _jit;
    private readonly Action<Action<string>> _launchAction;
    private UILabel _statusLabel = null!;
    private UIButton _launchBtn = null!;
    private UIButton _importBtn = null!;
    private UITextView _logView = null!;

    public LauncherViewController(bool jit, Action<Action<string>> launchAction)
    {
        _jit = jit;
        _launchAction = launchAction;
    }

    public override void ViewDidLoad()
    {
        base.ViewDidLoad();
        View!.BackgroundColor = UIColor.FromRGB(20, 30, 48);

        var stack = new UIStackView
        {
            Axis = UILayoutConstraintAxis.Vertical,
            Spacing = 12,
            Alignment = UIStackViewAlignment.Fill,
            TranslatesAutoresizingMaskIntoConstraints = false
        };

        var title = new UILabel
        {
            Text = "StardewMobile iOS — Phase 2 (Mobile-Rehost)",
            TextColor = UIColor.White,
            Font = UIFont.BoldSystemFontOfSize(22),
            TextAlignment = UITextAlignment.Center
        };

        _statusLabel = new UILabel
        {
            TextColor = UIColor.FromRGB(190, 215, 255),
            Font = UIFont.SystemFontOfSize(14),
            Lines = 0,
            TextAlignment = UITextAlignment.Center
        };

        var btnRow = new UIStackView
        {
            Axis = UILayoutConstraintAxis.Horizontal,
            Spacing = 12,
            Distribution = UIStackViewDistribution.FillEqually
        };

        _importBtn = MakeButton("Import GameData.zip", UIColor.FromRGB(46, 108, 184));
        _importBtn.TouchUpInside += (_, _) => OpenZipPicker();

        var copyBtn = MakeButton("Copy Log", UIColor.FromRGB(92, 74, 138));
        copyBtn.TouchUpInside += (_, _) =>
        {
            UIPasteboard.General.String = _logView.Text ?? "";
            copyBtn.SetTitle("Copied!", UIControlState.Normal);
        };

        _launchBtn = MakeButton("Launch Stardew", UIColor.FromRGB(42, 148, 86));
        _launchBtn.TouchUpInside += (_, _) =>
        {
            _launchBtn.Enabled = false;
            _logView.Text = "Booting native mobile Stardew Valley...\n";
            _launchAction(err =>
            {
                InvokeOnMainThread(() =>
                {
                    _launchBtn.Enabled = true;
                    _logView.Text = err;
                });
            });
        };

        btnRow.AddArrangedSubview(_importBtn);
        btnRow.AddArrangedSubview(copyBtn);
        btnRow.AddArrangedSubview(_launchBtn);

        _logView = new UITextView
        {
            BackgroundColor = UIColor.FromRGB(12, 18, 30),
            TextColor = UIColor.FromRGB(170, 240, 190),
            Font = UIFont.FromName("Menlo", 11) ?? UIFont.SystemFontOfSize(11),
            Editable = false,
            Layer = { CornerRadius = 8 }
        };

        stack.AddArrangedSubview(title);
        stack.AddArrangedSubview(_statusLabel);
        stack.AddArrangedSubview(btnRow);
        stack.AddArrangedSubview(_logView);
        View.AddSubview(stack);

        NSLayoutConstraint.ActivateConstraints(new[]
        {
            stack.TopAnchor.ConstraintEqualTo(View.SafeAreaLayoutGuide.TopAnchor, 16),
            stack.BottomAnchor.ConstraintEqualTo(View.SafeAreaLayoutGuide.BottomAnchor, -16),
            stack.LeadingAnchor.ConstraintEqualTo(View.SafeAreaLayoutGuide.LeadingAnchor, 20),
            stack.TrailingAnchor.ConstraintEqualTo(View.SafeAreaLayoutGuide.TrailingAnchor, -20),
            btnRow.HeightAnchor.ConstraintEqualTo(46)
        });

        RefreshStatus();
    }

    private static UIButton MakeButton(string title, UIColor bg)
    {
        var btn = UIButton.FromType(UIButtonType.System);
        btn.SetTitle(title, UIControlState.Normal);
        btn.SetTitleColor(UIColor.White, UIControlState.Normal);
        btn.TitleLabel!.Font = UIFont.BoldSystemFontOfSize(15);
        btn.BackgroundColor = bg;
        btn.Layer.CornerRadius = 10;
        return btn;
    }

    private void RefreshStatus()
    {
        string gameDataDir = Path.Combine(HostLogger.DocumentsDir, "GameData");
        string contentDir = Path.Combine(gameDataDir, "Content");
        string gameDll = Path.Combine(gameDataDir, "StardewValley.Mobile.iOS.dll");

        int xnbCount = Directory.Exists(contentDir)
            ? Directory.EnumerateFiles(contentDir, "*.xnb", SearchOption.AllDirectories).Count()
            : 0;
        bool hasDll = File.Exists(gameDll);

        string jitText = _jit ? "ARM64 JIT (StikDebug Active)" : "0% JIT (Mono Interpreter)";
        _statusLabel.Text =
            $"Mode: {jitText}  |  {RuntimeInformation.FrameworkDescription}\n" +
            $"Content/*.xnb: {xnbCount}  |  StardewValley.Mobile.iOS.dll: {(hasDll ? "READY" : "MISSING")}";

        _launchBtn.Enabled = hasDll && xnbCount > 0;
        _launchBtn.Alpha = _launchBtn.Enabled ? 1.0f : 0.45f;

        var sb = new System.Text.StringBuilder();
        if (File.Exists(HostLogger.LogPath))
            sb.AppendLine(File.ReadAllText(HostLogger.LogPath));
        if (File.Exists(HostLogger.PrevLogPath))
        {
            sb.AppendLine("=== PREVIOUS RUN LOG (tail) ===");
            var lines = File.ReadAllLines(HostLogger.PrevLogPath);
            foreach (var l in lines.Skip(Math.Max(0, lines.Length - 60)))
                sb.AppendLine(l);
        }
        _logView.Text = sb.ToString();
    }

    private void OpenZipPicker()
    {
        var picker = new UIDocumentPickerViewController(new[] { UTTypes.Zip, UTTypes.Archive }, asCopy: true);
        picker.Delegate = this;
        PresentViewController(picker, true, null);
    }

    [Export("documentPicker:didPickDocumentsAtURLs:")]
    public void DidPickDocument(UIDocumentPickerViewController controller, NSUrl[] urls)
    {
        if (urls.Length == 0 || string.IsNullOrEmpty(urls[0].Path)) return;
        string zipPath = urls[0].Path!;
        _importBtn.Enabled = false;
        _logView.Text = $"Extracting {Path.GetFileName(zipPath)} into Documents/GameData/...\nPlease wait...";

        Task.Run(() =>
        {
            try
            {
                string gameDataDir = Path.Combine(HostLogger.DocumentsDir, "GameData");
                Directory.CreateDirectory(gameDataDir);
                ZipFile.ExtractToDirectory(zipPath, gameDataDir, overwriteFiles: true);
                HostLogger.Log($"Imported archive {Path.GetFileName(zipPath)} -> {gameDataDir}");
                InvokeOnMainThread(() =>
                {
                    _importBtn.Enabled = true;
                    RefreshStatus();
                });
            }
            catch (Exception ex)
            {
                HostLogger.Log($"Import failed: {ex}");
                InvokeOnMainThread(() =>
                {
                    _importBtn.Enabled = true;
                    _logView.Text = $"Import error: {ex.Message}";
                });
            }
        });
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
        LogPath = Path.Combine(errDir, "SMAPI-iOS-boot.txt");
        PrevLogPath = Path.Combine(errDir, "SMAPI-iOS-prev.txt");

        if (File.Exists(LogPath))
        {
            try { File.Copy(LogPath, PrevLogPath, overwrite: true); } catch { }
        }

        _writer = new StreamWriter(new FileStream(LogPath, FileMode.Create, FileAccess.Write, FileShare.ReadWrite))
        {
            AutoFlush = true
        };
        _writer.WriteLine($"=== StardewMobileHost v0.2.10 Boot ({DateTime.UtcNow:O}) ===");

        // Mirror Console.WriteLine / Console.Error from StardewValley directly into our log file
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
