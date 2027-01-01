using System.Text;
using FFXIVClientStructs.FFXIV.Client.System.String;
using FFXIVClientStructs.FFXIV.Client.UI;

namespace AutoBeggar;

internal readonly record struct ChannelOption(string Command, string Label);

internal static unsafe class ChatSender
{
    private const int MaxUtf8Bytes = 480;

    public static readonly ChannelOption[] BegChannels =
    [
        new("/s", "说话 (/s)"),
        new("/y", "呼喊 (/y)"),
        new("/sh", "喊话 (/sh)"),
        new("/p", "小队 (/p)"),
        new("/fc", "部队 (/fc)"),
        new("/e", "默语 (/e 测试)"),
    ];

    public static readonly ChannelOption[] ThankChannels =
    [
        new("/s", "说话 (/s)"),
        new("/t", "悄悄话 (/t)"),
        new("/y", "呼喊 (/y)"),
        new("/e", "默语 (/e 测试)"),
    ];

    public static string NormalizeChannel(string? channel, ChannelOption[] allowed, string fallback)
    {
        var trimmed = (channel ?? string.Empty).Trim().ToLowerInvariant();
        foreach (var opt in allowed)
        {
            if (string.Equals(opt.Command, trimmed, StringComparison.OrdinalIgnoreCase))
                return opt.Command;
        }
        return fallback;
    }

    public static bool SendEmote(string command, bool motionOnly, out string sentText)
    {
        sentText = string.Empty;
        var raw = (command ?? string.Empty).Replace('\r', ' ').Replace('\n', ' ').Trim();
        if (raw.Length == 0)
            raw = "/grovel";

        var token = raw.Split(' ', StringSplitOptions.RemoveEmptyEntries)[0];
        if (!token.StartsWith('/'))
            token = "/" + token;

        sentText = motionOnly ? $"{token} motion" : token;
        return SendRaw(sentText);
    }

    public static bool SendChannelMessage(string channel, string message, out string sentText)
    {
        sentText = string.Empty;
        var clean = SanitizeMessage(message);
        if (clean.Length == 0)
            return false;

        var prefix = NormalizeChannel(channel, BegChannels, "/s");
        sentText = $"{prefix} {clean}";
        return SendRaw(sentText);
    }

    public static bool SendThankMessage(string channel, string partnerName, string message, out string sentText)
    {
        sentText = string.Empty;
        var clean = SanitizeMessage(message);
        if (clean.Length == 0)
            return false;

        var prefix = NormalizeChannel(channel, ThankChannels, "/s");
        if (prefix == "/t")
        {
            var target = SanitizeMessage(partnerName);
            if (target.Length > 0)
            {
                var formattedTarget = target.Contains(' ') ? $"\"{target}\"" : target;
                sentText = $"/t {formattedTarget} {clean}";
                return SendRaw(sentText);
            }
            // 无对方角色名时回退到说话频道
            prefix = "/s";
        }

        sentText = $"{prefix} {clean}";
        return SendRaw(sentText);
    }

    public static bool SendRaw(string text)
    {
        var truncated = TruncateUtf8(text, MaxUtf8Bytes);
        if (string.IsNullOrWhiteSpace(truncated))
            return false;

        var uiModule = UIModule.Instance();
        if (uiModule == null)
            return false;

        var utf8 = Utf8String.FromString(truncated);
        if (utf8 == null)
            return false;

        try
        {
            uiModule->ProcessChatBoxEntry(utf8, 0, false);
            return true;
        }
        finally
        {
            utf8->Dtor(true);
        }
    }

    private static string SanitizeMessage(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return string.Empty;

        var sb = new StringBuilder(text.Length);
        var lastWasSpace = false;
        foreach (var ch in text)
        {
            if (ch is '\r' or '\n' or '\t' or ' ')
            {
                if (!lastWasSpace && sb.Length > 0)
                {
                    sb.Append(' ');
                    lastWasSpace = true;
                }
                continue;
            }
            sb.Append(ch);
            lastWasSpace = false;
        }

        return sb.ToString().Trim();
    }

    private static string TruncateUtf8(string text, int maxBytes)
    {
        if (string.IsNullOrEmpty(text))
            return string.Empty;

        var totalBytes = Encoding.UTF8.GetByteCount(text);
        if (totalBytes <= maxBytes)
            return text;

        var used = 0;
        var length = 0;
        foreach (var rune in text.EnumerateRunes())
        {
            var runeBytes = rune.Utf8SequenceLength;
            if (used + runeBytes > maxBytes)
                break;
            used += runeBytes;
            length += rune.Utf16SequenceLength;
        }

        return text[..length].TrimEnd();
    }
}
