using Dalamud.Game.Chat;
using Dalamud.Game.ClientState.Objects.SubKinds;
using Dalamud.Game.Text;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Arrays;
using FFXIVClientStructs.FFXIV.Component.GUI;
using AddonSheetRow = Lumina.Excel.Sheets.Addon;

namespace AutoBeggar;

internal sealed unsafe class TradeHandler : IDisposable
{
    private const string TradeAddonName = "Trade";
    private const string SelectYesnoAddonName = "SelectYesno";
    private const uint PartnerNameNodeId = 17;
    private const uint CompleteTradeAddonRowId = 102223;
    private const int TradeConfirmCallback = 0; // 1 = Cancel，绝不调用
    private const int YesCallback = 0;
    private const int MaxAttemptsPerPhase = 3;
    private const long RetryCooldownMs = 1000;
    private const long PostCloseGraceMs = 350;

    private enum ConfirmStep
    {
        None,
        LockTrade,
        ConfirmYesno,
    }

    private sealed class TradeSession
    {
        public string PartnerName { get; set; } = string.Empty;
        public string PartnerHomeWorld { get; set; } = string.Empty;
        public long PreGil { get; set; }
        public long RemoteLockedAtMs { get; set; }
        public bool BothLocked { get; set; }
        public bool SawCompleteMessage { get; set; }
        public bool HadRemoteItems { get; set; }
        public long ExpectedRemoteGil { get; set; }
        public bool ItemSnapshotTaken { get; set; }
        public Dictionary<(uint ItemId, bool IsHq), int> RemoteItemCountsBefore { get; } = [];
    }

    private readonly IGameGui gameGui;
    private readonly IChatGui chatGui;
    private readonly IObjectTable objectTable;
    private readonly IPluginLog log;
    private readonly string[] completePromptPatterns;

    private TradeSession? session;
    private TradeSession? pendingFinish;
    private long pendingFinishAtMs;

    private ConfirmStep lastStep = ConfirmStep.None;
    private int stepAttempts;
    private long lastActionMs;

    public bool IsTrading { get; private set; }
    public string Status { get; private set; } = "空闲";
    public string CurrentPartner { get; private set; } = string.Empty;
    public int TradesCompleted { get; private set; }
    public long TotalGilReceived { get; private set; }
    public string LastPartnerName { get; private set; } = string.Empty;
    public long LastGilReceived { get; private set; }

    public Action<string, string, long>? OnTradeCompleted { get; set; }

    public TradeHandler(IGameGui gameGui, IChatGui chatGui, IObjectTable objectTable, IDataManager dataManager, IPluginLog log)
    {
        this.gameGui = gameGui;
        this.chatGui = chatGui;
        this.objectTable = objectTable;
        this.log = log;
        completePromptPatterns = BuildCompletePromptPatterns(dataManager);
        chatGui.ChatMessage += OnChatMessage;
    }

    public void Dispose()
    {
        chatGui.ChatMessage -= OnChatMessage;
    }

    public void ResetStats()
    {
        TradesCompleted = 0;
        TotalGilReceived = 0;
        LastPartnerName = string.Empty;
        LastGilReceived = 0;
    }

