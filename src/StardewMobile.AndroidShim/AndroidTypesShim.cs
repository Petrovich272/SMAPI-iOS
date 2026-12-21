using System.Globalization;
using StardewMobile.AndroidShim;

namespace Java.Interop
{
    public interface IJavaPeerable : IDisposable
    {
        IntPtr Handle { get; }
    }
}

namespace Android.Runtime
{
    public interface IJavaObject : IDisposable
    {
        IntPtr Handle { get; }
    }

    [AttributeUsage(AttributeTargets.All)]
    public sealed class GeneratedEnumAttribute : Attribute
    {
        public GeneratedEnumAttribute() { }
    }
}

namespace Java.Lang
{
    public class Object : Android.Runtime.IJavaObject, Java.Interop.IJavaPeerable
    {
        public IntPtr Handle { get; protected set; } = IntPtr.Zero;
        public virtual void Dispose() { }
    }

    public class IllegalArgumentException : Exception
    {
        public IllegalArgumentException() { }
        public IllegalArgumentException(string message) : base(message) { }
    }

    public sealed class Runtime
    {
        private static readonly Runtime _instance = new();
        public static Runtime GetRuntime() => _instance;
        public long MaxMemory() => 2L * 1024 * 1024 * 1024;
        public long TotalMemory() => GC.GetTotalMemory(false);
        public long FreeMemory() => Math.Max(0, MaxMemory() - TotalMemory());
        public int AvailableProcessors() => System.Environment.ProcessorCount;
    }
}

namespace Java.Util
{
    public class Locale : Java.Lang.Object
    {
        public static Locale Default => new(CultureInfo.CurrentUICulture.TwoLetterISOLanguageName);
        public string Language { get; }
        public Locale(string language) => Language = language;
    }

    namespace Jar
    {
        public class JarFile : Java.Lang.Object { }
        public class Attributes : Java.Lang.Object { }
    }
}

namespace Java.Time
{
    public class Instant : Java.Lang.Object { }
}

namespace Java.IO
{
    public abstract class OutputStream : Java.Lang.Object
    {
        public abstract void Write(byte[] buffer, int offset, int count);
        public virtual void Close() => Dispose();
    }

    public class FileOutputStream : OutputStream
    {
        private readonly FileStream _stream;
        public FileOutputStream(string path)
        {
            string? dir = System.IO.Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            _stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read);
        }
        public override void Write(byte[] buffer, int offset, int count) => _stream.Write(buffer, offset, count);
        public override void Close() { _stream.Flush(); _stream.Close(); }
        public override void Dispose() { _stream.Dispose(); base.Dispose(); }
    }

    public class File : Java.Lang.Object
    {
        public string AbsolutePath { get; }
        public string Path => AbsolutePath;
        public string CanonicalPath => System.IO.Path.GetFullPath(AbsolutePath);
        public string Name => System.IO.Path.GetFileName(AbsolutePath);

        public long UsableSpace
        {
            get
            {
                try
                {
                    var root = System.IO.Path.GetPathRoot(CanonicalPath);
                    if (!string.IsNullOrEmpty(root))
                        return new DriveInfo(root).AvailableFreeSpace;
                }
                catch { }
                return 4L * 1024 * 1024 * 1024; // Safe 4 GB fallback on iOS sandbox
            }
        }

        public File(string path) => AbsolutePath = path;
        public File(File parent, string child) => AbsolutePath = System.IO.Path.Combine(parent.AbsolutePath, child);
        public bool Exists() => System.IO.File.Exists(AbsolutePath) || Directory.Exists(AbsolutePath);
        public bool Mkdirs() { Directory.CreateDirectory(AbsolutePath); return true; }
        public override string ToString() => AbsolutePath;
    }
}

namespace Android.Graphics
{
    public class Point : Java.Lang.Object
    {
        public int X { get; set; }
        public int Y { get; set; }
        public Point() { }
        public Point(int x, int y) { X = x; Y = y; }
    }
}

namespace Android.Net
{
    public class Uri : Java.Lang.Object
    {
        public string Raw { get; }
        public string? LastPathSegment
        {
            get
            {
                if (string.IsNullOrEmpty(Raw)) return null;
                var trimmed = Raw.TrimEnd('/');
                int idx = trimmed.LastIndexOf('/');
                return idx >= 0 ? trimmed[(idx + 1)..] : trimmed;
            }
        }

