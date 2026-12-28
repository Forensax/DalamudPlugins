using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Game.ClientState.Objects.Enums;

namespace NpcNavigator;

internal sealed class MainWindow(Plugin plugin)
{
    private static readonly Vector4 TargetBg = new(0.86f, 0.93f, 1.00f, 1.00f);
    private static readonly Vector4 TargetBgHover = new(0.76f, 0.87f, 0.99f, 1.00f);
    private static readonly Vector4 TargetText = new(0.10f, 0.37f, 0.71f, 1.00f);

    private static readonly Vector4 NavBg = new(0.86f, 0.96f, 0.90f, 1.00f);
    private static readonly Vector4 NavBgHover = new(0.75f, 0.92f, 0.82f, 1.00f);
    private static readonly Vector4 NavText = new(0.12f, 0.48f, 0.26f, 1.00f);

    private static readonly Vector4 StopBg = new(0.99f, 0.88f, 0.88f, 1.00f);
    private static readonly Vector4 StopBgHover = new(0.97f, 0.78f, 0.78f, 1.00f);
    private static readonly Vector4 StopText = new(0.70f, 0.14f, 0.10f, 1.00f);

    private static readonly Vector4 DisabledBg = new(0.50f, 0.50f, 0.50f, 0.16f);
    private static readonly Vector4 DisabledText = new(0.62f, 0.62f, 0.62f, 0.85f);

    private static readonly Vector4 OkColor = new(0.24f, 0.75f, 0.46f, 1.00f);
    private static readonly Vector4 WarnColor = new(0.92f, 0.66f, 0.22f, 1.00f);
    private static readonly Vector4 ErrColor = new(0.88f, 0.34f, 0.32f, 1.00f);
    private static readonly Vector4 InfoColor = new(0.62f, 0.78f, 0.94f, 1.00f);
    private static readonly Vector4 MutedColor = new(0.64f, 0.66f, 0.70f, 1.00f);

    private static readonly string[] NavModeLabels = ["混合", "仅地面", "仅飞行"];

    public bool IsOpen;
    private bool wasOpen;
    private bool requestSettingsTab;
    private string searchText = string.Empty;
    private List<NpcEntry> cachedNearby = [];
    private List<NpcEntry> cachedMap = [];
    private long nextRefreshTick;
    private string lastFilter = string.Empty;

    public void Open(bool openSettings = false)
    {
        if (!IsOpen)
            ClearSearch();
        IsOpen = true;
        if (openSettings)
            requestSettingsTab = true;
        ForceRefresh();
    }

    public void Toggle()
    {
        IsOpen = !IsOpen;
        if (IsOpen)
        {
            ClearSearch();
            ForceRefresh();
        }
    }

    private void ClearSearch()
    {
        searchText = string.Empty;
        lastFilter = string.Empty;
    }

    public void ForceRefresh()
    {
        nextRefreshTick = 0;
    }

    public void Draw()
    {
        if (!IsOpen)
        {
            wasOpen = false;
            return;
        }

        if (!wasOpen)
        {
            wasOpen = true;
            ClearSearch();
            ForceRefresh();
        }

        ImGui.SetNextWindowSize(new Vector2(580, 440), ImGuiCond.FirstUseEver);
        ImGui.SetNextWindowSizeConstraints(new Vector2(400, 260), new Vector2(1200, 1200));

        if (!ImGui.Begin("NPC 导航###NpcNavigatorMain", ref IsOpen, ImGuiWindowFlags.NoCollapse))
        {
            ImGui.End();
            return;
        }

        DrawStatusBar();
        ImGui.Spacing();

        if (ImGui.BeginTabBar("NpcNavTabs"))
        {
            if (ImGui.BeginTabItem("附近 NPC"))
            {
                DrawSearchBar("nearby");
                RefreshIfNeeded(isMapTab: false);
                DrawNpcTable("NearbyNpcTable", cachedNearby, showCoord: false);
                ImGui.EndTabItem();
            }

            if (ImGui.BeginTabItem("本地图"))
            {
                DrawSearchBar("map");
                RefreshIfNeeded(isMapTab: true);
                DrawNpcTable("MapNpcTable", cachedMap, showCoord: true);
                ImGui.EndTabItem();
            }

            var settingsFlags = requestSettingsTab ? ImGuiTabItemFlags.SetSelected : ImGuiTabItemFlags.None;
            requestSettingsTab = false;
            if (ImGui.BeginTabItem("设置", settingsFlags))
            {
                DrawSettings();
                ImGui.EndTabItem();
            }

            ImGui.EndTabBar();
        }

        ImGui.End();
    }

