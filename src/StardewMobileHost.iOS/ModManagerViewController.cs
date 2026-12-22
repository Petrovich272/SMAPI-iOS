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
    public int SubModCount { get; set; } = 1;
}

internal static class ModDirectoryService
{
    public static string ModsDir => Path.Combine(HostLogger.DocumentsDir, "Mods");

    /// <summary>
    /// Scans Documents/Mods/ for real SMAPI mods (folders containing manifest.json).
    /// Also auto-merges orphaned config-only folders left behind if a mod saved config after being toggled.
    /// </summary>
    public static List<InstalledModEntry> ScanMods()
    {
        var list = new List<InstalledModEntry>();
        Directory.CreateDirectory(ModsDir);

        CleanupOrphanConfigFolders();

        foreach (string dir in Directory.EnumerateDirectories(ModsDir))
        {
            string folderName = Path.GetFileName(dir);
            if (string.IsNullOrEmpty(folderName) || folderName.Equals(".smapi", StringComparison.OrdinalIgnoreCase))
                continue;

            var manifests = FindAllFiles(dir, "manifest.json");
            // Ignore empty/orphan folders that have no manifest.json (prevents ghost duplicate entries)
            if (manifests.Count == 0)
                continue;

            bool enabled = !folderName.StartsWith('.');
            string cleanName = enabled ? folderName : folderName.TrimStart('.');
            string? directManifest = File.Exists(Path.Combine(dir, "manifest.json"))
                ? Path.Combine(dir, "manifest.json")
                : null;
            string? configPath = FindBestConfig(dir, manifests);

            string name = cleanName;
            string version = "";
            string author = "";

            // For multi-component mod packs (e.g. Stardew Valley Expanded with [CP]/[FTM]/Code subfolders),
            // keep the pack folder name as DisplayName and read Version/Author from the primary manifest.
            string chosenManifest = directManifest
                ?? manifests.FirstOrDefault(m => Path.GetFileName(Path.GetDirectoryName(m) ?? "").StartsWith("[CP]", StringComparison.OrdinalIgnoreCase))
                ?? manifests[0];

            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(chosenManifest), new JsonDocumentOptions
                {
                    CommentHandling = JsonCommentHandling.Skip,
                    AllowTrailingCommas = true
                });
                if (directManifest != null || manifests.Count == 1)
                {
                    if (doc.RootElement.TryGetProperty("Name", out var n) && n.ValueKind == JsonValueKind.String)
                        name = n.GetString() ?? cleanName;
                }
                if (doc.RootElement.TryGetProperty("Version", out var v) && v.ValueKind == JsonValueKind.String)
                    version = v.GetString() ?? "";
                if (doc.RootElement.TryGetProperty("Author", out var a) && a.ValueKind == JsonValueKind.String)
                    author = a.GetString() ?? "";
            }
            catch { }