        private Uri(string raw) => Raw = raw;
        public static Uri Parse(string uriString) => new(uriString ?? string.Empty);
        public static Uri FromParts(string scheme, string ssp, string? fragment) =>
            new($"{scheme}:{ssp}{(string.IsNullOrEmpty(fragment) ? "" : "#" + fragment)}");
        public override string ToString() => Raw;
    }
}

namespace Android.Util
{
    public static class Log
    {
        public static int Debug(string? tag, string? msg)
        {
            Console.WriteLine($"[{tag ?? "SMAPI"}] {msg}");
            return 0;
        }
        public static int Info(string? tag, string? msg) => Debug(tag, msg);
        public static int Warn(string? tag, string? msg) => Debug(tag, msg);
        public static int Error(string? tag, string? msg) => Debug(tag, msg);
    }

    public interface IAttributeSet { }

    public enum DisplayMetricsDensity
    {
        Low = 120,
        Medium = 160,
        High = 240,
        Xhigh = 320,
        Xxhigh = 480,
        Xxxhigh = 640
    }

    public class DisplayMetrics : Java.Lang.Object
    {
        public int WidthPixels { get; set; }
        public int HeightPixels { get; set; }
        public float Density { get; set; }
        public DisplayMetricsDensity DensityDpi { get; set; }
        public float Xdpi { get; set; }
        public float Ydpi { get; set; }

        public DisplayMetrics()
        {
            var (w, h, scale) = IosMobilePlatformBridge.GetDisplayMetrics();
            WidthPixels = w;
            HeightPixels = h;
            Density = scale;
            int dpi = (int)(scale * 160f);
            DensityDpi = (DisplayMetricsDensity)dpi;
            Xdpi = dpi;
            Ydpi = dpi;
        }
    }
}

namespace Android.Content.Res
{
    public class Configuration : Java.Lang.Object
    {
        public int Orientation { get; set; } = 2; // LANDSCAPE
        public int ScreenWidthDp { get; set; } = 844;
        public int ScreenHeightDp { get; set; } = 390;
    }

    public class Resources : Java.Lang.Object
    {
        public Android.Util.DisplayMetrics DisplayMetrics { get; } = new();
        public Configuration Configuration { get; } = new();
    }
}

namespace Android.Content.PM
{
    [Flags]
    public enum ConfigChanges
    {
        None = 0,
        Keyboard = 0x0010,
        KeyboardHidden = 0x0020,
        Orientation = 0x0080,
        ScreenLayout = 0x0100,
        UiMode = 0x0200,
        ScreenSize = 0x0400,
        SmallestScreenSize = 0x0800
    }

    public enum LaunchMode { Standard = 0, SingleTop = 1, SingleTask = 2, SingleInstance = 3 }
    public enum PackageInfoFlags { None = 0 }
    public enum PackageInfoFlagsLong : long { None = 0 }
    public enum Permission { Granted = 0, Denied = -1 }

    public enum ScreenOrientation
    {
        Unspecified = -1,
        Landscape = 0,
        Portrait = 1,
        SensorLandscape = 6,
        SensorPortrait = 7,
        UserLandscape = 11
    }

    public class PackageInfo : Java.Lang.Object
    {
        public string PackageName { get; set; } = "com.chucklefish.stardewvalley";
        public string VersionName { get; set; } = "1.6.15.3";
        public int VersionCode { get; set; } = 245;
        public long LongVersionCode => VersionCode;
    }

    public class PackageManager : Java.Lang.Object
    {
        public sealed class PackageInfoFlags : Java.Lang.Object
        {
            public long Value { get; }
            private PackageInfoFlags(long v) => Value = v;
            public static PackageInfoFlags Of(PackageInfoFlagsLong flags) => new((long)flags);
        }

        public Permission CheckPermission(string permName, string pkgName) => Permission.Granted;
        public PackageInfo GetPackageInfo(string packageName, Android.Content.PM.PackageInfoFlags flags) => new() { PackageName = packageName };
        public PackageInfo GetPackageInfo(string packageName, PackageInfoFlags flags) => new() { PackageName = packageName };
    }
}

namespace Android.Content
{
    [Flags]
    public enum ActivityFlags
    {
        None = 0,
        GrantReadUriPermission = 0x00000001,
        GrantWriteUriPermission = 0x00000002,
        GrantPersistableUriPermission = 0x00000040,
        NewTask = 0x10000000
    }

    public class DialogClickEventArgs : EventArgs
    {
        public int Which { get; }
        public DialogClickEventArgs(int which) => Which = which;
    }

    public class Intent : Java.Lang.Object
    {
        public string? Action { get; private set; }
        public Android.Net.Uri? Data { get; private set; }
        public ActivityFlags Flags { get; private set; }

