using System.Reflection;
using System.Runtime.Loader;
using System.Text.Json;
using CoreGraphics;
using Foundation;
using UIKit;

namespace StardewMobileHost.iOS;

/// <summary>
/// Native Apple HIG floating hotkey HUD for iOS SMAPI:
/// - Keys-only in-game overlay (no mod toggling while inside a live world)
/// - Translucent SystemMaterialDark frosted glass with subtle hairline borders & SF Symbols
/// - Freely draggable trigger pill & HUD window, plus smooth corner drag-to-resize
/// - Auto-detects hotkeys from enabled Mods/*/config.json (only real mods with manifest.json)
/// - Compact collapsible settings strip (button scale, opacity, Music.xwb mute & track info)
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
            HostLogger.Log("[HotkeyOverlay] Native iOS hotkey HUD installed.");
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
            foreach (var mod in ModDirectoryService.ScanMods())
            {
                if (!mod.IsEnabled || string.IsNullOrEmpty(mod.ConfigPath) || !File.Exists(mod.ConfigPath))
                    continue;

                try
                {
                    string shortMod = mod.DisplayName.Length > 11 ? mod.DisplayName[..10] + "…" : mod.DisplayName;

                    using var doc = JsonDocument.Parse(File.ReadAllText(mod.ConfigPath), new JsonDocumentOptions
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
    private const string PrefPrefix = "smapi_overlay_v6_";

    private UIVisualEffectView _triggerPill = null!;
    private UIView _panelContainer = null!;
    private UIVisualEffectView _panelBlur = null!;
    private UIView _headerBar = null!;
    private UIButton _muteBtn = null!;
    private UIButton _settingsBtn = null!;
    private UIButton _pinBtn = null!;
    private UIView _settingsDrawer = null!;
    private NSLayoutConstraint _settingsHeightConstraint = null!;
    private UIScrollView _hotkeysScroll = null!;
    private UIView _resizeHandle = null!;

    private UILabel _scaleValueLbl = null!;
    private UILabel _alphaValueLbl = null!;
    private UILabel _musicTrackLbl = null!;
    private UISlider _scaleSlider = null!;
    private UISlider _alphaSlider = null!;

    private readonly List<UIView> _hotkeyButtons = new();
    private List<(string KeyTitle, string ModHint, string SButton)> _cachedModHotkeys = new();

    private bool _panelVisible;
    private bool _pinned;
    private bool _settingsOpen;
    private float _buttonScale = 1.0f;
    private float _panelAlpha = 0.96f;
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
        BuildTriggerButton();
        BuildFloatingPanel();
    }

    private void LoadPrefs()
    {
        var ud = NSUserDefaults.StandardUserDefaults;
        float sc = ud.FloatForKey(PrefPrefix + "scale");
        if (sc >= 0.75f && sc <= 1.50f) _buttonScale = sc;
        float al = ud.FloatForKey(PrefPrefix + "alpha");
        if (al >= 0.45f && al <= 1.00f) _panelAlpha = al;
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
        View!.AddSubview(_triggerPill);
    }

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

        // Clean draggable top bar with centered iOS grabber capsule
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

        // Collapsible inline settings drawer (hidden by default)
        _settingsDrawer = BuildSettingsDrawer();
        content.AddSubview(_settingsDrawer);

        // Adaptive multi-row keycap scroll view
        _hotkeysScroll = new UIScrollView
        {
            ShowsVerticalScrollIndicator = true,
            AlwaysBounceVertical = true,
            TranslatesAutoresizingMaskIntoConstraints = false
        };
        content.AddSubview(_hotkeysScroll);

        // Subtle bottom-right resize handle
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

        // Row 1: Button scale
        var scaleRow = new UIStackView { Axis = UILayoutConstraintAxis.Horizontal, Spacing = 8, Alignment = UIStackViewAlignment.Center };
        var scaleTitle = new UILabel { Text = "Кнопки", TextColor = UIColor.FromWhiteAlpha(1f, 0.72f), Font = UIFont.SystemFontOfSize(12) };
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

        // Row 2: Opacity
        var alphaRow = new UIStackView { Axis = UILayoutConstraintAxis.Horizontal, Spacing = 8, Alignment = UIStackViewAlignment.Center };
        var alphaTitle = new UILabel { Text = "Видимость", TextColor = UIColor.FromWhiteAlpha(1f, 0.72f), Font = UIFont.SystemFontOfSize(12) };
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

        // Row 3: Music status + Reset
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
        resetBtn.SetTitle("Сбросить", UIControlState.Normal);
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

        // If panel is too short to comfortably show settings + keys, expand height gently
        if (_settingsOpen && _panelFrame.Height < 220)
        {
            double maxH = Math.Max(220, (double)View!.Bounds.Height - (double)_panelFrame.Y - 12);
            _panelFrame = new CGRect(_panelFrame.X, _panelFrame.Y, _panelFrame.Width, Math.Min(230, maxH));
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
            if (pw >= 230 && ph >= 115)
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
        double w = Math.Min((double)View!.Bounds.Width - 120, 420);
        if (w < 260) w = Math.Max(230, (double)View.Bounds.Width - 24);
        double h = Math.Min((double)View.Bounds.Height - 90, 176);
        if (h < 130) h = 130;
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

        foreach (var (keyTitle, modHint, sBtn) in _cachedModHotkeys)
        {
            if (added.Add(sBtn))
                _hotkeyButtons.Add(CreateKeycap(keyTitle, modHint, sBtn, isModKey: true));
        }

        foreach (var (label, key) in DefaultHotkeys)
        {
            if (added.Add(key))
                _hotkeyButtons.Add(CreateKeycap(label, null, key, isModKey: false));
        }

        foreach (var v in _hotkeyButtons)
            _hotkeysScroll.AddSubview(v);

        LayoutHotkeyGrid();
    }

    private void LayoutHotkeyGrid()
    {
        double availW = Math.Max(160, (double)_panelFrame.Width - 20);
        double gap = 6 * _buttonScale;
        double tileH = 42 * _buttonScale;
        double x = 0;
        double y = 0;

        foreach (var tile in _hotkeyButtons)
        {
            bool isWide = tile.Tag == 1;
            double tileW = (isWide ? 92 : 52) * _buttonScale;
            if (x > 0 && x + tileW > availW)
            {
                x = 0;
                y += tileH + gap;
            }
            tile.Frame = new CGRect(x, y, Math.Min(tileW, availW), tileH);
            x += tileW + gap;
        }

        _hotkeysScroll.ContentSize = new CGSize(availW, y + tileH + 8);
    }

    private UIView CreateKeycap(string mainText, string? subText, string sButtonName, bool isModKey)
    {
        var btn = UIButton.FromType(UIButtonType.Custom);
        btn.Tag = isModKey ? 1 : 0;
        btn.BackgroundColor = isModKey
            ? UIColor.SystemBlue.ColorWithAlpha(0.28f)
            : UIColor.FromWhiteAlpha(1f, 0.12f);
        btn.Layer.CornerRadius = 9;
        btn.Layer.BorderWidth = 0.5f;
        btn.Layer.BorderColor = isModKey
            ? UIColor.SystemBlue.ColorWithAlpha(0.55f).CGColor
            : UIColor.FromWhiteAlpha(1f, 0.15f).CGColor;

        if (!string.IsNullOrEmpty(subText))
        {
            var titleStr = new NSMutableAttributedString($"{mainText}\n{subText}");
            titleStr.AddAttributes(new UIStringAttributes
            {
                ForegroundColor = UIColor.White,
                Font = UIFont.SystemFontOfSize((nfloat)(13.5 * _buttonScale), UIFontWeight.Semibold)
            }, new NSRange(0, mainText.Length));
            titleStr.AddAttributes(new UIStringAttributes
            {
                ForegroundColor = UIColor.FromWhiteAlpha(1f, 0.72f),
                Font = UIFont.SystemFontOfSize((nfloat)(9.5 * _buttonScale), UIFontWeight.Regular)
            }, new NSRange(mainText.Length + 1, subText.Length));
            btn.TitleLabel!.Lines = 2;
            btn.TitleLabel.TextAlignment = UITextAlignment.Center;
            btn.SetAttributedTitle(titleStr, UIControlState.Normal);
        }
        else
        {
            btn.SetTitle(mainText, UIControlState.Normal);
            btn.SetTitleColor(UIColor.FromWhiteAlpha(1f, 0.94f), UIControlState.Normal);
            btn.TitleLabel!.Font = UIFont.SystemFontOfSize((nfloat)(13 * _buttonScale), UIFontWeight.Medium);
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

            VirtualHotkeyOverlay.SendKeyTap(sButtonName);
            if (!_pinned) HidePanel();
        };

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
        RebuildHotkeyButtons();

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
        double nw = Math.Clamp((double)_panelFrame.Width + (double)delta.X, 230, Math.Max(230, maxW));
        double nh = Math.Clamp((double)_panelFrame.Height + (double)delta.Y, 115, Math.Max(115, maxH));
        _panelFrame = new CGRect(_panelFrame.X, _panelFrame.Y, nw, nh);
        ApplyPanelFrame();
        if (pan.State == UIGestureRecognizerState.Ended) SavePrefs();
    }

    private void PromptCustomKey()
    {
        var alert = UIAlertController.Create(
            "Отправить клавишу",
            "Введите название клавиши SMAPI (например: P, F2, OemTilde, LeftControl).",
            UIAlertControllerStyle.Alert);
        alert.AddTextField(tf =>
        {
            tf.Placeholder = "P";
            tf.AutocapitalizationType = UITextAutocapitalizationType.None;
            tf.AutocorrectionType = UITextAutocorrectionType.No;
        });
        alert.AddAction(UIAlertAction.Create("Отмена", UIAlertActionStyle.Cancel, null));
        alert.AddAction(UIAlertAction.Create("Нажать", UIAlertActionStyle.Default, _ =>
        {
            string? key = alert.TextFields?[0].Text?.Trim();
            if (!string.IsNullOrEmpty(key))
            {
                VirtualHotkeyOverlay.SendKeyTap(key);
                if (!_pinned) HidePanel();
            }
        }));
        PresentViewController(alert, true, null);
    }
}
