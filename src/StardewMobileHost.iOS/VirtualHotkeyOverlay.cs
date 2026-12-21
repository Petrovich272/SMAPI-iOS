using System.Reflection;
using System.Runtime.Loader;
using System.Text.Json;
using CoreGraphics;
using Foundation;
using UIKit;

namespace StardewMobileHost.iOS;

/// <summary>
/// Draggable, resizable Frosted-Glass (Stardew Dark Gold) native UIKit overlay for iOS SMAPI:
/// - Resizable multi-row adaptive hotkey grid (drag corner handle to widen/heighten and see many keys at once)
/// - Draggable header + draggable floating trigger button (persists position, size, scale & opacity)
/// - Auto-detects mod hotkeys from Documents/Mods/*/config.json
/// - Built-in Mods tab (toggle mods, open config.json editor, open full Mod Manager)
/// - Style tab (button scale slider, opacity slider, Music.xwb track status & mute toggle)
/// </summary>
internal static class VirtualHotkeyOverlay
{
    private static PassthroughOverlayWindow? _overlayWindow;
    private static MethodInfo? _overrideButtonMethod;
    private static Type? _sButtonType;

    public static void Install()
    {
        UIApplication.SharedApplication.BeginInvokeOnMainThread(() =>
        {
            if (_overlayWindow != null) return;

            var scene = UIApplication.SharedApplication.ConnectedScenes
                .OfType<UIWindowScene>()
                .FirstOrDefault(s => s.ActivationState == UISceneActivationState.ForegroundActive)
                ?? UIApplication.SharedApplication.ConnectedScenes.OfType<UIWindowScene>().FirstOrDefault();

            var win = scene != null
                ? new PassthroughOverlayWindow(scene)
                : new PassthroughOverlayWindow(UIScreen.MainScreen.Bounds);

            win.WindowLevel = UIWindowLevel.StatusBar + 10;
            win.BackgroundColor = UIColor.Clear;
            win.Opaque = false;
            win.RootViewController = new HotkeyOverlayViewController();
            win.Hidden = false;
            _overlayWindow = win;
            HostLogger.Log("[HotkeyOverlay] Frosted-glass resizable SMAPI overlay installed.");
        });
    }