        public Intent() { }
        public Intent(string action) => Action = action;
        public Intent(string action, Android.Net.Uri uri) { Action = action; Data = uri; }
        public Intent SetAction(string action) { Action = action; return this; }
        public Intent SetData(Android.Net.Uri data) { Data = data; return this; }
        public Intent AddFlags(ActivityFlags flags) { Flags |= flags; return this; }
    }

    public class ContentResolver : Java.Lang.Object
    {
        public Stream? OpenInputStream(Android.Net.Uri uri)
        {
            string p = uri.Raw.StartsWith("file://", StringComparison.OrdinalIgnoreCase) ? uri.Raw[7..] : uri.Raw;
            return System.IO.File.Exists(p) ? System.IO.File.OpenRead(p) : null;
        }
    }

    public interface ISharedPreferences
    {
        string? GetString(string key, string? defValue);
        bool GetBoolean(string key, bool defValue);
        int GetInt(string key, int defValue);
        float GetFloat(string key, float defValue);
        bool Contains(string key);
        ISharedPreferencesEditor Edit();
    }

    public interface ISharedPreferencesEditor
    {
        ISharedPreferencesEditor PutString(string key, string? value);
        ISharedPreferencesEditor PutBoolean(string key, bool value);
        ISharedPreferencesEditor PutInt(string key, int value);
        ISharedPreferencesEditor PutFloat(string key, float value);
        ISharedPreferencesEditor Remove(string key);
        ISharedPreferencesEditor Clear();
        bool Commit();
        void Apply();
    }

    internal sealed class IosSharedPreferences : ISharedPreferences, ISharedPreferencesEditor
    {
        private readonly Dictionary<string, object?> _fallback = new();
        private readonly string _prefix;

        public IosSharedPreferences(string name) => _prefix = $"sdv_pref_{name}_";

        public string? GetString(string key, string? defValue)
        {
#if IOS
            return Foundation.NSUserDefaults.StandardUserDefaults.StringForKey(_prefix + key) ?? defValue;
#else
            return _fallback.TryGetValue(_prefix + key, out var v) ? v as string ?? defValue : defValue;
#endif
        }

        public bool GetBoolean(string key, bool defValue)
        {
#if IOS
            var ud = Foundation.NSUserDefaults.StandardUserDefaults;
            return ud.ValueForKey(new Foundation.NSString(_prefix + key)) != null
                ? ud.BoolForKey(_prefix + key)
                : defValue;
#else
            return _fallback.TryGetValue(_prefix + key, out var v) && v is bool b ? b : defValue;
#endif
        }

        public int GetInt(string key, int defValue)
        {
#if IOS
            var ud = Foundation.NSUserDefaults.StandardUserDefaults;
            return ud.ValueForKey(new Foundation.NSString(_prefix + key)) != null
                ? (int)ud.IntForKey(_prefix + key)
                : defValue;
#else
            return _fallback.TryGetValue(_prefix + key, out var v) && v is int i ? i : defValue;
#endif
        }

        public float GetFloat(string key, float defValue)
        {
#if IOS
            var ud = Foundation.NSUserDefaults.StandardUserDefaults;
            return ud.ValueForKey(new Foundation.NSString(_prefix + key)) != null
                ? ud.FloatForKey(_prefix + key)
                : defValue;
#else
            return _fallback.TryGetValue(_prefix + key, out var v) && v is float f ? f : defValue;
#endif
        }

        public bool Contains(string key)
        {
#if IOS
            return Foundation.NSUserDefaults.StandardUserDefaults.ValueForKey(new Foundation.NSString(_prefix + key)) != null;
#else
            return _fallback.ContainsKey(_prefix + key);
#endif
        }

        public ISharedPreferencesEditor Edit() => this;

        public ISharedPreferencesEditor PutString(string key, string? value)
        {
#if IOS
            if (value == null) Foundation.NSUserDefaults.StandardUserDefaults.RemoveObject(_prefix + key);
            else Foundation.NSUserDefaults.StandardUserDefaults.SetString(value, _prefix + key);
#else
            _fallback[_prefix + key] = value;
#endif
            return this;
        }

        public ISharedPreferencesEditor PutBoolean(string key, bool value)
        {
#if IOS
            Foundation.NSUserDefaults.StandardUserDefaults.SetBool(value, _prefix + key);
#else
            _fallback[_prefix + key] = value;
#endif
            return this;
        }

        public ISharedPreferencesEditor PutInt(string key, int value)
        {
#if IOS
            Foundation.NSUserDefaults.StandardUserDefaults.SetInt(value, _prefix + key);
#else
            _fallback[_prefix + key] = value;
#endif
            return this;
        }

