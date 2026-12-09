using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;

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

    private MessageDialog(Window owner, string title, string message, string primary, string? secondary, bool optIn = false)
    {
        InitializeComponent();
        Owner = owner;
        VisualSchemeResources.Inherit(this, owner);
        Icon = owner.Icon ?? WindowIcons.DefaultApplication;
        Title = title;
        MessageText.Text = message;
        PrimaryAction.Content = primary;

        if (optIn)
        {
            SecondaryAction.Visibility = Visibility.Collapsed;
            CancelAction.IsCancel = CancelAction.IsDefault = true;
            PrimaryAction.IsDefault = false;
            System.Windows.Input.FocusManager.SetFocusedElement(this, CancelAction);
        }
        else if (secondary is null)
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

    internal static bool OptIn(Window owner, string title, string message, string primary)
    {
        var dialog = new MessageDialog(owner, title, message, primary, secondary: null, optIn: true);
        dialog.ShowDialog();
        return dialog._choice == MessageChoice.Primary;
    }

    internal static async Task<bool> OptInWhileRunning(Window owner, string title, string message, string primary, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var dialog = new MessageDialog(owner, title, message, primary, secondary: null, optIn: true);
        // A modeless window cannot use WPF's modal DialogResult cancellation command.
        dialog.CancelAction.IsCancel = false;
        dialog.CancelAction.Click += (_, _) => dialog.Close();
        dialog.PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                e.Handled = true;
                dialog.Close();
            }
        };
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        dialog.Closed += (_, _) => closed.TrySetResult();
        using var closeOnCancel = token.Register(() => dialog.Dispatcher.BeginInvoke(DispatcherPriority.Send, () =>
        {
            if (!closed.Task.IsCompleted)
                dialog.Close();
        }));
        dialog.Show();
        await closed.Task;
        token.ThrowIfCancellationRequested();
        return dialog._choice == MessageChoice.Primary;
    }

    private void ChoosePrimary(object sender, RoutedEventArgs e) => Choose(MessageChoice.Primary);
    private void ChooseSecondary(object sender, RoutedEventArgs e) => Choose(MessageChoice.Secondary);

    private void Choose(MessageChoice choice)
    {
        _choice = choice;
        Close();
    }
}