    public void Update(long nowMs, bool running, Configuration config)
    {
        try
        {
            if (pendingFinish != null && nowMs >= pendingFinishAtMs)
            {
                EvaluateFinishedSession(pendingFinish);
                pendingFinish = null;
            }

            var im = InventoryManager.Instance();
            if (im == null)
            {
                SetIdle();
                return;
            }

            var local = im->TradeLocalState;
            var remote = im->TradeRemoteState;
            var tradingNow = local is not (0 or TradeState.NotTrading) ||
                             remote is not (0 or TradeState.NotTrading);

            if (!tradingNow)
            {
                if (session != null)
                {
                    pendingFinish = session;
                    pendingFinishAtMs = nowMs + PostCloseGraceMs;
                    session = null;
                }
                SetIdle();
                return;
            }

            // 新交易开始，若上一笔仍在等待窗口期则先结算
            if (pendingFinish != null)
            {
                EvaluateFinishedSession(pendingFinish);
                pendingFinish = null;
            }

            IsTrading = true;
            if (session == null)
            {
                var (partnerName, partnerWorld) = ReadPartnerIdentity(im);
                session = new TradeSession
                {
                    PreGil = im->GetGil(),
                    PartnerName = partnerName,
                    PartnerHomeWorld = partnerWorld,
                };
                ResetActionBudget();
            }
            else if (session.PartnerName.Length == 0 || session.PartnerHomeWorld.Length == 0)
            {
                var (partnerName, partnerWorld) = ReadPartnerIdentity(im);
                if (session.PartnerName.Length == 0 && partnerName.Length > 0)
                    session.PartnerName = partnerName;
                if (session.PartnerHomeWorld.Length == 0 && partnerWorld.Length > 0)
                    session.PartnerHomeWorld = partnerWorld;
            }

            CurrentPartner = session.PartnerName;

            var (sendGil, receiveGil) = ReadTradeGil(im);
            var selfItemCount = CountOfferItems(im->TradeItemsLocal);
            var remoteItemCount = CountOfferItems(im->TradeItemsRemote);
            var selfHasOffer = selfItemCount > 0 || sendGil > 0;
            var remoteHasOffer = remoteItemCount > 0 || receiveGil > 0;

            if (receiveGil > session.ExpectedRemoteGil)
                session.ExpectedRemoteGil = receiveGil;
            if (remoteItemCount > 0)
                session.HadRemoteItems = true;

            var localLocked = IsLockedOrLater(local);
            var remoteLocked = IsLockedOrLater(remote);
            if (localLocked && remoteLocked)
                session.BothLocked = true;

            if (remoteLocked)
            {
                if (session.RemoteLockedAtMs == 0)
                    session.RemoteLockedAtMs = nowMs;

                if (!session.ItemSnapshotTaken && remoteItemCount > 0)
                {
                    SnapshotRemoteItems(im, session.RemoteItemCountsBefore);
                    session.ItemSnapshotTaken = true;
                }
            }
            else
            {
                session.RemoteLockedAtMs = 0;
                session.ItemSnapshotTaken = false;
                session.RemoteItemCountsBefore.Clear();
                if (lastStep == ConfirmStep.LockTrade)
                    ResetActionBudget();
            }

            if (!running || !config.EnableAutoTrade)
            {
                Status = FormatTradingStatus("手动处理", CurrentPartner);
                return;
            }

            // 交易确认框优先检测（双方均已锁定且提示为交易确认）
            var yesnoAddon = GetVisibleReadyAddon(SelectYesnoAddonName);
            if (config.AutoConfirmYesno && yesnoAddon != null && localLocked && remoteLocked)
            {
                if (config.OnlyReceiveGifts && selfHasOffer)
                {
                    Status = FormatTradingStatus("己方有物品/金币，已暂停确认", CurrentPartner);
                    return;
                }

                if (IsCompleteTradePrompt((AddonSelectYesno*)yesnoAddon))
                {
                    TryFireStep(nowMs, ConfirmStep.ConfirmYesno, yesnoAddon, YesCallback, "已自动确认完成交易");
                    return;
                }
            }

            if (local == TradeState.TradeRequestPending)
            {
                Status = FormatTradingStatus("等待交易请求", CurrentPartner);
                return;
            }

            if (local == TradeState.SelectingTradeGoods)
            {
                if (!remoteLocked)
                {
                    Status = FormatTradingStatus("等待对方锁定交易", CurrentPartner);
                    return;
                }

                if (config.OnlyReceiveGifts && selfHasOffer)
                {
                    Status = FormatTradingStatus("己方有物品/金币，已暂停", CurrentPartner);
                    return;
                }

                if (config.RequireRemoteOffer && !remoteHasOffer)
                {
                    Status = FormatTradingStatus("对方未放入物品或金币，等待中", CurrentPartner);
                    return;
                }

                var delayMs = (long)(config.TradeConfirmDelaySeconds * 1000f);
                var elapsed = nowMs - session.RemoteLockedAtMs;
                if (elapsed < delayMs)
                {
                    var remain = (delayMs - elapsed) / 1000f;
                    Status = FormatTradingStatus($"将在 {remain:F1}s 后自动确认", CurrentPartner);
                    return;
                }

                var tradeAddon = GetVisibleReadyAddon(TradeAddonName);
                if (tradeAddon == null)
                {
                    Status = FormatTradingStatus("等待交易窗口就绪", CurrentPartner);
                    return;
                }

                TryFireStep(nowMs, ConfirmStep.LockTrade, tradeAddon, TradeConfirmCallback, "已点击交易锁定");
                return;
            }

            Status = local switch
            {
                TradeState.LockedIn => FormatTradingStatus("已锁定，等待对方", CurrentPartner),
                TradeState.WaitingForConfirmation => FormatTradingStatus("等待完成确认", CurrentPartner),
                TradeState.Confirmed => FormatTradingStatus("已完成己方确认", CurrentPartner),
                _ => FormatTradingStatus("交易中", CurrentPartner),
            };
        }
        catch (Exception ex)
        {
            log.Warning(ex, "处理交易状态时出错");
        }
    }

