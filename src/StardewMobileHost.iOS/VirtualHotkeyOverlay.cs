using System.Reflection;
using System.Runtime.Loader;
using System.Text.Json;
using CoreGraphics;
using Foundation;
using UIKit;

namespace StardewMobileHost.iOS;

internal sealed record HotkeyEntry(string KeyTitle, string Subtitle, string SButtonExpr, bool IsCustom);

/// <summary>
/// Native Apple HIG floating hotkey HUD for iOS SMAPI:
/// - Shows ONLY real keybinds detected from enabled Mods/*/config.json (+ user-added custom keys)
/// - Supports top-level keybinds (CJB Cheats Menu, CJB Item Spawner, UI Info Suite 2)
///   AND nested Controls/Keys objects (Lookup Anything, Chests Anywhere, Automate, Tractor Mod, TimeSpeed)
/// - Supports multi-key chords like "LeftControl + P"
/// - Clean translucent SystemMaterialDark frosted glass with SF Symbols, drag & corner resize
/// </summary>
internal static class VirtualHotkeyOverlay
{
    internal const string FloatingButtonPrefKey = "smapi_pref_floating_hotkey_btn_v8";

    private static PassthroughOverlayWindow? _overlayWindow;
    private static HotkeyOverlayViewController? _controller;
    private static MethodInfo? _overrideButtonMethod;
    private static Type? _sButtonType;
    private static readonly HashSet<IntPtr> _gestureWindows = new();
    private static readonly ThreeFingerGestureDelegate _gestureDelegate = new();
    private static NSObject? _keyWindowObs;

    public static bool GetFloatingButtonEnabled()
    {
        var ud = NSUserDefaults.StandardUserDefaults;
        if (ud.ValueForKey(new NSString(FloatingButtonPrefKey)) == null)
            return false; // Clean screen by default — 3-finger tap opens hotkeys
        return ud.BoolForKey(FloatingButtonPrefKey);
    }

    public static void SetFloatingButtonEnabled(bool enabled)
    {
        var ud = NSUserDefaults.StandardUserDefaults;
        ud.SetBool(enabled, FloatingButtonPrefKey);
        ud.Synchronize();
        UIApplication.SharedApplication.BeginInvokeOnMainThread(() => _controller?.UpdateFloatingButtonVisibility());
    }

    public static void Install()
    {
        UIApplication.SharedApplication.BeginInvokeOnMainThread(() =>
        {
            if (_overlayWindow != null)
            {
                AttachThreeFingerGestureToGameWindows();
                return;
            }

            var scene = UIApplication.SharedApplication.ConnectedScenes
                .OfType<UIWindowScene>()
                .FirstOrDefault(s => s.ActivationState == UISceneActivationState.ForegroundActive)
                ?? UIApplication.SharedApplication.ConnectedScenes.OfType<UIWindowScene>().FirstOrDefault();

            var win = scene != null
                ? new PassthroughOverlayWindow(scene)
                : new PassthroughOverlayWindow(UIScreen.MainScreen.Bounds);

            var vc = new HotkeyOverlayViewController();
            win.WindowLevel = UIWindowLevel.StatusBar + 10;
            win.BackgroundColor = UIColor.Clear;
            win.Opaque = false;
            win.RootViewController = vc;
            win.Hidden = false;
            _overlayWindow = win;
            _controller = vc;

            AttachThreeFingerGestureToGameWindows();
            _keyWindowObs ??= UIWindow.Notifications.ObserveDidBecomeKey((_, _) => AttachThreeFingerGestureToGameWindows());
            Task.Delay(3000).ContinueWith(_ =>
                UIApplication.SharedApplication.BeginInvokeOnMainThread(AttachThreeFingerGestureToGameWindows));

            HostLogger.Log($"[HotkeyOverlay] Native iOS HUD installed (3-finger tap active, floatingBtn={GetFloatingButtonEnabled()}).");
        });
    }

    internal static void AttachThreeFingerGestureToGameWindows()
    {
        try
        {
            var windows = UIApplication.SharedApplication.ConnectedScenes
                .OfType<UIWindowScene>()
                .SelectMany(s => s.Windows)
                .Where(w => w != null && w != _overlayWindow);

            foreach (var w in windows)
            {
                if (!_gestureWindows.Add(w.Handle)) continue;
                var tap = new UITapGestureRecognizer(() =>
                {
                    try
                    {
                        using var h = new UIImpactFeedbackGenerator(UIImpactFeedbackStyle.Light);
                        h.ImpactOccurred();
                    }
                    catch { }
                    _controller?.TogglePanelFromGesture();
                })
                {
                    NumberOfTouchesRequired = 3,
                    NumberOfTapsRequired = 1,
                    CancelsTouchesInView = false,
                    DelaysTouchesBegan = false,
                    DelaysTouchesEnded = false,
                    Delegate = _gestureDelegate
                };
                w.AddGestureRecognizer(tap);
            }
        }
        catch (Exception ex)
        {
            HostLogger.Log($"[HotkeyOverlay] 3-finger gesture attach note: {ex.Message}");
        }
    }

    private sealed class ThreeFingerGestureDelegate : UIGestureRecognizerDelegate
    {
        public override bool ShouldRecognizeSimultaneously(UIGestureRecognizer gestureRecognizer, UIGestureRecognizer otherGestureRecognizer) => true;
        public override bool ShouldReceiveTouch(UIGestureRecognizer recognizer, UITouch touch) => true;
    }

    public static bool SendKeyTap(string sButtonExpr)
    {
        try
        {
            if (!EnsureBridgeResolved())
            {
                HostLogger.Log($"[HotkeyOverlay] VirtualInputBridge not ready yet for '{sButtonExpr}'.");
                return false;
            }

            // Support combos like "LeftControl + P" as well as single keys like "P"
            var parts = sButtonExpr.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            var enumVals = new List<object>();
            foreach (var part in parts)
            {
                if (!TryParseSButton(part, out object? val) || val == null)
                {
                    HostLogger.Log($"[HotkeyOverlay] Unknown SButton '{part}' in '{sButtonExpr}'.");
                    return false;
                }
                enumVals.Add(val);
            }

            if (enumVals.Count == 0) return false;

            foreach (var val in enumVals)
                _overrideButtonMethod!.Invoke(null, new[] { val, (object)true });
            HostLogger.Log($"[HotkeyOverlay] KeyDown -> {string.Join("+", enumVals)}");

            Task.Delay(110).ContinueWith(_ =>
            {
                for (int i = enumVals.Count - 1; i >= 0; i--)
                {
                    try { _overrideButtonMethod?.Invoke(null, new[] { enumVals[i], (object)false }); }
                    catch { }
                }
            });
            return true;
        }
        catch (Exception ex)
        {
            HostLogger.Log($"[HotkeyOverlay] SendKeyTap({sButtonExpr}) error: {ex.InnerException?.Message ?? ex.Message}");
            return false;
        }
    }

    internal static bool IsValidSButtonExpr(string expr)
    {
        if (string.IsNullOrWhiteSpace(expr) || expr.Equals("None", StringComparison.OrdinalIgnoreCase))
            return false;

        EnsureBridgeResolved();
        var parts = expr.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0 || parts.Length > 3) return false;

