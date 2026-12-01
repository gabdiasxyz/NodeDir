using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Shell;

namespace NodeDir.Desktop;

public partial class MainWindow
{
    private void MinimizeFromCaption(object sender, RoutedEventArgs e) => SystemCommands.MinimizeWindow(this);

    private void ToggleMaximizedFromCaption(object sender, RoutedEventArgs e)
    {
        if (WindowState == WindowState.Maximized)
            SystemCommands.RestoreWindow(this);
        else
            SystemCommands.MaximizeWindow(this);
    }

    private void CloseFromCaption(object sender, RoutedEventArgs e) => SystemCommands.CloseWindow(this);

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000))
            return;

        var hwnd = new WindowInteropHelper(this).Handle;
        const int cornerPreference = 33, borderColor = 34;
        // DWM fixes the width of its border. Reduce its contrast to approximate 0.85 DIP.
        int rounded = 2, gray = 0x00434343;
        if (DwmSetWindowAttribute(hwnd, cornerPreference, in rounded, sizeof(int)) < 0 ||
            DwmSetWindowAttribute(hwnd, borderColor, in gray, sizeof(int)) < 0)
            return;

        // Let DWM clip and paint the same edge. A zero glass frame makes WPF set
        // an HWND region, which prevents DWM from rounding and antialiasing it.
        WindowChrome.GetWindowChrome(this).GlassFrameThickness = new Thickness(1);
        FallbackWindowOutline.Visibility = Visibility.Collapsed;
    }

    protected override void OnStateChanged(EventArgs e)
    {
        UpdateMaximizedContentBounds();
        base.OnStateChanged(e);
    }

    protected override void OnLocationChanged(EventArgs e)
    {
        UpdateMaximizedContentBounds();
        base.OnLocationChanged(e);
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        UpdateMaximizedContentBounds();
    }

    private void UpdateMaximizedContentBounds()
    {
        if (WindowSurface is null || PresentationSource.FromVisual(this) is not HwndSource source || source.IsDisposed)
            return;

        var insets = new Thickness();
        if (WindowState == WindowState.Maximized)
        {
            // Inset content laid out beneath the maximized window's invisible resize frame.
            var monitor = MonitorFromWindow(source.Handle, 2 /* MONITOR_DEFAULTTONEAREST */);
            var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
            if (monitor == 0 || !GetMonitorInfo(monitor, ref info) || !GetWindowRect(source.Handle, out var bounds))
                return;

            var fromDevice = source.CompositionTarget.TransformFromDevice;
            var near = fromDevice.Transform(new Vector(info.WorkArea.Left - bounds.Left, info.WorkArea.Top - bounds.Top));
            var far = fromDevice.Transform(new Vector(bounds.Right - info.WorkArea.Right, bounds.Bottom - info.WorkArea.Bottom));
            insets = new Thickness(Math.Max(0, near.X), Math.Max(0, near.Y), Math.Max(0, far.X), Math.Max(0, far.Y));
        }

        WindowSurface.Margin = insets;
        var chrome = WindowChrome.GetWindowChrome(this);
        chrome.CaptionHeight = CaptionRow.Height.Value - chrome.ResizeBorderThickness.Top + insets.Top;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        internal int Left, Top, Right, Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        internal int Size;
        internal NativeRect MonitorArea, WorkArea;
        internal uint Flags;
    }

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern nint MonitorFromWindow(nint window, uint flags);

    [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(nint monitor, ref MonitorInfo info);

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(nint window, out NativeRect bounds);

    [DllImport("dwmapi.dll", ExactSpelling = true)]
    private static extern int DwmSetWindowAttribute(nint window, int attribute, in int value, int size);
}
