using System.Text.Json;
using System.Text.Json.Nodes;
using CoreGraphics;
using Foundation;
using UIKit;
using UniformTypeIdentifiers;

namespace StardewMobileHost.iOS;

internal sealed class InstalledModEntry
{
    public string FolderPath { get; set; } = "";
    public string FolderName { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public string Version { get; set; } = "";
    public string Author { get; set; } = "";
    public string? ConfigPath { get; set; }
    public bool IsEnabled { get; set; }
}

internal static class ModDirectoryService
{
    public static string ModsDir => Path.Combine(HostLogger.DocumentsDir, "Mods");

    public static List<InstalledModEntry> ScanMods()
    {
        var list = new List<InstalledModEntry>();
        Directory.CreateDirectory(ModsDir);

        foreach (string dir in Directory.EnumerateDirectories(ModsDir))
        {
            string folderName = Path.GetFileName(dir);
            if (string.IsNullOrEmpty(folderName) || folderName.Equals(".smapi", StringComparison.OrdinalIgnoreCase))
                continue;

            bool enabled = !folderName.StartsWith('.');
            string cleanName = enabled ? folderName : folderName.TrimStart('.');

            string? manifestPath = FindFileShallow(dir, "manifest.json");
            string? configPath = FindFileShallow(dir, "config.json");

            string name = cleanName;
            string version = "";
            string author = "";

            if (manifestPath != null)
            {
                try
                {
                    using var doc = JsonDocument.Parse(File.ReadAllText(manifestPath), new JsonDocumentOptions
                    {
                        CommentHandling = JsonCommentHandling.Skip,
                        AllowTrailingCommas = true
                    });
                    if (doc.RootElement.TryGetProperty("Name", out var n) && n.ValueKind == JsonValueKind.String)
                        name = n.GetString() ?? cleanName;
                    if (doc.RootElement.TryGetProperty("Version", out var v) && v.ValueKind == JsonValueKind.String)
                        version = v.GetString() ?? "";
                    if (doc.RootElement.TryGetProperty("Author", out var a) && a.ValueKind == JsonValueKind.String)
                        author = a.GetString() ?? "";
                }
                catch { }
            }

            list.Add(new InstalledModEntry
            {
                FolderPath = dir,
                FolderName = folderName,
                DisplayName = name,
                Version = version,
                Author = author,
                ConfigPath = configPath,
                IsEnabled = enabled
            });
        }

        return list.OrderByDescending(m => m.IsEnabled).ThenBy(m => m.DisplayName, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public static bool ToggleMod(InstalledModEntry mod, bool enable)
    {
        try
        {
            string parent = Path.GetDirectoryName(mod.FolderPath)!;
            string clean = mod.FolderName.TrimStart('.');
            string targetName = enable ? clean : "." + clean;
            string targetPath = Path.Combine(parent, targetName);
            if (string.Equals(mod.FolderPath, targetPath, StringComparison.Ordinal))
                return true;
            if (Directory.Exists(targetPath))
                return false;

            Directory.Move(mod.FolderPath, targetPath);
            mod.FolderPath = targetPath;
            mod.FolderName = targetName;
            mod.IsEnabled = enable;
            if (mod.ConfigPath != null)
                mod.ConfigPath = FindFileShallow(targetPath, "config.json");
            return true;
        }
        catch (Exception ex)
        {
            HostLogger.Log($"[ModManager] ToggleMod failed: {ex.Message}");
            return false;
        }
    }

    public static bool DeleteMod(InstalledModEntry mod)
    {
        try
        {
            if (Directory.Exists(mod.FolderPath))
                Directory.Delete(mod.FolderPath, recursive: true);
            return true;
        }
        catch (Exception ex)
        {
            HostLogger.Log($"[ModManager] DeleteMod failed: {ex.Message}");
            return false;
        }
    }

    private static string? FindFileShallow(string dir, string fileName)
    {
        string direct = Path.Combine(dir, fileName);
        if (File.Exists(direct)) return direct;
        try
        {
            return Directory.EnumerateFiles(dir, fileName, SearchOption.AllDirectories).FirstOrDefault();
        }
        catch { return null; }
    }
}

/// <summary>
/// Full-featured native iOS Mod Manager: enable/disable mods, delete mods, import .zip mods,
/// and edit any mod's config.json (both visual form and raw JSON with syntax validation).
/// </summary>
internal sealed class ModManagerViewController : UIViewController, IUITableViewDataSource, IUITableViewDelegate, IUIDocumentPickerDelegate
{
    private readonly Action? _onChanged;
    private readonly bool _inGame;
    private List<InstalledModEntry> _mods = new();
    private UITableView _table = null!;
    private UILabel _bannerLabel = null!;
    private bool _hasModifications;

    private static readonly UIColor BgDark = UIColor.FromRGB(16, 22, 34);
    private static readonly UIColor CardDark = UIColor.FromRGB(26, 35, 52);
    private static readonly UIColor GoldAccent = UIColor.FromRGB(236, 188, 92);

    public ModManagerViewController(bool inGame, Action? onChanged = null)
    {
        _inGame = inGame;
        _onChanged = onChanged;
        ModalPresentationStyle = UIModalPresentationStyle.PageSheet;
    }

    public override void ViewDidLoad()
    {
        base.ViewDidLoad();
        View!.BackgroundColor = BgDark;

        var header = new UIView { BackgroundColor = UIColor.FromRGB(22, 30, 46), TranslatesAutoresizingMaskIntoConstraints = false };
        var title = new UILabel
        {
            Text = "SMAPI Mod Manager",
            TextColor = GoldAccent,
            Font = UIFont.BoldSystemFontOfSize(18),
            TranslatesAutoresizingMaskIntoConstraints = false
        };

        var importBtn = MakeHeaderBtn("+ Import .zip", UIColor.FromRGB(46, 118, 196));
        importBtn.TouchUpInside += (_, _) => OpenModPicker();

        var doneBtn = MakeHeaderBtn("Done", UIColor.FromRGB(52, 148, 92));
        doneBtn.TouchUpInside += (_, _) =>
        {
            _onChanged?.Invoke();
            DismissViewController(true, null);
        };

        header.AddSubview(title);
        header.AddSubview(importBtn);
        header.AddSubview(doneBtn);

        _bannerLabel = new UILabel
        {
            Text = _inGame
                ? "Toggle mods, edit config.json, or import .zip (restart app to reload toggled mods)"
                : "Toggle mods, edit config.json, or import .zip before launching SMAPI",
            TextColor = UIColor.FromRGB(175, 198, 232),
            Font = UIFont.SystemFontOfSize(12),
            Lines = 0,
            TextAlignment = UITextAlignment.Center,
            TranslatesAutoresizingMaskIntoConstraints = false
        };

        _table = new UITableView(CGRect.Empty, UITableViewStyle.Plain)
        {
            BackgroundColor = BgDark,
            SeparatorColor = UIColor.FromRGBA(255, 255, 255, 26),
            RowHeight = 72,
            DataSource = this,
            Delegate = this,
            TranslatesAutoresizingMaskIntoConstraints = false
        };

        View.AddSubview(header);
        View.AddSubview(_bannerLabel);
        View.AddSubview(_table);

        NSLayoutConstraint.ActivateConstraints(new[]
        {
            header.TopAnchor.ConstraintEqualTo(View.SafeAreaLayoutGuide.TopAnchor),
            header.LeadingAnchor.ConstraintEqualTo(View.LeadingAnchor),
            header.TrailingAnchor.ConstraintEqualTo(View.TrailingAnchor),
            header.HeightAnchor.ConstraintEqualTo(54),

            title.CenterYAnchor.ConstraintEqualTo(header.CenterYAnchor),
            title.LeadingAnchor.ConstraintEqualTo(header.LeadingAnchor, 16),

            doneBtn.CenterYAnchor.ConstraintEqualTo(header.CenterYAnchor),
            doneBtn.TrailingAnchor.ConstraintEqualTo(header.TrailingAnchor, -14),
            doneBtn.HeightAnchor.ConstraintEqualTo(34),

            importBtn.CenterYAnchor.ConstraintEqualTo(header.CenterYAnchor),
            importBtn.TrailingAnchor.ConstraintEqualTo(doneBtn.LeadingAnchor, -8),
            importBtn.HeightAnchor.ConstraintEqualTo(34),

            _bannerLabel.TopAnchor.ConstraintEqualTo(header.BottomAnchor, 8),
            _bannerLabel.LeadingAnchor.ConstraintEqualTo(View.SafeAreaLayoutGuide.LeadingAnchor, 14),
            _bannerLabel.TrailingAnchor.ConstraintEqualTo(View.SafeAreaLayoutGuide.TrailingAnchor, -14),

            _table.TopAnchor.ConstraintEqualTo(_bannerLabel.BottomAnchor, 8),
            _table.LeadingAnchor.ConstraintEqualTo(View.SafeAreaLayoutGuide.LeadingAnchor),
            _table.TrailingAnchor.ConstraintEqualTo(View.SafeAreaLayoutGuide.TrailingAnchor),
            _table.BottomAnchor.ConstraintEqualTo(View.BottomAnchor)
        });

        ReloadMods();
    }

    private void ReloadMods()
    {
        _mods = ModDirectoryService.ScanMods();
        _table.ReloadData();
        if (_hasModifications && _inGame)
        {
            _bannerLabel.Text = "Changes saved! Restart the app so SMAPI loads the updated mod list.";
            _bannerLabel.TextColor = GoldAccent;
        }
    }

    private static UIButton MakeHeaderBtn(string title, UIColor bg)
    {
        var btn = UIButton.FromType(UIButtonType.System);
        btn.SetTitle($"  {title}  ", UIControlState.Normal);
        btn.SetTitleColor(UIColor.White, UIControlState.Normal);
        btn.TitleLabel!.Font = UIFont.BoldSystemFontOfSize(13);
        btn.BackgroundColor = bg;
        btn.Layer.CornerRadius = 8;
        btn.TranslatesAutoresizingMaskIntoConstraints = false;
        return btn;
    }

    public nint RowsInSection(UITableView tableView, nint section) => _mods.Count;

    public UITableViewCell GetCell(UITableView tableView, NSIndexPath indexPath)
    {
        var mod = _mods[indexPath.Row];
        var cell = new UITableViewCell(UITableViewCellStyle.Default, null)
        {
            BackgroundColor = BgDark,
            SelectionStyle = UITableViewCellSelectionStyle.None
        };

        var card = new UIView
        {
            BackgroundColor = CardDark,
            Layer =
            {
                CornerRadius = 11,
                BorderWidth = 1f,
                BorderColor = mod.IsEnabled
                    ? UIColor.FromRGBA(90, 200, 140, 90).CGColor
                    : UIColor.FromRGBA(160, 170, 190, 50).CGColor
            },
            TranslatesAutoresizingMaskIntoConstraints = false
        };

        var nameLbl = new UILabel
        {
            Text = mod.DisplayName,
            TextColor = mod.IsEnabled ? UIColor.White : UIColor.FromRGB(145, 155, 170),
            Font = UIFont.BoldSystemFontOfSize(15),
            TranslatesAutoresizingMaskIntoConstraints = false
        };

        string sub = string.IsNullOrEmpty(mod.Version) ? mod.FolderName : $"v{mod.Version}";
        if (!string.IsNullOrEmpty(mod.Author)) sub += $"  ·  {mod.Author}";
        if (!mod.IsEnabled) sub += "  ·  DISABLED";

        var subLbl = new UILabel
        {
            Text = sub,
            TextColor = UIColor.FromRGB(160, 180, 210),
            Font = UIFont.SystemFontOfSize(12),
            TranslatesAutoresizingMaskIntoConstraints = false
        };

        var toggle = new UISwitch
        {
            On = mod.IsEnabled,
            OnTintColor = UIColor.FromRGB(48, 168, 102),
            TranslatesAutoresizingMaskIntoConstraints = false
        };
        toggle.ValueChanged += (_, _) =>
        {
            if (ModDirectoryService.ToggleMod(mod, toggle.On))
            {
                _hasModifications = true;
                ReloadMods();
            }
            else
            {
                toggle.SetState(mod.IsEnabled, animated: true);
            }
        };

        var delBtn = UIButton.FromType(UIButtonType.System);
        delBtn.SetTitle("✕", UIControlState.Normal);
        delBtn.SetTitleColor(UIColor.FromRGB(255, 120, 120), UIControlState.Normal);
        delBtn.TitleLabel!.Font = UIFont.BoldSystemFontOfSize(14);
        delBtn.BackgroundColor = UIColor.FromRGBA(180, 50, 60, 70);
        delBtn.Layer.CornerRadius = 8;
        delBtn.TranslatesAutoresizingMaskIntoConstraints = false;
        delBtn.TouchUpInside += (_, _) => ConfirmDelete(mod);

        var cfgBtn = UIButton.FromType(UIButtonType.System);
        cfgBtn.SetTitle("Config", UIControlState.Normal);
        cfgBtn.SetTitleColor(UIColor.FromRGB(24, 24, 30), UIControlState.Normal);
        cfgBtn.TitleLabel!.Font = UIFont.BoldSystemFontOfSize(12.5f);
        cfgBtn.BackgroundColor = mod.ConfigPath != null ? GoldAccent : UIColor.FromRGB(70, 78, 92);
        cfgBtn.Enabled = mod.ConfigPath != null;
        cfgBtn.Alpha = mod.ConfigPath != null ? 1.0f : 0.35f;
        cfgBtn.Layer.CornerRadius = 8;
        cfgBtn.TranslatesAutoresizingMaskIntoConstraints = false;
        cfgBtn.TouchUpInside += (_, _) =>
        {
            if (mod.ConfigPath != null)
            {
                var editor = new ModConfigEditorViewController(mod.DisplayName, mod.ConfigPath, () =>
                {
                    _hasModifications = true;
                    _onChanged?.Invoke();
                });
                PresentViewController(editor, true, null);
            }
        };

        card.AddSubview(nameLbl);
        card.AddSubview(subLbl);
        card.AddSubview(cfgBtn);
        card.AddSubview(toggle);
        card.AddSubview(delBtn);
        cell.ContentView.AddSubview(card);

        NSLayoutConstraint.ActivateConstraints(new[]
        {
            card.TopAnchor.ConstraintEqualTo(cell.ContentView.TopAnchor, 5),
            card.BottomAnchor.ConstraintEqualTo(cell.ContentView.BottomAnchor, -5),
            card.LeadingAnchor.ConstraintEqualTo(cell.ContentView.LeadingAnchor, 12),
            card.TrailingAnchor.ConstraintEqualTo(cell.ContentView.TrailingAnchor, -12),

            delBtn.CenterYAnchor.ConstraintEqualTo(card.CenterYAnchor),
            delBtn.TrailingAnchor.ConstraintEqualTo(card.TrailingAnchor, -10),
            delBtn.WidthAnchor.ConstraintEqualTo(32),
            delBtn.HeightAnchor.ConstraintEqualTo(32),

            toggle.CenterYAnchor.ConstraintEqualTo(card.CenterYAnchor),
            toggle.TrailingAnchor.ConstraintEqualTo(delBtn.LeadingAnchor, -10),

            cfgBtn.CenterYAnchor.ConstraintEqualTo(card.CenterYAnchor),
            cfgBtn.TrailingAnchor.ConstraintEqualTo(toggle.LeadingAnchor, -10),
            cfgBtn.WidthAnchor.ConstraintEqualTo(64),
            cfgBtn.HeightAnchor.ConstraintEqualTo(32),

            nameLbl.TopAnchor.ConstraintEqualTo(card.TopAnchor, 11),
            nameLbl.LeadingAnchor.ConstraintEqualTo(card.LeadingAnchor, 12),
            nameLbl.TrailingAnchor.ConstraintEqualTo(cfgBtn.LeadingAnchor, -8),

            subLbl.TopAnchor.ConstraintEqualTo(nameLbl.BottomAnchor, 3),
            subLbl.LeadingAnchor.ConstraintEqualTo(card.LeadingAnchor, 12),
            subLbl.TrailingAnchor.ConstraintEqualTo(cfgBtn.LeadingAnchor, -8)
        });

        return cell;
    }

    private void ConfirmDelete(InstalledModEntry mod)
    {
        var alert = UIAlertController.Create(
            $"Delete {mod.DisplayName}?",
            $"This permanently removes '{mod.FolderName}' from Documents/Mods/.",
            UIAlertControllerStyle.Alert);
        alert.AddAction(UIAlertAction.Create("Cancel", UIAlertActionStyle.Cancel, null));
        alert.AddAction(UIAlertAction.Create("Delete", UIAlertActionStyle.Destructive, _ =>
        {
            if (ModDirectoryService.DeleteMod(mod))
            {
                _hasModifications = true;
                ReloadMods();
            }
        }));
        PresentViewController(alert, true, null);
    }

    private void OpenModPicker()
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
        string zipName = Path.GetFileName(zipPath);

        Task.Run(() =>
        {
            try
            {
                string msg = LauncherViewController.ImportArchiveSmart(zipPath, zipName);
                HostLogger.Log(msg);
                InvokeOnMainThread(() =>
                {
                    _hasModifications = true;
                    ReloadMods();
                });
            }
            catch (Exception ex)
            {
                InvokeOnMainThread(() =>
                {
                    var alert = UIAlertController.Create("Import Failed", ex.Message, UIAlertControllerStyle.Alert);
                    alert.AddAction(UIAlertAction.Create("OK", UIAlertActionStyle.Default, null));
                    PresentViewController(alert, true, null);
                });
            }
        });
    }
}

/// <summary>
/// Dual-mode config.json editor: Visual form (auto-generated switches/fields for flat keys) + Raw JSON editor.
/// </summary>
internal sealed class ModConfigEditorViewController : UIViewController
{
    private readonly string _modName;
    private readonly string _configPath;
    private readonly Action? _onSaved;

