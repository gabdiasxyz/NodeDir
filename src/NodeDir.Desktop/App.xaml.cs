using System.Windows;

namespace NodeDir.Desktop;

public partial class App : Application
{
    internal const string ProductVersion = "1.0.088";

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        var elevation = RunElevation.ForCurrentProcess();
        // Ordinary launches inherit the Windows token (including native Run as administrator).
        // Reserved handoff arguments must not fall back to an ordinary editor on failure.
        var handoff = RunElevation.HasTransferArgument(e.Args);
        if (handoff && (!elevation.IsElevated || !RunElevation.IsTransferRequest(e.Args)))
        {
            Shutdown(1);
            return;
        }

        var editor = new MainWindow(WatchFolderPlaceholderPreferences.Load(), runElevation: elevation, startupArguments: e.Args);
        if (handoff && !editor.AdministratorTransferAccepted)
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            editor.Close();
            Shutdown(1);
            return;
        }

        MainWindow = editor;
        editor.Show();
    }
}