        public ISharedPreferencesEditor PutFloat(string key, float value)
        {
#if IOS
            Foundation.NSUserDefaults.StandardUserDefaults.SetFloat(value, _prefix + key);
#else
            _fallback[_prefix + key] = value;
#endif
            return this;
        }

        public ISharedPreferencesEditor Remove(string key)
        {
#if IOS
            Foundation.NSUserDefaults.StandardUserDefaults.RemoveObject(_prefix + key);
#else
            _fallback.Remove(_prefix + key);
#endif
            return this;
        }

        public ISharedPreferencesEditor Clear() { _fallback.Clear(); return this; }

        public bool Commit()
        {
#if IOS
            return Foundation.NSUserDefaults.StandardUserDefaults.Synchronize();
#else
            return true;
#endif
        }

        public void Apply() => Commit();
    }

    public class Context : Java.Lang.Object
    {
        public virtual string PackageName => "com.stardewmobile.ios.smapi";
        public virtual Android.Content.Res.Resources Resources { get; } = new();
        public virtual Android.Content.PM.PackageManager PackageManager { get; } = new();
        public virtual ContentResolver ContentResolver { get; } = new();
        public virtual Java.IO.File FilesDir => new(IosMobilePlatformBridge.GetDocumentsRoot());
        public virtual Java.IO.File CacheDir => new(System.IO.Path.Combine(IosMobilePlatformBridge.GetDocumentsRoot(), "..", "Library", "Caches"));
        public virtual Context ApplicationContext => this;

        public virtual Java.IO.File GetExternalFilesDir(string? type)
        {
            string root = IosMobilePlatformBridge.GetDocumentsRoot();
            string path = string.IsNullOrEmpty(type) ? root : System.IO.Path.Combine(root, type);
            Directory.CreateDirectory(path);
            return new Java.IO.File(path);
        }

        public virtual ISharedPreferences GetSharedPreferences(string name, int mode = 0) =>
            new IosSharedPreferences(name);

        public virtual Android.Content.PM.Permission CheckSelfPermission(string permission) =>
            Android.Content.PM.Permission.Granted;

        public virtual Java.Lang.Object? GetSystemService(string name) => name switch
        {
            "vibrator" => new Android.OS.Vibrator(),
            "power" => new Android.OS.PowerManager(),
            "window" => new Android.Views.IosWindowManager(),
            "activity" => new Android.App.ActivityManager(),
            _ => null
        };

        public virtual void StartActivity(Intent intent)
        {
            Console.WriteLine($"[StardewMobile.AndroidShim] StartActivity({intent.Action}, {intent.Data})");
        }
    }

    public class ContextWrapper : Context
    {
        public Context BaseContext => this;
    }
}

namespace Android.Preferences
{
    public static class PreferenceManager
    {
        private static readonly Android.Content.ISharedPreferences _default = new Android.Content.IosSharedPreferences("default");
        public static Android.Content.ISharedPreferences GetDefaultSharedPreferences(Android.Content.Context? context) => _default;
    }
}

namespace Android.OS
{
    public enum BuildVersionCodes
    {
        Kitkat = 19,
        Lollipop = 21,
        M = 23,
        N = 24,
        O = 26,
        P = 28,
        Q = 29,
        R = 30,
        S = 31,
        Tiramisu = 33,
        UpsideDownCake = 34
    }

    public class Bundle : Java.Lang.Object { }

    public class PowerManager : Java.Lang.Object
    {
        public bool IsInteractive => true;
    }

    public static class Process
    {
        public static int MyPid() => System.Environment.ProcessId;
        public static void KillProcess(int pid) => System.Environment.Exit(0);
    }

    public static class Build
    {
        public static string Model =>
#if IOS
            UIKit.UIDevice.CurrentDevice.Model;
#else
            "iPhone-Shim";
#endif
        public static string Manufacturer => "Apple";
        public static string Brand => "Apple";
        public static string Device => Model;

        public static class VERSION
        {
            public static BuildVersionCodes SdkInt => BuildVersionCodes.UpsideDownCake;
            public static string Release =>
#if IOS
                UIKit.UIDevice.CurrentDevice.SystemVersion;
#else
                "18.0";
#endif
        }
    }

    public static class Environment
    {
        public static string DirectoryPictures => "Pictures";
        public static Java.IO.File ExternalStorageDirectory => new(IosMobilePlatformBridge.GetDocumentsRoot());
        public static string ExternalStorageState => "mounted";