            list.Add(new InstalledModEntry
            {
                FolderPath = dir,
                FolderName = folderName,
                DisplayName = name,
                Version = version,
                Author = author,
                ConfigPath = configPath,
                IsEnabled = enabled,
                SubModCount = manifests.Count
            });
        }

        return list
            .OrderByDescending(m => m.IsEnabled)
            .ThenBy(m => m.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static void CleanupOrphanConfigFolders()
    {
        try
        {
            foreach (string dir in Directory.EnumerateDirectories(ModsDir))
            {
                string name = Path.GetFileName(dir);
                if (string.IsNullOrEmpty(name) || name.StartsWith('.')) continue;

                string dotSibling = Path.Combine(ModsDir, "." + name);
                if (!Directory.Exists(dotSibling)) continue;

                // If `MyMod` has NO manifest.json while `.MyMod` DOES have manifest.json,
                // preserve any newer config.json into `.MyMod` and delete the ghost folder.
                if (FindFile(dir, "manifest.json") == null && FindFile(dotSibling, "manifest.json") != null)
                {
                    string orphanCfg = Path.Combine(dir, "config.json");
                    if (File.Exists(orphanCfg))
                    {
                        try { File.Copy(orphanCfg, Path.Combine(dotSibling, "config.json"), overwrite: true); } catch { }
                    }
                    try { Directory.Delete(dir, recursive: true); } catch { }
                }
            }
        }
        catch { }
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
            {
                // If target is an orphan folder without manifest.json, remove it safely first
                if (FindFile(targetPath, "manifest.json") == null)
                    Directory.Delete(targetPath, recursive: true);
                else
                    return false;
            }

            Directory.Move(mod.FolderPath, targetPath);
            mod.FolderPath = targetPath;
            mod.FolderName = targetName;
            mod.IsEnabled = enable;
            if (mod.ConfigPath != null)
                mod.ConfigPath = FindFile(targetPath, "config.json");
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

    private static string? FindFile(string dir, string fileName)
    {
        string direct = Path.Combine(dir, fileName);
        if (File.Exists(direct)) return direct;
        try
        {
            return Directory.EnumerateFiles(dir, fileName, SearchOption.AllDirectories).FirstOrDefault();
        }
        catch { return null; }
    }

    private static List<string> FindAllFiles(string dir, string fileName)
    {
        try
        {
            return Directory.EnumerateFiles(dir, fileName, SearchOption.AllDirectories)
                .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
        catch { return new List<string>(); }
    }

    private static string? FindBestConfig(string dir, List<string> manifests)
    {
        string direct = Path.Combine(dir, "config.json");
        if (File.Exists(direct)) return direct;

        // Prefer [CP] config.json for multi-component packs like Stardew Valley Expanded
        var cpManifest = manifests.FirstOrDefault(m =>
            Path.GetFileName(Path.GetDirectoryName(m) ?? "").StartsWith("[CP]", StringComparison.OrdinalIgnoreCase));
        if (cpManifest != null)
        {
            string cpCfg = Path.Combine(Path.GetDirectoryName(cpManifest)!, "config.json");
            if (File.Exists(cpCfg)) return cpCfg;
        }

        return FindFile(dir, "config.json");
    }
}

/// <summary>
/// Clean native iOS InsetGrouped config.json editor (Visual Form + Raw JSON).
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
        Title = modName;
    }

    public override void ViewDidLoad()
    {
        base.ViewDidLoad();
        View!.BackgroundColor = UIColor.SystemGroupedBackground;

        NavigationItem.LargeTitleDisplayMode = UINavigationItemLargeTitleDisplayMode.Never;
        if (NavigationController == null || (NavigationController.ViewControllers?.Length ?? 0) <= 1)
            NavigationItem.LeftBarButtonItem = new UIBarButtonItem(UIBarButtonSystemItem.Cancel, (_, _) => DismissOrPop());
        NavigationItem.RightBarButtonItem = new UIBarButtonItem(UIBarButtonSystemItem.Save, (_, _) => SaveConfig());

        _modeSegment = new UISegmentedControl(new[] { L10n.T("Settings", "Настройки"), "JSON" })
        {
            SelectedSegment = 0,
            TranslatesAutoresizingMaskIntoConstraints = false
        };
        _modeSegment.ValueChanged += (_, _) => SwitchMode();

        _visualScroll = new UIScrollView
        {
            AlwaysBounceVertical = true,
            KeyboardDismissMode = UIScrollViewKeyboardDismissMode.Interactive,
            TranslatesAutoresizingMaskIntoConstraints = false
        };
        _visualStack = new UIStackView
        {
            Axis = UILayoutConstraintAxis.Vertical,
            Spacing = 1,
            Alignment = UIStackViewAlignment.Fill,
            TranslatesAutoresizingMaskIntoConstraints = false
        };

        var cardContainer = new UIView
        {
            BackgroundColor = UIColor.Separator,
            ClipsToBounds = true,
            Layer = { CornerRadius = 12 },
            TranslatesAutoresizingMaskIntoConstraints = false
        };
        cardContainer.AddSubview(_visualStack);
        _visualScroll.AddSubview(cardContainer);

        _rawTextView = new UITextView
        {
            BackgroundColor = UIColor.SecondarySystemGroupedBackground,
            TextColor = UIColor.Label,
            Font = UIFont.FromName("Menlo", 13) ?? UIFont.SystemFontOfSize(13),
            AutocapitalizationType = UITextAutocapitalizationType.None,
            AutocorrectionType = UITextAutocorrectionType.No,
            SmartQuotesType = UITextSmartQuotesType.No,
            SmartDashesType = UITextSmartDashesType.No,
            TextContainerInset = new UIEdgeInsets(12, 12, 12, 12),
            Hidden = true,
            Layer = { CornerRadius = 12 },
            TranslatesAutoresizingMaskIntoConstraints = false
        };

        View.AddSubview(_modeSegment);
        View.AddSubview(_visualScroll);
        View.AddSubview(_rawTextView);

        NSLayoutConstraint.ActivateConstraints(new[]
        {
            _modeSegment.TopAnchor.ConstraintEqualTo(View.SafeAreaLayoutGuide.TopAnchor, 12),
            _modeSegment.LeadingAnchor.ConstraintEqualTo(View.SafeAreaLayoutGuide.LeadingAnchor, 16),
            _modeSegment.TrailingAnchor.ConstraintEqualTo(View.SafeAreaLayoutGuide.TrailingAnchor, -16),

            _visualScroll.TopAnchor.ConstraintEqualTo(_modeSegment.BottomAnchor, 14),
            _visualScroll.LeadingAnchor.ConstraintEqualTo(View.SafeAreaLayoutGuide.LeadingAnchor, 16),
            _visualScroll.TrailingAnchor.ConstraintEqualTo(View.SafeAreaLayoutGuide.TrailingAnchor, -16),
            _visualScroll.BottomAnchor.ConstraintEqualTo(View.SafeAreaLayoutGuide.BottomAnchor, -12),

            cardContainer.TopAnchor.ConstraintEqualTo(_visualScroll.ContentLayoutGuide.TopAnchor),
            cardContainer.BottomAnchor.ConstraintEqualTo(_visualScroll.ContentLayoutGuide.BottomAnchor),
            cardContainer.LeadingAnchor.ConstraintEqualTo(_visualScroll.ContentLayoutGuide.LeadingAnchor),
            cardContainer.TrailingAnchor.ConstraintEqualTo(_visualScroll.ContentLayoutGuide.TrailingAnchor),
            cardContainer.WidthAnchor.ConstraintEqualTo(_visualScroll.FrameLayoutGuide.WidthAnchor),

            _visualStack.TopAnchor.ConstraintEqualTo(cardContainer.TopAnchor),
            _visualStack.BottomAnchor.ConstraintEqualTo(cardContainer.BottomAnchor),
            _visualStack.LeadingAnchor.ConstraintEqualTo(cardContainer.LeadingAnchor),
            _visualStack.TrailingAnchor.ConstraintEqualTo(cardContainer.TrailingAnchor),

            _rawTextView.TopAnchor.ConstraintEqualTo(_modeSegment.BottomAnchor, 14),
            _rawTextView.LeadingAnchor.ConstraintEqualTo(View.SafeAreaLayoutGuide.LeadingAnchor, 16),
            _rawTextView.TrailingAnchor.ConstraintEqualTo(View.SafeAreaLayoutGuide.TrailingAnchor, -16),
            _rawTextView.BottomAnchor.ConstraintEqualTo(View.SafeAreaLayoutGuide.BottomAnchor, -12)
        });

        LoadConfigText();
    }

    private void DismissOrPop()
    {
        if (NavigationController != null && (NavigationController.ViewControllers?.Length ?? 0) > 1)
            NavigationController.PopViewController(true);
        else
            DismissViewController(true, null);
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
                    BackgroundColor = UIColor.SecondarySystemGroupedBackground,
                    TranslatesAutoresizingMaskIntoConstraints = false
                };
                row.HeightAnchor.ConstraintEqualTo(48).Active = true;

                var lbl = new UILabel
                {
                    Text = key,
                    TextColor = UIColor.Label,
                    Font = UIFont.SystemFontOfSize(15),
                    TranslatesAutoresizingMaskIntoConstraints = false
                };
                row.AddSubview(lbl);

                if (jv.TryGetValue<bool>(out bool boolVal))
                {
                    var sw = new UISwitch
                    {
                        On = boolVal,
                        TranslatesAutoresizingMaskIntoConstraints = false
                    };
                    row.AddSubview(sw);
                    NSLayoutConstraint.ActivateConstraints(new[]
                    {
                        lbl.CenterYAnchor.ConstraintEqualTo(row.CenterYAnchor),
                        lbl.LeadingAnchor.ConstraintEqualTo(row.LeadingAnchor, 16),
                        lbl.TrailingAnchor.ConstraintEqualTo(sw.LeadingAnchor, -12),
                        sw.CenterYAnchor.ConstraintEqualTo(row.CenterYAnchor),
                        sw.TrailingAnchor.ConstraintEqualTo(row.TrailingAnchor, -16)
                    });
                    _visualApplyActions.Add(() => _jsonRoot![key] = JsonValue.Create(sw.On));
                }
                else
                {
                    bool isInt = jv.TryGetValue<long>(out _);
                    bool isDbl = !isInt && jv.TryGetValue<double>(out _);
                    string textVal = jv.TryGetValue<string>(out string? sVal) ? (sVal ?? "") : jv.ToJsonString();

                    var tf = new UITextField
                    {
                        Text = textVal,
                        TextColor = UIColor.SecondaryLabel,
                        Font = UIFont.SystemFontOfSize(15),
                        TextAlignment = UITextAlignment.Right,
                        AutocapitalizationType = UITextAutocapitalizationType.None,
                        AutocorrectionType = UITextAutocorrectionType.No,
                        BorderStyle = UITextBorderStyle.None,
                        TranslatesAutoresizingMaskIntoConstraints = false
                    };
                    row.AddSubview(tf);
                    NSLayoutConstraint.ActivateConstraints(new[]
                    {
                        lbl.CenterYAnchor.ConstraintEqualTo(row.CenterYAnchor),
                        lbl.LeadingAnchor.ConstraintEqualTo(row.LeadingAnchor, 16),
                        lbl.TrailingAnchor.ConstraintEqualTo(tf.LeadingAnchor, -12),
                        tf.CenterYAnchor.ConstraintEqualTo(row.CenterYAnchor),
                        tf.TrailingAnchor.ConstraintEqualTo(row.TrailingAnchor, -16),
                        tf.WidthAnchor.ConstraintGreaterThanOrEqualTo(110)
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
            var noteRow = new UIView
            {
                BackgroundColor = UIColor.SecondarySystemGroupedBackground,
                TranslatesAutoresizingMaskIntoConstraints = false
            };
            noteRow.HeightAnchor.ConstraintEqualTo(44).Active = true;
            var note = new UILabel
            {
                Text = L10n.T(
                    $"{nestedCount} nested section(s) available in the JSON tab",
                    $"Ещё {nestedCount} вложенных разделов доступны во вкладке JSON"),
                TextColor = UIColor.SecondaryLabel,
                Font = UIFont.SystemFontOfSize(13),
                TranslatesAutoresizingMaskIntoConstraints = false
            };
            noteRow.AddSubview(note);
            NSLayoutConstraint.ActivateConstraints(new[]
            {
                note.CenterYAnchor.ConstraintEqualTo(noteRow.CenterYAnchor),
                note.LeadingAnchor.ConstraintEqualTo(noteRow.LeadingAnchor, 16),
                note.TrailingAnchor.ConstraintEqualTo(noteRow.TrailingAnchor, -16)
            });
            _visualStack.AddArrangedSubview(noteRow);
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
                using var _ = JsonDocument.Parse(raw, new JsonDocumentOptions
                {
                    CommentHandling = JsonCommentHandling.Skip,
                    AllowTrailingCommas = true
                });
                output = raw;
            }

            File.WriteAllText(_configPath, output);
            _onSaved?.Invoke();
            DismissOrPop();
        }
        catch (Exception ex)
        {
            var alert = UIAlertController.Create(L10n.T("Invalid JSON", "Ошибка JSON"), ex.Message, UIAlertControllerStyle.Alert);
            alert.AddAction(UIAlertAction.Create("OK", UIAlertActionStyle.Default, null));
            PresentViewController(alert, true, null);
        }
    }
}

