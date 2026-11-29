using System.Windows;

namespace UnfairPlayedOnWin.App;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        ThemeManager.Initialize(AppThemeMode.System);
    }
}
