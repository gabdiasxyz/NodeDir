using System.Windows;

namespace NodeDir.Desktop;

public partial class App : Application
{
    internal const string ProductVersion = "0.0.080";

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        MainWindow = new MainWindow(WatchFolderPlaceholderPreferences.Load(), startupArguments: e.Args);
        MainWindow.Show();
    }
}
