using System.IO;
using System.Windows;
using System.Windows.Threading;
using ChzzkChatRanker.Core.Models;

namespace ChzzkChatRanker;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        if (!e.Args.Contains("--smoke-settings", StringComparer.OrdinalIgnoreCase))
        {
            var mainWindow = new ChzzkChatRanker.MainWindow();
            MainWindow = mainWindow;
            mainWindow.Show();
            return;
        }

        ShutdownMode = ShutdownMode.OnExplicitShutdown;
        var testDirectory = Path.Combine(
            Path.GetTempPath(),
            "chzzk-ranker-settings-smoke-" + Guid.NewGuid().ToString("N"));
        var settingsWindow = new BossSettingsWindow(new AppConfig(), testDirectory);
        MainWindow = settingsWindow;
        settingsWindow.Show();
        Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () =>
        {
            settingsWindow.Close();
            try
            {
                if (Directory.Exists(testDirectory) &&
                    Path.GetFileName(testDirectory).StartsWith(
                        "chzzk-ranker-settings-smoke-",
                        StringComparison.Ordinal))
                {
                    Directory.Delete(testDirectory, true);
                }
            }
            catch (Exception exception) when (
                exception is IOException or UnauthorizedAccessException)
            {
                // The smoke test itself succeeded; a temporary preview file can be cleaned later.
            }

            Shutdown(0);
        });
    }
}
