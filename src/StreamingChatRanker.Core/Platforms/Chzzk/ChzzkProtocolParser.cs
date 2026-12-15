using System.Text.Json;
namespace StreamingChatRanker.Core.Platforms.Chzzk;

/// <summary>One chat line as the unofficial CHZZK socket sends it.</summary>
public sealed record ChzzkChatMessage(
    string UserIdHash,
    string Nickname,
    string UserRoleCode,
    string Message,
    long Timestamp,
    bool IsRecent = false,
    bool IsHidden = false)
{
    public ChatEvent ToChatEvent() => new(
        StreamPlatform.Chzzk,
        UserIdHash,
        Nickname,
        IsHidden ? string.Empty : Message,
        Timestamp > 0 ? DateTimeOffset.FromUnixTimeMilliseconds(Timestamp) : DateTimeOffset.UtcNow,
        IsStreamer: string.Equals(UserRoleCode, "streamer", StringComparison.OrdinalIgnoreCase),
        IsModerator: UserRoleCode is "streaming_channel_manager" or "streaming_chat_manager",
        IsHidden: IsHidden);
}

public sealed record ProtocolMessage(bool IsPing, bool IsConnected, IReadOnlyList<ChzzkChatMessage> Chats)
{
    public static readonly ProtocolMessage Empty = new(false, false, Array.Empty<ChzzkChatMessage>());
}

public static class ChzzkProtocolParser
{
    public const int PingCommand = 0;
    public const int PongCommand = 10000;
    public const int ConnectedCommand = 10100;
    public const int RecentChatCommand = 15101;
    public const int ChatCommand = 93101;
    private const int TextMessageType = 1;

    public static ProtocolMessage Parse(string payload)
    {
        if (string.IsNullOrWhiteSpace(payload))
        {
            return ProtocolMessage.Empty;
        }

        try
        {
            using var document = JsonDocument.Parse(payload);
            var root = document.RootElement;
            var command = ReadInt(root, "cmd");

            if (command == PingCommand)
            {
                return new ProtocolMessage(true, false, Array.Empty<ChzzkChatMessage>());
            }

            if (command == ConnectedCommand)
            {
                return new ProtocolMessage(false, true, Array.Empty<ChzzkChatMessage>());
            }

            if (command is not ChatCommand and not RecentChatCommand)
            {
                return ProtocolMessage.Empty;
            }

            if (!root.TryGetProperty("bdy", out var body))
            {
                return ProtocolMessage.Empty;
            }

            var messages = new List<ChzzkChatMessage>();
            var isRecent = command == RecentChatCommand;

            if (body.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in body.EnumerateArray())
                {
                    TryAddChat(item, isRecent, messages);
                }
            }
            else if (body.ValueKind == JsonValueKind.Object &&
                     body.TryGetProperty("messageList", out var messageList) &&
                     messageList.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in messageList.EnumerateArray())
                {
                    TryAddChat(item, isRecent, messages);
                }
            }
            else if (body.ValueKind == JsonValueKind.Object)
            {
                TryAddChat(body, isRecent, messages);
            }

            return new ProtocolMessage(false, false, messages);
        }
        catch (JsonException)
        {
            return ProtocolMessage.Empty;
        }
    }

    private static void TryAddChat(JsonElement item, bool isRecent, ICollection<ChzzkChatMessage> messages)
    {
        var messageType = ReadInt(item, "msgTypeCode");
        if (messageType == 0)
        {
            messageType = ReadInt(item, "messageTypeCode");
        }

        if (messageType != TextMessageType)
        {
            return;
        }

        if (!item.TryGetProperty("profile", out var rawProfile))
        {
            return;
        }

        JsonDocument? profileDocument = null;
        try
        {
            JsonElement profile;
            if (rawProfile.ValueKind == JsonValueKind.String)
            {
                var profileJson = rawProfile.GetString();
                if (string.IsNullOrWhiteSpace(profileJson))
                {
                    return;
                }

                profileDocument = JsonDocument.Parse(profileJson);
                profile = profileDocument.RootElement;
            }
            else if (rawProfile.ValueKind == JsonValueKind.Object)
            {
                profile = rawProfile;
            }
            else
            {
                return;
            }

            var userId = ReadString(profile, "userIdHash");
            var nickname = ReadString(profile, "nickname");
            if (string.IsNullOrWhiteSpace(nickname))
            {
                return;
            }

            if (string.IsNullOrWhiteSpace(userId))
            {
                userId = $"nickname:{nickname}";
            }

            var role = ReadString(profile, "userRoleCode");
            var content = ReadString(item, "msg");
            if (string.IsNullOrEmpty(content))
            {
                content = ReadString(item, "content");
            }

            var timestamp = ReadLong(item, "msgTime");
            if (timestamp == 0)
            {
                timestamp = ReadLong(item, "messageTime");
            }

            var status = ReadString(item, "msgStatusType");
            if (string.IsNullOrEmpty(status))
            {
                status = ReadString(item, "messageStatusType");
            }

            messages.Add(new ChzzkChatMessage(
                userId,
                nickname,
                role,
                content,
                timestamp,
                isRecent,
                string.Equals(status, "HIDDEN", StringComparison.OrdinalIgnoreCase)));
        }
        catch (JsonException)
        {
            // A malformed profile should not stop the rest of the chat batch.
        }
        finally
        {
            profileDocument?.Dispose();
        }
    }

    private static string ReadString(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var value))
        {
            return string.Empty;
        }

        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString() ?? string.Empty,
            JsonValueKind.Number => value.GetRawText(),
            _ => string.Empty
        };
    }

    private static int ReadInt(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var value))
        {
            return 0;
        }

        return value.ValueKind switch
        {
            JsonValueKind.Number when value.TryGetInt32(out var number) => number,
            JsonValueKind.String when int.TryParse(value.GetString(), out var number) => number,
            _ => 0
        };
    }

    private static long ReadLong(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var value))
        {
            return 0;
        }

        return value.ValueKind switch
        {
            JsonValueKind.Number when value.TryGetInt64(out var number) => number,
            JsonValueKind.String when long.TryParse(value.GetString(), out var number) => number,
            _ => 0
        };
    }
}