        foreach (var part in parts)
        {
            if (_sButtonType != null)
            {
                if (!TryParseSButton(part, out _)) return false;
            }
            else
            {
                // Fallback heuristic if SMAPI hasn't loaded yet
                if (part.Length == 0 || part.Length > 18 || part.Contains(' ')) return false;
            }
        }
        return true;
    }

    private static bool TryParseSButton(string token, out object? enumVal)
    {
        enumVal = null;
        if (_sButtonType == null || string.IsNullOrWhiteSpace(token)) return false;
        if (int.TryParse(token, out _)) return false; // Avoid raw integer values parsing as arbitrary enum numbers
        if (Enum.TryParse(_sButtonType, token, ignoreCase: true, out object? parsed) && parsed != null)
        {
            if (string.Equals(parsed.ToString(), "None", StringComparison.OrdinalIgnoreCase))
                return false;
            enumVal = parsed;
            return true;
        }
        return false;
    }

    private static bool EnsureBridgeResolved()
    {
        if (_overrideButtonMethod != null && _sButtonType != null)
            return true;

        var smapiAsm = AssemblyLoadContext.Default.Assemblies.FirstOrDefault(a =>
            string.Equals(a.GetName().Name, "StardewModdingAPI", StringComparison.OrdinalIgnoreCase));
        if (smapiAsm == null) return false;

        var bridgeType = smapiAsm.GetType("StardewModdingAPI.Android.Input.VirtualInputBridge", throwOnError: false);
        var sBtnType = smapiAsm.GetType("StardewModdingAPI.SButton", throwOnError: false);
        var method = bridgeType?.GetMethod("OverrideButton", BindingFlags.Public | BindingFlags.Static);
        if (method == null || sBtnType == null) return false;

        _overrideButtonMethod = method;
        _sButtonType = sBtnType;
        return true;
    }

    public static List<HotkeyEntry> DetectInstalledModHotkeys()
    {
        var result = new List<HotkeyEntry>();
        var seenExprs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        try
        {
            EnsureBridgeResolved();

            foreach (var mod in ModDirectoryService.ScanMods())
            {
                if (!mod.IsEnabled || string.IsNullOrEmpty(mod.ConfigPath) || !File.Exists(mod.ConfigPath))
                    continue;

                try
                {
                    using var doc = JsonDocument.Parse(File.ReadAllText(mod.ConfigPath), new JsonDocumentOptions
                    {
                        CommentHandling = JsonCommentHandling.Skip,
                        AllowTrailingCommas = true
                    });
                    if (doc.RootElement.ValueKind != JsonValueKind.Object) continue;

                    var modBinds = new List<(string PropName, string Expr)>();
                    ExtractKeybindsFromObject(doc.RootElement, insideControlsSection: false, modBinds);

                    string shortMod = Truncate(mod.DisplayName, 14);
                    foreach (var (propName, expr) in modBinds)
                    {
                        if (!seenExprs.Add(expr)) continue;
                        string subtitle = modBinds.Count == 1 ? shortMod : Truncate(CleanPropLabel(propName), 14);
                        result.Add(new HotkeyEntry(FormatKeyTitle(expr), subtitle, expr, IsCustom: false));
                    }
                }
                catch { }
            }
        }
        catch { }

        return result;
    }

    private static void ExtractKeybindsFromObject(JsonElement obj, bool insideControlsSection, List<(string PropName, string Expr)> output)
    {
        foreach (var prop in obj.EnumerateObject())
        {
            string name = prop.Name;
            if (prop.Value.ValueKind == JsonValueKind.Object)
            {
                bool isControlsObj = insideControlsSection ||
                    name.Contains("Control", StringComparison.OrdinalIgnoreCase) ||
                    name.Contains("Key", StringComparison.OrdinalIgnoreCase) ||
                    name.Contains("Bind", StringComparison.OrdinalIgnoreCase);
                if (isControlsObj)
                    ExtractKeybindsFromObject(prop.Value, insideControlsSection: true, output);
                continue;
            }

            if (prop.Value.ValueKind != JsonValueKind.String)
                continue;

            bool nameLooksLikeBind = insideControlsSection ||
                name.Contains("Key", StringComparison.OrdinalIgnoreCase) ||
                name.Contains("Button", StringComparison.OrdinalIgnoreCase) ||
                name.Contains("Bind", StringComparison.OrdinalIgnoreCase);
            if (!nameLooksLikeBind)
                continue;

            string raw = (prop.Value.GetString() ?? "").Trim();
            if (string.IsNullOrEmpty(raw) || raw.Equals("None", StringComparison.OrdinalIgnoreCase))
                continue;

            // KeybindList may list comma-separated alternatives, e.g. "P, LeftShoulder" -> prefer first non-controller bind
            var alternatives = raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            string? picked = null;
            foreach (var alt in alternatives)
            {
                if (!IsValidSButtonExpr(alt)) continue;
                bool isController = alt.Contains("Controller", StringComparison.OrdinalIgnoreCase) ||
                    alt.Contains("DPad", StringComparison.OrdinalIgnoreCase) ||
                    alt.Contains("Stick", StringComparison.OrdinalIgnoreCase) ||
                    alt.Contains("Trigger", StringComparison.OrdinalIgnoreCase) ||
                    alt.Contains("Shoulder", StringComparison.OrdinalIgnoreCase);
                if (!isController)
                {
                    picked = NormalizeExpr(alt);
                    break;
                }
                picked ??= NormalizeExpr(alt);
            }

            if (!string.IsNullOrEmpty(picked))
                output.Add((name, picked));
        }
    }

    private static string NormalizeExpr(string expr)
    {
        var parts = expr.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return string.Join("+", parts);
    }

    private static string FormatKeyTitle(string expr)
    {
        return expr
            .Replace("LeftControl", "Ctrl", StringComparison.OrdinalIgnoreCase)
            .Replace("RightControl", "Ctrl", StringComparison.OrdinalIgnoreCase)
            .Replace("LeftShift", "Shift", StringComparison.OrdinalIgnoreCase)
            .Replace("RightShift", "Shift", StringComparison.OrdinalIgnoreCase)
            .Replace("LeftAlt", "Alt", StringComparison.OrdinalIgnoreCase)
            .Replace("RightAlt", "Alt", StringComparison.OrdinalIgnoreCase)
            .Replace("Escape", "Esc", StringComparison.OrdinalIgnoreCase)
            .Replace("OemTilde", "~", StringComparison.OrdinalIgnoreCase);
    }

    private static string CleanPropLabel(string propName)
    {
        string s = propName;
        foreach (string suffix in new[] { "Keybind", "Hotkey", "Button", "Key" })
        {
            if (s.Length > suffix.Length && s.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            {
                s = s[..^suffix.Length];
                break;
            }
        }
        return string.IsNullOrWhiteSpace(s) ? propName : s;
    }

    private static string Truncate(string text, int maxLen) =>
        text.Length <= maxLen ? text : text[..(maxLen - 1)] + "…";
}

internal sealed class PassthroughOverlayWindow : UIWindow
{
    public PassthroughOverlayWindow(UIWindowScene scene) : base(scene) { }
    public PassthroughOverlayWindow(CGRect frame) : base(frame) { }

