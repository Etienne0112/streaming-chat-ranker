using System.IO;
using System.Windows;
using System.Windows.Threading;
using ChzzkBattleArena.Core.Models;

namespace ChzzkBattleArena;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        if (e.Args.Contains("--smoke-overlay", StringComparer.OrdinalIgnoreCase))
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            _ = RunOverlaySmokeAsync();
            return;
        }
        if (e.Args.Contains("--smoke-main", StringComparer.OrdinalIgnoreCase))
        {
            RunMainWindowSmoke();
            return;
        }

        if (!e.Args.Contains("--smoke-settings", StringComparer.OrdinalIgnoreCase))
        {
            var mainWindow = new MainWindow();
            MainWindow = mainWindow;
            mainWindow.Show();
            return;
        }

        ShutdownMode = ShutdownMode.OnExplicitShutdown;
        var testDirectory = Path.Combine(
            Path.GetTempPath(),
            "chzzk-arena-settings-smoke-" + Guid.NewGuid().ToString("N"));
        var assetManager = new ArenaAssetManager(Path.Combine(testDirectory, "assets"));
        var settingsWindow = new SettingsWindow(new ArenaConfig(), [], assetManager);
        MainWindow = settingsWindow;
        settingsWindow.Show();
        Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () =>
        {
            settingsWindow.Close();
            try
            {
                if (Directory.Exists(testDirectory) &&
                    Path.GetFileName(testDirectory).StartsWith(
                        "chzzk-arena-settings-smoke-",
                        StringComparison.Ordinal))
                {
                    Directory.Delete(testDirectory, true);
                }
            }
            catch (Exception exception) when (
                exception is IOException or UnauthorizedAccessException)
            {
                // The window rendered correctly; temporary preview files can be cleaned later.
            }

            Shutdown(0);
        });
    }

    private async Task RunOverlaySmokeAsync()
    {
        var failureLogPath = Path.Combine(
            Path.GetTempPath(),
            "chzzk-arena-overlay-smoke-error.txt");
        var testDirectory = Path.Combine(
            Path.GetTempPath(),
            "chzzk-arena-overlay-smoke-" + Guid.NewGuid().ToString("N"));
        var exitCode = 0;
        try
        {
            if (File.Exists(failureLogPath))
            {
                File.Delete(failureLogPath);
            }
            await ArenaOverlaySmoke.RunAsync(testDirectory);
        }
        catch (Exception exception)
        {
            exitCode = 1;
            try
            {
                File.WriteAllText(failureLogPath, exception.ToString());
            }
            catch (Exception logException) when (
                logException is IOException or UnauthorizedAccessException)
            {
                // The process exit code still reports the failed smoke test.
            }
        }
        finally
        {
            try
            {
                if (Directory.Exists(testDirectory) &&
                    Path.GetFileName(testDirectory).StartsWith(
                        "chzzk-arena-overlay-smoke-",
                        StringComparison.Ordinal))
                {
                    Directory.Delete(testDirectory, true);
                }
            }
            catch (Exception exception) when (
                exception is IOException or UnauthorizedAccessException)
            {
                // Test output can be cleaned later.
            }

            Shutdown(exitCode);
        }
    }

    private void RunMainWindowSmoke()
    {
        ShutdownMode = ShutdownMode.OnExplicitShutdown;
        var testDirectory = Path.Combine(
            Path.GetTempPath(),
            "chzzk-arena-main-smoke-" + Guid.NewGuid().ToString("N"));
        var mainWindow = new MainWindow(testDirectory);
        MainWindow = mainWindow;
        mainWindow.Closed += (_, _) =>
        {
            try
            {
                if (Directory.Exists(testDirectory) &&
                    Path.GetFileName(testDirectory).StartsWith(
                        "chzzk-arena-main-smoke-",
                        StringComparison.Ordinal))
                {
                    Directory.Delete(testDirectory, true);
                }
            }
            catch (Exception exception) when (
                exception is IOException or UnauthorizedAccessException)
            {
                // The main window rendered and shut down correctly.
            }
            Shutdown(0);
        };
        mainWindow.Show();
        Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () => mainWindow.Close());
    }
}
