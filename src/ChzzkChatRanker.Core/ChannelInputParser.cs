using System.Text.RegularExpressions;

namespace ChzzkChatRanker.Core;

public static partial class ChannelInputParser
{
    [GeneratedRegex("(?<![0-9a-fA-F])[0-9a-fA-F]{32}(?![0-9a-fA-F])", RegexOptions.CultureInvariant)]
    private static partial Regex ChannelIdRegex();

    public static bool TryParse(string? input, out string channelId)
    {
        channelId = string.Empty;
        if (string.IsNullOrWhiteSpace(input))
        {
            return false;
        }

        var match = ChannelIdRegex().Match(input.Trim());
        if (!match.Success)
        {
            return false;
        }

        channelId = match.Value.ToLowerInvariant();
        return true;
    }
}
