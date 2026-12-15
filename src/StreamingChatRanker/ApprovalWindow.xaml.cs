using System.Windows;
using StreamingChatRanker.Core.Hub;

namespace StreamingChatRanker;

/// <summary>Asks the streamer whether a program may receive chat and rankings.</summary>
public partial class ApprovalWindow : Window
{
    public ApprovalWindow(ApprovalRequest request)
    {
        InitializeComponent();
        // Everything here was written by the requesting app, so it is shown as plain text only.
        AppNameText.Text = request.App.Name;
        DeveloperText.Text = "만든 곳: " + request.App.Developer;
        DescriptionText.Text = request.App.Description;
        DescriptionText.Visibility = request.App.Description.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        WebsiteText.Text = "웹사이트: " + request.App.Website;
        WebsiteText.Visibility = request.App.Website.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        OriginText.Text = request.Origin.Length > 0
            ? $"웹 페이지({request.Origin})에서 보낸 요청입니다. 직접 연 페이지가 아니라면 거절하세요."
            : string.Empty;
        OriginText.Visibility = request.Origin.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

        // The request can end without an answer: it timed out or the app that asked was closed.
        // Leaving the window open then would let the streamer "allow" something that no longer waits.
        request.Decision.ContinueWith(
            _ => Dispatcher.BeginInvoke(() =>
            {
                if (IsVisible)
                {
                    Close();
                }
            }),
            TaskScheduler.Default);
        Loaded += (_, _) =>
        {
            if (request.Decision.IsCompleted)
            {
                Close();
            }
        };
    }

    private void Allow_Click(object sender, RoutedEventArgs e) => DialogResult = true;
}
