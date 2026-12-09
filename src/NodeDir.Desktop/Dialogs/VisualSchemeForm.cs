using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;

namespace NodeDir.Desktop;

internal sealed class VisualSchemeForm : Grid
{
    internal ComboBox Preset { get; } = new();
    internal ColorSwatch BackgroundColor { get; } = new();
    internal ColorSwatch TextColor { get; } = new();
    internal ColorSwatch AccentColor { get; } = new();
    internal ComboBox UiFont { get; } = new();
    internal ComboBox MonospaceFont { get; } = new();
    internal TextBox BaseSize { get; } = new();
    private readonly TabControl _pages = new();
    private readonly Dictionary<VisualSchemeColor, ColorSwatch> _otherColors = new();
    private readonly TextBlock _error = new() { TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };
    private readonly Border _sample = new() { CornerRadius = new CornerRadius(4), BorderThickness = new Thickness(2, 0, 0, 0), Padding = new Thickness(12, 8, 12, 8) };
    private readonly TextBlock _sampleTitle = new() { Text = "Project preview" };
    private readonly TextBlock _sampleDetail = new() { Text = "Example.txt  →  Example-01.txt" };
    private readonly WindowsColorPicker _colorPicker = new();
    private bool _syncing;

    internal VisualSchemeForm(VisualScheme scheme)
    {
        Margin = new Thickness(18, 12, 18, 12);

        var fonts = Fonts.SystemFontFamilies.Select(font => font.Source).Distinct(StringComparer.OrdinalIgnoreCase)
            .Order(StringComparer.CurrentCultureIgnoreCase).ToArray();
        Preset.ItemsSource = new[] { "Custom" }.Concat(VisualScheme.Presets.Select(entry => entry.Name)).ToArray();
        UiFont.ItemsSource = fonts;
        MonospaceFont.ItemsSource = VisualScheme.MonospaceFonts.Distinct(StringComparer.OrdinalIgnoreCase)
            .Order(StringComparer.CurrentCultureIgnoreCase).ToArray();
        var presetRow = MakeRow("Preset", Preset);
        presetRow.Margin = new Thickness(14, 0, 14, 8);
        AddWideRow(presetRow);
        _pages.SetResourceReference(StyleProperty, "DialogTabs");
        AddWideRow(_pages);
        var main = new StackPanel { Margin = new Thickness(14, 10, 14, 12), MinHeight = 280 };
        _pages.Items.Add(new TabItem { Header = "Main", Content = main });
        main.Children.Add(MakeColorRow("Background", BackgroundColor));
        main.Children.Add(MakeColorRow("Text", TextColor));
        main.Children.Add(MakeColorRow("Accent", AccentColor));
        main.Children.Add(MakeRow("UI font", UiFont));
        main.Children.Add(MakeRow("Monospace font", MonospaceFont, "Used for values, paths and terminal output."));
        main.Children.Add(MakeRow("Base font size", BaseSize, $"{VisualScheme.MinimumFontSize}–{VisualScheme.MaximumFontSize}"));
        var lines = new StackPanel();
        lines.Children.Add(_sampleTitle);
        lines.Children.Add(_sampleDetail);
        _sample.Child = lines;
        _sample.Margin = new Thickness(0, 6, 0, 0);
        main.Children.Add(_sample);

        var other = new StackPanel { Margin = new Thickness(14, 8, 8, 8) };
        var scroll = new ScrollViewer { Content = other, Height = 302, Margin = new Thickness(0, 0, 6, 0),
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
        _pages.Items.Add(new TabItem { Header = "Others", Content = scroll });
        _pages.SelectedIndex = 0;
        foreach (var group in VisualSchemeColor.All.GroupBy(role => role.Group))
        {
            var heading = new TextBlock { Text = group.Key, FontWeight = FontWeights.SemiBold,
                Margin = new Thickness(0, other.Children.Count == 0 ? 0 : 8, 0, 2) };
            heading.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
            other.Children.Add(heading);
            foreach (var role in group)
            {
                var swatch = new ColorSwatch();
                _otherColors.Add(role, swatch);
                other.Children.Add(MakeColorRow(role.Label, swatch, "Adjusted for contrast if needed."));
            }
        }
        _error.Margin = new Thickness(0, 6, 0, 0);
        _error.SetResourceReference(TextBlock.ForegroundProperty, "StatusValidation");
        AutomationProperties.SetLiveSetting(_error, AutomationLiveSetting.Polite);
        AddWideRow(_error);

        LoadValues(scheme);
        Preset.SelectionChanged += (_, _) =>
        {
            if (!_syncing && Preset.SelectedIndex > 0)
                LoadValues(VisualScheme.Presets[Preset.SelectedIndex - 1].Scheme);
        };
        BaseSize.TextChanged += (_, _) => UpdateSample();
        UiFont.SelectionChanged += (_, _) => UpdateSample();
        MonospaceFont.SelectionChanged += (_, _) => UpdateSample();
    }

    private void LoadValues(VisualScheme scheme)
    {
        _syncing = true;
        VisualScheme.TryColor(scheme.Background, out var background);
        VisualScheme.TryColor(scheme.Text, out var text);
        VisualScheme.TryColor(scheme.Accent, out var accent);
        BackgroundColor.Color = background;
        TextColor.Color = text;
        AccentColor.Color = accent;
        foreach (var (role, swatch) in _otherColors)
            swatch.Color = scheme.ColorFor(role);
        UiFont.SelectedItem = MatchFont(UiFont, scheme.Font);
        MonospaceFont.SelectedItem = MatchFont(MonospaceFont, scheme.Monospace);
        BaseSize.Text = scheme.FontSize.ToString(CultureInfo.InvariantCulture);
        _syncing = false;
        UpdateSample();
    }

    private static string? MatchFont(ComboBox box, string name) => box.Items.Cast<string>()
        .FirstOrDefault(font => string.Equals(font, name, StringComparison.OrdinalIgnoreCase));

    private VisualScheme ReadValues()
    {
        var overrides = _otherColors.Select(entry => (Role: entry.Key, Value: VisualScheme.Hex(entry.Value.Color)))
            .Where(entry => entry.Value != entry.Role.DefaultHex)
            .ToDictionary(entry => entry.Role.Key, entry => entry.Value, StringComparer.Ordinal);
        return new(VisualScheme.Hex(BackgroundColor.Color), VisualScheme.Hex(TextColor.Color), VisualScheme.Hex(AccentColor.Color),
            UiFont.SelectedItem as string ?? "", MonospaceFont.SelectedItem as string ?? "",
            int.TryParse(BaseSize.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var size) ? size : 0,
            overrides.Count == 0 ? null : overrides);
    }

    private void UpdateSample()
    {
        if (_syncing) return;
        var draft = ReadValues();
        _syncing = true;
        var preset = 0;
        for (var i = 0; i < VisualScheme.Presets.Count; i++)
            if (VisualScheme.Presets[i].Scheme.Matches(draft))
            {
                preset = i + 1;
                break;
            }
        Preset.SelectedIndex = preset;
        _syncing = false;
        _error.Visibility = Visibility.Collapsed;
        _sample.Background = BackgroundColor.Ink;
        _sampleTitle.Foreground = _sampleDetail.Foreground = TextColor.Ink;
        _sample.BorderBrush = AccentColor.Ink;
        if (draft.Font.Length != 0) _sampleTitle.FontFamily = new FontFamily(draft.Font);
        if (draft.Monospace.Length != 0) _sampleDetail.FontFamily = new FontFamily(draft.Monospace);
        if (draft.FontSize is >= VisualScheme.MinimumFontSize and <= VisualScheme.MaximumFontSize)
        {
            _sampleTitle.FontSize = draft.FontSize;
            _sampleDetail.FontSize = draft.FontSize - 1;
        }
    }

    internal bool TryRead(out VisualScheme scheme)
    {
        if (ReadValues().TryValidate(out scheme, out var field, out var error)) return true;
        if (VisualSchemeColor.ByKey.TryGetValue(field, out var role) && _otherColors.TryGetValue(role, out var swatch))
        {
            _pages.SelectedIndex = 1;
            _pages.UpdateLayout();
            swatch.BringIntoView();
            ShowError(error, swatch);
            return false;
        }
        _pages.SelectedIndex = 0;
        _pages.UpdateLayout();
        ShowError(error, field switch
        {
            nameof(VisualScheme.Background) => BackgroundColor,
            nameof(VisualScheme.Text) => TextColor,
            nameof(VisualScheme.Accent) => AccentColor,
            nameof(VisualScheme.Font) => UiFont,
            nameof(VisualScheme.Monospace) => MonospaceFont,
            _ => BaseSize
        });
        return false;
    }

    internal void ShowError(string message, Control? field = null)
    {
        _error.Text = message;
        _error.Visibility = Visibility.Visible;
        field?.Focus();
        if (field is TextBox input) input.SelectAll();
    }

    private static DockPanel MakeRow(string label, Control field, string? tooltip = null)
    {
        var row = new DockPanel { MinHeight = 34 };
        var caption = new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center };
        if (field is ComboBox combo)
        {
            // Keep WPF's native dropdown template and its mouse, keyboard and focus handling.
            combo.SetResourceReference(ItemsControl.ItemTemplateProperty, "SchemeChoiceLabel");
            combo.MinHeight = 28;
            combo.MaxDropDownHeight = 240;
        }
        else field.SetResourceReference(StyleProperty, field is Button ? "DialogAction" : "DialogInput");
        field.Width = 184;
        field.VerticalAlignment = VerticalAlignment.Center;
        field.ToolTip = tooltip;
        AutomationProperties.SetLabeledBy(field, caption);
        DockPanel.SetDock(field, Dock.Right);
        row.Children.Add(field);
        DockPanel.SetDock(caption, Dock.Left);
        row.Children.Add(caption);
        var leader = new Border();
        leader.SetResourceReference(StyleProperty, "DialogDottedLeader");
        row.Children.Add(leader);
        return row;
    }