        public static Java.IO.File GetExternalStoragePublicDirectory(string type)
        {
            // Never report an old Android 1.4 "StardewValley" folder to migrate on iOS
            if (string.Equals(type, "StardewValley", StringComparison.OrdinalIgnoreCase))
                return new Java.IO.File(System.IO.Path.Combine(IosMobilePlatformBridge.GetDocumentsRoot(), "__no_android_migration__"));
            string path = System.IO.Path.Combine(IosMobilePlatformBridge.GetDocumentsRoot(), type ?? "Public");
            return new Java.IO.File(path);
        }
    }

    public class VibrationEffect : Java.Lang.Object
    {
        public long DurationMs { get; }
        public int Amplitude { get; }
        private VibrationEffect(long ms, int amp) { DurationMs = ms; Amplitude = amp; }
        public static VibrationEffect CreateOneShot(long milliseconds, int amplitude) => new(milliseconds, amplitude);
    }

    public class Vibrator : Java.Lang.Object
    {
        public bool HasVibrator => true;
        public void Vibrate(long milliseconds) => IosMobilePlatformBridge.VibrateShort();
        public void Vibrate(VibrationEffect effect) => IosMobilePlatformBridge.VibrateShort();
        public void Cancel() { }
    }
}

namespace Android.Views
{
    [Flags]
    public enum GravityFlags { NoGravity = 0, Center = 0x11, Top = 0x30, Bottom = 0x50, Left = 0x03, Right = 0x05 }
    public enum LayoutInDisplayCutoutMode { Default = 0, ShortEdges = 1, Never = 2, Always = 3 }
    [Flags]
    public enum StatusBarVisibility { Visible = 0, LowProfile = 1, HideNavigation = 2, Fullscreen = 4, LayoutStable = 256, LayoutHideNavigation = 512, LayoutFullscreen = 1024, Immersive = 2048, ImmersiveSticky = 4096 }
    public enum ViewStates { Visible = 0, Invisible = 4, Gone = 8 }
    public enum WindowFeatures { NoTitle = 1 }
    [Flags]
    public enum WindowManagerFlags { KeepScreenOn = 0x80, Fullscreen = 0x400, ForceNotFullscreen = 0x800, TranslucentStatus = 0x04000000, TranslucentNavigation = 0x08000000 }

    public class DisplayCutout : Java.Lang.Object
    {
        public int SafeInsetLeft { get; }
        public int SafeInsetRight { get; }

        public DisplayCutout()
        {
            var (left, right) = IosMobilePlatformBridge.GetSafeHorizontalInsets();
            SafeInsetLeft = left;
            SafeInsetRight = right;
        }
    }

    public class WindowInsets : Java.Lang.Object
    {
        public DisplayCutout DisplayCutout { get; } = new();
    }

    public class Display : Java.Lang.Object
    {
        public void GetRealMetrics(Android.Util.DisplayMetrics outMetrics)
        {
            var (w, h, scale) = IosMobilePlatformBridge.GetDisplayMetrics();
            outMetrics.WidthPixels = w;
            outMetrics.HeightPixels = h;
            outMetrics.Density = scale;
            int dpi = (int)(scale * 160f);
            outMetrics.DensityDpi = (Android.Util.DisplayMetricsDensity)dpi;
            outMetrics.Xdpi = dpi;
            outMetrics.Ydpi = dpi;
        }

        public void GetRealSize(Android.Graphics.Point outSize)
        {
            var (w, h, _) = IosMobilePlatformBridge.GetDisplayMetrics();
            outSize.X = w;
            outSize.Y = h;
        }
    }

    public interface IWindowManager
    {
        Display DefaultDisplay { get; }
    }

    internal sealed class IosWindowManager : Java.Lang.Object, IWindowManager
    {
        public Display DefaultDisplay { get; } = new();
    }

    public class WindowManagerLayoutParams : Java.Lang.Object
    {
        public LayoutInDisplayCutoutMode LayoutInDisplayCutoutMode { get; set; }
    }

    public class View : Java.Lang.Object
    {
        public WindowInsets RootWindowInsets { get; } = new();
        public StatusBarVisibility SystemUiVisibility { get; set; }
        public ViewStates Visibility { get; set; }
        public T? FindViewById<T>(int id) where T : View => null;
    }

    public class ViewGroup : View
    {
        public class LayoutParams : Java.Lang.Object
        {
            public int Width { get; set; }
            public int Height { get; set; }
            public LayoutParams(int width, int height) { Width = width; Height = height; }
        }

        public void AddView(View child, LayoutParams @params) { }
        public void RemoveView(View view) { }
    }

