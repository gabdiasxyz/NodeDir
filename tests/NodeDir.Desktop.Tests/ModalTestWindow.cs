using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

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

    // Drive only the native picker owned by this test window, without desktop mouse input.
    internal static Task ChooseColorAsync(nint owner, Color color, bool accept) => Task.Run(() =>
    {
        nint popup = 0;
        Assert.True(SpinWait.SpinUntil(() =>
        {
            popup = GetWindow(owner, 6 /* GW_ENABLEDPOPUP */);
            return popup != 0 && popup != owner && GetDlgItem(popup, 706 /* COLOR_RED */) != 0;
        }, TimeSpan.FromSeconds(4)), "The owned Windows color picker did not open.");
        var confirmed = false;
        try
        {
            Assert.True(SetDlgItemInt(popup, 706, color.R, false));
            Assert.True(SetDlgItemInt(popup, 707, color.G, false));
            Assert.True(SetDlgItemInt(popup, 708, color.B, false));
            confirmed = accept;
        }
        finally { PostMessage(popup, 0x0111 /* WM_COMMAND */, confirmed ? 1u : 2u, 0); }
    });

    [DllImport("user32.dll")]
    private static extern nint GetWindow(nint window, uint command);

    [DllImport("user32.dll")]
    private static extern nint GetDlgItem(nint dialog, int id);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetDlgItemInt(nint dialog, int id, uint value, [MarshalAs(UnmanagedType.Bool)] bool signed);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool IsWindowEnabled(nint window);

    [DllImport("user32.dll", EntryPoint = "PostMessageW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostMessage(nint window, uint message, nuint wParam, nint lParam);
}
