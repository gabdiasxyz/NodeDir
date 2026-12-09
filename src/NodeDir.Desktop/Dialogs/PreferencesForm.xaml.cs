using System.Windows;
using System.Windows.Controls;

namespace NodeDir.Desktop;

internal sealed partial class PreferencesForm : UserControl
{
    public PreferencesForm() => InitializeComponent();

    internal void ShowError(string message, TextBox field)
    {
        ValidationError.Text = message;
        ValidationError.Visibility = Visibility.Visible;
        Pages.SelectedItem = field == UndoDepth ? ProjectPage : ApplicationPage;
        Pages.UpdateLayout();
        field.Focus();
        field.SelectAll();
    }
}