    public class Window : Java.Lang.Object
    {
        public View DecorView { get; } = new();
        public WindowManagerLayoutParams Attributes { get; } = new();
        public void SetFlags(WindowManagerFlags flags, WindowManagerFlags mask) { }
        public void ClearFlags(WindowManagerFlags flags) { }
    }
}

namespace Android.Widget
{
    public enum ToastLength { Short = 0, Long = 1 }

    public class FrameLayout : Android.Views.ViewGroup
    {
        public new class LayoutParams : Android.Views.ViewGroup.LayoutParams
        {
            public Android.Views.GravityFlags Gravity { get; set; }
            public LayoutParams(int width, int height) : base(width, height) { }
        }
    }

    public class ProgressBar : Android.Views.View
    {
        public ProgressBar(Android.Content.Context? context, Android.Util.IAttributeSet? attrs, int defStyleAttr) { }
    }

    public class Toast : Java.Lang.Object
    {
        private readonly string _text;
        private Toast(string text) => _text = text;
        public static Toast MakeText(Android.Content.Context? context, string text, ToastLength duration) => new(text);
        public void Show() => Console.WriteLine($"[iOS Toast] {_text}");
    }
}

namespace Android.App
{
    public enum Result { Canceled = 0, Ok = -1, FirstUser = 1 }

    public class PendingIntent : Java.Lang.Object { }

    [AttributeUsage(AttributeTargets.Class)]
    public sealed class ActivityAttribute : Attribute
    {
        public string? Label { get; set; }
        public bool MainLauncher { get; set; }
        public string? Icon { get; set; }
        public string? Theme { get; set; }
        public bool AlwaysRetainTaskState { get; set; }
        public Android.Content.PM.LaunchMode LaunchMode { get; set; }
        public Android.Content.PM.ScreenOrientation ScreenOrientation { get; set; }
        public Android.Content.PM.ConfigChanges ConfigurationChanges { get; set; }
        public bool Exported { get; set; }
        public ActivityAttribute() { }
    }

    [AttributeUsage(AttributeTargets.Class | AttributeTargets.Assembly, AllowMultiple = true)]
    public sealed class MetaDataAttribute : Attribute
    {
        public string Name { get; }
        public string? Value { get; set; }
        public MetaDataAttribute(string name) => Name = name;
    }

    public class Dialog : Java.Lang.Object
    {
        protected string? TitleText;
        protected string? MessageText;
        protected string? PositiveText;
        protected EventHandler<Android.Content.DialogClickEventArgs>? PositiveHandler;
        protected string? NegativeText;
        protected EventHandler<Android.Content.DialogClickEventArgs>? NegativeHandler;

        public virtual void Show()
        {
#if IOS
            UIKit.UIApplication.SharedApplication.InvokeOnMainThread(() =>
            {
                var rootVc = UIKit.UIApplication.SharedApplication.ConnectedScenes
                    .OfType<UIKit.UIWindowScene>()
                    .SelectMany(s => s.Windows)
                    .FirstOrDefault(w => w.IsKeyWindow)?.RootViewController;
                if (rootVc == null) return;
                var alert = UIKit.UIAlertController.Create(TitleText ?? "", MessageText ?? "", UIKit.UIAlertControllerStyle.Alert);
                if (!string.IsNullOrEmpty(PositiveText))
                    alert.AddAction(UIKit.UIAlertAction.Create(PositiveText, UIKit.UIAlertActionStyle.Default, _ => PositiveHandler?.Invoke(this, new(-1))));
                if (!string.IsNullOrEmpty(NegativeText))
                    alert.AddAction(UIKit.UIAlertAction.Create(NegativeText, UIKit.UIAlertActionStyle.Cancel, _ => NegativeHandler?.Invoke(this, new(-2))));
                rootVc.PresentViewController(alert, true, null);
            });
#else
            Console.WriteLine($"[iOS AlertDialog] {TitleText}: {MessageText}");
#endif
        }
    }

    public class AlertDialog : Dialog
    {
        public class Builder : Java.Lang.Object
        {
            private readonly AlertDialog _dialog = new();
            public Builder(Android.Content.Context? context) { }
            public Builder SetTitle(string title) { _dialog.TitleText = title; return this; }
            public Builder SetMessage(string message) { _dialog.MessageText = message; return this; }
            public Builder SetCancelable(bool cancelable) => this;
            public Builder SetPositiveButton(string text, EventHandler<Android.Content.DialogClickEventArgs>? handler)
            {
                _dialog.PositiveText = text;
                _dialog.PositiveHandler = handler;
                return this;
            }
            public Builder SetNegativeButton(string text, EventHandler<Android.Content.DialogClickEventArgs>? handler)
            {
                _dialog.NegativeText = text;
                _dialog.NegativeHandler = handler;
                return this;
            }
            public AlertDialog Create() => _dialog;
        }
    }