    public override UIView? HitTest(CGPoint point, UIEvent? uievent)
    {
        var hit = base.HitTest(point, uievent);
        if (hit == null || hit == this || hit == RootViewController?.View)
            return null;
        return hit;
    }
}

internal sealed class HotkeyOverlayViewController : UIViewController
{
    private const string PrefPrefix = "smapi_overlay_v6_";
    private const string CustomKeysPrefKey = "smapi_overlay_custom_keys_v6";

    private UIVisualEffectView _triggerPill = null!;
    private UIVisualEffectView _loadingPill = null!;
    private UIActivityIndicatorView _loadingSpinner = null!;
    private NSTimer? _loadingPollTimer;
    private FieldInfo? _gameModeField;
    private bool _loadingPillShown;
    private UIView _panelContainer = null!;
    private UIVisualEffectView _panelBlur = null!;
    private UIView _headerBar = null!;
    private UIButton _muteBtn = null!;
    private UIButton _settingsBtn = null!;
    private UIButton _pinBtn = null!;
    private UIView _settingsDrawer = null!;
    private NSLayoutConstraint _settingsHeightConstraint = null!;
    private UIScrollView _hotkeysScroll = null!;
    private UILabel _emptyStateLabel = null!;
    private UIView _resizeHandle = null!;

    private UILabel _scaleValueLbl = null!;
    private UILabel _alphaValueLbl = null!;
    private UILabel _musicTrackLbl = null!;
    private UISlider _scaleSlider = null!;
    private UISlider _alphaSlider = null!;

    private readonly List<UIView> _hotkeyButtons = new();
    private List<HotkeyEntry> _cachedModHotkeys = new();
    private List<HotkeyEntry> _customHotkeys = new();

    private bool _panelVisible;
    private bool _pinned;
    private bool _settingsOpen;
    private float _buttonScale = 1.0f;
    private float _panelAlpha = 0.96f;
    private CGRect _panelFrame;
    private bool _initialLayoutDone;

    public override void ViewDidLoad()
    {
        base.ViewDidLoad();
        View!.BackgroundColor = UIColor.Clear;
        LoadPrefs();
        BuildTriggerButton();
        BuildLoadingPill();
        BuildFloatingPanel();
        StartLoadingModeMonitor();
    }

    private void BuildLoadingPill()
    {
        _loadingPill = new UIVisualEffectView(UIBlurEffect.FromStyle(UIBlurEffectStyle.SystemMaterialDark))
        {
            ClipsToBounds = true,
            Alpha = 0f,
            Hidden = true,
            UserInteractionEnabled = false,
            TranslatesAutoresizingMaskIntoConstraints = false
        };
        _loadingPill.Layer.CornerRadius = 18;
        _loadingPill.Layer.BorderWidth = 0.5f;
        _loadingPill.Layer.BorderColor = UIColor.FromWhiteAlpha(1f, 0.14f).CGColor;

        _loadingSpinner = new UIActivityIndicatorView(UIActivityIndicatorViewStyle.Medium)
        {
            Color = UIColor.FromWhiteAlpha(1f, 0.85f),
            TranslatesAutoresizingMaskIntoConstraints = false
        };

        var lbl = new UILabel
        {
            Text = L10n.T("Loading world…", "Загрузка мира…"),
            TextColor = UIColor.FromWhiteAlpha(1f, 0.90f),
            Font = UIFont.SystemFontOfSize(14, UIFontWeight.Medium),
            TranslatesAutoresizingMaskIntoConstraints = false
        };

        var stack = new UIStackView(new UIView[] { _loadingSpinner, lbl })
        {
            Axis = UILayoutConstraintAxis.Horizontal,
            Spacing = 9,
            Alignment = UIStackViewAlignment.Center,
            TranslatesAutoresizingMaskIntoConstraints = false
        };

        _loadingPill.ContentView.AddSubview(stack);
        View!.AddSubview(_loadingPill);

        NSLayoutConstraint.ActivateConstraints(new[]
        {
            _loadingPill.CenterXAnchor.ConstraintEqualTo(View.CenterXAnchor),
            _loadingPill.BottomAnchor.ConstraintEqualTo(View.SafeAreaLayoutGuide.BottomAnchor, -24),
            _loadingPill.HeightAnchor.ConstraintEqualTo(36),

            stack.LeadingAnchor.ConstraintEqualTo(_loadingPill.ContentView.LeadingAnchor, 14),
            stack.TrailingAnchor.ConstraintEqualTo(_loadingPill.ContentView.TrailingAnchor, -16),
            stack.CenterYAnchor.ConstraintEqualTo(_loadingPill.ContentView.CenterYAnchor)
        });
    }

    private void StartLoadingModeMonitor()
    {
        _loadingPollTimer = NSTimer.CreateRepeatingScheduledTimer(0.45, _ =>
        {
            try
            {
                if (_gameModeField == null)
                {
                    var sdvAsm = AssemblyLoadContext.Default.Assemblies.FirstOrDefault(a =>
                        string.Equals(a.GetName().Name, "StardewValley", StringComparison.OrdinalIgnoreCase));
                    var g1 = sdvAsm?.GetType("StardewValley.Game1", throwOnError: false);
                    _gameModeField = g1?.GetField("gameMode", BindingFlags.Public | BindingFlags.Static);
                }

                bool isLoading = _gameModeField?.GetValue(null) is byte mode && mode == 6;
                if (isLoading == _loadingPillShown) return;

                _loadingPillShown = isLoading;
                if (isLoading)
                {
                    _loadingSpinner.StartAnimating();
                    _loadingPill.Hidden = false;
                    UIView.Animate(0.20, () => _loadingPill.Alpha = 1f);
                }
                else
                {
                    UIView.Animate(0.18, () => _loadingPill.Alpha = 0f, () =>
                    {
                        if (!_loadingPillShown)
                        {
                            _loadingPill.Hidden = true;
                            _loadingSpinner.StopAnimating();
                        }
                    });
                }
            }
            catch { }
        });
    }

    private void LoadPrefs()
    {
        var ud = NSUserDefaults.StandardUserDefaults;
        float sc = ud.FloatForKey(PrefPrefix + "scale");
        if (sc >= 0.75f && sc <= 1.50f) _buttonScale = sc;
        float al = ud.FloatForKey(PrefPrefix + "alpha");
        if (al >= 0.45f && al <= 1.00f) _panelAlpha = al;

        _customHotkeys.Clear();
        string? rawCustom = ud.StringForKey(CustomKeysPrefKey);
        if (!string.IsNullOrEmpty(rawCustom))
        {
            try
            {
                var items = JsonSerializer.Deserialize<List<SavedCustomKey>>(rawCustom);
                if (items != null)
                {
                    foreach (var it in items)
                    {
                        if (!string.IsNullOrWhiteSpace(it.Expr))
                            _customHotkeys.Add(new HotkeyEntry(it.Expr, it.Label ?? "", it.Expr, IsCustom: true));
                    }
                }
            }
            catch { }
        }
    }

