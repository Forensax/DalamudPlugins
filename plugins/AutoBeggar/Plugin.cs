using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.Command;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;

namespace AutoBeggar;

public sealed class Plugin : IDalamudPlugin
{
    private const string Command = "/beggar";
    private const string Usage = "/beggar 打开界面，start 开启，stop 停止，toggle 切换，send 发送一条消息，config 设置，status 状态。";

    private readonly IDalamudPluginInterface pluginInterface;
    private readonly ICommandManager commands;
    private readonly IFramework framework;
    private readonly IClientState clientState;
    private readonly ICondition condition;
    private readonly IChatGui chatGui;
    private readonly IPluginLog log;
    private readonly TradeHandler tradeHandler;
    private readonly MainWindow mainWindow;
    private readonly Random random = new();

    private long nextEmoteAtMs;
    private long nextMessageAtMs;
    private int sequentialIndex;
    private (long SendAtMs, string PartnerName, string WhisperTarget, long GilReceived)? pendingThank;

    public Configuration Config { get; }
    public bool IsRunning { get; private set; }
    public bool IsPaused { get; private set; }
    public string RunStatusText { get; private set; } = "已停止";
    public string LastActionText { get; private set; } = "—";
    public string TradeStatusText => tradeHandler.Status;
    public int TradesCompleted => tradeHandler.TradesCompleted;
    public long TotalGilReceived => tradeHandler.TotalGilReceived;

    public string LastTradeText => tradeHandler.TradesCompleted == 0
        ? "—"
        : $"{(tradeHandler.LastPartnerName.Length > 0 ? tradeHandler.LastPartnerName : "未知")} (+{tradeHandler.LastGilReceived:N0})";

    public string NextEmoteText
    {
        get
        {
            if (!IsRunning || !Config.EnableEmote) return "未启用";
            if (IsPaused) return "已暂停";
            var remain = Math.Max(0, nextEmoteAtMs - NowMs);
            return $"{remain / 1000f:F1}s";
        }
    }

    public string NextMessageText
    {
        get
        {
            if (Config.BegSendMode == MessageSendMode.Manual) return "手动发送";
            if (!IsRunning || !Config.EnableBegMessage) return "未启用";
            if (IsPaused) return "已暂停";
            var remain = Math.Max(0, nextMessageAtMs - NowMs);
            return $"{remain / 1000f:F1}s";
        }
    }

    private static long NowMs => Environment.TickCount64;

    public Plugin(
        IDalamudPluginInterface pluginInterface,
        ICommandManager commands,
        IFramework framework,
        IClientState clientState,
        ICondition condition,
        IGameGui gameGui,
        IObjectTable objectTable,
        IDataManager dataManager,
        IChatGui chatGui,
        IPluginLog log)
    {
        this.pluginInterface = pluginInterface;
        this.commands = commands;
        this.framework = framework;
        this.clientState = clientState;
        this.condition = condition;
        this.chatGui = chatGui;
        this.log = log;

        Config = pluginInterface.GetPluginConfig() as Configuration ?? new Configuration();
        Config.Sanitize();

        tradeHandler = new TradeHandler(gameGui, chatGui, objectTable, dataManager, log)
        {
            OnTradeCompleted = HandleTradeCompleted,
        };
        mainWindow = new MainWindow(this);

        if (!commands.AddHandler(Command, new CommandInfo(HandleCommand) { HelpMessage = Usage }))
            throw new InvalidOperationException("无法注册 /beggar。");

        framework.Update += OnFrameworkUpdate;
        pluginInterface.UiBuilder.Draw += mainWindow.Draw;
        pluginInterface.UiBuilder.OpenMainUi += OpenMainUi;
        pluginInterface.UiBuilder.OpenConfigUi += OpenConfigUi;
    }

    public void Dispose()
    {
        pluginInterface.UiBuilder.OpenConfigUi -= OpenConfigUi;
        pluginInterface.UiBuilder.OpenMainUi -= OpenMainUi;
        pluginInterface.UiBuilder.Draw -= mainWindow.Draw;
        framework.Update -= OnFrameworkUpdate;
        commands.RemoveHandler(Command);
        tradeHandler.Dispose();
    }

    public void SaveConfig()
    {
        Config.Sanitize();
        pluginInterface.SavePluginConfig(Config);
    }

    public void OnBegSendModeChanged()
    {
        if (Config.BegSendMode == MessageSendMode.Auto)
            nextMessageAtMs = NowMs + Config.BegIntervalSeconds * 1000L;
    }

    public void SetRunning(bool running)
    {
        if (IsRunning == running)
            return;

        IsRunning = running;
        var now = NowMs;
        if (running)
        {
            nextEmoteAtMs = now;
            nextMessageAtMs = Config.BegSendMode == MessageSendMode.Auto && Config.SendMessageOnStart
                ? now
                : now + Config.BegIntervalSeconds * 1000L;
            RunStatusText = "运行中";
            LastActionText = "已开始自动乞讨";
        }
        else
        {
            IsPaused = false;
            pendingThank = null;
            RunStatusText = "已停止";
            LastActionText = "已停止自动乞讨";
        }
    }

    public void TriggerEmoteOnce()
    {
        if (!clientState.IsLoggedIn)
        {
            LastActionText = "未登录游戏";
            return;
        }

        if (ChatSender.SendEmote(Config.EmoteCommand, Config.EmoteMotionOnly, out var sent))
            LastActionText = $"动作: {sent}";
        else
            LastActionText = "动作发送失败";
    }