    private UISegmentedControl _modeSegment = null!;
    private UIScrollView _visualScroll = null!;
    private UIStackView _visualStack = null!;
    private UITextView _rawTextView = null!;
    private JsonObject? _jsonRoot;
    private readonly List<Action> _visualApplyActions = new();

    public ModConfigEditorViewController(string modName, string configPath, Action? onSaved = null)
    {
        _modName = modName;
        _configPath = configPath;
        _onSaved = onSaved;
        ModalPresentationStyle = UIModalPresentationStyle.PageSheet;
    }

    public override void ViewDidLoad()
    {
        base.ViewDidLoad();
        View!.BackgroundColor = UIColor.FromRGB(16, 22, 34);

        var header = new UIView { BackgroundColor = UIColor.FromRGB(22, 30, 46), TranslatesAutoresizingMaskIntoConstraints = false };
        var title = new UILabel
        {
            Text = $"{_modName} — config.json",
            TextColor = UIColor.FromRGB(236, 188, 92),
            Font = UIFont.BoldSystemFontOfSize(15),
            TranslatesAutoresizingMaskIntoConstraints = false
        };

        var cancelBtn = MakeBtn("Cancel", UIColor.FromRGB(74, 84, 102));
        cancelBtn.TouchUpInside += (_, _) => DismissViewController(true, null);

        var saveBtn = MakeBtn("Save", UIColor.FromRGB(46, 152, 92));
        saveBtn.TouchUpInside += (_, _) => SaveConfig();

        header.AddSubview(title);
        header.AddSubview(cancelBtn);
        header.AddSubview(saveBtn);

        _modeSegment = new UISegmentedControl(new[] { "Visual Form", "Raw JSON" })
        {
            SelectedSegment = 0,
            TranslatesAutoresizingMaskIntoConstraints = false
        };
        _modeSegment.ValueChanged += (_, _) => SwitchMode();

        _visualScroll = new UIScrollView { TranslatesAutoresizingMaskIntoConstraints = false };
        _visualStack = new UIStackView
        {
            Axis = UILayoutConstraintAxis.Vertical,
            Spacing = 10,
            Alignment = UIStackViewAlignment.Fill,
            TranslatesAutoresizingMaskIntoConstraints = false
        };
        _visualScroll.AddSubview(_visualStack);

        _rawTextView = new UITextView
        {
            BackgroundColor = UIColor.FromRGB(11, 16, 26),
            TextColor = UIColor.FromRGB(178, 240, 198),
            Font = UIFont.FromName("Menlo", 12) ?? UIFont.SystemFontOfSize(12),
            AutocapitalizationType = UITextAutocapitalizationType.None,
            AutocorrectionType = UITextAutocorrectionType.No,
            SmartQuotesType = UITextSmartQuotesType.No,
            SmartDashesType = UITextSmartDashesType.No,
            Hidden = true,
            Layer = { CornerRadius = 10 },
            TranslatesAutoresizingMaskIntoConstraints = false
        };

        View.AddSubview(header);
        View.AddSubview(_modeSegment);
        View.AddSubview(_visualScroll);
        View.AddSubview(_rawTextView);

        NSLayoutConstraint.ActivateConstraints(new[]
        {
            header.TopAnchor.ConstraintEqualTo(View.SafeAreaLayoutGuide.TopAnchor),
            header.LeadingAnchor.ConstraintEqualTo(View.LeadingAnchor),
            header.TrailingAnchor.ConstraintEqualTo(View.TrailingAnchor),
            header.HeightAnchor.ConstraintEqualTo(52),

            cancelBtn.CenterYAnchor.ConstraintEqualTo(header.CenterYAnchor),
            cancelBtn.LeadingAnchor.ConstraintEqualTo(header.LeadingAnchor, 12),
            cancelBtn.HeightAnchor.ConstraintEqualTo(32),

            saveBtn.CenterYAnchor.ConstraintEqualTo(header.CenterYAnchor),
            saveBtn.TrailingAnchor.ConstraintEqualTo(header.TrailingAnchor, -12),
            saveBtn.HeightAnchor.ConstraintEqualTo(32),

            title.CenterYAnchor.ConstraintEqualTo(header.CenterYAnchor),
            title.LeadingAnchor.ConstraintEqualTo(cancelBtn.TrailingAnchor, 10),
            title.TrailingAnchor.ConstraintEqualTo(saveBtn.LeadingAnchor, -10),

            _modeSegment.TopAnchor.ConstraintEqualTo(header.BottomAnchor, 10),
            _modeSegment.LeadingAnchor.ConstraintEqualTo(View.SafeAreaLayoutGuide.LeadingAnchor, 16),
            _modeSegment.TrailingAnchor.ConstraintEqualTo(View.SafeAreaLayoutGuide.TrailingAnchor, -16),

            _visualScroll.TopAnchor.ConstraintEqualTo(_modeSegment.BottomAnchor, 10),
            _visualScroll.LeadingAnchor.ConstraintEqualTo(View.SafeAreaLayoutGuide.LeadingAnchor, 14),
            _visualScroll.TrailingAnchor.ConstraintEqualTo(View.SafeAreaLayoutGuide.TrailingAnchor, -14),
            _visualScroll.BottomAnchor.ConstraintEqualTo(View.SafeAreaLayoutGuide.BottomAnchor, -12),

            _visualStack.TopAnchor.ConstraintEqualTo(_visualScroll.ContentLayoutGuide.TopAnchor),
            _visualStack.BottomAnchor.ConstraintEqualTo(_visualScroll.ContentLayoutGuide.BottomAnchor),
            _visualStack.LeadingAnchor.ConstraintEqualTo(_visualScroll.ContentLayoutGuide.LeadingAnchor),
            _visualStack.TrailingAnchor.ConstraintEqualTo(_visualScroll.ContentLayoutGuide.TrailingAnchor),
            _visualStack.WidthAnchor.ConstraintEqualTo(_visualScroll.FrameLayoutGuide.WidthAnchor),

            _rawTextView.TopAnchor.ConstraintEqualTo(_modeSegment.BottomAnchor, 10),
            _rawTextView.LeadingAnchor.ConstraintEqualTo(View.SafeAreaLayoutGuide.LeadingAnchor, 14),
            _rawTextView.TrailingAnchor.ConstraintEqualTo(View.SafeAreaLayoutGuide.TrailingAnchor, -14),
            _rawTextView.BottomAnchor.ConstraintEqualTo(View.SafeAreaLayoutGuide.BottomAnchor, -12)
        });

        LoadConfigText();
    }