    private DockPanel MakeColorRow(string label, ColorSwatch swatch, string? hint = null)
    {
        var row = MakeRow(label, swatch, hint ?? $"Choose the {label.ToLowerInvariant()} color.");
        swatch.Click += (_, _) =>
        {
            if (Window.GetWindow(this) is not { } owner || _colorPicker.Pick(owner, swatch.Color) is not { } selection) return;
            swatch.Color = selection;
            UpdateSample();
        };
        return row;
    }

    private void AddWideRow(UIElement content)
    {
        SetRow(content, RowDefinitions.Count);
        RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Children.Add(content);
    }

    internal sealed class ColorSwatch : Button
    {
        private readonly Border _chip = new() { Width = 22, Height = 14, CornerRadius = new CornerRadius(2),
            BorderThickness = new Thickness(1), Margin = new Thickness(0, 0, 8, 0) };

        internal ColorSwatch()
        {
            _chip.SetResourceReference(Border.BorderBrushProperty, "Frame");
            var row = new StackPanel { Orientation = Orientation.Horizontal };
            row.Children.Add(_chip);
            row.Children.Add(new TextBlock { Text = "Choose…" });
            Content = row;
        }

        internal Brush Ink => _chip.Background;

        internal Color Color
        {
            get => ((SolidColorBrush)_chip.Background).Color;
            set => _chip.Background = new SolidColorBrush(value);
        }
    }
}