    private void SaveCustomKeys()
    {
        var ud = NSUserDefaults.StandardUserDefaults;
        var list = _customHotkeys.Select(k => new SavedCustomKey { Expr = k.SButtonExpr, Label = k.Subtitle }).ToList();
        ud.SetString(JsonSerializer.Serialize(list), CustomKeysPrefKey);
        ud.Synchronize();
    }

    private sealed class SavedCustomKey
    {
        public string Expr { get; set; } = "";
        public string? Label { get; set; }
    }

    private void SavePrefs()
    {
        var ud = NSUserDefaults.StandardUserDefaults;
        ud.SetFloat(_buttonScale, PrefPrefix + "scale");
        ud.SetFloat(_panelAlpha, PrefPrefix + "alpha");
        ud.SetDouble((double)_panelFrame.X, PrefPrefix + "px");
        ud.SetDouble((double)_panelFrame.Y, PrefPrefix + "py");
        ud.SetDouble((double)_panelFrame.Width, PrefPrefix + "pw");
        ud.SetDouble((double)_panelFrame.Height, PrefPrefix + "ph");
        ud.SetDouble((double)_triggerPill.Center.X, PrefPrefix + "bx");
        ud.SetDouble((double)_triggerPill.Center.Y, PrefPrefix + "by");
        ud.Synchronize();
    }

    private static UIImage? Symbol(string name, nfloat pointSize, UIImageSymbolWeight weight = UIImageSymbolWeight.Medium)
    {
        var cfg = UIImageSymbolConfiguration.Create(pointSize, weight);
        return UIImage.GetSystemImage(name, cfg);
    }

    private void BuildTriggerButton()
    {
        _triggerPill = new UIVisualEffectView(UIBlurEffect.FromStyle(UIBlurEffectStyle.SystemMaterialDark))
        {
            Frame = new CGRect(116, 12, 38, 38),
            ClipsToBounds = true,
            Alpha = 0.62f
        };
        _triggerPill.Layer.CornerRadius = 11;
        _triggerPill.Layer.BorderWidth = 0.5f;
        _triggerPill.Layer.BorderColor = UIColor.FromWhiteAlpha(1f, 0.18f).CGColor;

        var btn = UIButton.FromType(UIButtonType.System);
        btn.Frame = _triggerPill.Bounds;
        btn.AutoresizingMask = UIViewAutoresizing.FlexibleWidth | UIViewAutoresizing.FlexibleHeight;
        btn.TintColor = UIColor.FromWhiteAlpha(1f, 0.92f);
        btn.SetImage(Symbol("keyboard", 15, UIImageSymbolWeight.Medium), UIControlState.Normal);
        btn.TouchUpInside += (_, _) => TogglePanel();
        _triggerPill.ContentView.AddSubview(btn);

        _triggerPill.AddGestureRecognizer(new UIPanGestureRecognizer(HandleTriggerDrag));
        _triggerPill.Hidden = !VirtualHotkeyOverlay.GetFloatingButtonEnabled();
        View!.AddSubview(_triggerPill);
    }

    internal void UpdateFloatingButtonVisibility()
    {
        if (_triggerPill != null)
            _triggerPill.Hidden = !VirtualHotkeyOverlay.GetFloatingButtonEnabled();
    }

    internal void TogglePanelFromGesture() => TogglePanel();