    private void LoadConfigText()
    {
        string raw = File.Exists(_configPath) ? File.ReadAllText(_configPath) : "{}";
        _rawTextView.Text = raw;
        BuildVisualFormFromRaw(raw);
    }

    private void BuildVisualFormFromRaw(string raw)
    {
        foreach (var v in _visualStack.ArrangedSubviews)
        {
            _visualStack.RemoveArrangedSubview(v);
            v.RemoveFromSuperview();
        }
        _visualApplyActions.Clear();
        _jsonRoot = null;

        try
        {
            var node = JsonNode.Parse(raw, documentOptions: new JsonDocumentOptions
            {
                CommentHandling = JsonCommentHandling.Skip,
                AllowTrailingCommas = true
            });
            _jsonRoot = node as JsonObject;
        }
        catch { }

        if (_jsonRoot == null)
        {
            _modeSegment.SelectedSegment = 1;
            _visualScroll.Hidden = true;
            _rawTextView.Hidden = false;
            return;
        }

        int nestedCount = 0;
        foreach (var kv in _jsonRoot)
        {
            string key = kv.Key;
            var val = kv.Value;

            if (val is JsonValue jv)
            {
                var row = new UIView
                {
                    BackgroundColor = UIColor.FromRGB(26, 35, 52),
                    Layer = { CornerRadius = 10 },
                    TranslatesAutoresizingMaskIntoConstraints = false
                };
                row.HeightAnchor.ConstraintEqualTo(48).Active = true;

                var lbl = new UILabel
                {
                    Text = key,
                    TextColor = UIColor.White,
                    Font = UIFont.SystemFontOfSize(13.5f),
                    TranslatesAutoresizingMaskIntoConstraints = false
                };
                row.AddSubview(lbl);

                if (jv.TryGetValue<bool>(out bool boolVal))
                {
                    var sw = new UISwitch
                    {
                        On = boolVal,
                        OnTintColor = UIColor.FromRGB(48, 168, 102),
                        TranslatesAutoresizingMaskIntoConstraints = false
                    };
                    row.AddSubview(sw);
                    NSLayoutConstraint.ActivateConstraints(new[]
                    {
                        lbl.CenterYAnchor.ConstraintEqualTo(row.CenterYAnchor),
                        lbl.LeadingAnchor.ConstraintEqualTo(row.LeadingAnchor, 12),
                        lbl.TrailingAnchor.ConstraintEqualTo(sw.LeadingAnchor, -8),
                        sw.CenterYAnchor.ConstraintEqualTo(row.CenterYAnchor),
                        sw.TrailingAnchor.ConstraintEqualTo(row.TrailingAnchor, -12)
                    });
                    _visualApplyActions.Add(() => _jsonRoot![key] = JsonValue.Create(sw.On));
                }
                else
                {
                    bool isInt = jv.TryGetValue<long>(out long lVal);
                    bool isDbl = !isInt && jv.TryGetValue<double>(out double dVal);
                    string textVal = jv.TryGetValue<string>(out string? sVal) ? (sVal ?? "") : jv.ToJsonString();

                    var tf = new UITextField
                    {
                        Text = textVal,
                        TextColor = UIColor.FromRGB(236, 210, 140),
                        BackgroundColor = UIColor.FromRGB(16, 22, 34),
                        Font = UIFont.FromName("Menlo", 13) ?? UIFont.SystemFontOfSize(13),
                        TextAlignment = UITextAlignment.Right,
                        AutocapitalizationType = UITextAutocapitalizationType.None,
                        AutocorrectionType = UITextAutocorrectionType.No,
                        BorderStyle = UITextBorderStyle.RoundedRect,
                        TranslatesAutoresizingMaskIntoConstraints = false
                    };
                    row.AddSubview(tf);
                    NSLayoutConstraint.ActivateConstraints(new[]
                    {
                        lbl.CenterYAnchor.ConstraintEqualTo(row.CenterYAnchor),
                        lbl.LeadingAnchor.ConstraintEqualTo(row.LeadingAnchor, 12),
                        lbl.TrailingAnchor.ConstraintEqualTo(tf.LeadingAnchor, -8),
                        tf.CenterYAnchor.ConstraintEqualTo(row.CenterYAnchor),
                        tf.TrailingAnchor.ConstraintEqualTo(row.TrailingAnchor, -10),
                        tf.WidthAnchor.ConstraintEqualTo(145),
                        tf.HeightAnchor.ConstraintEqualTo(32)
                    });

                    _visualApplyActions.Add(() =>
                    {
                        string t = tf.Text ?? "";
                        if (isInt && long.TryParse(t, out long nl)) _jsonRoot![key] = JsonValue.Create(nl);
                        else if (isDbl && double.TryParse(t, System.Globalization.CultureInfo.InvariantCulture, out double nd)) _jsonRoot![key] = JsonValue.Create(nd);
                        else _jsonRoot![key] = JsonValue.Create(t);
                    });
                }

                _visualStack.AddArrangedSubview(row);
            }
            else
            {
                nestedCount++;
            }
        }

        if (nestedCount > 0)
        {
            var note = new UILabel
            {
                Text = $"+ {nestedCount} nested section(s) — switch to 'Raw JSON' tab to edit them directly.",
                TextColor = UIColor.FromRGB(150, 175, 210),
                Font = UIFont.SystemFontOfSize(12),
                Lines = 0,
                TextAlignment = UITextAlignment.Center
            };
            _visualStack.AddArrangedSubview(note);
        }
    }

