using Microsoft.UI.Xaml;

namespace OpenPath.WinUI;

public partial class App : Application
{
    private MainWindow? window;

    public App()
    {
        InitializeComponent();
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        window = new MainWindow();
        window.Activate();
        if (Program.SignInLaunch && window.StartHiddenInTray)
        {
            window.HideToTray();
        }
    }

    internal void RestoreWindow() => window?.RestoreWindow();
}
