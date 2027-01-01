using System.Numerics;
using Dalamud.Bindings.ImGui;

namespace AutoBeggar;

internal sealed class MainWindow(Plugin plugin)
{
    private static readonly Vector4 StartBg = new(0.14f, 0.45f, 0.27f, 1.00f);
    private static readonly Vector4 StartBgHover = new(0.17f, 0.54f, 0.33f, 1.00f);
    private static readonly Vector4 StopBg = new(0.62f, 0.18f, 0.18f, 1.00f);
    private static readonly Vector4 StopBgHover = new(0.73f, 0.22f, 0.22f, 1.00f);
    private static readonly Vector4 TextWhite = new(0.97f, 0.98f, 0.99f, 1.00f);
    private static readonly Vector4 OkColor = new(0.28f, 0.80f, 0.49f, 1.00f);
    private static readonly Vector4 WarnColor = new(0.96f, 0.72f, 0.24f, 1.00f);
    private static readonly Vector4 MutedColor = new(0.64f, 0.67f, 0.72f, 1.00f);

    public bool IsOpen;
    private bool requestConfigTab;

    public void Open(bool openSettings = false)
    {
        IsOpen = true;
        if (openSettings)
            requestConfigTab = true;
    }

    public void Toggle() => IsOpen = !IsOpen;

    public void Draw()
    {
        if (!IsOpen)
            return;

        ImGui.SetNextWindowSize(new Vector2(440, 360), ImGuiCond.FirstUseEver);
        ImGui.SetNextWindowSizeConstraints(new Vector2(360, 280), new Vector2(820, 720));

        if (!ImGui.Begin("自动乞讨###AutoBeggarMain", ref IsOpen, ImGuiWindowFlags.NoCollapse))
        {
            ImGui.End();
            return;
        }

        if (ImGui.BeginTabBar("AutoBeggarTabs"))
        {
            if (ImGui.BeginTabItem("运行"))
            {
                DrawRunTab();
                ImGui.EndTabItem();
            }

            if (ImGui.BeginTabItem("消息"))
            {
                DrawMessagesTab();
                ImGui.EndTabItem();
            }

            var settingsFlags = requestConfigTab ? ImGuiTabItemFlags.SetSelected : ImGuiTabItemFlags.None;
            requestConfigTab = false;
            if (ImGui.BeginTabItem("设置", settingsFlags))
            {
                DrawSettingsTab();
                ImGui.EndTabItem();
            }

            ImGui.EndTabBar();
        }

        ImGui.End();
    }

    private void DrawRunTab()
    {
        var cfg = plugin.Config;
        var running = plugin.IsRunning;

        // 主控按钮与状态行
        ImGui.PushStyleColor(ImGuiCol.Button, running ? StopBg : StartBg);
        ImGui.PushStyleColor(ImGuiCol.ButtonHovered, running ? StopBgHover : StartBgHover);
        ImGui.PushStyleColor(ImGuiCol.ButtonActive, running ? StopBg : StartBg);
        ImGui.PushStyleColor(ImGuiCol.Text, TextWhite);
        if (ImGui.Button(running ? "停止乞讨" : "开始乞讨", new Vector2(110, 28)))
            plugin.SetRunning(!running);
        ImGui.PopStyleColor(4);

        ImGui.SameLine();
        var statusColor = running ? (plugin.IsPaused ? WarnColor : OkColor) : MutedColor;
        ImGui.AlignTextToFramePadding();
        ImGui.TextColored(statusColor, plugin.RunStatusText);

        ImGui.Spacing();
        ImGui.Separator();
        ImGui.Spacing();

        // 模块快速开关
        var dirty = false;
        var enableEmote = cfg.EnableEmote;
        var enableMsg = cfg.EnableBegMessage;
        var enableTrade = cfg.EnableAutoTrade;
        var enableThank = cfg.EnableThankYou;

        if (ImGui.Checkbox("情感动作", ref enableEmote)) { cfg.EnableEmote = enableEmote; dirty = true; }
        ImGui.SameLine();
        var msgManual = cfg.BegSendMode == MessageSendMode.Manual;
        ImGui.BeginDisabled(msgManual);
        if (ImGui.Checkbox("乞讨消息", ref enableMsg)) { cfg.EnableBegMessage = enableMsg; dirty = true; }
        ImGui.EndDisabled();
        ImGui.SameLine();
        if (ImGui.Checkbox("自动交易", ref enableTrade)) { cfg.EnableAutoTrade = enableTrade; dirty = true; }
        ImGui.SameLine();
        if (ImGui.Checkbox("自动致谢", ref enableThank)) { cfg.EnableThankYou = enableThank; dirty = true; }
        if (dirty) plugin.SaveConfig();

        ImGui.Spacing();
        ImGui.Separator();
        ImGui.Spacing();

        // 状态与统计表
        if (ImGui.BeginTable("AutoBeggarStatus", 2, ImGuiTableFlags.SizingStretchProp))
        {
            ImGui.TableSetupColumn("项", ImGuiTableColumnFlags.WidthFixed, 108f);
            ImGui.TableSetupColumn("值", ImGuiTableColumnFlags.WidthStretch);

            Row("下次动作", plugin.NextEmoteText);
            Row("下次消息", plugin.NextMessageText);
            Row("交易状态", plugin.TradeStatusText);
            Row("完成交易", $"{plugin.TradesCompleted} 次");
            Row("累计获得金币", $"{plugin.TotalGilReceived:N0}");
            Row("最近交易", plugin.LastTradeText);
            Row("最近操作", plugin.LastActionText);

            ImGui.EndTable();
        }

        ImGui.Spacing();
        ImGui.Separator();
        ImGui.Spacing();

        if (ImGui.Button("测试动作", new Vector2(88, 26)))
            plugin.TriggerEmoteOnce();
        ImGui.SameLine();
        var msgBtnLabel = cfg.BegSendMode == MessageSendMode.Manual ? "发送消息" : "测试消息";
        if (ImGui.Button(msgBtnLabel, new Vector2(88, 26)))
            plugin.TriggerBegMessageOnce();
        ImGui.SameLine();
        if (ImGui.Button("重置统计", new Vector2(88, 26)))
            plugin.ResetStats();
    }