/// <summary>
/// Clean modal log viewer (only shown when user opens Logs from Launcher Tools).
/// </summary>
internal sealed class LogViewerViewController : UIViewController
{
    public override void ViewDidLoad()
    {
        base.ViewDidLoad();
        Title = L10n.T("SMAPI Logs", "Журнал SMAPI");
        NavigationItem.LargeTitleDisplayMode = UINavigationItemLargeTitleDisplayMode.Never;
        View!.BackgroundColor = UIColor.SystemBackground;

        NavigationItem.RightBarButtonItem = new UIBarButtonItem(
            UIImage.GetSystemImage("doc.on.doc")!,
            UIBarButtonItemStyle.Plain,
            (_, _) =>
            {
                UIPasteboard.General.String = BuildLogText();
                var ok = UIAlertController.Create(
                    L10n.T("Copied", "Скопировано"),
                    L10n.T("Log copied to clipboard.", "Лог скопирован в буфер обмена."),
                    UIAlertControllerStyle.Alert);
                ok.AddAction(UIAlertAction.Create("OK", UIAlertActionStyle.Default, null));
                PresentViewController(ok, true, null);
            });

        var tv = new UITextView
        {
            Editable = false,
            BackgroundColor = UIColor.SystemBackground,
            TextColor = UIColor.Label,
            Font = UIFont.FromName("Menlo", 11) ?? UIFont.SystemFontOfSize(11),
            Text = BuildLogText(),
            TextContainerInset = new UIEdgeInsets(12, 12, 12, 12),
            TranslatesAutoresizingMaskIntoConstraints = false
        };
        View.AddSubview(tv);

        NSLayoutConstraint.ActivateConstraints(new[]
        {
            tv.TopAnchor.ConstraintEqualTo(View.SafeAreaLayoutGuide.TopAnchor),
            tv.BottomAnchor.ConstraintEqualTo(View.BottomAnchor),
            tv.LeadingAnchor.ConstraintEqualTo(View.SafeAreaLayoutGuide.LeadingAnchor),
            tv.TrailingAnchor.ConstraintEqualTo(View.SafeAreaLayoutGuide.TrailingAnchor)
        });
    }