    private void BuildFloatingPanel()
    {
        _panelContainer = new UIView
        {
            Hidden = true,
            Alpha = _panelAlpha,
            BackgroundColor = UIColor.Clear
        };
        _panelContainer.Layer.ShadowColor = UIColor.Black.CGColor;
        _panelContainer.Layer.ShadowOpacity = 0.38f;
        _panelContainer.Layer.ShadowRadius = 18;
        _panelContainer.Layer.ShadowOffset = new CGSize(0, 8);

        _panelBlur = new UIVisualEffectView(UIBlurEffect.FromStyle(UIBlurEffectStyle.SystemMaterialDark))
        {
            AutoresizingMask = UIViewAutoresizing.FlexibleWidth | UIViewAutoresizing.FlexibleHeight,
            ClipsToBounds = true
        };
        _panelBlur.Layer.CornerRadius = 18;
        _panelBlur.Layer.BorderWidth = 0.5f;
        _panelBlur.Layer.BorderColor = UIColor.FromWhiteAlpha(1f, 0.16f).CGColor;
        _panelContainer.AddSubview(_panelBlur);

        var content = _panelBlur.ContentView;

        _headerBar = new UIView
        {
            BackgroundColor = UIColor.Clear,
            TranslatesAutoresizingMaskIntoConstraints = false
        };
        _headerBar.AddGestureRecognizer(new UIPanGestureRecognizer(HandlePanelDrag));

        var grabber = new UIView
        {
            BackgroundColor = UIColor.FromWhiteAlpha(1f, 0.28f),
            TranslatesAutoresizingMaskIntoConstraints = false
        };
        grabber.Layer.CornerRadius = 2;

        var sep = new UIView
        {
            BackgroundColor = UIColor.FromWhiteAlpha(1f, 0.10f),
            TranslatesAutoresizingMaskIntoConstraints = false
        };

        _muteBtn = MakeIconButton(XactMusicStreaming.IsMuted ? "speaker.slash" : "speaker.wave.2");
        _muteBtn.TouchUpInside += (_, _) =>
        {
            XactMusicStreaming.ToggleMute();
            UpdateMuteIcon();
        };

        _settingsBtn = MakeIconButton("slider.horizontal.3");
        _settingsBtn.TouchUpInside += (_, _) => ToggleSettingsDrawer();

        var customKeyBtn = MakeIconButton("plus");
        customKeyBtn.TouchUpInside += (_, _) => PromptCustomKey();

        _pinBtn = MakeIconButton("pin");
        _pinBtn.TouchUpInside += (_, _) =>
        {
            _pinned = !_pinned;
            _pinBtn.SetImage(Symbol(_pinned ? "pin.fill" : "pin", 13.5f), UIControlState.Normal);
            _pinBtn.TintColor = _pinned ? UIColor.SystemBlue : UIColor.FromWhiteAlpha(1f, 0.78f);
            _pinBtn.BackgroundColor = _pinned ? UIColor.SystemBlue.ColorWithAlpha(0.18f) : UIColor.Clear;
        };

        var closeBtn = MakeIconButton("xmark");
        closeBtn.TouchUpInside += (_, _) => HidePanel();

        _headerBar.AddSubview(grabber);
        _headerBar.AddSubview(_muteBtn);
        _headerBar.AddSubview(_settingsBtn);
        _headerBar.AddSubview(customKeyBtn);
        _headerBar.AddSubview(_pinBtn);
        _headerBar.AddSubview(closeBtn);
        _headerBar.AddSubview(sep);
        content.AddSubview(_headerBar);

        _settingsDrawer = BuildSettingsDrawer();
        content.AddSubview(_settingsDrawer);

        _hotkeysScroll = new UIScrollView
        {
            ShowsVerticalScrollIndicator = true,
            AlwaysBounceVertical = true,
            TranslatesAutoresizingMaskIntoConstraints = false
        };
        content.AddSubview(_hotkeysScroll);

        _emptyStateLabel = new UILabel
        {
            Text = L10n.T(
                "No mod hotkeys detected\nBinds appear automatically from mod config.json files\nor tap + to add a custom key",
                "Нет клавиш от модов\nБинды появятся автоматически из config.json модов\nили нажмите + чтобы добавить вручную"),
            TextColor = UIColor.FromWhiteAlpha(1f, 0.48f),
            Font = UIFont.SystemFontOfSize(12.5f),
            TextAlignment = UITextAlignment.Center,
            Lines = 0,
            Hidden = true,
            TranslatesAutoresizingMaskIntoConstraints = false
        };
        content.AddSubview(_emptyStateLabel);

        _resizeHandle = new UIView
        {
            BackgroundColor = UIColor.Clear,
            TranslatesAutoresizingMaskIntoConstraints = false
        };
        var resizeIcon = new UIImageView(Symbol("arrow.up.left.and.arrow.down.right", 10.5f, UIImageSymbolWeight.Semibold))
        {
            TintColor = UIColor.FromWhiteAlpha(1f, 0.38f),
            ContentMode = UIViewContentMode.Center,
            TranslatesAutoresizingMaskIntoConstraints = false
        };
        _resizeHandle.AddSubview(resizeIcon);
        _resizeHandle.AddGestureRecognizer(new UIPanGestureRecognizer(HandleResizeDrag));
        content.AddSubview(_resizeHandle);

        _settingsHeightConstraint = _settingsDrawer.HeightAnchor.ConstraintEqualTo(0);

        NSLayoutConstraint.ActivateConstraints(new[]
        {
            _headerBar.TopAnchor.ConstraintEqualTo(content.TopAnchor),
            _headerBar.LeadingAnchor.ConstraintEqualTo(content.LeadingAnchor),
            _headerBar.TrailingAnchor.ConstraintEqualTo(content.TrailingAnchor),
            _headerBar.HeightAnchor.ConstraintEqualTo(40),

            grabber.TopAnchor.ConstraintEqualTo(_headerBar.TopAnchor, 6),
            grabber.CenterXAnchor.ConstraintEqualTo(_headerBar.CenterXAnchor),
            grabber.WidthAnchor.ConstraintEqualTo(36),
            grabber.HeightAnchor.ConstraintEqualTo(4),

            _muteBtn.CenterYAnchor.ConstraintEqualTo(_headerBar.CenterYAnchor, 2),
            _muteBtn.LeadingAnchor.ConstraintEqualTo(_headerBar.LeadingAnchor, 8),
            _muteBtn.WidthAnchor.ConstraintEqualTo(30),
            _muteBtn.HeightAnchor.ConstraintEqualTo(28),

            _settingsBtn.CenterYAnchor.ConstraintEqualTo(_headerBar.CenterYAnchor, 2),
            _settingsBtn.LeadingAnchor.ConstraintEqualTo(_muteBtn.TrailingAnchor, 4),
            _settingsBtn.WidthAnchor.ConstraintEqualTo(30),
            _settingsBtn.HeightAnchor.ConstraintEqualTo(28),

            closeBtn.CenterYAnchor.ConstraintEqualTo(_headerBar.CenterYAnchor, 2),
            closeBtn.TrailingAnchor.ConstraintEqualTo(_headerBar.TrailingAnchor, -8),
            closeBtn.WidthAnchor.ConstraintEqualTo(30),
            closeBtn.HeightAnchor.ConstraintEqualTo(28),

            _pinBtn.CenterYAnchor.ConstraintEqualTo(_headerBar.CenterYAnchor, 2),
            _pinBtn.TrailingAnchor.ConstraintEqualTo(closeBtn.LeadingAnchor, -4),
            _pinBtn.WidthAnchor.ConstraintEqualTo(30),
            _pinBtn.HeightAnchor.ConstraintEqualTo(28),

            customKeyBtn.CenterYAnchor.ConstraintEqualTo(_headerBar.CenterYAnchor, 2),
            customKeyBtn.TrailingAnchor.ConstraintEqualTo(_pinBtn.LeadingAnchor, -4),
            customKeyBtn.WidthAnchor.ConstraintEqualTo(30),
            customKeyBtn.HeightAnchor.ConstraintEqualTo(28),

            sep.LeadingAnchor.ConstraintEqualTo(_headerBar.LeadingAnchor),
            sep.TrailingAnchor.ConstraintEqualTo(_headerBar.TrailingAnchor),
            sep.BottomAnchor.ConstraintEqualTo(_headerBar.BottomAnchor),
            sep.HeightAnchor.ConstraintEqualTo(0.5f),

            _settingsDrawer.TopAnchor.ConstraintEqualTo(_headerBar.BottomAnchor),
            _settingsDrawer.LeadingAnchor.ConstraintEqualTo(content.LeadingAnchor, 10),
            _settingsDrawer.TrailingAnchor.ConstraintEqualTo(content.TrailingAnchor, -10),
            _settingsHeightConstraint,

            _hotkeysScroll.TopAnchor.ConstraintEqualTo(_settingsDrawer.BottomAnchor, 8),
            _hotkeysScroll.LeadingAnchor.ConstraintEqualTo(content.LeadingAnchor, 10),
            _hotkeysScroll.TrailingAnchor.ConstraintEqualTo(content.TrailingAnchor, -10),
            _hotkeysScroll.BottomAnchor.ConstraintEqualTo(content.BottomAnchor, -18),

            _emptyStateLabel.CenterXAnchor.ConstraintEqualTo(_hotkeysScroll.CenterXAnchor),
            _emptyStateLabel.CenterYAnchor.ConstraintEqualTo(_hotkeysScroll.CenterYAnchor),
            _emptyStateLabel.LeadingAnchor.ConstraintGreaterThanOrEqualTo(_hotkeysScroll.LeadingAnchor, 12),
            _emptyStateLabel.TrailingAnchor.ConstraintLessThanOrEqualTo(_hotkeysScroll.TrailingAnchor, -12),

            _resizeHandle.TrailingAnchor.ConstraintEqualTo(content.TrailingAnchor, -2),
            _resizeHandle.BottomAnchor.ConstraintEqualTo(content.BottomAnchor, -2),
            _resizeHandle.WidthAnchor.ConstraintEqualTo(26),
            _resizeHandle.HeightAnchor.ConstraintEqualTo(26),

            resizeIcon.CenterXAnchor.ConstraintEqualTo(_resizeHandle.CenterXAnchor),
            resizeIcon.CenterYAnchor.ConstraintEqualTo(_resizeHandle.CenterYAnchor)
        });

        View!.AddSubview(_panelContainer);
    }

