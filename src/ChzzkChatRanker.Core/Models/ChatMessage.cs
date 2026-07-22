namespace ChzzkChatRanker.Core.Models;

public sealed record ChatMessage(
    string UserIdHash,
    string Nickname,
    string UserRoleCode,
    string Message,
    long Timestamp,
    bool IsRecent = false,
    bool IsHidden = false);
