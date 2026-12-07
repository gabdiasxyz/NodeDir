using System.Windows;

namespace NodeDir.Desktop;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        MainWindow = new MainWindow(WatchFolderPlaceholderPreferences.Load(), startupArguments: e.Args);
        MainWindow.Show();
    }
}
