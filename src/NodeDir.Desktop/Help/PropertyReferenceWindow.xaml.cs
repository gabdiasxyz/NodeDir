using System.Windows;
using System.Windows.Controls;
using NodeDir.Core;

namespace NodeDir.Desktop;

public partial class PropertyReferenceWindow : Window
{
    private IReadOnlyList<PropertyReferenceRow> _rows = [];
    private bool _closed;

    public PropertyReferenceWindow() : this(null) { }

    internal PropertyReferenceWindow(Window? owner)
    {
        InitializeComponent();
        if (owner is null)
        {
            VisualSchemeResources.Apply(this, VisualScheme.Dark);
            return;
        }
        Owner = owner;
        VisualSchemeResources.Inherit(this, owner);
        Icon = owner.Icon ?? WindowIcons.DefaultApplication;
    }

    private async void LoadReference(object sender, RoutedEventArgs e)
    {
        Loaded -= LoadReference;
        try
        {
            var catalog = await Task.Run(WindowsPropertySort.GetPropertyCatalog);
            if (_closed)
                return;
            _rows = catalog.Where(property => property.SortType is not null && FilePropertyGuide.IsFileProperty(property.CanonicalName))
                .Select(PropertyReferenceRow.Create).ToArray();
            FilterRows();
            ReferenceStatus.Text = $"{_rows.Count:N0} sortable file properties. Enter a canonical name in Sort.";
        }
        catch (Exception error)
        {
            if (!_closed)
                ReferenceStatus.Text = $"Could not load the Windows property catalog: {error.Message}";
        }
    }

    private void ReferenceClosed(object? sender, EventArgs e) => _closed = true;

    private void FilterChanged(object sender, TextChangedEventArgs e) => FilterRows();

    private void FilterRows()
    {
        if (Properties is null || PropertyFilter is null)
            return;
        var terms = PropertyFilter.Text.Split(' ', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        Properties.ItemsSource = terms.Length == 0 ? _rows : _rows.Where(row => terms.All(row.Matches)).ToArray();
    }
}

internal sealed record PropertyReferenceRow(string CanonicalName, string Purpose, string SortType, string FormatExamples)
{
    public static PropertyReferenceRow Create(WindowsFileProperty property)
    {
        return new(property.CanonicalName, FilePropertyGuide.DescriptionFor(property.CanonicalName) ?? property.DisplayName,
            property.SortType ?? throw new ArgumentException("Expected a sortable property.", nameof(property)),
            FilePropertyGuide.FormatsFor(property.CanonicalName));
    }

    public bool Matches(string term) => CanonicalName.Contains(term, StringComparison.OrdinalIgnoreCase) ||
        Purpose.Contains(term, StringComparison.OrdinalIgnoreCase) || SortType.Contains(term, StringComparison.OrdinalIgnoreCase) ||
        FormatExamples.Contains(term, StringComparison.OrdinalIgnoreCase);
}
