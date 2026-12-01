using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media.Imaging;

namespace NodeDir.Desktop;

internal static class WindowIcons
{
    private static readonly Lazy<BitmapSource?> DefaultIcon = new(LoadDefaultIcon);
    internal static BitmapSource? DefaultApplication => DefaultIcon.Value;

    private static BitmapSource? LoadDefaultIcon()
    {
        // IDI_APPLICATION is shared by Windows; the returned handle is not owned by NodeDir.
        var handle = LoadIcon(0, 32512);
        if (handle == 0)
            return null;
        var image = Imaging.CreateBitmapSourceFromHIcon(handle, Int32Rect.Empty, BitmapSizeOptions.FromWidthAndHeight(16, 16));
        image.Freeze();
        return image;
    }

    [DllImport("user32.dll", EntryPoint = "LoadIconW", ExactSpelling = true)]
    private static extern nint LoadIcon(nint instance, nint name);
}