    public class Application : Android.Content.ContextWrapper
    {
        public static Android.Content.Context Context { get; } = new Application();
    }

    public abstract class Service : Android.Content.ContextWrapper
    {
        public const string ActivityService = "activity";
    }

    public class ActivityManager : Java.Lang.Object
    {
        public class MemoryInfo : Java.Lang.Object
        {
            public long TotalMem { get; set; }
            public long AvailMem { get; set; }
            public bool LowMemory { get; set; }
        }

        public void GetMemoryInfo(MemoryInfo outInfo)
        {
            var gcInfo = GC.GetGCMemoryInfo();
            outInfo.TotalMem = gcInfo.TotalAvailableMemoryBytes > 0 ? gcInfo.TotalAvailableMemoryBytes : 4L * 1024 * 1024 * 1024;
            long used = GC.GetTotalMemory(false);
            outInfo.AvailMem = Math.Max(0, outInfo.TotalMem - used);
            outInfo.LowMemory = outInfo.AvailMem < 256L * 1024 * 1024;
        }
    }

    public class Activity : Android.Content.ContextWrapper
    {
        public static Activity? CurrentHost { get; set; }

        public bool IsFinishing { get; protected set; }
        public Android.Views.Window Window { get; } = new();
        public Android.Views.IWindowManager WindowManager { get; } = new Android.Views.IosWindowManager();
        public Android.Content.PM.ScreenOrientation RequestedOrientation { get; set; }

        public virtual bool RequestWindowFeature(Android.Views.WindowFeatures featureId) => true;
        public virtual void SetContentView(Android.Views.View? view) { }
        public virtual void RequestPermissions(string[] permissions, int requestCode) { }
        public virtual bool ShouldShowRequestPermissionRationale(string permission) => false;
        public virtual void StartActivityForResult(Android.Content.Intent intent, int requestCode) { }
        protected virtual void OnActivityResult(int requestCode, Result resultCode, Android.Content.Intent? data) { }
        protected virtual void OnStop() { }
        public virtual void OnWindowFocusChanged(bool hasFocus) { }

        public virtual void RunOnUiThread(Action action)
        {
#if IOS
            UIKit.UIApplication.SharedApplication.InvokeOnMainThread(action);
#else
            action();
#endif
        }

        public virtual void Finish()
        {
            IsFinishing = true;
            Console.WriteLine("[StardewMobile.AndroidShim] Activity.Finish() requested.");
        }

        public virtual void FinishAndRemoveTask() => Finish();
    }
}

namespace AndroidX.DocumentFile.Provider
{
    public class DocumentFile : Java.Lang.Object
    {
        private readonly string _path;
        private DocumentFile(string path) => _path = path;

        public string Name => System.IO.Path.GetFileName(_path);
        public bool IsDirectory => Directory.Exists(_path);
        public bool Exists() => Directory.Exists(_path) || File.Exists(_path);
        public Android.Net.Uri Uri => Android.Net.Uri.Parse("file://" + _path);

        public static DocumentFile? FromTreeUri(Android.Content.Context? context, Android.Net.Uri uri)
        {
            string p = uri.Raw.StartsWith("file://", StringComparison.OrdinalIgnoreCase) ? uri.Raw[7..] : uri.Raw;
            return new DocumentFile(p);
        }

        public DocumentFile[] ListFiles()
        {
            if (!Directory.Exists(_path)) return Array.Empty<DocumentFile>();
            return Directory.EnumerateFileSystemEntries(_path).Select(e => new DocumentFile(e)).ToArray();
        }
    }
}

namespace Com.Google.Licensingservicehelper
{
    public interface ILicensingServiceCallback
    {
        void Allow(int reason);
        void DontAllow(int reason);
        void ApplicationError(int errorCode);
    }

    /// <summary>
    /// No-op on iOS (Google Play Licensing does not exist on iOS; user provides legally owned game assets).
    /// </summary>
    public class LicensingServiceHelper : Java.Lang.Object
    {
        public LicensingServiceHelper(Android.Content.Context? context, string? publicKey) { }
        public void CheckLicense(ILicensingServiceCallback? callback) => callback?.Allow(256);
        public void OnDestroy() { }
        public void ShowPaywall(Android.App.PendingIntent? intent) { }
    }
}

namespace _Microsoft.Android.Resource.Designer
{
    public class ResourceConstant { }
}

namespace Android.Provider
{
    public static class Settings
    {
        public static class Global
        {
            public const string AdbEnabled = "adb_enabled";
            public static int GetInt(Android.Content.ContentResolver? cr, string name, int def) => def;
        }
    }

