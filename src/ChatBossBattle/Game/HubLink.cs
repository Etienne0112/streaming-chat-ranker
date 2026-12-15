using StreamingChatRanker.Client;

namespace ChatBossBattle.Game;

/// <summary>Where the connection to Streaming Chat Ranker stands, in terms the window can show.</summary>
public enum HubLinkStatus
{
    /// <summary>Not started (for example in screenshot mode).</summary>
    Idle,

    /// <summary>Looking for Streaming Chat Ranker.</summary>
    Searching,

    /// <summary>Looked and did not find it; still retrying every few seconds.</summary>
    NotRunning,

    /// <summary>Found it; the streamer has to press "allow" in its window.</summary>
    WaitingForApproval,

    Connected,

    /// <summary>Was connected and the connection dropped; reconnecting.</summary>
    Lost,

    /// <summary>The approval request was refused, timed out or was cut off. Retrying is up to the user.</summary>
    Declined
}

/// <summary>Turns the raw state changes of <see cref="HubClient"/> into a <see cref="HubLinkStatus"/>.</summary>
public sealed class HubLinkTracker
{
    private HubClientState _previous = HubClientState.Disconnected;

    public HubLinkStatus Status { get; private set; } = HubLinkStatus.Idle;

    public HubLinkStatus Apply(HubClientState state)
    {
        Status = state switch
        {
            // While the main app is not running the client keeps looking; do not flicker back to "searching".
            HubClientState.Connecting => Status == HubLinkStatus.NotRunning
                ? HubLinkStatus.NotRunning
                : HubLinkStatus.Searching,
            HubClientState.WaitingForApproval => HubLinkStatus.WaitingForApproval,
            HubClientState.Connected => HubLinkStatus.Connected,
            _ => _previous switch
            {
                HubClientState.Connecting => HubLinkStatus.NotRunning,
                HubClientState.WaitingForApproval => HubLinkStatus.Declined,
                HubClientState.Connected => HubLinkStatus.Lost,
                _ => Status
            }
        };
        _previous = state;
        return Status;
    }

    /// <summary>
    /// Records that nothing is listening on any hub port, found out by other means while the client
    /// is still working through the ports. Returns false when the search already got somewhere.
    /// </summary>
    public bool MarkNotRunning()
    {
        if (Status != HubLinkStatus.Searching)
        {
            return false;
        }

        Status = HubLinkStatus.NotRunning;
        return true;
    }
}
