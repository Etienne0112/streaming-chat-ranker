namespace ChzzkChatRanker.Core.Models;

public enum ConnectionState
{
    Stopped,
    Connecting,
    WaitingForLive,
    Connected,
    Reconnecting,
    Error
}

public sealed record ConnectionStatus(
    ConnectionState State,
    string Summary,
    string Detail,
    string? ChannelName = null);