    public static class CalendarContract { }
}

namespace Android.Renderscripts
{
    public class RenderScript : Java.Lang.Object { }
    public class ScriptGroup : Java.Lang.Object { }
}

namespace StardewMobile.AndroidShim
{
    /// <summary>
    /// Compatibility targets for the 7 Stardew-custom / Android-only MonoGame members
    /// that do not exist in standard NuGet MonoGame.Framework.iOS 3.8.2.
    /// </summary>
    public static class MonoGameCompatShim
    {
        private sealed class ImageDims { public int W; public int H; }
        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<object, ImageDims> _dims = new();

        public static float TextureTuckAmount = 0.001f;
        public static Action<object, EventHandler<EventArgs>>? OnAddExiting;
        public static Action<object>? OnAudioEngineUpdate;
        public static Action<object>? OnCuePlay;
        public static Action<object, string>? OnSoundBankPlayCue;

        public static Microsoft.Xna.Framework.AndroidGameActivity? GetActivity() =>
            Android.App.Activity.CurrentHost as Microsoft.Xna.Framework.AndroidGameActivity;

        public static void SafeAudioEngineUpdate(object? engine)
        {
            if (engine == null) return;
            try { OnAudioEngineUpdate?.Invoke(engine); } catch (NotImplementedException) { } catch { }
        }

        public static void SafeCuePlay(object? cue)
        {
            if (cue == null) return;
            try { OnCuePlay?.Invoke(cue); } catch (NotImplementedException) { } catch { }
        }

        public static void SafePlayCue(object? soundBank, string? name)
        {
            if (soundBank == null || string.IsNullOrEmpty(name)) return;
            try { OnSoundBankPlayCue?.Invoke(soundBank, name); } catch (NotImplementedException) { } catch { }
        }

        public static void AddExiting(object? game, EventHandler<EventArgs>? handler)
        {
            if (game != null && handler != null)
                OnAddExiting?.Invoke(game, handler);
        }

        public static void RemoveExiting(object? game, EventHandler<EventArgs>? handler) { }
        public static void AddTextInput(object? window, Delegate? handler) { }
        public static void RemoveTextInput(object? window, Delegate? handler) { }

        public static void SetImageSize(object? texture, int width, int height)
        {
            if (texture == null) return;
            var d = _dims.GetOrCreateValue(texture);
            d.W = width;
            d.H = height;
        }

        public static bool TryGetImageSize(object? texture, out int width, out int height)
        {
            if (texture != null && _dims.TryGetValue(texture, out var d) && d.W > 0 && d.H > 0)
            {
                width = d.W;
                height = d.H;
                return true;
            }
            width = 0;
            height = 0;
            return false;
        }
    }

    /// <summary>
    /// Managed hook target for 0Harmony.dll PatchTools.DetourMethod on iOS (0% JIT Mono Interpreter detours).
    /// Bound at startup by StardewMobileHost.iOS.HarmonyNativeBridge.
    /// </summary>
    public static class IosHarmonyBridge
    {
        public static Action<System.Reflection.MethodBase, System.Reflection.MethodBase>? OnDetourMethod;
        public static Action<System.Reflection.MethodBase>? OnUndetourMethod;
        public static Action<System.Reflection.MethodBase>? OnAllowMethod;
        public static Action<System.Reflection.FieldInfo>? OnAllowField;

        public static void DetourMethod(System.Reflection.MethodBase original, System.Reflection.MethodBase replacement)
        {
            if (OnDetourMethod == null)
                throw new PlatformNotSupportedException("IosHarmonyBridge.OnDetourMethod is not bound.");
            OnDetourMethod(original, replacement);
        }

        public static void UndetourMethod(System.Reflection.MethodBase original) =>
            OnUndetourMethod?.Invoke(original);

        public static void AllowMethod(System.Reflection.MethodBase method) =>
            OnAllowMethod?.Invoke(method);

        public static void AllowField(System.Reflection.FieldInfo field) =>
            OnAllowField?.Invoke(field);
    }
}

namespace Microsoft.Xna.Framework
{
    /// <summary>
    /// Shim base class for Android StardewValley.MainActivity when hosted on iOS MonoGame.
    /// Only Microsoft.Xna.Framework.AndroidGameActivity is redirected here by AndroidToIosRewriter.
    /// </summary>
    public class AndroidGameActivity : Android.App.Activity
    {
        protected virtual void OnCreate(Android.OS.Bundle? bundle) { }
        protected virtual void OnResume() { }
        protected virtual void OnPause() { }
        protected virtual void OnDestroy() { }
    }
}