    private void SwitchMode()
    {
        if (_modeSegment.SelectedSegment == 1)
        {
            if (_jsonRoot != null)
            {
                foreach (var apply in _visualApplyActions) apply();
                _rawTextView.Text = _jsonRoot.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
            }
            _visualScroll.Hidden = true;
            _rawTextView.Hidden = false;
        }
        else
        {
            BuildVisualFormFromRaw(_rawTextView.Text ?? "{}");
            _visualScroll.Hidden = false;
            _rawTextView.Hidden = true;
        }
    }

    private void SaveConfig()
    {
        try
        {
            string output;
            if (_modeSegment.SelectedSegment == 0 && _jsonRoot != null)
            {
                foreach (var apply in _visualApplyActions) apply();
                output = _jsonRoot.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
            }
            else
            {
                string raw = _rawTextView.Text ?? "{}";
                // Validate JSON syntax before saving
                using var _ = JsonDocument.Parse(raw, new JsonDocumentOptions
                {
                    CommentHandling = JsonCommentHandling.Skip,
                    AllowTrailingCommas = true
                });
                output = raw;
            }

            File.WriteAllText(_configPath, output);
            _onSaved?.Invoke();
            DismissViewController(true, null);
        }
        catch (Exception ex)
        {
            var alert = UIAlertController.Create("Invalid JSON", ex.Message, UIAlertControllerStyle.Alert);
            alert.AddAction(UIAlertAction.Create("OK", UIAlertActionStyle.Default, null));
            PresentViewController(alert, true, null);
        }
    }

    private static UIButton MakeBtn(string title, UIColor bg)
    {
        var btn = UIButton.FromType(UIButtonType.System);
        btn.SetTitle($"  {title}  ", UIControlState.Normal);
        btn.SetTitleColor(UIColor.White, UIControlState.Normal);
        btn.TitleLabel!.Font = UIFont.BoldSystemFontOfSize(13);
        btn.BackgroundColor = bg;
        btn.Layer.CornerRadius = 8;
        btn.TranslatesAutoresizingMaskIntoConstraints = false;
        return btn;
    }
}