    private void DrawMessagesTab()
    {
        var cfg = plugin.Config;
        var dirty = false;

        ImGui.TextUnformatted("乞讨消息");
        ImGui.Spacing();

        var modeIndex = (int)cfg.BegSendMode;
        ImGui.SetNextItemWidth(120);
        if (ImGui.Combo("模式##BegSendMode", ref modeIndex, "自动定时\0手动点击\0"))
        {
            cfg.BegSendMode = (MessageSendMode)modeIndex;
            plugin.OnBegSendModeChanged();
            dirty = true;
        }

        ImGui.SameLine();
        ImGui.SetNextItemWidth(150);
        if (DrawChannelCombo("##BegChannel", cfg.BegChannel, ChatSender.BegChannels, out var newBegChannel))
        {
            cfg.BegChannel = newBegChannel;
            dirty = true;
        }

        var isManual = cfg.BegSendMode == MessageSendMode.Manual;
        ImGui.BeginDisabled(isManual);
        ImGui.SetNextItemWidth(110);
        var begInterval = cfg.BegIntervalSeconds;
        if (ImGui.InputInt("间隔(秒)##BegInterval", ref begInterval, 5, 15))
        {
            cfg.BegIntervalSeconds = Math.Clamp(begInterval, 10, 3600);
            dirty = true;
        }

        ImGui.SameLine();
        var sendOnStart = cfg.SendMessageOnStart;
        if (ImGui.Checkbox("启动时立即发送", ref sendOnStart))
        {
            cfg.SendMessageOnStart = sendOnStart;
            dirty = true;
        }
        ImGui.EndDisabled();

        var orderIndex = (int)cfg.BegOrder;
        ImGui.SetNextItemWidth(120);
        if (ImGui.Combo("顺序##BegOrder", ref orderIndex, "顺序轮询\0随机抽取\0"))
        {
            cfg.BegOrder = (MessageOrder)orderIndex;
            dirty = true;
        }

        ImGui.SameLine();
        if (ImGui.Button("发送消息", new Vector2(88, 26)))
            plugin.TriggerBegMessageOnce();

        var msgText = cfg.BegMessagesText;
        if (ImGui.InputTextMultiline("##BegMessages", ref msgText, 4096, new Vector2(-1, 96)))
        {
            cfg.BegMessagesText = msgText;
            dirty = true;
        }

        ImGui.Spacing();
        ImGui.Separator();
        ImGui.Spacing();

        ImGui.TextUnformatted("交易致谢（支持 {name}、{gil}）");
        ImGui.Spacing();

        ImGui.SetNextItemWidth(160);
        if (DrawChannelCombo("##ThankChannel", cfg.ThankChannel, ChatSender.ThankChannels, out var newThankChannel))
        {
            cfg.ThankChannel = newThankChannel;
            dirty = true;
        }

        ImGui.SameLine();
        ImGui.SetNextItemWidth(110);
        var thankDelay = cfg.ThankDelaySeconds;
        if (ImGui.InputFloat("延迟(秒)##ThankDelay", ref thankDelay, 0.5f, 1.0f, "%.1f"))
        {
            cfg.ThankDelaySeconds = Math.Clamp(thankDelay, 0.5f, 15.0f);
            dirty = true;
        }

        var thankMsg = cfg.ThankMessage;
        ImGui.SetNextItemWidth(-1);
        if (ImGui.InputText("##ThankMessage", ref thankMsg, 256))
        {
            cfg.ThankMessage = thankMsg;
            dirty = true;
        }

        if (dirty)
            plugin.SaveConfig();
    }

