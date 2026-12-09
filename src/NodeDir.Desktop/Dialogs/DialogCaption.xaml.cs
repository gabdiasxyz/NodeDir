using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace NodeDir.Desktop;

internal sealed partial class DialogCaption : UserControl
{
    public DialogCaption()
    {
        InitializeComponent();
        ApplicationIcon.Source = WindowIcons.Caption;
    }

    private void CloseFromTitle(object sender, RoutedEventArgs e) => Window.GetWindow(this)?.Close();
    private void DragTitle(object sender, MouseButtonEventArgs e) => Window.GetWindow(this)?.DragMove();
}
