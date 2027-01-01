using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Plugin.Services;

namespace WalkParade;

internal sealed class MainWindow(Plugin plugin, IGameGui gameGui)
{
    private const int RingSegments = 64;
    private static readonly Vector4 StartBg = new(0.14f, 0.45f, 0.27f, 1.00f);
    private static readonly Vector4 StartBgHover = new(0.17f, 0.54f, 0.33f, 1.00f);
    private static readonly Vector4 StopBg = new(0.62f, 0.18f, 0.18f, 1.00f);
    private static readonly Vector4 StopBgHover = new(0.73f, 0.22f, 0.22f, 1.00f);
    private static readonly Vector4 TextWhite = new(0.97f, 0.98f, 0.99f, 1.00f);
    private static readonly Vector4 OkColor = new(0.28f, 0.80f, 0.49f, 1.00f);
    private static readonly Vector4 WarnColor = new(0.96f, 0.72f, 0.24f, 1.00f);
    private static readonly Vector4 ErrColor = new(0.96f, 0.36f, 0.40f, 1.00f);
    private static readonly Vector4 MutedColor = new(0.64f, 0.67f, 0.72f, 1.00f);

    public bool IsOpen;
    private bool requestSettingsTab;
    private List<CrystalEntry> cachedCrystals = [];
    private long nextCrystalRefreshMs;

    public void Open(bool openSettings = false)
    {
        IsOpen = true;
        nextCrystalRefreshMs = 0;
        if (openSettings)
            requestSettingsTab = true;
    }

    public void Toggle()
    {
        IsOpen = !IsOpen;
        if (IsOpen)
            nextCrystalRefreshMs = 0;
    }