    private void DrawSettingsTab()
    {
        var cfg = plugin.Config;
        var dirty = false;

        ImGui.TextUnformatted("情感动作");
        ImGui.Spacing();

        ImGui.SetNextItemWidth(140);
        var emoteCmd = cfg.EmoteCommand;
        if (ImGui.InputText("动作指令", ref emoteCmd, 64))
        {
            cfg.EmoteCommand = emoteCmd;
            dirty = true;
        }

        ImGui.SameLine();
        ImGui.SetNextItemWidth(100);
        var emoteInterval = cfg.EmoteIntervalSeconds;
        if (ImGui.InputInt("间隔(秒)##EmoteInterval", ref emoteInterval, 1, 5))
        {
            cfg.EmoteIntervalSeconds = Math.Clamp(emoteInterval, 3, 300);
            dirty = true;
        }

        var motionOnly = cfg.EmoteMotionOnly;
        if (ImGui.Checkbox("仅播放动作 (motion)", ref motionOnly))
        {
            cfg.EmoteMotionOnly = motionOnly;
            dirty = true;
        }

        ImGui.Spacing();
        ImGui.Separator();
        ImGui.Spacing();

        ImGui.TextUnformatted("自动交易安全");
        ImGui.Spacing();

        ImGui.SetNextItemWidth(110);
        var confirmDelay = cfg.TradeConfirmDelaySeconds;
        if (ImGui.InputFloat("确认延迟(秒)", ref confirmDelay, 0.2f, 0.5f, "%.1f"))
        {
            cfg.TradeConfirmDelaySeconds = Math.Clamp(confirmDelay, 0.3f, 10.0f);
            dirty = true;
        }

        var onlyGifts = cfg.OnlyReceiveGifts;
        if (ImGui.Checkbox("仅接收赠礼（己方有物品/金币时不确认）", ref onlyGifts))
        {
            cfg.OnlyReceiveGifts = onlyGifts;
            dirty = true;
        }

        var reqOffer = cfg.RequireRemoteOffer;
        if (ImGui.Checkbox("仅在对方放入物品或金币时确认", ref reqOffer))
        {
            cfg.RequireRemoteOffer = reqOffer;
            dirty = true;
        }

        var autoYesno = cfg.AutoConfirmYesno;
        if (ImGui.Checkbox("自动点击完成交易确认框", ref autoYesno))
        {
            cfg.AutoConfirmYesno = autoYesno;
            dirty = true;
        }

        ImGui.Spacing();
        ImGui.Separator();
        ImGui.Spacing();

        ImGui.TextUnformatted("循环暂停");
        ImGui.Spacing();

        var pauseTrade = cfg.PauseDuringTrade;
        if (ImGui.Checkbox("交易中暂停动作与乞讨消息", ref pauseTrade))
        {
            cfg.PauseDuringTrade = pauseTrade;
            dirty = true;
        }

        var pauseBusy = cfg.PauseWhenBusy;
        if (ImGui.Checkbox("战斗 / 过场 / 死亡 / 副本中暂停", ref pauseBusy))
        {
            cfg.PauseWhenBusy = pauseBusy;
            dirty = true;
        }

        if (dirty)
            plugin.SaveConfig();
    }

    private static bool DrawChannelCombo(string id, string current, ChannelOption[] options, out string selected)
    {
        selected = current;
        var currentLabel = options[0].Label;
        foreach (var opt in options)
        {
            if (string.Equals(opt.Command, current, StringComparison.OrdinalIgnoreCase))
            {
                currentLabel = opt.Label;
                break;
            }
        }

        var changed = false;
        if (ImGui.BeginCombo(id, currentLabel))
        {
            foreach (var opt in options)
            {
                var isSelected = string.Equals(opt.Command, current, StringComparison.OrdinalIgnoreCase);
                if (ImGui.Selectable(opt.Label, isSelected))
                {
                    selected = opt.Command;
                    changed = true;
                }
                if (isSelected)
                    ImGui.SetItemDefaultFocus();
            }
            ImGui.EndCombo();
        }
        return changed;
    }

    private static void Row(string label, string value)
    {
        ImGui.TableNextRow();
        ImGui.TableNextColumn();
        ImGui.TextColored(MutedColor, label);
        ImGui.TableNextColumn();
        ImGui.TextUnformatted(value);
    }
}