    private UIView BuildSettingsDrawer()
    {
        var container = new UIView
        {
            ClipsToBounds = true,
            Alpha = 0f,
            TranslatesAutoresizingMaskIntoConstraints = false
        };

        var card = new UIView
        {
            BackgroundColor = UIColor.FromWhiteAlpha(1f, 0.06f),
            Layer = { CornerRadius = 10 },
            TranslatesAutoresizingMaskIntoConstraints = false
        };
        container.AddSubview(card);

        var stack = new UIStackView
        {
            Axis = UILayoutConstraintAxis.Vertical,
            Spacing = 6,
            Alignment = UIStackViewAlignment.Fill,
            TranslatesAutoresizingMaskIntoConstraints = false
        };
        card.AddSubview(stack);

        var scaleRow = new UIStackView { Axis = UILayoutConstraintAxis.Horizontal, Spacing = 8, Alignment = UIStackViewAlignment.Center };
        var scaleTitle = new UILabel { Text = L10n.T("Buttons", "Кнопки"), TextColor = UIColor.FromWhiteAlpha(1f, 0.72f), Font = UIFont.SystemFontOfSize(12) };
        scaleTitle.WidthAnchor.ConstraintEqualTo(76).Active = true;
        _scaleSlider = new UISlider { MinValue = 0.75f, MaxValue = 1.50f, Value = _buttonScale };
        _scaleValueLbl = new UILabel
        {
            Text = $"{(int)(_buttonScale * 100)}%",
            TextColor = UIColor.FromWhiteAlpha(1f, 0.85f),
            Font = UIFont.MonospacedDigitSystemFontOfSize(12, UIFontWeight.Medium),
            TextAlignment = UITextAlignment.Right
        };
        _scaleValueLbl.WidthAnchor.ConstraintEqualTo(38).Active = true;
        _scaleSlider.ValueChanged += (_, _) =>
        {
            _buttonScale = _scaleSlider.Value;
            _scaleValueLbl.Text = $"{(int)(_buttonScale * 100)}%";
            RebuildHotkeyButtons(rescanDisk: false);
            SavePrefs();
        };
        scaleRow.AddArrangedSubview(scaleTitle);
        scaleRow.AddArrangedSubview(_scaleSlider);
        scaleRow.AddArrangedSubview(_scaleValueLbl);

        var alphaRow = new UIStackView { Axis = UILayoutConstraintAxis.Horizontal, Spacing = 8, Alignment = UIStackViewAlignment.Center };
        var alphaTitle = new UILabel { Text = L10n.T("Opacity", "Видимость"), TextColor = UIColor.FromWhiteAlpha(1f, 0.72f), Font = UIFont.SystemFontOfSize(12) };
        alphaTitle.WidthAnchor.ConstraintEqualTo(76).Active = true;
        _alphaSlider = new UISlider { MinValue = 0.45f, MaxValue = 1.00f, Value = _panelAlpha };
        _alphaValueLbl = new UILabel
        {
            Text = $"{(int)(_panelAlpha * 100)}%",
            TextColor = UIColor.FromWhiteAlpha(1f, 0.85f),
            Font = UIFont.MonospacedDigitSystemFontOfSize(12, UIFontWeight.Medium),
            TextAlignment = UITextAlignment.Right
        };
        _alphaValueLbl.WidthAnchor.ConstraintEqualTo(38).Active = true;
        _alphaSlider.ValueChanged += (_, _) =>
        {
            _panelAlpha = _alphaSlider.Value;
            _panelContainer.Alpha = _panelAlpha;
            _alphaValueLbl.Text = $"{(int)(_panelAlpha * 100)}%";
            SavePrefs();
        };
        alphaRow.AddArrangedSubview(alphaTitle);
        alphaRow.AddArrangedSubview(_alphaSlider);
        alphaRow.AddArrangedSubview(_alphaValueLbl);

        var footerRow = new UIStackView { Axis = UILayoutConstraintAxis.Horizontal, Spacing = 6, Alignment = UIStackViewAlignment.Center };
        var noteIcon = new UIImageView(Symbol("music.note", 11, UIImageSymbolWeight.Regular))
        {
            TintColor = UIColor.FromWhiteAlpha(1f, 0.55f),
            ContentMode = UIViewContentMode.ScaleAspectFit
        };
        noteIcon.WidthAnchor.ConstraintEqualTo(14).Active = true;
        noteIcon.HeightAnchor.ConstraintEqualTo(14).Active = true;

        _musicTrackLbl = new UILabel
        {
            Text = XactMusicStreaming.CurrentTrackInfo,
            TextColor = UIColor.FromWhiteAlpha(1f, 0.62f),
            Font = UIFont.SystemFontOfSize(11.5f),
            LineBreakMode = UILineBreakMode.TailTruncation
        };

        var resetBtn = UIButton.FromType(UIButtonType.System);
        resetBtn.SetTitle(L10n.T("Reset", "Сбросить"), UIControlState.Normal);
        resetBtn.TitleLabel!.Font = UIFont.SystemFontOfSize(12, UIFontWeight.Medium);
        resetBtn.SetContentHuggingPriority(1000, UILayoutConstraintAxis.Horizontal);
        resetBtn.TouchUpInside += (_, _) =>
        {
            _buttonScale = 1.0f;
            _panelAlpha = 0.96f;
            _scaleSlider.Value = _buttonScale;
            _alphaSlider.Value = _panelAlpha;
            _scaleValueLbl.Text = "100%";
            _alphaValueLbl.Text = "96%";
            _panelContainer.Alpha = _panelAlpha;
            ResetDefaultFrame();
            RebuildHotkeyButtons(rescanDisk: false);
            SavePrefs();
        };

        footerRow.AddArrangedSubview(noteIcon);
        footerRow.AddArrangedSubview(_musicTrackLbl);
        footerRow.AddArrangedSubview(resetBtn);

        stack.AddArrangedSubview(scaleRow);
        stack.AddArrangedSubview(alphaRow);
        stack.AddArrangedSubview(footerRow);

        NSLayoutConstraint.ActivateConstraints(new[]
        {
            card.TopAnchor.ConstraintEqualTo(container.TopAnchor, 8),
            card.LeadingAnchor.ConstraintEqualTo(container.LeadingAnchor),
            card.TrailingAnchor.ConstraintEqualTo(container.TrailingAnchor),
            card.BottomAnchor.ConstraintEqualTo(container.BottomAnchor),

            stack.TopAnchor.ConstraintEqualTo(card.TopAnchor, 8),
            stack.BottomAnchor.ConstraintEqualTo(card.BottomAnchor, -8),
            stack.LeadingAnchor.ConstraintEqualTo(card.LeadingAnchor, 10),
            stack.TrailingAnchor.ConstraintEqualTo(card.TrailingAnchor, -10)
        });

        return container;
    }

    private static UIButton MakeIconButton(string symbolName)
    {
        var btn = UIButton.FromType(UIButtonType.System);
        btn.SetImage(Symbol(symbolName, 13.5f, UIImageSymbolWeight.Medium), UIControlState.Normal);
        btn.TintColor = UIColor.FromWhiteAlpha(1f, 0.78f);
        btn.Layer.CornerRadius = 7;
        btn.TranslatesAutoresizingMaskIntoConstraints = false;
        return btn;
    }

    private void UpdateMuteIcon()
    {
        bool muted = XactMusicStreaming.IsMuted;
        _muteBtn.SetImage(Symbol(muted ? "speaker.slash.fill" : "speaker.wave.2", 13.5f), UIControlState.Normal);
        _muteBtn.TintColor = muted ? UIColor.SystemRed : UIColor.FromWhiteAlpha(1f, 0.78f);
    }