    private void DrawStatusBar()
    {
        var navStatus = plugin.LastNavexStatus;
        var activeName = plugin.ActiveTargetName;
        var activeStateText = plugin.ActiveStatusText;

        if (!string.IsNullOrEmpty(activeName))
        {
            var stopBtnWidth = 64f;
            var rightX = ImGui.GetCursorPosX() + ImGui.GetContentRegionAvail().X - stopBtnWidth;
            ImGui.AlignTextToFramePadding();
            ImGui.TextColored(OkColor, activeStateText);
            if (rightX > ImGui.GetItemRectMax().X - ImGui.GetWindowPos().X + 8f)
                ImGui.SameLine(rightX);
            else
                ImGui.SameLine();
            if (DrawPillButton("停止##ActiveStop", StopBg, StopBgHover, StopText, true, stopBtnWidth))
                plugin.StopNavigation("已停止导航。");
            return;
        }

        if (!navStatus.Available)
        {
            ImGui.TextColored(ErrColor, "Navex 未就绪");
            return;
        }

        if (navStatus.IsBuilding && !navStatus.GroundReady)
        {
            ImGui.TextColored(WarnColor, $"Navex 构建中 ({navStatus.GroundProgress * 100f:F0}%)");
            return;
        }

        if (navStatus.IsReady || navStatus.GroundReady)
        {
            ImGui.TextColored(OkColor, navStatus.FlightReady ? "Navex 已就绪（地面/飞行）" : "Navex 已就绪（地面）");
            return;
        }

        ImGui.TextColored(MutedColor, "等待当前地图导航数据");
    }

    private void DrawSearchBar(string id)
    {
        var avail = ImGui.GetContentRegionAvail().X;
        var hasText = searchText.Length > 0;
        var clearWidth = hasText ? 30f : 0f;
        var spacing = hasText ? ImGui.GetStyle().ItemSpacing.X : 0f;

        ImGui.PushStyleVar(ImGuiStyleVar.FrameRounding, 10f);
        ImGui.PushStyleVar(ImGuiStyleVar.FramePadding, new Vector2(10f, 6f));
        ImGui.SetNextItemWidth(avail - clearWidth - spacing);
        ImGui.InputTextWithHint($"##Search_{id}", "搜索名称/称号/全拼/缩写", ref searchText, 128);
        ImGui.PopStyleVar(2);

        if (hasText)
        {
            ImGui.SameLine();
            ImGui.PushStyleVar(ImGuiStyleVar.FrameRounding, 10f);
            ImGui.PushStyleVar(ImGuiStyleVar.FramePadding, new Vector2(0f, 6f));
            if (ImGui.Button($"×##Clear_{id}", new Vector2(clearWidth, 0f)))
            {
                ClearSearch();
                ForceRefresh();
            }
            ImGui.PopStyleVar(2);
        }

        ImGui.Spacing();
    }

    private void RefreshIfNeeded(bool isMapTab)
    {
        var now = Environment.TickCount64;
        if (now < nextRefreshTick && string.Equals(lastFilter, searchText, StringComparison.Ordinal))
            return;

        nextRefreshTick = now + 250;
        lastFilter = searchText;

        if (isMapTab)
            cachedMap = plugin.QueryMapNpcs(searchText);
        else
            cachedNearby = plugin.QueryNearbyNpcs(searchText);
    }

