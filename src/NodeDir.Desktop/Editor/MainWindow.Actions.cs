using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;

namespace NodeDir.Desktop;

public partial class MainWindow
{
    private static readonly string ShortcutPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "NodeDir", "hotkeys.json");
    private static readonly (string Id, string Name, Key Key, ModifierKeys Modifiers)[] Actions =
    [
        ("New", "New Project", Key.N, ModifierKeys.Control), ("Open", "Open Project", Key.O, ModifierKeys.Control),
        ("Save", "Save Project", Key.S, ModifierKeys.Control), ("SaveAs", "Save Project As", Key.S, ModifierKeys.Control | ModifierKeys.Shift),
        ("Close", "Close Project", Key.W, ModifierKeys.Control), ("Quit", "Quit", Key.Q, ModifierKeys.Control),
        ("Cut", "Cut Nodes", Key.X, ModifierKeys.Control), ("Copy", "Copy Nodes", Key.C, ModifierKeys.Control),
        ("Paste", "Paste Nodes", Key.V, ModifierKeys.Control), ("Delete", "Delete Selection", Key.Delete, ModifierKeys.None),
        ("Collapse", "Collapse into Subnet", Key.G, ModifierKeys.Control),
        ("Fit", "Fit Graph", Key.F, ModifierKeys.Control), ("Preview", "Run Preview", Key.F5, ModifierKeys.None),
        ("Preferences", "Preferences", Key.None, ModifierKeys.None), ("Hotkeys", "Hotkeys", Key.None, ModifierKeys.None),
        ("AddNode", "Add Node", Key.Tab, ModifierKeys.None), ("About", "About", Key.None, ModifierKeys.None)
    ];
    private Dictionary<string, Shortcut> _shortcuts = LoadShortcuts();

    private void MenuAction(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { Tag: string action })
            ExecuteAction(action);
    }

    private async void ExecuteAction(string action)
    {
        if (_running)
            return;
        switch (action)
        {
            case "New": AddProject(new ProjectTab($"Untitled {_nextUntitled++}", new WorkflowGraph())); break;
            case "Open": OpenProjects(); break;
            case "Save": if (_active is { } tab) SaveProject(tab); break;
            case "SaveAs": if (_active is { } copy) SaveProject(copy, saveAs: true); break;
            case "SaveSubnet": SaveSubnet(); break;
            case "AddSubnet": AddSubnet(); break;
            case "Close": CloseProject(); break;
            case "Quit": Close(); break;
            case "Cut": CopyNodes(cut: true); break;
            case "Copy": CopyNodes(cut: false); break;
            case "Paste": PasteNodes(); break;
            case "Delete": DeleteSelection(); break;
            case "Collapse": CollapseSelection(); break;
            case "AddNode": OpenNodePalette(Mouse.GetPosition(Editor)); break;
            case "Fit": Editor.FitToScreen(); break;
            case "Preview": await RefreshPreview(explicitlyRequested: true); break;
            case "Preferences": ShowPreferences(); break;
            case "Hotkeys": ShowHotkeys(); break;
            case "PropertyReference": new PropertyReferenceWindow { Owner = this }.ShowDialog(); break;
            case "RegexHelp": new RegexHelpWindow { Owner = this }.ShowDialog(); break;
            case "About": MessageBox.Show(this, "NodeDir version 0.0.011", "About NodeDir"); break;
        }
    }

    private void HandleKey(object sender, KeyEventArgs e)
    {
        if (_running || e.IsRepeat)
            return;
        var key = ReadKey(e);
        if (key is { Key: Key.Escape, Modifiers: ModifierKeys.None } && !NodePalette.IsOpen && Editor.IsKeyboardFocusWithin &&
            e.OriginalSource is not (TextBoxBase or ComboBox) && !Editor.IsSelecting && LeaveSubnet())
        {
            e.Handled = true;
            return;
        }
        if (key.Key == Key.None)
            return;
        var action = _shortcuts.FirstOrDefault(pair => pair.Value == key).Key;
        if (action is null)
            return;
        var editing = e.OriginalSource is TextBoxBase or PasswordBox;
        var graphAction = action is "Cut" or "Copy" or "Paste" or "Delete" or "Collapse";
        if ((action == "AddNode" && (_active is null || NodePalette.IsOpen || editing ||
            MainMenu.IsKeyboardFocusWithin || !(Editor.IsKeyboardFocusWithin || Editor.IsMouseOver))) ||
            (graphAction && (editing || !Editor.IsKeyboardFocusWithin)) ||
            (editing && key.Modifiers == ModifierKeys.None) ||
            (action == "Delete" && e.OriginalSource is Nodify.Connector))
            return;
        e.Handled = true;
        ExecuteAction(action);
    }

    private void ShowPreferences()
    {
        if (_active is not { } tab)
            return;
        var panel = new StackPanel();
        var autoSave = AddOption("Autosave after edits", tab.Options.Autosave);
        var autoPreview = AddOption("Automatically refresh preview", tab.Options.AutomaticPreview);
        var fit = AddOption("Fit graph when opening this project", tab.Options.FitOnOpen);
        var dialog = SettingsDialog("Project Preferences", panel, 430);
        if (dialog.ShowDialog() != true)
            return;
        var options = new ProjectOptions(autoSave.IsChecked == true, autoPreview.IsChecked == true, fit.IsChecked == true);
        if (tab.Options != options)
        {
            tab.Options = options;
            GraphEdited();
        }
        return;

        CheckBox AddOption(string label, bool value)
        {
            var box = new CheckBox { Content = label, IsChecked = value, Margin = new Thickness(0, 0, 0, 9) };
            panel.Children.Add(box);
            return box;
        }
    }

    private void ShowHotkeys()
    {
        var values = new Dictionary<string, Shortcut>(_shortcuts);
        var panel = new StackPanel();
        var hint = new TextBlock { Text = "Click a shortcut, then press a key or a combination. Esc cancels; Backspace clears.",
            TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 12) };
        panel.Children.Add(hint);
        var buttons = new Dictionary<string, Button>();
        string? recording = null;
        foreach (var (id, name, _, _) in Actions)
        {
            var row = new DockPanel { Margin = new Thickness(0, 0, 0, 4) };
            var button = new Button { Content = values[id].Label, MinWidth = 135 };
            buttons[id] = button;
            DockPanel.SetDock(button, Dock.Right);
            row.Children.Add(button);
            row.Children.Add(new TextBlock { Text = name, VerticalAlignment = VerticalAlignment.Center });
            panel.Children.Add(row);
            button.Click += (_, _) =>
            {
                if (recording is not null)
                    buttons[recording].Content = values[recording].Label;
                recording = id;
                button.Content = "Press keys…";
                button.Focus();
            };
        }
        var dialog = SettingsDialog("Hotkeys", new ScrollViewer { Content = panel, MaxHeight = 500,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto }, 490);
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
            buttons[id].Content = values[id].Label;
            hint.Text = "Click a shortcut, then press a key or a combination. Esc cancels; Backspace clears.";
            recording = null;
        };
        if (dialog.ShowDialog() != true)
            return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(ShortcutPath)!);
            Core.ProjectFile.WriteAtomically(ShortcutPath, JsonSerializer.Serialize(values));
            _shortcuts = values;
            UpdateShortcutLabels();
        }
        catch (Exception error) when (IsDocumentError(error)) { ReportError("Hotkeys", error); }
    }

    private Window SettingsDialog(string title, UIElement content, double width)
    {
        var panel = new DockPanel { Margin = new Thickness(16) };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 12, 0, 0) };
        var apply = new Button { Content = "Apply", IsDefault = true, MinWidth = 80 };
        buttons.Children.Add(apply);
        buttons.Children.Add(new Button { Content = "Cancel", IsCancel = true, MinWidth = 80, Margin = new Thickness(8, 0, 0, 0) });
        DockPanel.SetDock(buttons, Dock.Bottom);
        panel.Children.Add(buttons);
        panel.Children.Add(content);
        var dialog = new Window { Owner = this, Title = title, Content = panel, Width = width,
            SizeToContent = SizeToContent.Height, ResizeMode = ResizeMode.NoResize, ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, Background = new SolidColorBrush(Color.FromRgb(32, 32, 32)),
            Foreground = Brushes.WhiteSmoke };
        apply.Click += (_, _) => dialog.DialogResult = true;
        return dialog;
    }

    private static Shortcut ReadKey(KeyEventArgs args)
    {
        var key = args.Key == Key.System ? args.SystemKey : args.Key;
        return key is Key.None or Key.LeftCtrl or Key.RightCtrl or Key.LeftShift or Key.RightShift or Key.LeftAlt or
            Key.RightAlt or Key.LWin or Key.RWin or Key.ImeProcessed or Key.DeadCharProcessed
            ? default : new Shortcut(key, Keyboard.Modifiers);
    }

    private static Dictionary<string, Shortcut> LoadShortcuts()
    {
        var defaults = Actions.ToDictionary(a => a.Id, a => new Shortcut(a.Key, a.Modifiers));
        try
        {
            if (!File.Exists(ShortcutPath) || JsonSerializer.Deserialize<Dictionary<string, Shortcut>>(File.ReadAllText(ShortcutPath)) is not { } saved)
                return defaults;
            var applied = defaults.ToDictionary(p => p.Key, p => saved.TryGetValue(p.Key, out var value) && Enum.IsDefined(value.Key) ? value : p.Value);
            if (!saved.ContainsKey("Collapse") && applied.Any(p => p.Key != "Collapse" && p.Value == applied["Collapse"]))
                applied["Collapse"] = default;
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