    public static bool SendKeyTap(string sButtonName)
    {
        try
        {
            if (!EnsureBridgeResolved())
            {
                HostLogger.Log($"[HotkeyOverlay] VirtualInputBridge not ready yet for '{sButtonName}'.");
                return false;
            }

            if (!Enum.TryParse(_sButtonType!, sButtonName, ignoreCase: true, out object? enumVal) || enumVal == null)
            {
                HostLogger.Log($"[HotkeyOverlay] Unknown SButton '{sButtonName}'.");
                return false;
            }

            _overrideButtonMethod!.Invoke(null, new[] { enumVal, (object)true });
            HostLogger.Log($"[HotkeyOverlay] KeyDown -> SButton.{enumVal}");

            Task.Delay(110).ContinueWith(_ =>
            {
                try { _overrideButtonMethod?.Invoke(null, new[] { enumVal, (object)false }); }
                catch { }
            });
            return true;
        }
        catch (Exception ex)
        {
            HostLogger.Log($"[HotkeyOverlay] SendKeyTap({sButtonName}) error: {ex.InnerException?.Message ?? ex.Message}");
            return false;
        }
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

    public static List<(string KeyTitle, string ModHint, string SButton)> DetectInstalledModHotkeys()
    {
        var result = new List<(string, string, string)>();
        var seenButtons = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        try
        {
            string modsDir = Path.Combine(HostLogger.DocumentsDir, "Mods");
            if (!Directory.Exists(modsDir)) return result;

            foreach (string cfg in Directory.EnumerateFiles(modsDir, "config.json", SearchOption.AllDirectories))
            {
                try
                {
                    string modFolder = Path.GetFileName(Path.GetDirectoryName(cfg)!) ?? "Mod";
                    if (modFolder.StartsWith('.')) continue; // skip disabled mods
                    string shortMod = modFolder.Length > 10 ? modFolder[..10] : modFolder;

                    using var doc = JsonDocument.Parse(File.ReadAllText(cfg), new JsonDocumentOptions
                    {
                        CommentHandling = JsonCommentHandling.Skip,
                        AllowTrailingCommas = true
                    });
                    if (doc.RootElement.ValueKind != JsonValueKind.Object) continue;

                    foreach (var prop in doc.RootElement.EnumerateObject())
                    {
                        if (!prop.Name.Contains("Key", StringComparison.OrdinalIgnoreCase) &&
                            !prop.Name.Contains("Button", StringComparison.OrdinalIgnoreCase))
                            continue;
                        if (prop.Value.ValueKind != JsonValueKind.String) continue;

                        string raw = (prop.Value.GetString() ?? "").Trim();
                        if (string.IsNullOrEmpty(raw) || raw.Equals("None", StringComparison.OrdinalIgnoreCase))
                            continue;

                        string firstKey = raw.Split(',', '+')[0].Trim();
                        if (firstKey.Length == 0 || firstKey.Length > 14) continue;
                        if (seenButtons.Add(firstKey))
                        {
                            result.Add((firstKey, shortMod, firstKey));
                        }
                    }
                }
                catch { }
            }
        }
        catch { }

        return result;
    }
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
    private const string PrefPrefix = "smapi_overlay_v5_";
    private static readonly UIColor GoldBorder = UIColor.FromRGB(236, 188, 92);
    private static readonly UIColor EmeraldBg = UIColor.FromRGB(36, 134, 88);
    private static readonly UIColor SlateKeyBg = UIColor.FromRGBA(52, 74, 114, 225);

    private UIVisualEffectView _togglePill = null!;
    private UIView _panelContainer = null!;
    private UIVisualEffectView _panelBlur = null!;
    private UIView _headerBar = null!;
    private UISegmentedControl _tabControl = null!;
    private UIButton _pinBtn = null!;
    private UIView _resizeGrip = null!;

    // Tab 0: Adaptive multi-row hotkey grid
    private UIScrollView _hotkeysScroll = null!;
    private readonly List<UIView> _hotkeyButtons = new();

    // Tab 1: Quick Mods list + Open Full Manager
    private UIScrollView _modsScroll = null!;
    private UIStackView _modsStack = null!;

    // Tab 2: Style & Music settings
    private UIScrollView _styleScroll = null!;
    private UILabel _scaleLabel = null!;
    private UILabel _alphaLabel = null!;
    private UILabel _musicLabel = null!;
    private UIButton _muteBtn = null!;

    private bool _panelVisible;
    private bool _pinned;
    private float _buttonScale = 1.0f;
    private float _panelAlpha = 0.94f;
    private CGRect _panelFrame;
    private bool _initialLayoutDone;

    private static readonly (string Label, string Key)[] DefaultHotkeys =
    {
        ("P", "P"),
        ("I", "I"),
        ("F1", "F1"),
        ("F2", "F2"),
        ("F3", "F3"),
        ("F4", "F4"),
        ("F5", "F5"),
        ("Esc", "Escape"),
        ("Tab", "Tab"),
        ("E", "E"),
        ("B", "B"),
        ("K", "K"),
        ("L", "L"),
        ("R", "R"),
        ("T", "T"),
        ("U", "U"),
        ("V", "V"),
        ("G", "G"),
        ("Space", "Space"),
        ("Enter", "Enter"),
        ("Shift", "LeftShift"),
        ("Ctrl", "LeftControl")
    };

    public override void ViewDidLoad()
    {
        base.ViewDidLoad();
        View!.BackgroundColor = UIColor.Clear;
        LoadPrefs();

        BuildFloatingTrigger();
        BuildGlassPanel();
    }

    private void LoadPrefs()
    {
        var ud = NSUserDefaults.StandardUserDefaults;
        float sc = ud.FloatForKey(PrefPrefix + "scale");
        if (sc >= 0.7f && sc <= 1.6f) _buttonScale = sc;
        float al = ud.FloatForKey(PrefPrefix + "alpha");
        if (al >= 0.35f && al <= 1.0f) _panelAlpha = al;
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
        ud.SetDouble((double)_togglePill.Center.X, PrefPrefix + "bx");
        ud.SetDouble((double)_togglePill.Center.Y, PrefPrefix + "by");
        ud.Synchronize();
    }

    private void BuildFloatingTrigger()
    {
        _togglePill = new UIVisualEffectView(UIBlurEffect.FromStyle(UIBlurEffectStyle.SystemUltraThinMaterialDark))
        {
            Frame = new CGRect(120, 12, 46, 36),
            ClipsToBounds = true
        };
        _togglePill.Layer.CornerRadius = 12;
        _togglePill.Layer.BorderWidth = 1.2f;
        _togglePill.Layer.BorderColor = GoldBorder.ColorWithAlpha(0.75f).CGColor;

        var btn = UIButton.FromType(UIButtonType.System);
        btn.Frame = _togglePill.Bounds;
        btn.AutoresizingMask = UIViewAutoresizing.FlexibleWidth | UIViewAutoresizing.FlexibleHeight;
        btn.SetTitle("⌨", UIControlState.Normal);
        btn.SetTitleColor(GoldBorder, UIControlState.Normal);
        btn.TitleLabel!.Font = UIFont.BoldSystemFontOfSize(18);
        btn.TouchUpInside += (_, _) => TogglePanel();
        _togglePill.ContentView.AddSubview(btn);

        var pan = new UIPanGestureRecognizer(HandleTriggerDrag);
        _togglePill.AddGestureRecognizer(pan);
        View!.AddSubview(_togglePill);
    }

    private void BuildGlassPanel()
    {
        _panelContainer = new UIView
        {
            Hidden = true,
            Alpha = _panelAlpha,
            BackgroundColor = UIColor.Clear
        };
        _panelContainer.Layer.ShadowColor = UIColor.Black.CGColor;
        _panelContainer.Layer.ShadowOpacity = 0.55f;
        _panelContainer.Layer.ShadowRadius = 14;
        _panelContainer.Layer.ShadowOffset = new CGSize(0, 6);

        _panelBlur = new UIVisualEffectView(UIBlurEffect.FromStyle(UIBlurEffectStyle.SystemChromeMaterialDark))
        {
            AutoresizingMask = UIViewAutoresizing.FlexibleWidth | UIViewAutoresizing.FlexibleHeight,
            ClipsToBounds = true
        };
        _panelBlur.Layer.CornerRadius = 16;
        _panelBlur.Layer.BorderWidth = 1.2f;
        _panelBlur.Layer.BorderColor = GoldBorder.ColorWithAlpha(0.65f).CGColor;
        _panelContainer.AddSubview(_panelBlur);

        var content = _panelBlur.ContentView;

        // Draggable header bar
        _headerBar = new UIView
        {
            BackgroundColor = UIColor.FromRGBA(255, 220, 150, 18),
            TranslatesAutoresizingMaskIntoConstraints = false
        };
        _headerBar.AddGestureRecognizer(new UIPanGestureRecognizer(HandlePanelDrag));

        _tabControl = new UISegmentedControl(new[] { "Keys", "Mods", "Style" })
        {
            SelectedSegment = 0,
            SelectedSegmentTintColor = GoldBorder.ColorWithAlpha(0.92f),
            TranslatesAutoresizingMaskIntoConstraints = false
        };
        _tabControl.SetTitleTextAttributes(new UIStringAttributes { ForegroundColor = UIColor.FromRGB(20, 22, 28), Font = UIFont.BoldSystemFontOfSize(11.5f) }, UIControlState.Selected);
        _tabControl.SetTitleTextAttributes(new UIStringAttributes { ForegroundColor = UIColor.FromRGB(220, 230, 245), Font = UIFont.SystemFontOfSize(11.5f) }, UIControlState.Normal);
        _tabControl.ValueChanged += (_, _) => SwitchTab();

        var customBtn = MakeHeaderActionBtn("+Key", UIColor.FromRGBA(70, 112, 180, 210));
        customBtn.TouchUpInside += (_, _) => PromptCustomKey();

        _pinBtn = MakeHeaderActionBtn("Pin", UIColor.FromRGBA(80, 90, 110, 190));
        _pinBtn.TouchUpInside += (_, _) =>
        {
            _pinned = !_pinned;
            _pinBtn.BackgroundColor = _pinned ? EmeraldBg : UIColor.FromRGBA(80, 90, 110, 190);
            _pinBtn.SetTitle(_pinned ? "📌" : "Pin", UIControlState.Normal);
        };

        var closeBtn = MakeHeaderActionBtn("✕", UIColor.FromRGBA(175, 58, 66, 210));
        closeBtn.TouchUpInside += (_, _) => HidePanel();

        _headerBar.AddSubview(_tabControl);
        _headerBar.AddSubview(customBtn);
        _headerBar.AddSubview(_pinBtn);
        _headerBar.AddSubview(closeBtn);
        content.AddSubview(_headerBar);

        // Tab 0: Multi-row adaptive hotkeys scroll
        _hotkeysScroll = new UIScrollView
        {
            ShowsVerticalScrollIndicator = true,
            AlwaysBounceVertical = true,
            TranslatesAutoresizingMaskIntoConstraints = false
        };
        content.AddSubview(_hotkeysScroll);

        // Tab 1: Quick Mods tab
        _modsScroll = new UIScrollView
        {
            Hidden = true,
            AlwaysBounceVertical = true,
            TranslatesAutoresizingMaskIntoConstraints = false
        };
        _modsStack = new UIStackView
        {
            Axis = UILayoutConstraintAxis.Vertical,
            Spacing = 6,
            Alignment = UIStackViewAlignment.Fill,
            TranslatesAutoresizingMaskIntoConstraints = false
        };
        _modsScroll.AddSubview(_modsStack);
        content.AddSubview(_modsScroll);

        // Tab 2: Style & Music tab
        _styleScroll = new UIScrollView
        {
            Hidden = true,
            AlwaysBounceVertical = true,
            TranslatesAutoresizingMaskIntoConstraints = false
        };
        BuildStyleTab();
        content.AddSubview(_styleScroll);

        // Bottom-right resize grip handle (drag to resize width & height smoothly!)
        _resizeGrip = new UIView
        {
            BackgroundColor = GoldBorder.ColorWithAlpha(0.28f),
            TranslatesAutoresizingMaskIntoConstraints = false
        };
        _resizeGrip.Layer.CornerRadius = 8;
        var gripLbl = new UILabel
        {
            Text = "⤡",
            TextColor = GoldBorder,
            Font = UIFont.BoldSystemFontOfSize(14),
            TextAlignment = UITextAlignment.Center,
            AutoresizingMask = UIViewAutoresizing.FlexibleWidth | UIViewAutoresizing.FlexibleHeight,
            Frame = new CGRect(0, 0, 28, 28)
        };
        _resizeGrip.AddSubview(gripLbl);
        _resizeGrip.AddGestureRecognizer(new UIPanGestureRecognizer(HandleResizeDrag));
        content.AddSubview(_resizeGrip);

        NSLayoutConstraint.ActivateConstraints(new[]
        {
            _headerBar.TopAnchor.ConstraintEqualTo(content.TopAnchor),
            _headerBar.LeadingAnchor.ConstraintEqualTo(content.LeadingAnchor),
            _headerBar.TrailingAnchor.ConstraintEqualTo(content.TrailingAnchor),
            _headerBar.HeightAnchor.ConstraintEqualTo(40),

            _tabControl.CenterYAnchor.ConstraintEqualTo(_headerBar.CenterYAnchor),
            _tabControl.LeadingAnchor.ConstraintEqualTo(_headerBar.LeadingAnchor, 8),
            _tabControl.WidthAnchor.ConstraintEqualTo(162),
            _tabControl.HeightAnchor.ConstraintEqualTo(26),

            closeBtn.CenterYAnchor.ConstraintEqualTo(_headerBar.CenterYAnchor),
            closeBtn.TrailingAnchor.ConstraintEqualTo(_headerBar.TrailingAnchor, -8),
            closeBtn.HeightAnchor.ConstraintEqualTo(26),
            closeBtn.WidthAnchor.ConstraintEqualTo(28),

            _pinBtn.CenterYAnchor.ConstraintEqualTo(_headerBar.CenterYAnchor),
            _pinBtn.TrailingAnchor.ConstraintEqualTo(closeBtn.LeadingAnchor, -5),
            _pinBtn.HeightAnchor.ConstraintEqualTo(26),
            _pinBtn.WidthAnchor.ConstraintEqualTo(34),

            customBtn.CenterYAnchor.ConstraintEqualTo(_headerBar.CenterYAnchor),
            customBtn.TrailingAnchor.ConstraintEqualTo(_pinBtn.LeadingAnchor, -5),
            customBtn.HeightAnchor.ConstraintEqualTo(26),
            customBtn.WidthAnchor.ConstraintEqualTo(42),

            _hotkeysScroll.TopAnchor.ConstraintEqualTo(_headerBar.BottomAnchor, 6),
            _hotkeysScroll.LeadingAnchor.ConstraintEqualTo(content.LeadingAnchor, 8),
            _hotkeysScroll.TrailingAnchor.ConstraintEqualTo(content.TrailingAnchor, -8),
            _hotkeysScroll.BottomAnchor.ConstraintEqualTo(content.BottomAnchor, -26),

            _modsScroll.TopAnchor.ConstraintEqualTo(_headerBar.BottomAnchor, 6),
            _modsScroll.LeadingAnchor.ConstraintEqualTo(content.LeadingAnchor, 8),
            _modsScroll.TrailingAnchor.ConstraintEqualTo(content.TrailingAnchor, -8),
            _modsScroll.BottomAnchor.ConstraintEqualTo(content.BottomAnchor, -26),

            _modsStack.TopAnchor.ConstraintEqualTo(_modsScroll.ContentLayoutGuide.TopAnchor),
            _modsStack.BottomAnchor.ConstraintEqualTo(_modsScroll.ContentLayoutGuide.BottomAnchor),
            _modsStack.LeadingAnchor.ConstraintEqualTo(_modsScroll.ContentLayoutGuide.LeadingAnchor),
            _modsStack.TrailingAnchor.ConstraintEqualTo(_modsScroll.ContentLayoutGuide.TrailingAnchor),
            _modsStack.WidthAnchor.ConstraintEqualTo(_modsScroll.FrameLayoutGuide.WidthAnchor),

            _styleScroll.TopAnchor.ConstraintEqualTo(_headerBar.BottomAnchor, 6),
            _styleScroll.LeadingAnchor.ConstraintEqualTo(content.LeadingAnchor, 10),
            _styleScroll.TrailingAnchor.ConstraintEqualTo(content.TrailingAnchor, -10),
            _styleScroll.BottomAnchor.ConstraintEqualTo(content.BottomAnchor, -26),

            _resizeGrip.TrailingAnchor.ConstraintEqualTo(content.TrailingAnchor, -4),
            _resizeGrip.BottomAnchor.ConstraintEqualTo(content.BottomAnchor, -4),
            _resizeGrip.WidthAnchor.ConstraintEqualTo(28),
            _resizeGrip.HeightAnchor.ConstraintEqualTo(28)
        });

        View!.AddSubview(_panelContainer);
    }

    private void BuildStyleTab()
    {
        var stack = new UIStackView
        {
            Axis = UILayoutConstraintAxis.Vertical,
            Spacing = 10,
            Alignment = UIStackViewAlignment.Fill,
            TranslatesAutoresizingMaskIntoConstraints = false
        };
        _styleScroll.AddSubview(stack);

        NSLayoutConstraint.ActivateConstraints(new[]
        {
            stack.TopAnchor.ConstraintEqualTo(_styleScroll.ContentLayoutGuide.TopAnchor),
            stack.BottomAnchor.ConstraintEqualTo(_styleScroll.ContentLayoutGuide.BottomAnchor),
            stack.LeadingAnchor.ConstraintEqualTo(_styleScroll.ContentLayoutGuide.LeadingAnchor),
            stack.TrailingAnchor.ConstraintEqualTo(_styleScroll.ContentLayoutGuide.TrailingAnchor),
            stack.WidthAnchor.ConstraintEqualTo(_styleScroll.FrameLayoutGuide.WidthAnchor)
        });

        _scaleLabel = new UILabel { Text = $"Button Size: {(int)(_buttonScale * 100)}%", TextColor = UIColor.White, Font = UIFont.BoldSystemFontOfSize(12.5f) };
        var scaleSlider = new UISlider { MinValue = 0.75f, MaxValue = 1.50f, Value = _buttonScale, MinimumTrackTintColor = GoldBorder };
        scaleSlider.ValueChanged += (_, _) =>
        {
            _buttonScale = scaleSlider.Value;
            _scaleLabel.Text = $"Button Size: {(int)(_buttonScale * 100)}%";
            LayoutHotkeyGrid();
            SavePrefs();
        };

        _alphaLabel = new UILabel { Text = $"Opacity: {(int)(_panelAlpha * 100)}%", TextColor = UIColor.White, Font = UIFont.BoldSystemFontOfSize(12.5f) };
        var alphaSlider = new UISlider { MinValue = 0.40f, MaxValue = 1.00f, Value = _panelAlpha, MinimumTrackTintColor = GoldBorder };
        alphaSlider.ValueChanged += (_, _) =>
        {
            _panelAlpha = alphaSlider.Value;
            _panelContainer.Alpha = _panelAlpha;
            _alphaLabel.Text = $"Opacity: {(int)(_panelAlpha * 100)}%";
            SavePrefs();
        };

        var musicRow = new UIStackView { Axis = UILayoutConstraintAxis.Horizontal, Spacing = 8, Alignment = UIStackViewAlignment.Center };
        _musicLabel = new UILabel { Text = $"Music: {XactMusicStreaming.CurrentTrackInfo}", TextColor = UIColor.FromRGB(190, 220, 255), Font = UIFont.SystemFontOfSize(12), Lines = 1 };
        _muteBtn = MakeHeaderActionBtn(XactMusicStreaming.IsMuted ? "Unmute" : "Mute", UIColor.FromRGB(70, 96, 148));
        _muteBtn.WidthAnchor.ConstraintEqualTo(68).Active = true;
        _muteBtn.HeightAnchor.ConstraintEqualTo(28).Active = true;
        _muteBtn.TouchUpInside += (_, _) =>
        {
            XactMusicStreaming.ToggleMute();
            _muteBtn.SetTitle(XactMusicStreaming.IsMuted ? "Unmute" : "Mute", UIControlState.Normal);
        };
        musicRow.AddArrangedSubview(_musicLabel);
        musicRow.AddArrangedSubview(_muteBtn);

        var resetBtn = UIButton.FromType(UIButtonType.System);
        resetBtn.SetTitle("Reset Panel Size & Position", UIControlState.Normal);
        resetBtn.SetTitleColor(UIColor.White, UIControlState.Normal);
        resetBtn.TitleLabel!.Font = UIFont.BoldSystemFontOfSize(12.5f);
        resetBtn.BackgroundColor = UIColor.FromRGBA(130, 82, 54, 210);
        resetBtn.Layer.CornerRadius = 8;
        resetBtn.HeightAnchor.ConstraintEqualTo(34).Active = true;
        resetBtn.TouchUpInside += (_, _) =>
        {
            _buttonScale = 1.0f;
            _panelAlpha = 0.94f;
            scaleSlider.Value = _buttonScale;
            alphaSlider.Value = _panelAlpha;
            _scaleLabel.Text = "Button Size: 100%";
            _alphaLabel.Text = "Opacity: 94%";
            _panelContainer.Alpha = _panelAlpha;
            ResetDefaultFrame();
            SavePrefs();
        };

        stack.AddArrangedSubview(_scaleLabel);
        stack.AddArrangedSubview(scaleSlider);
        stack.AddArrangedSubview(_alphaLabel);
        stack.AddArrangedSubview(alphaSlider);
        stack.AddArrangedSubview(musicRow);
        stack.AddArrangedSubview(resetBtn);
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
            if (pw >= 260 && ph >= 140)
            {
                double px = Math.Clamp(ud.DoubleForKey(PrefPrefix + "px"), 8, Math.Max(8, (double)View.Bounds.Width - pw - 8));
                double py = Math.Clamp(ud.DoubleForKey(PrefPrefix + "py"), 8, Math.Max(8, (double)View.Bounds.Height - ph - 8));
                _panelFrame = new CGRect(px, py, Math.Min(pw, (double)View.Bounds.Width - 16), Math.Min(ph, (double)View.Bounds.Height - 16));
            }
            else
            {
                ResetDefaultFrame();
            }

            double bx = ud.DoubleForKey(PrefPrefix + "bx");
            double by = ud.DoubleForKey(PrefPrefix + "by");
            if (bx > 20 && by > 16)
            {
                _togglePill.Center = new CGPoint(
                    Math.Clamp(bx, 26, (double)View.Bounds.Width - 26),
                    Math.Clamp(by, 22, (double)View.Bounds.Height - 22));
            }

            ApplyPanelFrame();
            RebuildHotkeyButtons();
        }
    }

