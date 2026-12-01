using System.Windows;
using System.Windows.Input;

namespace NodeDir.Desktop;

internal enum MessageChoice
{
    Dismissed,
    Primary,
    Secondary
}

internal sealed partial class MessageDialog : Window
{
    private MessageChoice _choice = MessageChoice.Dismissed;

    private MessageDialog(Window owner, string title, string message, string primary, string? secondary)
    {
        InitializeComponent();
        Owner = owner;
        Icon = owner.Icon ?? WindowIcons.DefaultApplication;
        Title = title;
        MessageText.Text = message;
        PrimaryAction.Content = primary;

        if (secondary is null)
        {
            WarningIcon.Visibility = SecondaryAction.Visibility = CancelAction.Visibility = Visibility.Collapsed;
            InformationIcon.Visibility = Visibility.Visible;
            PrimaryAction.IsCancel = true;
        }
        else
        {
            SecondaryAction.Content = secondary;
            CancelAction.IsCancel = true;
        }
    }

    internal static MessageChoice Confirm(Window owner, string title, string message, string primary, string secondary)
    {
        var dialog = new MessageDialog(owner, title, message, primary, secondary);
        dialog.ShowDialog();
        return dialog._choice;
    }

    internal static void Inform(Window owner, string title, string message) =>
        new MessageDialog(owner, title, message, "OK", secondary: null).ShowDialog();

    private void ChoosePrimary(object sender, RoutedEventArgs e) => Choose(MessageChoice.Primary);
    private void ChooseSecondary(object sender, RoutedEventArgs e) => Choose(MessageChoice.Secondary);
    private void CloseFromTitle(object sender, RoutedEventArgs e) => Close();
    private void DragTitle(object sender, MouseButtonEventArgs e) => DragMove();

    private void Choose(MessageChoice choice)
    {
        _choice = choice;
        Close();
    }
}
