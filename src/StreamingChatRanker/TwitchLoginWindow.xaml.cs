using System.ComponentModel;
using System.Diagnostics;
using System.Net.Http;
using System.Windows;
using StreamingChatRanker.Core;
using StreamingChatRanker.Core.Platforms;
using StreamingChatRanker.Core.Platforms.Twitch;

namespace StreamingChatRanker;

/// <summary>Twitch device-code login: the streamer approves a short code on twitch.tv.</summary>
public partial class TwitchLoginWindow : Window
{
    private readonly AppHost _host;
    private readonly HttpClient _httpClient = new() { Timeout = TimeSpan.FromSeconds(20) };
    private readonly CancellationTokenSource _cancellation = new();
    private string _verificationUrl = string.Empty;

    public TwitchLoginWindow(AppHost host)
    {
        _host = host;
        InitializeComponent();
        Loaded += async (_, _) => await RunAsync();
        Closed += (_, _) =>
        {
            _cancellation.Cancel();
            _httpClient.Dispose();
        };
    }

    private async Task RunAsync()
    {
        var auth = new TwitchAuth(_host.Api, _httpClient);
        try
        {
            var code = await auth.StartDeviceFlowAsync(_cancellation.Token);
            CodeText.Text = code.UserCode;
            _verificationUrl = code.VerificationUri;
            OpenButton.IsEnabled = true;
            StatusText.Text = "브라우저에서 허용을 누르면 자동으로 넘어갑니다.";
            OpenVerificationPage();

            var token = await auth.WaitForApprovalAsync(code, _cancellation.Token);
            if (token is null)
            {
                StatusText.Text = "코드가 만료되었거나 거절되었습니다. 창을 닫고 다시 시도해 주세요.";
                return;
            }

            _host.Tokens.Set(StreamPlatform.Twitch, token);
            DialogResult = true;
        }
        catch (OperationCanceledException)
        {
            // The streamer closed the window.
        }
        catch (Exception exception) when (exception is HttpRequestException or LoginRequiredException or
                                              System.Text.Json.JsonException or InvalidOperationException)
        {
            StatusText.Text = "트위치에 연결하지 못했습니다. 잠시 후 다시 시도해 주세요.";
        }
    }

    private void Open_Click(object sender, RoutedEventArgs e) => OpenVerificationPage();

    private void OpenVerificationPage()
    {
        // Only ever open Twitch's own page.
        if (!Uri.TryCreate(_verificationUrl, UriKind.Absolute, out var uri) ||
            uri.Scheme != Uri.UriSchemeHttps ||
            !(uri.Host == "twitch.tv" || uri.Host.EndsWith(".twitch.tv", StringComparison.OrdinalIgnoreCase)))
        {
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
        }
        catch (Exception exception) when (exception is Win32Exception or InvalidOperationException)
        {
            StatusText.Text = "브라우저를 열지 못했습니다. twitch.tv/activate 에서 위 코드를 입력해 주세요.";
        }
    }
}
