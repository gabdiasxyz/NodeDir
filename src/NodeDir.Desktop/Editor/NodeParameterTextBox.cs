using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;

namespace NodeDir.Desktop;

public sealed class NodeParameterTextBox : TextBox
{
    public static readonly DependencyProperty SuggestionSourceProperty = DependencyProperty.Register(
        nameof(SuggestionSource), typeof(Func<string, Task<IReadOnlyList<string>>>), typeof(NodeParameterTextBox),
        new PropertyMetadata(null, (control, _) => ((NodeParameterTextBox)control).CloseSuggestions()));

    public Func<string, Task<IReadOnlyList<string>>>? SuggestionSource
    {
        get => (Func<string, Task<IReadOnlyList<string>>>?)GetValue(SuggestionSourceProperty);
        set => SetValue(SuggestionSourceProperty, value);
    }

    private ListBox? _options;
    private int _request;
    private bool _committing;
    internal Popup? SuggestionPopup { get; private set; }

    public NodeParameterTextBox()
    {
        Unloaded += (_, _) => CloseSuggestions();
        DataContextChanged += (_, _) => CloseSuggestions();
        IsEnabledChanged += (_, _) => { if (!IsEnabled) CloseSuggestions(); };
    }

    private bool CanSuggest => IsEnabled && IsLoaded && IsKeyboardFocusWithin && SuggestionSource is not null;

    protected override void OnTextChanged(TextChangedEventArgs e)
    {
        base.OnTextChanged(e);
        if (CanSuggest && !_committing)
            RefreshSuggestions();
    }

    protected override void OnLostKeyboardFocus(KeyboardFocusChangedEventArgs e)
    {
        base.OnLostKeyboardFocus(e);
        CloseSuggestions();
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        if (SuggestionPopup?.IsOpen == true && _options is { } list && Keyboard.Modifiers == ModifierKeys.None)
        {
            switch (e.Key)
            {
                case Key.Down:
                case Key.Up:
                    list.SelectedIndex = Math.Clamp(list.SelectedIndex + (e.Key == Key.Down ? 1 : -1), 0, list.Items.Count - 1);
                    list.ScrollIntoView(list.SelectedItem);
                    e.Handled = true;
                    return;
                case Key.Enter when list.SelectedItem is string suggestion:
                    Commit(suggestion);
                    e.Handled = true;
                    return;
                case Key.Escape:
                    CloseSuggestions();
                    e.Handled = true;
                    return;
            }
        }
        else if (CanSuggest && e.Key == Key.Down && Keyboard.Modifiers == ModifierKeys.None)
        {
            RefreshSuggestions();
            e.Handled = true;
            return;
        }
        base.OnPreviewKeyDown(e);
    }

    private async void RefreshSuggestions()
    {
        // Do not leave results for the previous text visible while a new query is pending.
        CloseSuggestions();
        var request = _request;
        if (SuggestionSource is not { } source)
            return;
        IReadOnlyList<string> options;
        try { options = await source(Text); }
        catch (Exception error)
        {
            Trace.TraceWarning("Could not load text suggestions: {0}", error.Message);
            return; // Manual entry continues to work if the source is unavailable.
        }
        if (request != _request || !CanSuggest || options.Count == 0)
            return;

        EnsurePopup();
        _options!.ItemsSource = options;
        _options.SelectedIndex = 0;
        SuggestionPopup!.IsOpen = true;
    }

    private void EnsurePopup()
    {
        if (SuggestionPopup is not null)
            return;
        var list = new ListBox
        {
            MinWidth = 275,
            MaxHeight = 220,
            FontFamily = FontFamily,
            FontSize = FontSize,
            Background = TryFindResource("SurfacePanel") as Brush ?? Background,
            Foreground = Foreground,
            BorderBrush = TryFindResource("Frame") as Brush ?? BorderBrush,
            Focusable = false
        };
        list.PreviewMouseLeftButtonDown += (_, e) =>
        {
            if (CanSuggest && e.OriginalSource is DependencyObject source &&
                ItemsControl.ContainerFromElement(list, source) is ListBoxItem { Content: string suggestion })
            {
                Commit(suggestion);
                e.Handled = true;
            }
        };
        _options = list;
        SuggestionPopup = new Popup { PlacementTarget = this, Placement = PlacementMode.Bottom, Child = list };
    }

    private void Commit(string suggestion)
    {
        if (!CanSuggest)
            return;
        CloseSuggestions();
        _committing = true;
        try
        {
            SetCurrentValue(TextProperty, suggestion);
            CaretIndex = Text.Length;
        }
        finally { _committing = false; }
    }

    private void CloseSuggestions()
    {
        _request++;
        if (SuggestionPopup is not null)
            SuggestionPopup.IsOpen = false;
    }
}