    private void OnChatMessage(IHandleableChatMessage chatMessage)
    {
        if (session == null && pendingFinish == null)
            return;

        if (chatMessage.LogKind is not (XivChatType.SystemMessage or XivChatType.Notice or XivChatType.Echo))
            return;

        var text = chatMessage.Message.TextValue;
        if (string.IsNullOrEmpty(text))
            return;

        if (text.Contains("交易完成", StringComparison.Ordinal) ||
            text.Contains("已完成交易", StringComparison.Ordinal) ||
            text.Contains("Trade complete", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("取引が成立", StringComparison.Ordinal))
        {
            if (session != null)
                session.SawCompleteMessage = true;
            if (pendingFinish != null)
                pendingFinish.SawCompleteMessage = true;
        }
    }

    private void EvaluateFinishedSession(TradeSession finished)
    {
        try
        {
            var im = InventoryManager.Instance();
            long gilDelta = 0;
            bool itemsIncreased = false;

            if (im != null)
            {
                gilDelta = im->GetGil() - finished.PreGil;
                if (gilDelta < 0)
                    gilDelta = 0;

                foreach (var (key, beforeCount) in finished.RemoteItemCountsBefore)
                {
                    var afterCount = im->GetInventoryItemCount(key.ItemId, key.IsHq, false, false, 0);
                    if (afterCount > beforeCount)
                    {
                        itemsIncreased = true;
                        break;
                    }
                }
            }

            var completed = finished.SawCompleteMessage ||
                            (finished.BothLocked && (gilDelta > 0 || itemsIncreased));

            if (!completed)
            {
                log.Debug("交易已关闭但未检测到完成信号，跳过致谢。Partner={Partner}", finished.PartnerName);
                return;
            }

            TradesCompleted++;
            TotalGilReceived += gilDelta;
            LastPartnerName = finished.PartnerName;
            LastGilReceived = gilDelta;
            var whisperTarget = finished.PartnerName.Length > 0 && finished.PartnerHomeWorld.Length > 0
                ? $"{finished.PartnerName}@{finished.PartnerHomeWorld}"
                : string.Empty;
            OnTradeCompleted?.Invoke(finished.PartnerName, whisperTarget, gilDelta);
        }
        catch (Exception ex)
        {
            log.Warning(ex, "结算交易结果时出错");
        }
    }

    private void TryFireStep(long nowMs, ConfirmStep step, AtkUnitBase* addon, int callbackValue, string okText)
    {
        if (step != lastStep)
        {
            lastStep = step;
            stepAttempts = 0;
        }

        if (stepAttempts >= MaxAttemptsPerPhase)
        {
            Status = FormatTradingStatus("自动点击未生效，请手动确认", CurrentPartner);
            return;
        }

        if (nowMs - lastActionMs < RetryCooldownMs)
            return;

        lastActionMs = nowMs;
        stepAttempts++;
        addon->FireCallbackInt(callbackValue);
        Status = FormatTradingStatus(okText, CurrentPartner);
        log.Information("AutoBeggar 交易操作: {Step} (attempt {Attempt}) partner={Partner}", step, stepAttempts, CurrentPartner);
    }

    private void SetIdle()
    {
        IsTrading = false;
        CurrentPartner = string.Empty;
        Status = "空闲";
        ResetActionBudget();
    }

    private void ResetActionBudget()
    {
        lastStep = ConfirmStep.None;
        stepAttempts = 0;
        lastActionMs = 0;
    }

    private static bool IsLockedOrLater(TradeState state) =>
        state is TradeState.LockedIn or TradeState.WaitingForConfirmation or TradeState.Confirmed;

    private static string FormatTradingStatus(string text, string partner) =>
        partner.Length > 0 ? $"{text}（{partner}）" : text;

    private AtkUnitBase* GetVisibleReadyAddon(string name)
    {
        var ptr = gameGui.GetAddonByName(name);
        if (ptr.IsNull || !ptr.IsVisible)
            return null;

        var addon = (AtkUnitBase*)ptr.Address;
        return addon->IsFullyLoaded() ? addon : null;
    }

    private (string Name, string HomeWorld) ReadPartnerIdentity(InventoryManager* im)
    {
        var name = string.Empty;
        var world = string.Empty;

        // 优先通过 TradePartnerEntityId 从对象表解析角色名与原始服务器
        var partnerEntityId = im->TradePartnerEntityId;
        if (partnerEntityId is not (0 or 0xE0000000))
        {
            if (objectTable.SearchByEntityId(partnerEntityId) is IPlayerCharacter pc)
            {
                name = pc.Name.TextValue.Trim();
                world = pc.HomeWorld.ValueNullable?.Name.ExtractText().Trim() ?? string.Empty;
            }
        }

        if (name.Length == 0)
        {
            var rawName = im->TradePartnerNameString;
            if (!string.IsNullOrWhiteSpace(rawName))
                name = rawName.Trim();
        }

        if (name.Length == 0)
        {
            var tradeAddon = GetVisibleReadyAddon(TradeAddonName);
            if (tradeAddon != null)
            {
                var textNode = tradeAddon->GetTextNodeById(PartnerNameNodeId);
                if (textNode != null)
                {
                    var nodeText = textNode->NodeText.ToString();
                    if (!string.IsNullOrWhiteSpace(nodeText))
                        name = nodeText.Trim();
                }
            }
        }

        // 兼容已带 @World 的名称
        var atIdx = name.IndexOf('@');
        if (atIdx > 0)
        {
            if (world.Length == 0)
                world = name[(atIdx + 1)..].Trim();
            name = name[..atIdx].Trim();
        }

        // 兜底：若仍缺少服务器名，按角色名在对象表中查找
        if (name.Length > 0 && world.Length == 0)
        {
            foreach (var obj in objectTable)
            {
                if (obj is IPlayerCharacter pc && string.Equals(pc.Name.TextValue.Trim(), name, StringComparison.Ordinal))
                {
                    world = pc.HomeWorld.ValueNullable?.Name.ExtractText().Trim() ?? string.Empty;
                    if (world.Length > 0)
                        break;
                }
            }
        }

        return (name, world);
    }

    private static (long SendGil, long ReceiveGil) ReadTradeGil(InventoryManager* im)
    {
        long sendGil = 0;
        long receiveGil = 0;

        var arr = TradeNumberArray.Instance();
        if (arr != null)
        {
            sendGil = arr->SendGilCount;
            receiveGil = arr->ReceiveGilCount;
        }

        if (sendGil == 0 && im->TradeItemsLocal.Length > 5)
            sendGil = im->TradeItemsLocal[5].Quantity;
        if (receiveGil == 0 && im->TradeItemsRemote.Length > 5)
            receiveGil = im->TradeItemsRemote[5].Quantity;

        return (sendGil, receiveGil);
    }

    private static int CountOfferItems(Span<InventoryItem> slots)
    {
        var count = 0;
        var limit = Math.Min(5, slots.Length);
        for (var i = 0; i < limit; i++)
        {
            if (slots[i].ItemId != 0 && slots[i].Quantity > 0)
                count++;
        }
        return count;
    }

    private static void SnapshotRemoteItems(InventoryManager* im, Dictionary<(uint ItemId, bool IsHq), int> counts)
    {
        counts.Clear();
        var slots = im->TradeItemsRemote;
        var limit = Math.Min(5, slots.Length);
        for (var i = 0; i < limit; i++)
        {
            if (slots[i].ItemId == 0 || slots[i].Quantity == 0)
                continue;

            var key = (slots[i].ItemId, slots[i].Flags.HasFlag(InventoryItem.ItemFlags.HighQuality));
            if (!counts.ContainsKey(key))
                counts[key] = im->GetInventoryItemCount(key.Item1, key.Item2, false, false, 0);
        }
    }

    private bool IsCompleteTradePrompt(AddonSelectYesno* yesno)
    {
        if (yesno == null || yesno->PromptText == null)
            return false;

        var prompt = NormalizeText(yesno->PromptText->NodeText.ToString());
        if (prompt.Length == 0)
            return false;

        foreach (var pattern in completePromptPatterns)
        {
            if (prompt.Contains(pattern, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    private static string[] BuildCompletePromptPatterns(IDataManager dataManager)
    {
        var list = new List<string>();
        var row = dataManager.GetExcelSheet<AddonSheetRow>()?.GetRowOrDefault(CompleteTradeAddonRowId);
        var localized = NormalizeText(row?.Text.ExtractText() ?? string.Empty);
        if (localized.Length > 0)
            list.Add(localized);

        list.Add("完成交易");
        list.Add("Complete trade");
        list.Add("取引を完了");
        return list.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private static string NormalizeText(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return string.Empty;

        return text.Replace("\r", string.Empty)
            .Replace("\n", string.Empty)
            .Trim();
    }
}