    private void ResetDefaultFrame()
    {
        double w = Math.Min((double)View!.Bounds.Width - 120, 460);
        if (w < 300) w = Math.Max(280, (double)View.Bounds.Width - 24);
        double h = Math.Min((double)View.Bounds.Height - 90, 210);
        if (h < 150) h = 150;
        _panelFrame = new CGRect(((double)View.Bounds.Width - w) / 2.0, 52, w, h);
        ApplyPanelFrame();
    }

    private void ApplyPanelFrame()
    {
        _panelContainer.Frame = _panelFrame;
        _panelBlur.Frame = _panelContainer.Bounds;
        LayoutHotkeyGrid();
    }

    private void RebuildHotkeyButtons()
    {
        foreach (var v in _hotkeyButtons) v.RemoveFromSuperview();
        _hotkeyButtons.Clear();

        var detected = VirtualHotkeyOverlay.DetectInstalledModHotkeys();
        var added = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var (keyTitle, modHint, sBtn) in detected)
        {
            if (added.Add(sBtn))
                _hotkeyButtons.Add(CreateKeyTile(keyTitle, modHint, sBtn, EmeraldBg, isModKey: true));
        }

        foreach (var (label, key) in DefaultHotkeys)
        {
            if (added.Add(key))
                _hotkeyButtons.Add(CreateKeyTile(label, null, key, SlateKeyBg, isModKey: false));
        }

