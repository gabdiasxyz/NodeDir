using System.Windows;
using System.Windows.Input;

namespace NodeDir.Desktop;

internal sealed partial class SettingsDialog : Window
{
    private readonly Func<bool>? _canApply;

    internal SettingsDialog(Window owner, string title, UIElement body, double width, string primary = "Apply",
        IInputElement? initialFocus = null, Func<bool>? canApply = null)
    {
        InitializeComponent();
        Owner = owner;
        VisualSchemeResources.Inherit(this, owner);
        Icon = owner.Icon ?? WindowIcons.DefaultApplication;
        Title = title;
        Width = width;
        Body.Content = body;
        PrimaryAction.Content = primary;
        FocusManager.SetFocusedElement(this, initialFocus ?? PrimaryAction);
        _canApply = canApply;
    }

    private void Apply(object sender, RoutedEventArgs e)
    {
        if (_canApply?.Invoke() != false)
            DialogResult = true;
    }
}