    private void ToggleSettingsDrawer()
    {
        _settingsOpen = !_settingsOpen;
        _musicTrackLbl.Text = XactMusicStreaming.CurrentTrackInfo;
        _settingsBtn.TintColor = _settingsOpen ? UIColor.SystemBlue : UIColor.FromWhiteAlpha(1f, 0.78f);
        _settingsBtn.BackgroundColor = _settingsOpen ? UIColor.SystemBlue.ColorWithAlpha(0.18f) : UIColor.Clear;

        if (_settingsOpen && _panelFrame.Height < 215)
        {
            double maxH = Math.Max(215, (double)View!.Bounds.Height - (double)_panelFrame.Y - 12);
            _panelFrame = new CGRect(_panelFrame.X, _panelFrame.Y, _panelFrame.Width, Math.Min(225, maxH));
            ApplyPanelFrame();
        }

        _settingsHeightConstraint.Constant = _settingsOpen ? 104 : 0;
        UIView.Animate(0.20, () =>
        {
            _settingsDrawer.Alpha = _settingsOpen ? 1f : 0f;
            _panelBlur.ContentView.LayoutIfNeeded();
        });
    }

    public override void ViewDidLayoutSubviews()
    {
        base.ViewDidLayoutSubviews();
        if (!_initialLayoutDone && View!.Bounds.Width > 100)
        {
            _initialLayoutDone = true;
            var ud = NSUserDefaults.StandardUserDefaults;
            double pw = ud.DoubleForKey(PrefPrefix + "pw");
            double ph = ud.DoubleForKey(PrefPrefix + "ph");
            if (pw >= 210 && ph >= 110)
            {
                double maxW = (double)View.Bounds.Width - 16;
                double maxH = (double)View.Bounds.Height - 16;
                double w = Math.Min(pw, maxW);
                double h = Math.Min(ph, maxH);
                double px = Math.Clamp(ud.DoubleForKey(PrefPrefix + "px"), 8, Math.Max(8, (double)View.Bounds.Width - w - 8));
                double py = Math.Clamp(ud.DoubleForKey(PrefPrefix + "py"), 8, Math.Max(8, (double)View.Bounds.Height - h - 8));
                _panelFrame = new CGRect(px, py, w, h);
            }
            else
            {
                ResetDefaultFrame();
            }

            double bx = ud.DoubleForKey(PrefPrefix + "bx");
            double by = ud.DoubleForKey(PrefPrefix + "by");
            if (bx > 20 && by > 16)
            {
                _triggerPill.Center = new CGPoint(
                    Math.Clamp(bx, 24, (double)View.Bounds.Width - 24),
                    Math.Clamp(by, 24, (double)View.Bounds.Height - 24));
            }

            ApplyPanelFrame();
            RebuildHotkeyButtons();
        }
    }

    private void ResetDefaultFrame()
    {
        double w = Math.Min((double)View!.Bounds.Width - 120, 340);
        if (w < 240) w = Math.Max(220, (double)View.Bounds.Width - 24);
        double h = 132;
        _panelFrame = new CGRect(((double)View.Bounds.Width - w) / 2.0, 54, w, h);
        ApplyPanelFrame();
    }

    private void ApplyPanelFrame()
    {
        _panelContainer.Frame = _panelFrame;
        _panelBlur.Frame = _panelContainer.Bounds;
        LayoutHotkeyGrid();
    }

    private void RebuildHotkeyButtons(bool rescanDisk = true)
    {
        foreach (var v in _hotkeyButtons) v.RemoveFromSuperview();
        _hotkeyButtons.Clear();

        if (rescanDisk)
            _cachedModHotkeys = VirtualHotkeyOverlay.DetectInstalledModHotkeys();

        var added = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var entry in _cachedModHotkeys)
        {
            if (added.Add(entry.SButtonExpr))
                _hotkeyButtons.Add(CreateKeycap(entry));
        }

        foreach (var entry in _customHotkeys)
        {
            if (added.Add(entry.SButtonExpr))
                _hotkeyButtons.Add(CreateKeycap(entry));
        }

        foreach (var v in _hotkeyButtons)
            _hotkeysScroll.AddSubview(v);