    private void DrawNpcTable(string tableId, List<NpcEntry> items, bool showCoord)
    {
        var flags = ImGuiTableFlags.BordersInnerH |
                    ImGuiTableFlags.ScrollY |
                    ImGuiTableFlags.RowBg |
                    ImGuiTableFlags.SizingStretchProp;

        var colCount = showCoord ? 4 : 3;
        var tableHeight = MathF.Max(ImGui.GetContentRegionAvail().Y, 80f);

        ImGui.PushStyleVar(ImGuiStyleVar.CellPadding, new Vector2(8f, 6f));
        if (!ImGui.BeginTable(tableId, colCount, flags, new Vector2(0f, tableHeight)))
        {
            ImGui.PopStyleVar();
            return;
        }

        ImGui.TableSetupScrollFreeze(0, 1);
        ImGui.TableSetupColumn("名称", ImGuiTableColumnFlags.WidthStretch, 1f);
        if (showCoord)
            ImGui.TableSetupColumn("坐标", ImGuiTableColumnFlags.WidthFixed, 92f);
        ImGui.TableSetupColumn("距离", ImGuiTableColumnFlags.WidthFixed, 68f);
        ImGui.TableSetupColumn("操作", ImGuiTableColumnFlags.WidthFixed, 118f);
        ImGui.TableHeadersRow();

        if (items.Count == 0)
        {
            ImGui.TableNextRow();
            ImGui.TableNextColumn();
            ImGui.TextColored(MutedColor, "无匹配 NPC");
            ImGui.EndTable();
            ImGui.PopStyleVar();
            return;
        }

        var activeKey = plugin.ActiveTargetKey;
        var canNavigate = plugin.LastNavexStatus.Available;

        for (var i = 0; i < items.Count; i++)
        {
            var entry = items[i];
            var isCurrent = activeKey == entry.RowKey;

            ImGui.TableNextRow();
            ImGui.PushID(i);

            // 名称
            ImGui.TableNextColumn();
            ImGui.AlignTextToFramePadding();
            ImGui.TextUnformatted(entry.Name);
            var hovered = ImGui.IsItemHovered();
            if (plugin.Config.ShowInfoInList)
            {
                if (entry.Kind == ObjectKind.EventObj)
                {
                    ImGui.SameLine(0f, 6f);
                    ImGui.TextColored(WarnColor, "[互动]");
                    hovered |= ImGui.IsItemHovered();
                }
                else if (entry.Kind == ObjectKind.BattleNpc)
                {
                    ImGui.SameLine(0f, 6f);
                    ImGui.TextColored(MutedColor, "[战斗]");
                    hovered |= ImGui.IsItemHovered();
                }

                if (!string.IsNullOrWhiteSpace(entry.Title))
                {
                    ImGui.SameLine(0f, 6f);
                    ImGui.TextColored(InfoColor, FormatTitle(entry.Title));
                    hovered |= ImGui.IsItemHovered();
                }
            }
            if (hovered)
            {
                ImGui.BeginTooltip();
                ImGui.TextUnformatted(entry.Name);
                var typeLabel = entry.Kind switch
                {
                    ObjectKind.EventObj => "类型: 互动点",
                    ObjectKind.BattleNpc => "类型: 战斗 NPC",
                    _ => "类型: NPC",
                };
                ImGui.TextColored(entry.Kind == ObjectKind.EventObj ? WarnColor : MutedColor, typeLabel);
                if (!string.IsNullOrWhiteSpace(entry.Title))
                    ImGui.TextColored(InfoColor, $"称号: {FormatTitle(entry.Title)}");
                if (entry.MapCoord is { } mc)
                    ImGui.TextColored(MutedColor, $"坐标: ({mc.X:F1}, {mc.Y:F1})");
                ImGui.TextColored(MutedColor, $"位置: {entry.Position.X:F1}, {entry.Position.Y:F1}, {entry.Position.Z:F1}");
                ImGui.TextColored(entry.IsLoaded ? OkColor : WarnColor, entry.IsLoaded ? "状态: 已加载" : "状态: 未加载（远距离或当前阶段未出现）");
                if (entry.BaseId != 0)
                    ImGui.TextColored(MutedColor, $"ID: {entry.BaseId}");
                ImGui.EndTooltip();
            }

            // 坐标（本地图标签页）
            if (showCoord)
            {
                ImGui.TableNextColumn();
                ImGui.AlignTextToFramePadding();
                if (entry.MapCoord is { } coord)
                    ImGui.TextColored(MutedColor, $"{coord.X:F1}, {coord.Y:F1}");
                else
                    ImGui.TextColored(MutedColor, "-");
            }

            // 距离
            ImGui.TableNextColumn();
            ImGui.AlignTextToFramePadding();
            if (showCoord && !entry.IsLoaded)
                ImGui.TextColored(MutedColor, $"{entry.Distance:F1}m");
            else
                ImGui.TextUnformatted($"{entry.Distance:F1}m");

            // 操作
            ImGui.TableNextColumn();
            if (DrawPillButton("选中", TargetBg, TargetBgHover, TargetText, entry.IsLoaded && entry.IsTargetable, 52f))
                plugin.SelectNpc(entry);

            ImGui.SameLine(0f, 6f);
            if (isCurrent)
            {
                if (DrawPillButton("停止", StopBg, StopBgHover, StopText, true, 52f))
                    plugin.StopNavigation("已停止导航。");
            }
            else
            {
                if (DrawPillButton("寻路", NavBg, NavBgHover, NavText, canNavigate, 52f))
                    plugin.NavigateTo(entry);
            }

            ImGui.PopID();
        }

        ImGui.EndTable();
        ImGui.PopStyleVar();
    }