        foreach (var v in _hotkeyButtons)
            _hotkeysScroll.AddSubview(v);

        LayoutHotkeyGrid();
    }

    private void LayoutHotkeyGrid()
    {
        double availW = Math.Max(180, (double)_panelFrame.Width - 16);
        double gap = 6 * _buttonScale;
        double baseTileH = 44 * _buttonScale;
        double x = 0;
        double y = 0;

        foreach (var tile in _hotkeyButtons)
        {
            bool isWide = tile.Tag == 1;
            double tileW = (isWide ? 96 : 56) * _buttonScale;
            if (x > 0 && x + tileW > availW)
            {
                x = 0;
                y += baseTileH + gap;
            }
            tile.Frame = new CGRect(x, y, Math.Min(tileW, availW), baseTileH);
            x += tileW + gap;
        }

        _hotkeysScroll.ContentSize = new CGSize(availW, y + baseTileH + 8);
    }

    private UIView CreateKeyTile(string mainText, string? subText, string sButtonName, UIColor bg, bool isModKey)
    {
        var btn = UIButton.FromType(UIButtonType.Custom);
        btn.Tag = isModKey ? 1 : 0;
        btn.BackgroundColor = bg;
        btn.Layer.CornerRadius = 10;
        btn.Layer.BorderWidth = 1f;
        btn.Layer.BorderColor = isModKey
            ? UIColor.FromRGBA(130, 240, 180, 140).CGColor
            : UIColor.FromRGBA(160, 195, 245, 70).CGColor;

        if (!string.IsNullOrEmpty(subText))
        {
            var titleStr = new NSMutableAttributedString($"{mainText}\n{subText}");
            titleStr.AddAttributes(new UIStringAttributes
            {
                ForegroundColor = UIColor.White,
                Font = UIFont.BoldSystemFontOfSize((nfloat)(14 * _buttonScale))
            }, new NSRange(0, mainText.Length));
            titleStr.AddAttributes(new UIStringAttributes
            {
                ForegroundColor = UIColor.FromRGB(210, 250, 225),
                Font = UIFont.SystemFontOfSize((nfloat)(9.5 * _buttonScale))
            }, new NSRange(mainText.Length + 1, subText.Length));
            btn.TitleLabel!.Lines = 2;
            btn.TitleLabel.TextAlignment = UITextAlignment.Center;
            btn.SetAttributedTitle(titleStr, UIControlState.Normal);
        }
        else
        {
            btn.SetTitle(mainText, UIControlState.Normal);
            btn.SetTitleColor(UIColor.White, UIControlState.Normal);
            btn.TitleLabel!.Font = UIFont.BoldSystemFontOfSize((nfloat)(13.5 * _buttonScale));
        }

        btn.TouchDown += (_, _) => btn.Alpha = 0.65f;
        btn.TouchUpOutside += (_, _) => btn.Alpha = 1.0f;
        btn.TouchCancel += (_, _) => btn.Alpha = 1.0f;
        btn.TouchUpInside += (_, _) =>
        {
            btn.Alpha = 1.0f;
            try
            {
                using var h = new UIImpactFeedbackGenerator(UIImpactFeedbackStyle.Light);
                h.ImpactOccurred();
            }
            catch { }

            VirtualHotkeyOverlay.SendKeyTap(sButtonName);
            if (!_pinned) HidePanel();
        };

        return btn;
    }

    private void RebuildQuickModsTab()
    {
        foreach (var v in _modsStack.ArrangedSubviews)
        {
            _modsStack.RemoveArrangedSubview(v);
            v.RemoveFromSuperview();
        }

        var openFullBtn = UIButton.FromType(UIButtonType.System);
        openFullBtn.SetTitle("Open Full Mod Manager & Import .zip…", UIControlState.Normal);
        openFullBtn.SetTitleColor(UIColor.FromRGB(20, 22, 28), UIControlState.Normal);
        openFullBtn.TitleLabel!.Font = UIFont.BoldSystemFontOfSize(12.5f);
        openFullBtn.BackgroundColor = GoldBorder;
        openFullBtn.Layer.CornerRadius = 9;
        openFullBtn.HeightAnchor.ConstraintEqualTo(34).Active = true;
        openFullBtn.TouchUpInside += (_, _) =>
        {
            var mgr = new ModManagerViewController(inGame: true, onChanged: () =>
            {
                RebuildHotkeyButtons();
                RebuildQuickModsTab();
            });
            PresentViewController(mgr, true, null);
        };
        _modsStack.AddArrangedSubview(openFullBtn);

        var mods = ModDirectoryService.ScanMods();
        foreach (var mod in mods)
        {
            var row = new UIView
            {
                BackgroundColor = UIColor.FromRGBA(28, 38, 56, 220),
                Layer = { CornerRadius = 9 },
                TranslatesAutoresizingMaskIntoConstraints = false
            };
            row.HeightAnchor.ConstraintEqualTo(42).Active = true;

            var lbl = new UILabel
            {
                Text = $"{mod.DisplayName}{(string.IsNullOrEmpty(mod.Version) ? "" : $" v{mod.Version}")}",
                TextColor = mod.IsEnabled ? UIColor.White : UIColor.FromRGB(140, 150, 165),
                Font = UIFont.SystemFontOfSize(12.5f),
                TranslatesAutoresizingMaskIntoConstraints = false
            };

            var sw = new UISwitch
            {
                On = mod.IsEnabled,
                OnTintColor = EmeraldBg,
                Transform = CGAffineTransform.MakeScale(0.75f, 0.75f),
                TranslatesAutoresizingMaskIntoConstraints = false
            };
            sw.ValueChanged += (_, _) =>
            {
                if (ModDirectoryService.ToggleMod(mod, sw.On))
                {
                    RebuildQuickModsTab();
                    RebuildHotkeyButtons();
                }
            };

            var cfgBtn = MakeHeaderActionBtn("Cfg", mod.ConfigPath != null ? GoldBorder : UIColor.FromRGB(70, 78, 92));
            cfgBtn.SetTitleColor(UIColor.FromRGB(20, 22, 28), UIControlState.Normal);
            cfgBtn.Enabled = mod.ConfigPath != null;
            cfgBtn.Alpha = mod.ConfigPath != null ? 1.0f : 0.35f;
            cfgBtn.TouchUpInside += (_, _) =>
            {
                if (mod.ConfigPath != null)
                {
                    PresentViewController(new ModConfigEditorViewController(mod.DisplayName, mod.ConfigPath, () => RebuildHotkeyButtons()), true, null);
                }
            };

            row.AddSubview(lbl);
            row.AddSubview(cfgBtn);
            row.AddSubview(sw);

            NSLayoutConstraint.ActivateConstraints(new[]
            {
                sw.CenterYAnchor.ConstraintEqualTo(row.CenterYAnchor),
                sw.TrailingAnchor.ConstraintEqualTo(row.TrailingAnchor, -6),

                cfgBtn.CenterYAnchor.ConstraintEqualTo(row.CenterYAnchor),
                cfgBtn.TrailingAnchor.ConstraintEqualTo(sw.LeadingAnchor, -4),
                cfgBtn.WidthAnchor.ConstraintEqualTo(38),
                cfgBtn.HeightAnchor.ConstraintEqualTo(24),

                lbl.CenterYAnchor.ConstraintEqualTo(row.CenterYAnchor),
                lbl.LeadingAnchor.ConstraintEqualTo(row.LeadingAnchor, 10),
                lbl.TrailingAnchor.ConstraintEqualTo(cfgBtn.LeadingAnchor, -6)
            });

            _modsStack.AddArrangedSubview(row);
        }
    }

    private void SwitchTab()
    {
        nint idx = _tabControl.SelectedSegment;
        _hotkeysScroll.Hidden = idx != 0;
        _modsScroll.Hidden = idx != 1;
        _styleScroll.Hidden = idx != 2;

        if (idx == 0) RebuildHotkeyButtons();
        else if (idx == 1) RebuildQuickModsTab();
        else if (idx == 2)
        {
            _musicLabel.Text = $"Music: {XactMusicStreaming.CurrentTrackInfo}";
            _muteBtn.SetTitle(XactMusicStreaming.IsMuted ? "Unmute" : "Mute", UIControlState.Normal);
        }
    }

    private static UIButton MakeHeaderActionBtn(string title, UIColor bg)
    {
        var btn = UIButton.FromType(UIButtonType.System);
        btn.SetTitle(title, UIControlState.Normal);
        btn.SetTitleColor(UIColor.White, UIControlState.Normal);
        btn.TitleLabel!.Font = UIFont.BoldSystemFontOfSize(11);
        btn.BackgroundColor = bg;
        btn.Layer.CornerRadius = 7;
        btn.TranslatesAutoresizingMaskIntoConstraints = false;
        return btn;
    }

    private void TogglePanel()
    {
        if (_panelVisible) HidePanel();
        else
        {
            _panelVisible = true;
            _panelContainer.Hidden = false;
            SwitchTab();
        }
    }

    private void HidePanel()
    {
        _panelVisible = false;
        _panelContainer.Hidden = true;
    }

    private void PromptCustomKey()
    {
        var alert = UIAlertController.Create(
            "Send SMAPI Key",
            "Enter any SMAPI SButton name (e.g. P, I, F1, F5, OemTilde, Space):",
            UIAlertControllerStyle.Alert);
        alert.AddTextField(tf =>
        {
            tf.Placeholder = "P";
            tf.AutocapitalizationType = UITextAutocapitalizationType.None;
            tf.AutocorrectionType = UITextAutocorrectionType.No;
        });
        alert.AddAction(UIAlertAction.Create("Cancel", UIAlertActionStyle.Cancel, null));
        alert.AddAction(UIAlertAction.Create("Send", UIAlertActionStyle.Default, _ =>
        {
            string? key = alert.TextFields?[0]?.Text?.Trim();
            if (!string.IsNullOrEmpty(key))
            {
                VirtualHotkeyOverlay.SendKeyTap(key);
                if (!_pinned) HidePanel();
            }
        }));
        PresentViewController(alert, true, null);
    }

    private void HandleTriggerDrag(UIPanGestureRecognizer gr)
    {
        var d = gr.TranslationInView(View);
        var c = _togglePill.Center;
        nfloat nx = (nfloat)Math.Clamp((double)(c.X + d.X), 26.0, (double)(View!.Bounds.Width - 26));
        nfloat ny = (nfloat)Math.Clamp((double)(c.Y + d.Y), 22.0, (double)(View.Bounds.Height - 22));
        _togglePill.Center = new CGPoint(nx, ny);
        gr.SetTranslation(CGPoint.Empty, View);
        if (gr.State == UIGestureRecognizerState.Ended) SavePrefs();
    }

    private void HandlePanelDrag(UIPanGestureRecognizer gr)
    {
        var d = gr.TranslationInView(View);
        double nx = Math.Clamp((double)(_panelFrame.X + d.X), 6.0, Math.Max(6.0, (double)(View!.Bounds.Width - _panelFrame.Width - 6)));
        double ny = Math.Clamp((double)(_panelFrame.Y + d.Y), 6.0, Math.Max(6.0, (double)(View.Bounds.Height - _panelFrame.Height - 6)));
        _panelFrame = new CGRect(nx, ny, _panelFrame.Width, _panelFrame.Height);
        ApplyPanelFrame();
        gr.SetTranslation(CGPoint.Empty, View);
        if (gr.State == UIGestureRecognizerState.Ended) SavePrefs();
    }

    private void HandleResizeDrag(UIPanGestureRecognizer gr)
    {
        var d = gr.TranslationInView(View);
        double maxW = Math.Max(280.0, (double)(View!.Bounds.Width - _panelFrame.X - 8));
        double maxH = Math.Max(150.0, (double)(View.Bounds.Height - _panelFrame.Y - 8));
        double nw = Math.Clamp((double)(_panelFrame.Width + d.X), 280.0, maxW);
        double nh = Math.Clamp((double)(_panelFrame.Height + d.Y), 140.0, maxH);
        _panelFrame = new CGRect(_panelFrame.X, _panelFrame.Y, nw, nh);
        ApplyPanelFrame();
        gr.SetTranslation(CGPoint.Empty, View);
        if (gr.State == UIGestureRecognizerState.Ended) SavePrefs();
    }
}