    public void Draw()
    {
        if (!IsOpen)
            return;

        if (plugin.Config.ShowRingPreview)
            DrawWorldRingPreview();

        ImGui.SetNextWindowSize(new Vector2(390, 310), ImGuiCond.FirstUseEver);
        ImGui.SetNextWindowSizeConstraints(new Vector2(340, 250), new Vector2(760, 640));

        if (!ImGui.Begin("暴走团###WalkParadeMain", ref IsOpen, ImGuiWindowFlags.NoCollapse))
        {
            ImGui.End();
            return;
        }

        if (ImGui.BeginTabBar("WalkParadeTabs"))
        {
            if (ImGui.BeginTabItem("运行"))
            {
                DrawRunTab();
                ImGui.EndTabItem();
            }

            if (ImGui.BeginTabItem("圆心"))
            {
                DrawCenterTab();
                ImGui.EndTabItem();
            }

            var settingsFlags = requestSettingsTab ? ImGuiTabItemFlags.SetSelected : ImGuiTabItemFlags.None;
            requestSettingsTab = false;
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

        ImGui.PushStyleColor(ImGuiCol.Button, running ? StopBg : StartBg);
        ImGui.PushStyleColor(ImGuiCol.ButtonHovered, running ? StopBgHover : StartBgHover);
        ImGui.PushStyleColor(ImGuiCol.ButtonActive, running ? StopBg : StartBg);
        ImGui.PushStyleColor(ImGuiCol.Text, TextWhite);
        if (ImGui.Button(running ? "停止行走" : "开始行走", new Vector2(106, 28)))
            plugin.SetRunning(!running);
        ImGui.PopStyleColor(4);

        ImGui.SameLine();
        var statusColor = !plugin.MovementReady
            ? ErrColor
            : running
                ? (plugin.IsPaused ? WarnColor : OkColor)
                : MutedColor;
        ImGui.AlignTextToFramePadding();
        ImGui.TextColored(statusColor, plugin.RunStatusText);

        ImGui.Spacing();
        ImGui.Separator();
        ImGui.Spacing();

        var dirty = false;
        ImGui.SetNextItemWidth(104);
        var dirIndex = (int)cfg.Direction;
        if (ImGui.Combo("方向", ref dirIndex, "顺时针\0逆时针\0"))
        {
            cfg.Direction = (WalkDirection)dirIndex;
            dirty = true;
        }

        ImGui.SameLine();
        var forceWalk = cfg.ForceWalkMode;
        if (ImGui.Checkbox("强制行走", ref forceWalk))
        {
            cfg.ForceWalkMode = forceWalk;
            plugin.OnForceWalkChanged();
            dirty = true;
        }

        var radius = cfg.Radius;
        ImGui.SetNextItemWidth(-60);
        if (ImGui.SliderFloat("半径", ref radius, Configuration.MinRadius, Configuration.MaxRadius, "%.1f m"))
        {
            cfg.Radius = MathF.Round(radius * 2f) / 2f;
            dirty = true;
        }

        if (dirty)
            plugin.SaveConfig();

        ImGui.Spacing();
        ImGui.Separator();
        ImGui.Spacing();

        if (ImGui.BeginTable("WalkParadeStatus", 2, ImGuiTableFlags.SizingStretchProp))
        {
            ImGui.TableSetupColumn("项", ImGuiTableColumnFlags.WidthFixed, 92f);
            ImGui.TableSetupColumn("值", ImGuiTableColumnFlags.WidthStretch);

            Row("圆心", plugin.CenterLabelText);
            Row("距圆心", plugin.DistanceText);
            Row("移动模式", plugin.WalkModeText);
            Row("圈数 / 时长", plugin.ProgressText);
            Row("控制器", plugin.MovementStatusText);

            ImGui.EndTable();
        }
    }

    private void DrawCenterTab()
    {
        var cfg = plugin.Config;
        var dirty = false;

        var modeIndex = (int)cfg.CenterMode;
        ImGui.SetNextItemWidth(160);
        if (ImGui.Combo("圆心模式", ref modeIndex, "自动大水晶\0指定水晶\0当前目标\0自定义坐标\0"))
        {
            cfg.CenterMode = (CenterMode)modeIndex;
            plugin.OnCenterChanged();
            nextCrystalRefreshMs = 0;
            dirty = true;
        }

        ImGui.SameLine();
        if (ImGui.Button("刷新", new Vector2(68, 26)))
            nextCrystalRefreshMs = 0;

        ImGui.Spacing();
        ImGui.Separator();
        ImGui.Spacing();

        switch (cfg.CenterMode)
        {
            case CenterMode.AutoBigCrystal:
            {
                var preview = plugin.PreviewCenter();
                ImGui.TextColored(preview.Found ? OkColor : WarnColor,
                    preview.Found ? $"当前锁定：{preview.Label}" : preview.Error);
                if (preview.Found)
                    ImGui.TextColored(MutedColor, $"坐标：X {preview.Position.X:F1}, Z {preview.Position.Z:F1}");
                break;
            }

            case CenterMode.SelectedAetheryte:
            {
                var now = Environment.TickCount64;
                if (now >= nextCrystalRefreshMs)
                {
                    cachedCrystals = plugin.GetNearbyCrystals();
                    nextCrystalRefreshMs = now + 1000;
                }

                if (cachedCrystals.Count == 0)
                {
                    ImGui.TextColored(WarnColor, "附近未检测到水晶");
                }
                else if (ImGui.BeginTable("NearbyCrystals", 3,
                    ImGuiTableFlags.RowBg | ImGuiTableFlags.BordersInnerH | ImGuiTableFlags.ScrollY,
                    new Vector2(0, 145)))
                {
                    ImGui.TableSetupColumn("类型", ImGuiTableColumnFlags.WidthFixed, 42f);
                    ImGui.TableSetupColumn("名称", ImGuiTableColumnFlags.WidthStretch);
                    ImGui.TableSetupColumn("距离", ImGuiTableColumnFlags.WidthFixed, 64f);
                    ImGui.TableHeadersRow();

                    foreach (var item in cachedCrystals)
                    {
                        ImGui.TableNextRow();
                        ImGui.TableNextColumn();
                        var selected = item.BaseId == cfg.SelectedAetheryteBaseId;
                        var typeLabel = item.IsBigCrystal ? "大" : "小";
                        if (ImGui.Selectable($"{typeLabel}##{item.EntityId}", selected,
                            ImGuiSelectableFlags.SpanAllColumns))
                        {
                            cfg.SelectedAetheryteBaseId = item.BaseId;
                            plugin.OnCenterChanged();
                            dirty = true;
                        }

                        ImGui.TableNextColumn();
                        ImGui.TextUnformatted(item.Name);
                        ImGui.TableNextColumn();
                        ImGui.TextUnformatted($"{item.Distance:F1} m");
                    }

                    ImGui.EndTable();
                }
                break;
            }

            case CenterMode.CurrentTarget:
            {
                var preview = plugin.PreviewCenter();
                ImGui.TextColored(preview.Found ? OkColor : WarnColor,
                    preview.Found ? $"当前目标：{preview.Label}" : preview.Error);
                if (preview.Found)
                    ImGui.TextColored(MutedColor, $"坐标：X {preview.Position.X:F1}, Z {preview.Position.Z:F1}");
                break;
            }

            case CenterMode.CustomPoint:
            {
                if (ImGui.Button("设为当前位置", new Vector2(118, 26)))
                    plugin.SetCustomCenterToPlayer();

                ImGui.Spacing();
                var x = cfg.CustomCenterX;
                var z = cfg.CustomCenterZ;
                ImGui.SetNextItemWidth(130);
                if (ImGui.InputFloat("X 坐标", ref x, 0.5f, 2.0f, "%.1f"))
                {
                    cfg.CustomCenterX = x;
                    cfg.HasCustomCenter = true;
                    plugin.OnCenterChanged();
                    dirty = true;
                }

                ImGui.SetNextItemWidth(130);
                if (ImGui.InputFloat("Z 坐标", ref z, 0.5f, 2.0f, "%.1f"))
                {
                    cfg.CustomCenterZ = z;
                    cfg.HasCustomCenter = true;
                    plugin.OnCenterChanged();
                    dirty = true;
                }
                break;
            }
        }

        if (dirty)
            plugin.SaveConfig();
    }

    private void DrawSettingsTab()
    {
        var cfg = plugin.Config;
        var dirty = false;

        var forceWalk = cfg.ForceWalkMode;
        if (ImGui.Checkbox("强制行走模式（关闭时保持当前步态）", ref forceWalk))
        {
            cfg.ForceWalkMode = forceWalk;
            plugin.OnForceWalkChanged();
            dirty = true;
        }

        var restore = cfg.RestoreWalkOnStop;
        if (ImGui.Checkbox("停止时恢复原行走/跑步状态", ref restore))
        {
            cfg.RestoreWalkOnStop = restore;
            dirty = true;
        }

        var smoothTurn = cfg.SmoothTurnInStandardMode;
        if (ImGui.Checkbox("标准模式下自动平滑转向朝前走", ref smoothTurn))
        {
            cfg.SmoothTurnInStandardMode = smoothTurn;
            dirty = true;
        }

        var preview = cfg.ShowRingPreview;
        if (ImGui.Checkbox("界面打开时显示地面圆环预览", ref preview))
        {
            cfg.ShowRingPreview = preview;
            dirty = true;
        }

        ImGui.Spacing();
        ImGui.Separator();
        ImGui.Spacing();

        var inputIdx = (int)cfg.OnUserInput;
        ImGui.SetNextItemWidth(140);
        if (ImGui.Combo("手动移动时", ref inputIdx, "临时让出控制\0自动停止\0"))
        {
            cfg.OnUserInput = (UserInputBehavior)inputIdx;
            dirty = true;
        }

        var stopZone = cfg.StopOnZoneChange;
        if (ImGui.Checkbox("切换地图时自动停止", ref stopZone))
        {
            cfg.StopOnZoneChange = stopZone;
            dirty = true;
        }

        var pauseBusy = cfg.PauseWhenBusy;
        if (ImGui.Checkbox("战斗 / 过场 / 交易 / 死亡时暂停", ref pauseBusy))
        {
            cfg.PauseWhenBusy = pauseBusy;
            dirty = true;
        }

        var stuckSec = cfg.StuckStopSeconds;
        ImGui.SetNextItemWidth(110);
        if (ImGui.InputInt("受阻自动停止(秒)", ref stuckSec, 1, 5))
        {
            cfg.StuckStopSeconds = Math.Clamp(stuckSec, 0, 60);
            dirty = true;
        }
        ImGui.SameLine();
        ImGui.TextColored(MutedColor, "0=仅提示");

        if (dirty)
            plugin.SaveConfig();
    }

    private void DrawWorldRingPreview()
    {
        if (!plugin.TryGetPreviewRing(out var center, out var radius, out var groundY))
            return;

        var drawList = ImGui.GetBackgroundDrawList();
        var color = plugin.IsRunning
            ? ImGui.ColorConvertFloat4ToU32(new Vector4(0.98f, 0.44f, 0.52f, 0.85f))
            : ImGui.ColorConvertFloat4ToU32(new Vector4(0.98f, 0.44f, 0.52f, 0.55f));

        Vector2 prev = default;
        var hasPrev = false;
        for (var i = 0; i <= RingSegments; i++)
        {
            var angle = CircleMath.TwoPi * i / RingSegments;
            var world = new Vector3(
                center.X + MathF.Cos(angle) * radius,
                groundY + 0.1f,
                center.Z + MathF.Sin(angle) * radius);

            if (gameGui.WorldToScreen(world, out var screen))
            {
                if (hasPrev)
                    drawList.AddLine(prev, screen, color, 2.0f);
                prev = screen;
                hasPrev = true;
            }
            else
            {
                hasPrev = false;
            }
        }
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
