using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace NodeDir.Desktop;

internal sealed class WindowsColorPicker
{
    private const int InitializeColor = 0x0001;
    private const int OpenExpanded = 0x0002;
    private const int AnyColor = 0x0100;
    private readonly int[] _swatches = new int[16];

    internal Color? Pick(Window owner, Color current)
    {
        // The common dialog reads and writes this 16-entry COLORREF array while it is open.
        var swatches = GCHandle.Alloc(_swatches, GCHandleType.Pinned);
        try
        {
            var settings = new ChooseColor
            {
                Size = Marshal.SizeOf<ChooseColor>(),
                Owner = new WindowInteropHelper(owner).EnsureHandle(),
                Selected = current.R | current.G << 8 | current.B << 16,
                CustomColors = swatches.AddrOfPinnedObject(),
                Flags = InitializeColor | OpenExpanded | AnyColor
            };
            if (!ChooseColorW(ref settings)) return null;
            return Color.FromRgb((byte)settings.Selected, (byte)(settings.Selected >> 8), (byte)(settings.Selected >> 16));
        }
        finally { swatches.Free(); }
    }

    [DllImport("comdlg32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ChooseColorW(ref ChooseColor settings);

    [StructLayout(LayoutKind.Sequential)]
    private struct ChooseColor
    {
        internal int Size;
        internal nint Owner;
        internal nint Instance;
        internal int Selected;
        internal nint CustomColors;
        internal int Flags;
        internal nint Data;
        internal nint Hook;
        internal nint Template;
    }
}
