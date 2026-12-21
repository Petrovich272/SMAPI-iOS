using System.Reflection;
using System.Runtime.Loader;
using System.Text.Json;
using CoreGraphics;
using Foundation;
using UIKit;

namespace StardewMobileHost.iOS;

/// <summary>
/// Draggable floating native UIKit hotkey bar that injects keyboard SButton presses directly
/// into SMAPI's VirtualInputBridge.OverrideButton(SButton, bool) so PC mods (CJB Cheats Menu [P],
/// CJB Item Spawner [I], Lookup Anything [F1], GMCM, etc.) work seamlessly on iPhone/iPad.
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
            HostLogger.Log("[HotkeyOverlay] Native UIKit virtual hotkeys overlay installed.");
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

            // Release after ~110ms (~6 game frames) so SMAPI Input.ButtonPressed / ButtonsChanged fires cleanly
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

    /// <summary>
    /// Scans Documents/Mods/*/config.json for likely keybind entries (e.g. OpenMenuKey: "P")
    /// so installed mods' hotkeys appear automatically at the top of the hotkey bar.
    /// </summary>
    public static List<(string Label, string SButton)> DetectInstalledModHotkeys()
    {
        var result = new List<(string, string)>();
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
                    string shortMod = modFolder.Length > 10 ? modFolder[..10] : modFolder;
                    using var doc = JsonDocument.Parse(File.ReadAllText(cfg));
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

                        // Handle comma-separated keybind lists like "P, LeftShoulder" -> take first key
                        string firstKey = raw.Split(',', '+')[0].Trim();
                        if (firstKey.Length == 0 || firstKey.Length > 16) continue;
                        if (seenButtons.Add(firstKey))
                        {
                            result.Add(($"{firstKey} ({shortMod})", firstKey));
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
        // Pass touches straight through to Stardew Valley unless hitting our button or panel
        if (hit == null || hit == this || hit == RootViewController?.View)
            return null;
        return hit;
    }
}

internal sealed class HotkeyOverlayViewController : UIViewController
{
    private UIButton _toggleBtn = null!;
    private UIView _panel = null!;
    private UIStackView _keysStack = null!;
    private bool _panelVisible;
    private bool _pinned;
    private UIButton _pinBtn = null!;

    private static readonly (string Label, string Key)[] DefaultHotkeys =
    {
        ("P", "P"),
        ("I", "I"),
        ("F1", "F1"),
        ("F2", "F2"),
        ("F3", "F3"),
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
        ("Enter", "Enter")
    };

    public override void ViewDidLoad()
    {
        base.ViewDidLoad();
        View!.BackgroundColor = UIColor.Clear;

        // Floating draggable toggle button (top-center-left, clear of clock and toolbar)
        _toggleBtn = UIButton.FromType(UIButtonType.System);
        _toggleBtn.Frame = new CGRect(120, 12, 42, 34);
        _toggleBtn.SetTitle("⌨", UIControlState.Normal);
        _toggleBtn.SetTitleColor(UIColor.White, UIControlState.Normal);
        _toggleBtn.TitleLabel!.Font = UIFont.BoldSystemFontOfSize(18);
        _toggleBtn.BackgroundColor = UIColor.FromRGBA(18, 26, 42, 185);
        _toggleBtn.Layer.CornerRadius = 10;
        _toggleBtn.Layer.BorderWidth = 1f;
        _toggleBtn.Layer.BorderColor = UIColor.FromRGBA(140, 190, 255, 160).CGColor;
        _toggleBtn.TouchUpInside += (_, _) => TogglePanel();

        var pan = new UIPanGestureRecognizer(HandleDrag);
        _toggleBtn.AddGestureRecognizer(pan);
        View.AddSubview(_toggleBtn);

        // Expandable hotkey bar panel
        _panel = new UIView
        {
            BackgroundColor = UIColor.FromRGBA(14, 20, 34, 225),
            Hidden = true,
            Layer =
            {
                CornerRadius = 12,
                BorderWidth = 1f,
                BorderColor = UIColor.FromRGBA(120, 175, 255, 170).CGColor
            }
        };

        var header = new UIStackView
        {
            Axis = UILayoutConstraintAxis.Horizontal,
            Spacing = 6,
            Distribution = UIStackViewDistribution.Fill,
            TranslatesAutoresizingMaskIntoConstraints = false
        };

        var hdrLabel = new UILabel
        {
            Text = "SMAPI Hotkeys",
            TextColor = UIColor.FromRGB(190, 220, 255),
            Font = UIFont.BoldSystemFontOfSize(12)
        };

        var customBtn = MakeSmallBtn("Any Key…", UIColor.FromRGB(64, 96, 152));
        customBtn.TouchUpInside += (_, _) => PromptCustomKey();

        _pinBtn = MakeSmallBtn("Pin", UIColor.FromRGB(60, 74, 96));
        _pinBtn.TouchUpInside += (_, _) =>
        {
            _pinned = !_pinned;
            _pinBtn.BackgroundColor = _pinned ? UIColor.FromRGB(42, 148, 86) : UIColor.FromRGB(60, 74, 96);
            _pinBtn.SetTitle(_pinned ? "Pinned" : "Pin", UIControlState.Normal);
        };

        var closeBtn = MakeSmallBtn("✕", UIColor.FromRGB(145, 52, 58));
        closeBtn.TouchUpInside += (_, _) => HidePanel();

        header.AddArrangedSubview(hdrLabel);
        header.AddArrangedSubview(customBtn);
        header.AddArrangedSubview(_pinBtn);
        header.AddArrangedSubview(closeBtn);

        var scroll = new UIScrollView
        {
            ShowsHorizontalScrollIndicator = true,
            AlwaysBounceHorizontal = true,
            TranslatesAutoresizingMaskIntoConstraints = false
        };

        _keysStack = new UIStackView
        {
            Axis = UILayoutConstraintAxis.Horizontal,
            Spacing = 6,
            Alignment = UIStackViewAlignment.Fill,
            TranslatesAutoresizingMaskIntoConstraints = false
        };
        scroll.AddSubview(_keysStack);

        _panel.AddSubview(header);
        _panel.AddSubview(scroll);
        View.AddSubview(_panel);

        NSLayoutConstraint.ActivateConstraints(new[]
        {
            header.TopAnchor.ConstraintEqualTo(_panel.TopAnchor, 6),
            header.LeadingAnchor.ConstraintEqualTo(_panel.LeadingAnchor, 10),
            header.TrailingAnchor.ConstraintEqualTo(_panel.TrailingAnchor, -10),
            header.HeightAnchor.ConstraintEqualTo(24),

            scroll.TopAnchor.ConstraintEqualTo(header.BottomAnchor, 6),
            scroll.LeadingAnchor.ConstraintEqualTo(_panel.LeadingAnchor, 8),
            scroll.TrailingAnchor.ConstraintEqualTo(_panel.TrailingAnchor, -8),
            scroll.BottomAnchor.ConstraintEqualTo(_panel.BottomAnchor, -8),

            _keysStack.TopAnchor.ConstraintEqualTo(scroll.ContentLayoutGuide.TopAnchor),
            _keysStack.BottomAnchor.ConstraintEqualTo(scroll.ContentLayoutGuide.BottomAnchor),
            _keysStack.LeadingAnchor.ConstraintEqualTo(scroll.ContentLayoutGuide.LeadingAnchor),
            _keysStack.TrailingAnchor.ConstraintEqualTo(scroll.ContentLayoutGuide.TrailingAnchor),
            _keysStack.HeightAnchor.ConstraintEqualTo(scroll.FrameLayoutGuide.HeightAnchor)
        });

        RebuildHotkeyButtons();
    }