    public void TriggerBegMessageOnce()
    {
        if (!clientState.IsLoggedIn)
        {
            LastActionText = "未登录游戏";
            return;
        }

        var messages = Config.GetBegMessages();
        if (messages.Count == 0)
        {
            LastActionText = "未配置乞讨消息";
            return;
        }

        var msg = PickBegMessage(messages);
        if (ChatSender.SendChannelMessage(Config.BegChannel, msg, out var sent))
            LastActionText = $"消息: {sent}";
        else
            LastActionText = "消息发送失败";
    }

    public void ResetStats()
    {
        tradeHandler.ResetStats();
        LastActionText = "已重置统计";
    }

    private void OpenMainUi() => mainWindow.Open(false);
    private void OpenConfigUi() => mainWindow.Open(true);

    private void HandleCommand(string command, string arguments)
    {
        switch (arguments.Trim().ToLowerInvariant())
        {
            case "":
                mainWindow.Toggle();
                break;
            case "start" or "on":
                SetRunning(true);
                chatGui.Print("[自动乞讨] 已开启。");
                break;
            case "stop" or "off":
                SetRunning(false);
                chatGui.Print("[自动乞讨] 已停止。");
                break;
            case "toggle":
                SetRunning(!IsRunning);
                chatGui.Print($"[自动乞讨] {(IsRunning ? "已开启" : "已停止")}。");
                break;
            case "send" or "msg":
                TriggerBegMessageOnce();
                break;
            case "config":
                mainWindow.Open(true);
                break;
            case "status":
                chatGui.Print($"[自动乞讨] {RunStatusText}｜交易 {TradesCompleted} 次｜获得 {TotalGilReceived:N0} 金币。");
                break;
            default:
                chatGui.Print("[自动乞讨] " + Usage);
                break;
        }
    }

    private void OnFrameworkUpdate(IFramework _)
    {
        if (!clientState.IsLoggedIn)
        {
            if (IsRunning)
            {
                IsPaused = true;
                RunStatusText = "未登录，等待中";
            }
            return;
        }

        var now = NowMs;
        tradeHandler.Update(now, IsRunning, Config);

        // 无论是否暂停，已完成的交易致谢在窗口关闭后按延迟发送
        if (pendingThank.HasValue && now >= pendingThank.Value.SendAtMs)
        {
            var thank = pendingThank.Value;
            pendingThank = null;
            SendThankYou(thank.PartnerName, thank.WhisperTarget, thank.GilReceived);
        }

        if (!IsRunning)
        {
            IsPaused = false;
            RunStatusText = "已停止";
            return;
        }

        var pauseReason = GetPauseReason();
        if (pauseReason != null)
        {
            IsPaused = true;
            RunStatusText = pauseReason;
            return;
        }

        IsPaused = false;
        RunStatusText = "运行中";

        if (Config.EnableEmote && now >= nextEmoteAtMs)
        {
            nextEmoteAtMs = now + Config.EmoteIntervalSeconds * 1000L;
            if (ChatSender.SendEmote(Config.EmoteCommand, Config.EmoteMotionOnly, out var sent))
                LastActionText = $"动作: {sent}";
        }

        if (Config.EnableBegMessage && Config.BegSendMode == MessageSendMode.Auto && now >= nextMessageAtMs)
        {
            nextMessageAtMs = now + Config.BegIntervalSeconds * 1000L;
            var messages = Config.GetBegMessages();
            if (messages.Count > 0)
            {
                var msg = PickBegMessage(messages);
                if (ChatSender.SendChannelMessage(Config.BegChannel, msg, out var sent))
                    LastActionText = $"消息: {sent}";
            }
        }
    }

    private void HandleTradeCompleted(string partnerName, string whisperTarget, long gilReceived)
    {
        LastActionText = $"交易完成: {(partnerName.Length > 0 ? partnerName : "未知")} (+{gilReceived:N0})";
        if (!IsRunning || !Config.EnableThankYou)
            return;

        pendingThank = (NowMs + (long)(Config.ThankDelaySeconds * 1000f), partnerName, whisperTarget, gilReceived);
    }

    private void SendThankYou(string partnerName, string whisperTarget, long gilReceived)
    {
        try
        {
            var text = Config.ThankMessage
                .Replace("{name}", partnerName.Length > 0 ? partnerName : "好心人", StringComparison.OrdinalIgnoreCase)
                .Replace("{gil}", gilReceived.ToString("N0"), StringComparison.OrdinalIgnoreCase);

            if (ChatSender.SendThankMessage(Config.ThankChannel, whisperTarget, text, out var sent))
                LastActionText = $"致谢: {sent}";
        }
        catch (Exception ex)
        {
            log.Warning(ex, "发送致谢消息失败");
        }
    }

    private string? GetPauseReason()
    {
        if (Config.PauseDuringTrade && (tradeHandler.IsTrading || condition[ConditionFlag.TradeOpen]))
            return "交易中，已暂停循环";

        if (!Config.PauseWhenBusy)
            return null;

        if (condition[ConditionFlag.InCombat])
            return "战斗中，已暂停";
        if (condition[ConditionFlag.OccupiedInCutSceneEvent] || condition[ConditionFlag.WatchingCutscene] ||
            condition[ConditionFlag.WatchingCutscene78])
            return "过场中，已暂停";
        if (condition[ConditionFlag.Unconscious])
            return "无法战斗，已暂停";
        if (condition[ConditionFlag.BoundByDuty] || condition[ConditionFlag.BoundByDuty56] ||
            condition[ConditionFlag.BoundByDuty95])
            return "副本中，已暂停";

        return null;
    }

    private string PickBegMessage(List<string> messages)
    {
        if (messages.Count == 1)
            return messages[0];

        if (Config.BegOrder == MessageOrder.Random)
            return messages[random.Next(messages.Count)];

        var index = sequentialIndex % messages.Count;
        sequentialIndex = (index + 1) % messages.Count;
        return messages[index];
    }
}
