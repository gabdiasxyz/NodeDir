using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace NodeDir.Desktop.Tests;

internal static class ModalTestWindow
{
    internal static MessageDialog GetMessageDialog(Window owner, nint ownerHandle)
    {
        var dialog = owner.OwnedWindows.OfType<MessageDialog>().SingleOrDefault();
        if (dialog is null)
        {
            // Dismiss a regressed native MessageBox before asserting, rather than waiting for user input.
            var popup = GetLastActivePopup(ownerHandle);
            if (popup != 0 && popup != ownerHandle)
                // IDCANCEL works even when the native prompt's title close is disabled.
                PostMessage(popup, 0x0111 /* WM_COMMAND */, 2 /* IDCANCEL */, 0);
            foreach (Window owned in owner.OwnedWindows)
                if (new WindowInteropHelper(owned).Handle == popup)
                    owned.Close();
        }
        Assert.NotNull(dialog);
        return dialog;
    }

    [DllImport("user32.dll")]
    private static extern nint GetLastActivePopup(nint window);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool IsWindowEnabled(nint window);

    [DllImport("user32.dll", EntryPoint = "PostMessageW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostMessage(nint window, uint message, nuint wParam, nint lParam);
}