    public override void ViewDidLayoutSubviews()
    {
        base.ViewDidLayoutSubviews();
        nfloat w = (nfloat)Math.Min((double)(View!.Bounds.Width - 160), 480.0);
        if (w < 260) w = View.Bounds.Width - 24;
        _panel.Frame = new CGRect((View.Bounds.Width - w) / 2, 54, w, 86);
    }

    private void RebuildHotkeyButtons()
    {
        foreach (var v in _keysStack.ArrangedSubviews)
        {
            _keysStack.RemoveArrangedSubview(v);
            v.RemoveFromSuperview();
        }

        var detected = VirtualHotkeyOverlay.DetectInstalledModHotkeys();
        var added = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var (label, key) in detected)
        {
            if (added.Add(key))
                _keysStack.AddArrangedSubview(MakeKeyButton(label, key, UIColor.FromRGB(42, 136, 92)));
        }

        foreach (var (label, key) in DefaultHotkeys)
        {
            if (added.Add(key))
                _keysStack.AddArrangedSubview(MakeKeyButton(label, key, UIColor.FromRGB(46, 72, 118)));
        }
    }

    private UIButton MakeKeyButton(string title, string sButtonName, UIColor bg)
    {
        var btn = UIButton.FromType(UIButtonType.System);
        btn.SetTitle($"  {title}  ", UIControlState.Normal);
        btn.SetTitleColor(UIColor.White, UIControlState.Normal);
        btn.TitleLabel!.Font = UIFont.BoldSystemFontOfSize(14);
        btn.BackgroundColor = bg;
        btn.Layer.CornerRadius = 8;
        btn.TouchUpInside += (_, _) =>
        {
            try
            {
                using var h = new UIImpactFeedbackGenerator(UIImpactFeedbackStyle.Light);
                h.ImpactOccurred();
            }
            catch { }

            VirtualHotkeyOverlay.SendKeyTap(sButtonName);
            if (!_pinned)
                HidePanel();
        };
        return btn;
    }

    private static UIButton MakeSmallBtn(string title, UIColor bg)
    {
        var btn = UIButton.FromType(UIButtonType.System);
        btn.SetTitle($" {title} ", UIControlState.Normal);
        btn.SetTitleColor(UIColor.White, UIControlState.Normal);
        btn.TitleLabel!.Font = UIFont.BoldSystemFontOfSize(11);
        btn.BackgroundColor = bg;
        btn.Layer.CornerRadius = 6;
        return btn;
    }

    private void TogglePanel()
    {
        if (_panelVisible)
            HidePanel();
        else
        {
            RebuildHotkeyButtons();
            _panelVisible = true;
            _panel.Hidden = false;
        }
    }

    private void HidePanel()
    {
        _panelVisible = false;
        _panel.Hidden = true;
    }

    private void PromptCustomKey()
    {
        var alert = UIAlertController.Create(
            "Send SMAPI Key",
            "Enter any SMAPI SButton name (e.g. P, I, F1, F5, OemTilde, LeftControl, Space):",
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

    private void HandleDrag(UIPanGestureRecognizer gr)
    {
        var delta = gr.TranslationInView(View);
        var c = _toggleBtn.Center;
        nfloat nx = (nfloat)Math.Clamp((double)(c.X + delta.X), 24.0, (double)(View!.Bounds.Width - 24));
        nfloat ny = (nfloat)Math.Clamp((double)(c.Y + delta.Y), 20.0, (double)(View.Bounds.Height - 20));
        _toggleBtn.Center = new CGPoint(nx, ny);
        gr.SetTranslation(CGPoint.Empty, View);
    }
}
