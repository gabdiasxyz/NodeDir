using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;

namespace NodeDir.Desktop;

public partial class MainWindow
{
    private static readonly string DefaultShortcutPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "NodeDir", "hotkeys.json");
    private static readonly (string Id, string Name, Key Key, ModifierKeys Modifiers)[] Actions =
    [
        ("New", "New Project", Key.N, ModifierKeys.Control), ("Open", "Open Project", Key.O, ModifierKeys.Control),
        ("Save", "Save Project", Key.S, ModifierKeys.Control), ("SaveAs", "Save Project As", Key.S, ModifierKeys.Control | ModifierKeys.Shift),
        ("Close", "Close Project", Key.W, ModifierKeys.Control), ("Quit", "Quit", Key.Q, ModifierKeys.Control),
        ("Cut", "Cut Nodes", Key.X, ModifierKeys.Control), ("Copy", "Copy Nodes", Key.C, ModifierKeys.Control),
        ("Paste", "Paste Nodes", Key.V, ModifierKeys.Control), ("Delete", "Delete Selection", Key.Delete, ModifierKeys.None),
        ("Undo", "Undo", Key.Z, ModifierKeys.Control), ("Redo", "Redo", Key.Z, ModifierKeys.Control | ModifierKeys.Alt),
        ("Collapse", "Collapse into Subnet", Key.G, ModifierKeys.Control),
        ("FindNode", "Find Node", Key.F, ModifierKeys.Control | ModifierKeys.Shift),
        ("Fit", "Fit Graph", Key.F, ModifierKeys.Control), ("Preview", "Run Preview", Key.F5, ModifierKeys.None),
        ("DebugMode", "Debug Mode", Key.D, ModifierKeys.Control | ModifierKeys.Shift),
        ("Preferences", "Preferences", Key.None, ModifierKeys.None), ("Hotkeys", "Hotkeys", Key.None, ModifierKeys.None),
        ("AddNode", "Add Node", Key.Tab, ModifierKeys.None), ("About", "About", Key.None, ModifierKeys.None)
    ];
    private readonly string _shortcutPath;
    private readonly string? _preferencesPath;
    private Dictionary<string, Shortcut> _shortcuts;
    private WatchFolderPlaceholderPreferences _watchFolderPlaceholderPreferences;

    private void MenuAction(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { Tag: string action })
            ExecuteAction(action);
    }

    private async void ExecuteAction(string action)
    {
        if (_running || CloseEditsLocked || (_dragEdit is not null && action != "AddNode"))
            return;
        switch (action)
        {
            case "New": AddProject(new ProjectTab($"Untitled {_nextUntitled++}", new WorkflowGraph())); break;
            case "Open": OpenProjects(); break;
            case "Reload": ReloadProject(); break;
            case "OpenAdministrator": await OpenWithAdministratorPrivileges(); break;
            case "Save":
            case "SaveAs":
                if (_active is { } tab)
                {
                    CommitFocusedFieldEdit();
                    SaveProject(tab, saveAs: action == "SaveAs");
                }
                break;
            case "SaveSubnet":
                if (_projects.Any(project => project.DebugPending)) ReportErrors("Save Subnet", ["Undo pending Debug Mode file operations before saving."]);
                else SaveSubnet();
                break;
            case "AddSubnet": AddSubnet(); break;
            case "Close": CloseProject(); break;
            case "Quit": Close(); break;
            case "Cut": CopyNodes(cut: true); break;
            case "Copy": CopyNodes(cut: false); break;
            case "Undo": RestoreHistory(redo: false); break;
            case "Redo": RestoreHistory(redo: true); break;
            case "Paste": PasteNodes(); break;
            case "Delete": DeleteSelection(); break;
            case "Collapse": CollapseSelection(); break;
            case "AddNode": OpenNodePalette(Mouse.GetPosition(Editor)); break;
            case "FindNode": ShowFindNode(); break;
            case "Fit": Editor.FitToScreen(); break;
            case "Preview":
                CommitFocusedFieldEdit();
                await RefreshPreview(explicitlyRequested: true);
                break;
            case "DebugMode": await ToggleDebug(); break;
            case "Preferences": ShowPreferences(); break;
            case "VisualScheme": ShowVisualScheme(); break;
            case "Hotkeys": ShowHotkeys(); break;
            case "Documentation": OpenDocumentation(); break;
            case "PropertyReference": new PropertyReferenceWindow(this).ShowDialog(); break;
            case "About": MessageDialog.Inform(this, "About NodeDir", $"NodeDir version {App.ProductVersion}"); break;
        }
    }

    private void HandleKey(object sender, KeyEventArgs e)
    {
        if (_running || CloseEditsLocked || e.IsRepeat)
            return;
        var key = ReadKey(e);
        if (key is { Key: Key.Escape, Modifiers: ModifierKeys.None } && !NodePalette.IsOpen &&
            (CancelDeferredPalette() | CancelPendingWire()))
        {
            e.Handled = true;
            return;
        }
        if (FindNodeBar.IsVisible && HandleFindNodeKey(e))
            return;
        if (key is { Key: Key.Escape, Modifiers: ModifierKeys.None } && !NodePalette.IsOpen && Editor.IsKeyboardFocusWithin &&
            e.OriginalSource is not (TextBoxBase or ComboBox) && !Editor.IsSelecting && !Editor.IsDragging &&
            _dragEdit is null && LeaveSubnet())
        {
            e.Handled = true;
            return;
        }
        if (key.Key == Key.None)
            return;
        var action = _shortcuts.FirstOrDefault(pair => pair.Value == key).Key;
        if (action is null)
            return;
        var editing = e.OriginalSource is TextBoxBase or PasswordBox ||
            Keyboard.FocusedElement is TextBoxBase or PasswordBox;
        var graphAction = action is "Cut" or "Copy" or "Paste" or "Delete" or "Collapse";
        var historyAction = action is "Undo" or "Redo";
        if ((action == "AddNode" && (_active is null || NodePalette.IsOpen || editing ||
            PreviewListPane.IsKeyboardFocusWithin || PreviewAttributePane.IsKeyboardFocusWithin ||
            MainMenu.IsKeyboardFocusWithin || TitleBar.IsKeyboardFocusWithin || !(Editor.IsKeyboardFocusWithin || Editor.IsMouseOver))) ||
            (action == "FindNode" && (editing || e.OriginalSource is ComboBox || !CanFindNode)) ||
            (graphAction && (editing || !Editor.IsKeyboardFocusWithin || Editor.IsDragging)) ||
            (historyAction && (editing || Editor.IsDragging || NodePalette.IsOpen)) ||
            (action == "DebugMode" && (_active is null || _active.DebugRestoring || editing ||
                e.OriginalSource is ComboBox || Editor.IsDragging || NodePalette.IsOpen)) ||
            (editing && key.Modifiers == ModifierKeys.None &&
                !(action == "Preview" && key.Key is >= Key.F1 and <= Key.F24)) ||
            (action == "Delete" && e.OriginalSource is Nodify.Connector))
            return;
        e.Handled = true;
        ExecuteAction(action);
    }

    private void ApplyTimingPreferences()
    {
        _autosave.Interval = TimeSpan.FromSeconds(_watchFolderPlaceholderPreferences.AutosaveDelaySeconds);
        _refresh.Interval = TimeSpan.FromMilliseconds(_watchFolderPlaceholderPreferences.AutoPreviewDelayMilliseconds);
    }

    private void ShowPreferences()
    {
        var tab = _active;
        var options = tab?.Options ?? new ProjectOptions();
        var form = new PreferencesForm();
        form.Autosave.IsChecked = options.Autosave;
        form.AutoPreview.IsChecked = options.AutomaticPreview;
        form.FitOnOpen.IsChecked = options.FitOnOpen;
        form.AutomaticallyClearTerminal.IsChecked = options.AutomaticallyClearTerminal;
        form.ProjectOptions.IsEnabled = tab is not null;
        if (_runElevation.IsElevated)
        {
            form.AutoPreview.IsEnabled = form.Autosave.IsEnabled = false;
            form.AutoPreview.ToolTip = form.Autosave.ToolTip = "Unavailable in the administrator editor.";
            ToolTipService.SetShowOnDisabled(form.AutoPreview, true);
            ToolTipService.SetShowOnDisabled(form.Autosave, true);
        }
        form.UndoDepth.Text = _undoDepth.ToString();
        form.PlaceholderFiles.Text = _watchFolderPlaceholderPreferences.WatchFolderPlaceholders;
        form.DebugCache.Text = _watchFolderPlaceholderPreferences.MaxDebugCacheMiB.ToString();
        form.AutosaveDelay.Text = _watchFolderPlaceholderPreferences.AutosaveDelaySeconds.ToString();
        form.AutoPreviewDelay.Text = _watchFolderPlaceholderPreferences.AutoPreviewDelayMilliseconds.ToString();
        var preferences = _watchFolderPlaceholderPreferences;
        var depth = _undoDepth;
        var dialog = new SettingsDialog(this, "Project Preferences", form, 510, primary: "Save",
            initialFocus: tab is null ? form.UndoDepth : _runElevation.IsElevated ? form.FitOnOpen : form.AutoPreview, canApply: TrySave);
        if (dialog.ShowDialog() != true)
            return;

        if (preferences != _watchFolderPlaceholderPreferences)
        {
            var placeholdersChanged = preferences.WatchFolderPlaceholders != _watchFolderPlaceholderPreferences.WatchFolderPlaceholders;
            _watchFolderPlaceholderPreferences = preferences;
            ApplyTimingPreferences();
            if (placeholdersChanged)
            {
                InvalidatePreview();
                QueueAutomaticPreview();
                ShowPreview();
            }
        }
        SetUndoDepth(depth);
        options = new ProjectOptions(form.Autosave.IsChecked == true, form.AutoPreview.IsChecked == true,
            form.FitOnOpen.IsChecked == true, form.AutomaticallyClearTerminal.IsChecked == true);
        if (tab is not null && tab.Options != options)
        {
            tab.Options = options;
            GraphEdited();
        }
        return;

        bool TrySave()
        {
            if (!int.TryParse(form.UndoDepth.Text, out depth) || depth < 0)
            {
                form.ShowError("Enter a non-negative whole number for Undo Depth.", form.UndoDepth);
                return false;
            }
            if (!int.TryParse(form.DebugCache.Text, out var cacheMiB) || cacheMiB <= 0)
            {
                form.ShowError("Enter a positive whole number for Max Debug Cache (MiB).", form.DebugCache);
                return false;
            }
            if (!int.TryParse(form.AutosaveDelay.Text, out var autosaveDelay) || !WatchFolderPlaceholderPreferences.IsAutosaveDelayValid(autosaveDelay))
            {
                form.ShowError("Enter an Autosave delay from 1 to 120 seconds.", form.AutosaveDelay);
                return false;
            }
            if (!int.TryParse(form.AutoPreviewDelay.Text, out var previewDelay) || !WatchFolderPlaceholderPreferences.IsAutoPreviewDelayValid(previewDelay))
            {
                form.ShowError("Enter an Auto Preview delay from 100 to 5000 ms.", form.AutoPreviewDelay);
                return false;
            }
            try
            {
                var candidate = _watchFolderPlaceholderPreferences with
                {
                    WatchFolderPlaceholders = WatchWorkflow.NormalizePlaceholders(form.PlaceholderFiles.Text),
                    MaxDebugCacheMiB = cacheMiB,
                    AutosaveDelaySeconds = autosaveDelay,
                    AutoPreviewDelayMilliseconds = previewDelay
                };
                if (candidate != _watchFolderPlaceholderPreferences)
                    _watchFolderPlaceholderPreferences.SaveOperationalChanges(_preferencesPath, candidate);
                preferences = candidate;
                return true;
            }
            catch (Exception problem) when (IsDocumentError(problem))
            {
                form.ShowError(problem.Message, form.PlaceholderFiles);
                return false;
            }
        }
    }

    private void ShowHotkeys()
    {
        const string instructions = "Choose a shortcut, then press a key or combination. Esc cancels recording; Backspace clears the shortcut.";
        var values = new Dictionary<string, Shortcut>(_shortcuts);
        var panel = new DockPanel { Margin = new Thickness(16, 12, 16, 8) };
        var hint = new TextBlock { Text = instructions, TextWrapping = TextWrapping.Wrap, MinHeight = 34 };
        hint.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
        DockPanel.SetDock(hint, Dock.Top);
        panel.Children.Add(hint);
        var scroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, MaxHeight = 384, Focusable = false };
        var rows = new StackPanel { Margin = new Thickness(0, 0, 8, 0) };
        scroll.Content = rows;
        panel.Children.Add(scroll);

        var buttons = new Dictionary<string, Button>();
        string? recording = null;
        foreach (var (id, name, _, _) in Actions)
        {
            var row = new DockPanel { Margin = new Thickness(0, 0, 0, 3) };
            var button = new Button { Tag = id, Content = values[id].Label, Width = 148 };
            button.SetResourceReference(StyleProperty, "DialogAction");
            button.SetBinding(System.Windows.Automation.AutomationProperties.NameProperty, new System.Windows.Data.Binding(nameof(Content))
            {
                RelativeSource = System.Windows.Data.RelativeSource.Self, StringFormat = $"{name}: {{0}}"
            });
            buttons[id] = button;
            DockPanel.SetDock(button, Dock.Right);
            row.Children.Add(button);
            var label = new TextBlock { Text = name, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
            DockPanel.SetDock(label, Dock.Left);
            row.Children.Add(label);
            var leader = new Border();
            leader.SetResourceReference(StyleProperty, "DialogDottedLeader");
            row.Children.Add(leader);
            rows.Children.Add(row);
            button.Click += (_, _) =>
            {
                StopRecording();
                recording = id;
                button.Content = "Press keys…";
                button.Focus();
            };
            button.LostKeyboardFocus += (_, _) => { if (recording == id) StopRecording(); };
        }

        var dialog = new SettingsDialog(this, "Hotkeys", panel, 500, initialFocus: buttons[Actions[0].Id]);
        dialog.PreviewKeyDown += (_, args) =>
        {
            if (recording is not { } id)
                return;
            args.Handled = true;
            var shortcut = ReadKey(args);
            if (shortcut.Key == Key.None)
                return;
            if (shortcut is { Key: Key.Back, Modifiers: ModifierKeys.None })
                values[id] = default;
            else if (shortcut.Key != Key.Escape)
            {
                var conflict = Actions.FirstOrDefault(a => a.Id != id && values[a.Id] == shortcut);
                if (conflict.Id is not null)
                {
                    hint.Text = $"{shortcut.Label} is already assigned to {conflict.Name}. Press another key.";
                    return;
                }
                values[id] = shortcut;
            }
            StopRecording();
        };
        if (dialog.ShowDialog() != true)
            return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_shortcutPath)!);
            Core.ProjectFile.WriteAtomically(_shortcutPath, JsonSerializer.Serialize(values));
            _shortcuts = values;
            UpdateShortcutLabels();
            ShowPreview();
        }
        catch (Exception error) when (IsDocumentError(error)) { ReportError("Hotkeys", error); }
        return;

        void StopRecording()
        {
            if (recording is not { } id)
                return;
            buttons[id].Content = values[id].Label;
            hint.Text = instructions;
            recording = null;
        }
    }

    private static Shortcut ReadKey(KeyEventArgs args)
    {
        var key = args.Key == Key.System ? args.SystemKey : args.Key;
        return key is Key.None or Key.LeftCtrl or Key.RightCtrl or Key.LeftShift or Key.RightShift or Key.LeftAlt or
            Key.RightAlt or Key.LWin or Key.RWin or Key.ImeProcessed or Key.DeadCharProcessed
            ? default : new Shortcut(key, Keyboard.Modifiers);
    }

    private static Dictionary<string, Shortcut> LoadShortcuts(string path)
    {
        var defaults = Actions.ToDictionary(a => a.Id, a => new Shortcut(a.Key, a.Modifiers));
        try
        {
            if (!File.Exists(path) || JsonSerializer.Deserialize<Dictionary<string, Shortcut>>(File.ReadAllText(path)) is not { } saved)
                return defaults;
            var applied = defaults.ToDictionary(p => p.Key, p => saved.TryGetValue(p.Key, out var value) && Enum.IsDefined(value.Key) ? value : p.Value);
            foreach (var added in new[] { "Collapse", "Cut", "Undo", "Redo", "DebugMode", "FindNode" })
                if (!saved.ContainsKey(added) && applied.Any(p => p.Key != added && p.Value == applied[added]))
                    applied[added] = default;
            var assignments = applied.Values.Where(v => v.Key != Key.None).ToArray();
            return assignments.Distinct().Count() == assignments.Length ? applied : defaults;
        }
        catch (Exception error) when (IsDocumentError(error)) { return defaults; }
    }

    private void UpdateShortcutLabels()
    {
        foreach (var section in MainMenu.Items.OfType<MenuItem>())
            foreach (var item in section.Items.OfType<MenuItem>())
                if (item.Tag is string id && _shortcuts.TryGetValue(id, out var key))
                    item.InputGestureText = key.Key == Key.None ? "" : key.Label;
    }

    private readonly record struct Shortcut(Key Key, ModifierKeys Modifiers)
    {
        [JsonIgnore]
        public string Label => Key == Key.None ? "Unassigned" :
            (Modifiers.HasFlag(ModifierKeys.Control) ? "Ctrl+" : "") +
            (Modifiers.HasFlag(ModifierKeys.Shift) ? "Shift+" : "") +
            (Modifiers.HasFlag(ModifierKeys.Alt) ? "Alt+" : "") +
            (Modifiers.HasFlag(ModifierKeys.Windows) ? "Win+" : "") + Key;
    }
}
