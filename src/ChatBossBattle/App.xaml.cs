using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Threading;
using ChatBossBattle.Game;

namespace ChatBossBattle;

public partial class App : Application
{
    private const string AppTitle = "Chat Boss Battle";

    private Mutex? _instanceMutex;
    private EventWaitHandle? _showSignal;
    private BossHost? _host;
    private string? _dataDirectory;

    public static Version CurrentVersion
    {
        get
        {
            var version = typeof(App).Assembly.GetName().Version ?? new Version(2, 0, 0);
            return new Version(version.Major, version.Minor, Math.Max(0, version.Build));
        }
    }

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        var options = BossStartOptions.Parse(e.Args, Environment.GetEnvironmentVariable("CBB_DATA_DIR"));
        var screenshots = options.ScreenshotDirectory is not null;

        // Screenshot mode shows made-up sample data, so it never touches the real data folder.
        var dataDirectory = options.DataDirectory ?? (screenshots
            ? Path.Combine(Path.GetTempPath(), "ChatBossBattle-screenshot-" + Guid.NewGuid().ToString("N"))
            : BossStartOptions.DefaultDataDirectory);
        _dataDirectory = dataDirectory;

        // One running copy per data folder: a second start only brings the first window forward.
        var instanceId = Convert.ToHexString(
            SHA256.HashData(Encoding.UTF8.GetBytes(dataDirectory.ToLowerInvariant())))[..16];
        _instanceMutex = new Mutex(true, $"Local\\ChatBossBattle-{instanceId}", out var isFirst);
        _showSignal = new EventWaitHandle(false, EventResetMode.AutoReset, $"Local\\ChatBossBattle-show-{instanceId}");
        if (!isFirst)
        {
            _showSignal.Set();
            Shutdown();
            return;
        }

        DispatcherUnhandledException += OnUnhandledException;

        string? overlayProblem = null;
        try
        {
            // Boss settings and progress from CHZZK Chat Ranker 1.x are brought over once.
            // The old folder is only read.
            var legacyDirectory = screenshots
                ? null
                : options.LegacyDirectory ?? LegacyBossImport.DefaultLegacyDirectory;
            _host = new BossHost(dataDirectory, legacyDirectory);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            MessageBox.Show(
                "앱을 시작할 수 없습니다. 데이터 폴더를 만들거나 읽지 못했습니다.\n\n" +
                $"폴더: {dataDirectory}\n원인: {exception.Message}\n\n" +
                "폴더가 다른 프로그램에서 열려 있지 않은지, 디스크에 여유 공간이 있는지 확인한 뒤 다시 실행해 주세요.",
                AppTitle,
                MessageBoxButton.OK,
                MessageBoxImage.Error);
            Shutdown();
            return;
        }

        try
        {
            _host.StartOverlay(options.Port ?? BossOverlayServer.DefaultPort);
        }
        catch (InvalidOperationException exception)
        {
            // The window still opens so settings can be changed; it explains that OBS cannot connect.
            overlayProblem = exception.Message;
        }

        var window = new MainWindow(_host, overlayProblem);
        MainWindow = window;
        window.Show();
        WatchForSecondStart(window);

        if (options.ScreenshotDirectory is not null)
        {
            await window.RunScreenshotModeAsync(options.ScreenshotDirectory);
            await window.CloseHostAndExitAsync();
            return;
        }

        _host.ConnectHub(options.HubPort ?? BossHost.DefaultHubPort);
    }

    private void WatchForSecondStart(Window window)
    {
        var signal = _showSignal!;
        var thread = new Thread(() =>
        {
            try
            {
                while (signal.WaitOne())
                {
                    Dispatcher.BeginInvoke(() =>
                    {
                        if (window.WindowState == WindowState.Minimized)
                        {
                            window.WindowState = WindowState.Normal;
                        }

                        window.Show();
                        window.Activate();
                    });
                }
            }
            catch (Exception exception) when (exception is ObjectDisposedException or AbandonedMutexException)
            {
                // The app is closing.
            }
        })
        {
            IsBackground = true,
            Name = "second-start-watch"
        };
        thread.Start();
    }

    private void OnUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        // Keep the boss battle running even when one screen action fails.
        e.Handled = true;
        try
        {
            var directory = _host?.DataDirectory ?? _dataDirectory ?? BossStartOptions.DefaultDataDirectory;
            File.AppendAllText(
                Path.Combine(directory, "error.log"),
                $"{DateTimeOffset.Now:O} {e.Exception}\n\n");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Nowhere to write; the message box below still tells the user.
        }

        MessageBox.Show(
            "작업 중 문제가 생겼습니다. 보스전은 계속 진행됩니다.\n\n" + e.Exception.Message +
            "\n\n같은 문제가 반복되면 앱을 다시 실행해 주세요. 자세한 내용은 데이터 폴더의 error.log에 기록했습니다.",
            AppTitle,
            MessageBoxButton.OK,
            MessageBoxImage.Warning);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _showSignal?.Dispose();
        _instanceMutex?.Dispose();
        base.OnExit(e);
    }
}