    private void DrawSettings()
    {
        var config = plugin.Config;
        var changed = false;

        ImGui.Spacing();

        var mode = Math.Clamp(config.NavigationMode, 0, NavModeLabels.Length - 1);
        ImGui.SetNextItemWidth(160f);
        if (ImGui.Combo("寻路模式", ref mode, NavModeLabels, NavModeLabels.Length))
        {
            config.NavigationMode = mode;
            changed = true;
        }

        var stopDist = config.StopDistance;
        ImGui.SetNextItemWidth(160f);
        if (ImGui.SliderFloat("停止距离 (m)", ref stopDist, 1.0f, 10.0f, "%.1f"))
        {
            config.StopDistance = Math.Clamp(MathF.Round(stopDist * 2f) / 2f, 1.0f, 10.0f);
            changed = true;
        }

        ImGui.Spacing();
        ImGui.Separator();
        ImGui.Spacing();

        var onlyTargetable = config.OnlyTargetable;
        if (ImGui.Checkbox("仅显示可选中 NPC", ref onlyTargetable))
        {
            config.OnlyTargetable = onlyTargetable;
            changed = true;
        }

        var hideUnloadedNearby = config.HideUnloadedNearby;
        if (ImGui.Checkbox("隐藏附近未加载的 NPC（55m 内）", ref hideUnloadedNearby))
        {
            config.HideUnloadedNearby = hideUnloadedNearby;
            changed = true;
        }

        var includeEventObj = config.IncludeEventObj;
        if (ImGui.Checkbox("显示互动点（如石像、指定地点等）", ref includeEventObj))
        {
            config.IncludeEventObj = includeEventObj;
            changed = true;
        }

        var includeBattle = config.IncludeBattleNpc;
        if (ImGui.Checkbox("附近列表包含战斗 NPC", ref includeBattle))
        {
            config.IncludeBattleNpc = includeBattle;
            changed = true;
        }

        var showInfoInList = config.ShowInfoInList;
        if (ImGui.Checkbox("列表显示 NPC 称号与类型", ref showInfoInList))
        {
            config.ShowInfoInList = showInfoInList;
            changed = true;
        }

        var dedup = config.DeduplicateByName;
        if (ImGui.Checkbox("合并同名 NPC（保留最近）", ref dedup))
        {
            config.DeduplicateByName = dedup;
            changed = true;
        }

        ImGui.Spacing();
        ImGui.Separator();
        ImGui.Spacing();

        var autoTarget = config.AutoTargetOnArrival;
        if (ImGui.Checkbox("到达后自动选中目标", ref autoTarget))
        {
            config.AutoTargetOnArrival = autoTarget;
            changed = true;
        }

        var printStatus = config.PrintChatStatus;
        if (ImGui.Checkbox("在聊天框显示导航状态", ref printStatus))
        {
            config.PrintChatStatus = printStatus;
            changed = true;
        }

        if (changed)
        {
            plugin.SaveConfig();
            ForceRefresh();
        }
    }

    private static string FormatTitle(string raw)
    {
        var t = raw.Trim();
        if (t.Length == 0)
            return string.Empty;

        if ((t.StartsWith('<') && t.EndsWith('>')) ||
            (t.StartsWith('«') && t.EndsWith('»')) ||
            (t.StartsWith('《') && t.EndsWith('》')))
            return t;

        return $"<{t}>";
    }

    private static bool DrawPillButton(
        string label,
        Vector4 bg,
        Vector4 bgHover,
        Vector4 textColor,
        bool enabled,
        float width)
    {
        ImGui.PushStyleVar(ImGuiStyleVar.FrameRounding, 11f);
        ImGui.PushStyleVar(ImGuiStyleVar.FramePadding, new Vector2(8f, 3f));

        if (!enabled)
        {
            ImGui.BeginDisabled();
            ImGui.PushStyleColor(ImGuiCol.Button, DisabledBg);
            ImGui.PushStyleColor(ImGuiCol.ButtonHovered, DisabledBg);
            ImGui.PushStyleColor(ImGuiCol.ButtonActive, DisabledBg);
            ImGui.PushStyleColor(ImGuiCol.Text, DisabledText);
        }
        else
        {
            ImGui.PushStyleColor(ImGuiCol.Button, bg);
            ImGui.PushStyleColor(ImGuiCol.ButtonHovered, bgHover);
            ImGui.PushStyleColor(ImGuiCol.ButtonActive, bgHover);
            ImGui.PushStyleColor(ImGuiCol.Text, textColor);
        }

        var clicked = ImGui.Button(label, new Vector2(width, 0f));

        ImGui.PopStyleColor(4);
        if (!enabled)
            ImGui.EndDisabled();

        ImGui.PopStyleVar(2);
        return enabled && clicked;
    }
}
