using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Threading;
using StreamingChatRanker.Core;
using StreamingChatRanker.Core.Stats;

namespace StreamingChatRanker;

public partial class App : Application
{
    private Mutex? _instanceMutex;
    private EventWaitHandle? _showSignal;
    private AppHost? _host;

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

        var options = StartOptions.Parse(e.Args);
        var dataDirectory = options.DataDirectory ?? AppHost.DefaultDataDirectory;

        // One running copy per data folder: a second start only brings the first window forward.
        var instanceId = Convert.ToHexString(
            SHA256.HashData(Encoding.UTF8.GetBytes(dataDirectory.ToLowerInvariant())))[..16];
        _instanceMutex = new Mutex(true, $"Local\\StreamingChatRanker-{instanceId}", out var isFirst);
        _showSignal = new EventWaitHandle(false, EventResetMode.AutoReset, $"Local\\StreamingChatRanker-show-{instanceId}");
        if (!isFirst)
        {
            _showSignal.Set();
            Shutdown();
            return;
        }

        DispatcherUnhandledException += OnUnhandledException;

        try
        {
            // Rankings from 1.x are brought over once; a custom data folder (tests) starts clean.
            var legacyDirectory = options.DataDirectory is null ? LegacyImport.DefaultLegacyDirectory : null;
            _host = new AppHost(dataDirectory, new DpapiProtector(), CurrentVersion.ToString(3), legacyDirectory);
            _host.Start(options.Port ?? AppHost.DefaultPort);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            MessageBox.Show(
                "앱을 시작할 수 없습니다.\n\n" + exception.Message,
                "Streaming Chat Ranker",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
            Shutdown();
            return;
        }

        var window = new MainWindow(_host, options);
        MainWindow = window;
        window.Show();
        WatchForSecondStart(window);

        if (options.ScreenshotDirectory is not null)
        {
            await window.RunScreenshotModeAsync(options.ScreenshotDirectory);
            await window.CloseHostAndExitAsync();
        }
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
        // Keep counting chat even when one screen action fails.
        e.Handled = true;
        try
        {
            var directory = _host?.DataDirectory ?? AppHost.DefaultDataDirectory;
            File.AppendAllText(
                Path.Combine(directory, "error.log"),
                $"{DateTimeOffset.Now:O} {e.Exception}\n\n");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Nowhere to write; the message box below still tells the user.
        }

        MessageBox.Show(
            "작업 중 문제가 생겼습니다. 채팅 집계는 계속됩니다.\n\n" + e.Exception.Message,
            "Streaming Chat Ranker",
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

public sealed class StartOptions
{
    public string? DataDirectory { get; private init; }
    public int? Port { get; private init; }

    /// <summary>Development check: fill the screens with sample data, save each as a PNG, exit.</summary>
    public string? ScreenshotDirectory { get; private init; }

    public bool Demo { get; private init; }

    public static StartOptions Parse(string[] args)
    {
        string? dataDirectory = Environment.GetEnvironmentVariable("SCR_DATA_DIR");
        string? screenshots = null;
        int? port = null;
        var demo = false;
        for (var index = 0; index < args.Length; index++)
        {
            switch (args[index])
            {
                case "--data-dir" when index + 1 < args.Length:
                    dataDirectory = args[++index];
                    break;
                case "--port" when index + 1 < args.Length && int.TryParse(args[index + 1], out var parsed):
                    port = parsed;
                    index++;
                    break;
                case "--screenshot" when index + 1 < args.Length:
                    screenshots = args[++index];
                    break;
                case "--demo":
                    demo = true;
                    break;
            }
        }

        return new StartOptions
        {
            DataDirectory = string.IsNullOrWhiteSpace(dataDirectory) ? null : Path.GetFullPath(dataDirectory),
            Port = port,
            ScreenshotDirectory = screenshots is null ? null : Path.GetFullPath(screenshots),
            Demo = demo || screenshots is not null
        };
    }
}
