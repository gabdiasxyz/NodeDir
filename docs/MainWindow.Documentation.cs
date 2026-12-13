using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net.Sockets;

namespace NodeDir.Desktop;

public partial class MainWindow
{
    private DocumentationHost? _documentationHost;
    internal Action<ProcessStartInfo> DocumentationBrowserStart { private get; set; } = start => Process.Start(start)?.Dispose();

    private void OpenDocumentation()
    {
        try
        {
            var theme = DocumentationTheme.Capture(this);
            if (_documentationHost is null)
                _documentationHost = new(new DocumentationCatalog(this), theme);
            else
                _documentationHost.UpdateTheme(theme);
            DocumentationBrowserStart(new ProcessStartInfo(_documentationHost.Address.AbsoluteUri) { UseShellExecute = true });
        }
        catch (Exception error) when (error is SocketException or Win32Exception or InvalidOperationException or IOException)
        {
            ReportErrors("Documentation", [$"Could not open the local documentation: {error.Message}"]);
        }
    }
}