    public static string BuildLogText()
    {
        var sb = new System.Text.StringBuilder();
        if (File.Exists(HostLogger.LogPath))
            sb.AppendLine(File.ReadAllText(HostLogger.LogPath));

        string prevStderr = HostLogger.PrevLogPath + ".stderr.txt";
        if (File.Exists(prevStderr))
        {
            string errTxt = File.ReadAllText(prevStderr).Trim();
            if (!string.IsNullOrEmpty(errTxt))
            {
                sb.AppendLine("=== PREVIOUS NATIVE STDERR ===");
                sb.AppendLine(errTxt);
            }
        }

        if (File.Exists(HostLogger.PrevLogPath))
        {
            sb.AppendLine("=== PREVIOUS HOST LOG (tail) ===");
            var lines = File.ReadAllLines(HostLogger.PrevLogPath);
            foreach (var l in lines.Skip(Math.Max(0, lines.Length - 80)))
                sb.AppendLine(l);
        }

        string smapiLog = Path.Combine(HostLogger.DocumentsDir, "ErrorLogs", "SMAPI-latest.txt");
        if (File.Exists(smapiLog))
        {
            sb.AppendLine("=== SMAPI-latest.txt (tail) ===");
            var lines = File.ReadAllLines(smapiLog);
            foreach (var l in lines.Skip(Math.Max(0, lines.Length - 120)))
                sb.AppendLine(l);
        }
        return sb.ToString();
    }
}
