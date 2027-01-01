using Dalamud.Configuration;

namespace AutoBeggar;

public enum MessageOrder
{
    Sequential = 0,
    Random = 1,
}

public enum MessageSendMode
{
    Auto = 0,
    Manual = 1,
}

[Serializable]
public sealed class Configuration : IPluginConfiguration
{
    public int Version { get; set; } = 1;

    // 模块开关
    public bool EnableEmote { get; set; } = true;
    public bool EnableBegMessage { get; set; } = true;
    public bool EnableAutoTrade { get; set; } = true;
    public bool EnableThankYou { get; set; } = true;

    // 情感动作设置
    public string EmoteCommand { get; set; } = "/grovel";
    public bool EmoteMotionOnly { get; set; } = true;
    public int EmoteIntervalSeconds { get; set; } = 10;

    // 乞讨消息设置
    public MessageSendMode BegSendMode { get; set; } = MessageSendMode.Auto;
    public string BegChannel { get; set; } = "/s";
    public int BegIntervalSeconds { get; set; } = 60;
    public MessageOrder BegOrder { get; set; } = MessageOrder.Sequential;
    public bool SendMessageOnStart { get; set; } = true;
    public string BegMessagesText { get; set; } =
        "求好心人施舍一点金币买面包吃~\n大佬行行好，可怜可怜刚来的小豆芽吧~";

    // 自动交易设置
    public float TradeConfirmDelaySeconds { get; set; } = 1.2f;
    public bool OnlyReceiveGifts { get; set; } = true;
    public bool RequireRemoteOffer { get; set; } = true;
    public bool AutoConfirmYesno { get; set; } = true;

    // 自动致谢设置
    public string ThankChannel { get; set; } = "/s";
    public float ThankDelaySeconds { get; set; } = 1.5f;
    public string ThankMessage { get; set; } = "谢谢好心人！";

    // 运行暂停保护
    public bool PauseDuringTrade { get; set; } = true;
    public bool PauseWhenBusy { get; set; } = true;

    public void Sanitize()
    {
        EmoteCommand = string.IsNullOrWhiteSpace(EmoteCommand) ? "/grovel" : EmoteCommand.Trim();
        EmoteIntervalSeconds = Math.Clamp(EmoteIntervalSeconds, 3, 300);

        if (!Enum.IsDefined(BegSendMode))
            BegSendMode = MessageSendMode.Auto;
        BegChannel = ChatSender.NormalizeChannel(BegChannel, ChatSender.BegChannels, "/s");
        BegIntervalSeconds = Math.Clamp(BegIntervalSeconds, 10, 3600);
        if (!Enum.IsDefined(BegOrder))
            BegOrder = MessageOrder.Sequential;
        BegMessagesText ??= string.Empty;

        TradeConfirmDelaySeconds = float.IsFinite(TradeConfirmDelaySeconds)
            ? Math.Clamp(TradeConfirmDelaySeconds, 0.3f, 10.0f)
            : 1.2f;

        ThankChannel = ChatSender.NormalizeChannel(ThankChannel, ChatSender.ThankChannels, "/s");
        ThankDelaySeconds = float.IsFinite(ThankDelaySeconds)
            ? Math.Clamp(ThankDelaySeconds, 0.5f, 15.0f)
            : 1.5f;
        ThankMessage = string.IsNullOrWhiteSpace(ThankMessage) ? "谢谢好心人！" : ThankMessage.Trim();
    }

    public List<string> GetBegMessages()
    {
        var list = new List<string>();
        foreach (var raw in (BegMessagesText ?? string.Empty).Split('\n'))
        {
            var line = raw.Replace('\r', ' ').Replace('\t', ' ').Trim();
            if (line.Length > 0)
                list.Add(line);
        }
        return list;
    }
}