        _emptyStateLabel.Hidden = _hotkeyButtons.Count > 0;
        LayoutHotkeyGrid();
    }

    private void LayoutHotkeyGrid()
    {
        double availW = Math.Max(150, (double)_panelFrame.Width - 20);
        double gap = 7 * _buttonScale;
        double tileH = 48 * _buttonScale;
        double tileW = 104 * _buttonScale;
        double x = 0;
        double y = 0;

        foreach (var tile in _hotkeyButtons)
        {
            if (x > 0 && x + tileW > availW)
            {
                x = 0;
                y += tileH + gap;
            }
            tile.Frame = new CGRect(x, y, Math.Min(tileW, availW), tileH);
            x += tileW + gap;
        }

        _hotkeysScroll.ContentSize = new CGSize(availW, _hotkeyButtons.Count == 0 ? 60 : y + tileH + 8);
    }

    private UIView CreateKeycap(HotkeyEntry entry)
    {
        var btn = UIButton.FromType(UIButtonType.Custom);
        btn.BackgroundColor = entry.IsCustom
            ? UIColor.FromWhiteAlpha(1f, 0.13f)
            : UIColor.SystemBlue.ColorWithAlpha(0.26f);
        btn.Layer.CornerRadius = 10;
        btn.Layer.BorderWidth = 0.5f;
        btn.Layer.BorderColor = entry.IsCustom
            ? UIColor.FromWhiteAlpha(1f, 0.16f).CGColor
            : UIColor.SystemBlue.ColorWithAlpha(0.55f).CGColor;

        if (!string.IsNullOrEmpty(entry.Subtitle))
        {
            var titleStr = new NSMutableAttributedString($"{entry.KeyTitle}\n{entry.Subtitle}");
            titleStr.AddAttributes(new UIStringAttributes
            {
                ForegroundColor = UIColor.White,
                Font = UIFont.SystemFontOfSize((nfloat)(14 * _buttonScale), UIFontWeight.Semibold)
            }, new NSRange(0, entry.KeyTitle.Length));
            titleStr.AddAttributes(new UIStringAttributes
            {
                ForegroundColor = UIColor.FromWhiteAlpha(1f, 0.72f),
                Font = UIFont.SystemFontOfSize((nfloat)(10 * _buttonScale), UIFontWeight.Regular)
            }, new NSRange(entry.KeyTitle.Length + 1, entry.Subtitle.Length));
            btn.TitleLabel!.Lines = 2;
            btn.TitleLabel.TextAlignment = UITextAlignment.Center;
            btn.SetAttributedTitle(titleStr, UIControlState.Normal);
        }
        else
        {
            btn.SetTitle(entry.KeyTitle, UIControlState.Normal);
            btn.SetTitleColor(UIColor.White, UIControlState.Normal);
            btn.TitleLabel!.Font = UIFont.SystemFontOfSize((nfloat)(14 * _buttonScale), UIFontWeight.Semibold);
        }

        btn.TouchDown += (_, _) =>
        {
            btn.Alpha = 0.55f;
            btn.Transform = CGAffineTransform.MakeScale(0.95f, 0.95f);
        };
        void ResetVisual()
        {
            btn.Alpha = 1.0f;
            btn.Transform = CGAffineTransform.MakeIdentity();
        }
        btn.TouchUpOutside += (_, _) => ResetVisual();
        btn.TouchCancel += (_, _) => ResetVisual();
        btn.TouchUpInside += (_, _) =>
        {
            ResetVisual();
            try
            {
                using var h = new UIImpactFeedbackGenerator(UIImpactFeedbackStyle.Light);
                h.ImpactOccurred();
            }
            catch { }

            VirtualHotkeyOverlay.SendKeyTap(entry.SButtonExpr);
            if (!_pinned) HidePanel();
        };

        if (entry.IsCustom)
        {
            var lp = new UILongPressGestureRecognizer(gr =>
            {
                if (gr.State != UIGestureRecognizerState.Began) return;
                var sheet = UIAlertController.Create(
                    L10n.T($"Remove key “{entry.KeyTitle}”?", $"Удалить клавишу «{entry.KeyTitle}»?"),
                    null,
                    UIAlertControllerStyle.Alert);
                sheet.AddAction(UIAlertAction.Create(L10n.T("Delete", "Удалить"), UIAlertActionStyle.Destructive, _ =>
                {
                    _customHotkeys.RemoveAll(k => k.SButtonExpr.Equals(entry.SButtonExpr, StringComparison.OrdinalIgnoreCase));
                    SaveCustomKeys();
                    RebuildHotkeyButtons(rescanDisk: false);
                }));
                sheet.AddAction(UIAlertAction.Create(L10n.T("Cancel", "Отмена"), UIAlertActionStyle.Cancel, null));
                PresentViewController(sheet, true, null);
            });
            btn.AddGestureRecognizer(lp);
        }

        return btn;
    }

    private void TogglePanel()
    {
        if (_panelVisible) HidePanel();
        else ShowPanel();
    }

    private void ShowPanel()
    {
        _panelVisible = true;
        UpdateMuteIcon();
        _musicTrackLbl.Text = XactMusicStreaming.CurrentTrackInfo;
        RebuildHotkeyButtons(rescanDisk: true);

        _panelContainer.Alpha = 0f;
        _panelContainer.Transform = CGAffineTransform.MakeScale(0.96f, 0.96f);
        _panelContainer.Hidden = false;
        UIView.Animate(0.16, () =>
        {
            _panelContainer.Alpha = _panelAlpha;
            _panelContainer.Transform = CGAffineTransform.MakeIdentity();
            _triggerPill.Alpha = 0.95f;
        });
    }

    private void HidePanel()
    {
        _panelVisible = false;
        UIView.Animate(0.14, () =>
        {
            _panelContainer.Alpha = 0f;
            _panelContainer.Transform = CGAffineTransform.MakeScale(0.96f, 0.96f);
            _triggerPill.Alpha = 0.62f;
        }, () =>
        {
            _panelContainer.Hidden = true;
            _panelContainer.Transform = CGAffineTransform.MakeIdentity();
        });
    }

    private void HandleTriggerDrag(UIPanGestureRecognizer pan)
    {
        var delta = pan.TranslationInView(View);
        pan.SetTranslation(CGPoint.Empty, View);
        double nx = Math.Clamp((double)_triggerPill.Center.X + (double)delta.X, 24, (double)View!.Bounds.Width - 24);
        double ny = Math.Clamp((double)_triggerPill.Center.Y + (double)delta.Y, 24, (double)View.Bounds.Height - 24);
        _triggerPill.Center = new CGPoint(nx, ny);
        if (pan.State == UIGestureRecognizerState.Ended) SavePrefs();
    }

    private void HandlePanelDrag(UIPanGestureRecognizer pan)
    {
        var delta = pan.TranslationInView(View);
        pan.SetTranslation(CGPoint.Empty, View);
        double maxX = Math.Max(8, (double)View!.Bounds.Width - (double)_panelFrame.Width - 8);
        double maxY = Math.Max(8, (double)View.Bounds.Height - (double)_panelFrame.Height - 8);
        double nx = Math.Clamp((double)_panelFrame.X + (double)delta.X, 8, maxX);
        double ny = Math.Clamp((double)_panelFrame.Y + (double)delta.Y, 8, maxY);
        _panelFrame = new CGRect(nx, ny, _panelFrame.Width, _panelFrame.Height);
        ApplyPanelFrame();
        if (pan.State == UIGestureRecognizerState.Ended) SavePrefs();
    }

    private void HandleResizeDrag(UIPanGestureRecognizer pan)
    {
        var delta = pan.TranslationInView(View);
        pan.SetTranslation(CGPoint.Empty, View);
        double maxW = (double)View!.Bounds.Width - (double)_panelFrame.X - 8;
        double maxH = (double)View.Bounds.Height - (double)_panelFrame.Y - 8;
        double nw = Math.Clamp((double)_panelFrame.Width + (double)delta.X, 210, Math.Max(210, maxW));
        double nh = Math.Clamp((double)_panelFrame.Height + (double)delta.Y, 110, Math.Max(110, maxH));
        _panelFrame = new CGRect(_panelFrame.X, _panelFrame.Y, nw, nh);
        ApplyPanelFrame();
        if (pan.State == UIGestureRecognizerState.Ended) SavePrefs();
    }

    private void PromptCustomKey()
    {
        var alert = UIAlertController.Create(
            L10n.T("Add Key", "Добавить клавишу"),
            L10n.T(
                "Enter a SMAPI key (e.g. P, F1, LeftControl+P). Long-press a custom button to delete it.",
                "Клавиша SMAPI (например: P, F1, LeftControl+P). Удерживайте добавленную кнопку, чтобы удалить."),
            UIAlertControllerStyle.Alert);
        alert.AddTextField(tf =>
        {
            tf.Placeholder = L10n.T("Key (e.g. P or F1)", "Клавиша (например P или F1)");
            tf.AutocapitalizationType = UITextAutocapitalizationType.None;
            tf.AutocorrectionType = UITextAutocorrectionType.No;
        });
        alert.AddTextField(tf =>
        {
            tf.Placeholder = L10n.T("Label (optional)", "Подпись (необязательно)");
        });
        alert.AddAction(UIAlertAction.Create(L10n.T("Add to Panel", "Добавить на панель"), UIAlertActionStyle.Default, _ =>
        {
            string key = (alert.TextFields?[0].Text ?? "").Trim();
            string label = (alert.TextFields?[1].Text ?? "").Trim();
            if (string.IsNullOrEmpty(key)) return;

            _customHotkeys.RemoveAll(k => k.SButtonExpr.Equals(key, StringComparison.OrdinalIgnoreCase));
            _customHotkeys.Add(new HotkeyEntry(key, label, key, IsCustom: true));
            SaveCustomKeys();
            RebuildHotkeyButtons(rescanDisk: false);
        }));
        alert.AddAction(UIAlertAction.Create(L10n.T("Tap Once", "Нажать один раз"), UIAlertActionStyle.Default, _ =>
        {
            string key = (alert.TextFields?[0].Text ?? "").Trim();
            if (!string.IsNullOrEmpty(key))
            {
                VirtualHotkeyOverlay.SendKeyTap(key);
                if (!_pinned) HidePanel();
            }
        }));
        alert.AddAction(UIAlertAction.Create(L10n.T("Cancel", "Отмена"), UIAlertActionStyle.Cancel, null));
        PresentViewController(alert, true, null);
    }
}
