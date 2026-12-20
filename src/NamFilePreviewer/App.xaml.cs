using System.Windows;
using NamFilePreviewer.Localization;
using NamFilePreviewer.Themes;

namespace NamFilePreviewer;

public partial class App : Application
{
    public static string? StartupFolder { get; private set; }

    protected override void OnStartup(StartupEventArgs e)
    {
        for (var i = 0; i < e.Args.Length - 1; i++)
        {
            if (e.Args[i] is "--folder" or "-folder")
            {
                StartupFolder = e.Args[i + 1];
                break;
            }
        }

        // Apply before StartupUri creates MainWindow so first paint matches prefs.
        Loc.InitializeFromSavedPreference();
        Theme.InitializeFromSavedPreference();
        base.OnStartup(e);
    }
}
