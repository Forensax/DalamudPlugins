using System.Numerics;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.Command;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;

namespace WalkParade;

public sealed class Plugin : IDalamudPlugin
{
    private const string Command = "/bzt";
    private const string Usage = "/bzt 打开界面，start 开始，stop 停止，toggle 切换，center 设为当前位置，config 设置，status 状态。";

    private readonly IDalamudPluginInterface pluginInterface;
    private readonly ICommandManager commands;
    private readonly IFramework framework;
    private readonly IClientState clientState;
    private readonly IObjectTable objectTable;
    private readonly ICondition condition;
    private readonly IChatGui chatGui;
    private readonly CrystalFinder crystalFinder;
    private readonly WalkMovement movement;
    private readonly MainWindow mainWindow;

    private uint startTerritory;
    private Vector3 activeCenter;
    private bool hasActiveCenter;
    private float? previousAngle;
    private float accumulatedRadians;
    private long startedAtMs;
    private long lastProgressMs;
    private Vector3 lastProgressPos;
    private bool isStuck;

    public Configuration Config { get; }
    public bool IsRunning { get; private set; }
    public bool IsPaused { get; private set; }
    public bool MovementReady => movement.IsReady;
    public string MovementStatusText => movement.StatusText;
    public string RunStatusText { get; private set; } = "已停止";
    public string CenterLabelText { get; private set; } = "—";
    public string DistanceText { get; private set; } = "—";

    public string WalkModeText
    {
        get
        {
            if (!clientState.IsLoggedIn)
                return "未登录";
            return WalkMovement.GetGameWalkMode() ? "行走" : "跑步";
        }
    }

    public string ProgressText
    {
        get
        {
            if (!IsRunning && accumulatedRadians <= 0f)
                return "0 圈 · 00:00";

            var laps = (int)MathF.Floor(MathF.Max(0f, accumulatedRadians) / CircleMath.TwoPi);
            var elapsedMs = IsRunning ? Math.Max(0, NowMs - startedAtMs) : 0;
            var ts = TimeSpan.FromMilliseconds(elapsedMs);
            var timeStr = ts.TotalHours >= 1
                ? $"{(int)ts.TotalHours:D2}:{ts.Minutes:D2}:{ts.Seconds:D2}"
                : $"{ts.Minutes:D2}:{ts.Seconds:D2}";
            return $"{laps} 圈 · {timeStr}";
        }
    }

    private static long NowMs => Environment.TickCount64;

    public Plugin(
        IDalamudPluginInterface pluginInterface,
        ICommandManager commands,
        IFramework framework,
        IClientState clientState,
        IObjectTable objectTable,
        ITargetManager targetManager,
        ICondition condition,
        IDataManager dataManager,
        IGameGui gameGui,
        IGameConfig gameConfig,
        ISigScanner sigScanner,
        IGameInteropProvider gameInterop,
        IChatGui chatGui,
        IPluginLog log)
    {
        this.pluginInterface = pluginInterface;
        this.commands = commands;
        this.framework = framework;
        this.clientState = clientState;
        this.objectTable = objectTable;
        this.condition = condition;
        this.chatGui = chatGui;

        Config = pluginInterface.GetPluginConfig() as Configuration ?? new Configuration();
        Config.Sanitize();

        crystalFinder = new CrystalFinder(objectTable, targetManager, dataManager);
        movement = new WalkMovement(sigScanner, gameInterop, objectTable, gameConfig, log);
        mainWindow = new MainWindow(this, gameGui);

        if (!commands.AddHandler(Command, new CommandInfo(HandleCommand) { HelpMessage = Usage }))
            throw new InvalidOperationException("无法注册 /bzt。");

        framework.Update += OnFrameworkUpdate;
        pluginInterface.UiBuilder.Draw += mainWindow.Draw;
        pluginInterface.UiBuilder.OpenMainUi += OpenMainUi;
        pluginInterface.UiBuilder.OpenConfigUi += OpenConfigUi;

        if (!movement.IsReady)
            RunStatusText = movement.StatusText;
    }

    public void Dispose()
    {
        pluginInterface.UiBuilder.OpenConfigUi -= OpenConfigUi;
        pluginInterface.UiBuilder.OpenMainUi -= OpenMainUi;
        pluginInterface.UiBuilder.Draw -= mainWindow.Draw;
        framework.Update -= OnFrameworkUpdate;
        commands.RemoveHandler(Command);
        movement.EndSession(Config.RestoreWalkOnStop);
        movement.Dispose();
    }

    public void SaveConfig()
    {
        Config.Sanitize();
        pluginInterface.SavePluginConfig(Config);
    }

    internal List<CrystalEntry> GetNearbyCrystals() => crystalFinder.GetNearbyCrystals();

    internal ResolvedCenter PreviewCenter() => crystalFinder.Resolve(Config);

    public bool TryGetPreviewRing(out Vector3 center, out float radius, out float groundY)
    {
        center = default;
        radius = Config.Radius;
        groundY = 0f;

        var player = objectTable.LocalPlayer;
        if (!clientState.IsLoggedIn || player == null)
            return false;

        if (IsRunning && hasActiveCenter)
        {
            center = activeCenter;
            groundY = player.Position.Y;
            return true;
        }

        var resolved = crystalFinder.Resolve(Config);
        if (!resolved.Found)
            return false;

        center = resolved.Position;
        groundY = player.Position.Y;
        return true;
    }

    public void SetCustomCenterToPlayer()
    {
        var player = objectTable.LocalPlayer;
        if (player == null)
        {
            chatGui.Print("[暴走团] 请先登录角色。");
            return;
        }

        var pos = player.Position;
        Config.CenterMode = CenterMode.CustomPoint;
        Config.CustomCenterX = pos.X;
        Config.CustomCenterY = pos.Y;
        Config.CustomCenterZ = pos.Z;
        Config.HasCustomCenter = true;
        OnCenterChanged();
        SaveConfig();
        chatGui.Print($"[暴走团] 已将圆心设为 ({pos.X:F1}, {pos.Z:F1})。");
    }

    public void OnCenterChanged()
    {
        if (!IsRunning)
            return;

        var resolved = crystalFinder.Resolve(Config);
        if (resolved.Found)
        {
            activeCenter = resolved.Position;
            hasActiveCenter = true;
            CenterLabelText = resolved.Label;
            previousAngle = null;
        }
        else
        {
            StopInternal(resolved.Error);
        }
    }

    public void OnForceWalkChanged()
    {
        if (IsRunning && Config.ForceWalkMode)
            WalkMovement.SetGameWalkMode(true);
    }

    public void SetRunning(bool running)
    {
        if (running)
            StartInternal();
        else
            StopInternal("已停止");
    }

    private void StartInternal()
    {
        if (IsRunning)
            return;

        if (!movement.IsReady)
        {
            RunStatusText = movement.StatusText;
            chatGui.Print($"[暴走团] 无法启动：{movement.StatusText}。");
            return;
        }

        if (!clientState.IsLoggedIn || objectTable.LocalPlayer == null)
        {
            RunStatusText = "未登录游戏";
            chatGui.Print("[暴走团] 请先登录角色。");
            return;
        }

        var resolved = crystalFinder.Resolve(Config);
        if (!resolved.Found)
        {
            RunStatusText = resolved.Error;
            CenterLabelText = resolved.Label;
            chatGui.Print($"[暴走团] {resolved.Error}。");
            return;
        }

        activeCenter = resolved.Position;
        hasActiveCenter = true;
        CenterLabelText = resolved.Label;
        startTerritory = clientState.TerritoryType;
        previousAngle = null;
        accumulatedRadians = 0f;
        startedAtMs = NowMs;
        lastProgressMs = startedAtMs;
        lastProgressPos = objectTable.LocalPlayer.Position;
        isStuck = false;

        IsRunning = true;
        IsPaused = false;
        RunStatusText = "行走中";

        movement.SmoothTurnInStandardMode = Config.SmoothTurnInStandardMode;
        movement.IgnoreUserInput = false;
        movement.BeginSession(Config.ForceWalkMode);
    }

    private void StopInternal(string reason)
    {
        if (!IsRunning && !movement.IsHookEnabled)
        {
            RunStatusText = reason;
            return;
        }

        IsRunning = false;
        IsPaused = false;
        hasActiveCenter = false;
        previousAngle = null;
        isStuck = false;
        RunStatusText = reason;
        movement.EndSession(Config.RestoreWalkOnStop);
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
                StartInternal();
                if (IsRunning)
                    chatGui.Print($"[暴走团] 已开始绕 {CenterLabelText} 行走（半径 {Config.Radius:F1}m）。");
                break;
            case "stop" or "off":
                StopInternal("已停止");
                chatGui.Print("[暴走团] 已停止。");
                break;
            case "toggle":
                SetRunning(!IsRunning);
                chatGui.Print($"[暴走团] {(IsRunning ? "已开始行走" : "已停止")}。");
                break;
            case "center":
                SetCustomCenterToPlayer();
                break;
            case "config":
                mainWindow.Open(true);
                break;
            case "status":
                chatGui.Print($"[暴走团] {RunStatusText}｜圆心：{CenterLabelText}｜模式：{WalkModeText}｜{ProgressText}。");
                break;
            default:
                chatGui.Print("[暴走团] " + Usage);
                break;
        }
    }

    private void OnFrameworkUpdate(IFramework _)
    {
        if (!clientState.IsLoggedIn || objectTable.LocalPlayer is not { } player)
        {
            if (IsRunning)
                StopInternal("已退出登录");
            return;
        }

        if (!IsRunning)
        {
            var preview = crystalFinder.Resolve(Config);
            CenterLabelText = preview.Label;
            DistanceText = preview.Found
                ? $"{CircleMath.HorizontalDistance(player.Position, preview.Position):F1} m / 目标 {Config.Radius:F1} m"
                : "—";
            return;
        }

        if (Config.StopOnZoneChange && clientState.TerritoryType != startTerritory)
        {
            StopInternal("切换地图，已停止");
            chatGui.Print("[暴走团] 检测到切换地图，已自动停止。");
            return;
        }

        var pauseReason = GetPauseReason();
        if (pauseReason != null)
        {
            IsPaused = true;
            RunStatusText = pauseReason;
            movement.DriveActive = false;
            lastProgressMs = NowMs;
            lastProgressPos = player.Position;
            return;
        }

        // 若目标为当前选中对象，实时跟踪其最新位置
        if (Config.CenterMode == CenterMode.CurrentTarget)
        {
            var targetCenter = crystalFinder.Resolve(Config);
            if (!targetCenter.Found)
            {
                StopInternal(targetCenter.Error);
                return;
            }
            activeCenter = targetCenter.Position;
            CenterLabelText = targetCenter.Label;
        }

        if (movement.UserInputDetected)
        {
            if (Config.OnUserInput == UserInputBehavior.Stop)
            {
                StopInternal("手动操作，已停止");
                return;
            }

            IsPaused = true;
            RunStatusText = "手动操作中";
            movement.DriveActive = false;
            lastProgressMs = NowMs;
            lastProgressPos = player.Position;
            return;
        }

        if (Config.ForceWalkMode && !WalkMovement.GetGameWalkMode())
            WalkMovement.SetGameWalkMode(true);

        var pos = player.Position;
        var dist = CircleMath.HorizontalDistance(pos, activeCenter);
        DistanceText = $"{dist:F1} m / 目标 {Config.Radius:F1} m";

        var currentAngle = CircleMath.PolarAngle(pos, activeCenter);
        if (previousAngle.HasValue)
        {
            var signedDelta = CircleMath.ComputeSignedDelta(previousAngle.Value, currentAngle, Config.Direction);
            if (signedDelta > 0f)
                accumulatedRadians += signedDelta;
        }
        previousAngle = currentAngle;

        // 卡住检测
        var now = NowMs;
        if (CircleMath.HorizontalDistance(pos, lastProgressPos) >= 0.3f)
        {
            lastProgressPos = pos;
            lastProgressMs = now;
            isStuck = false;
        }
        else if (now - lastProgressMs >= 3500)
        {
            isStuck = true;
            if (Config.StuckStopSeconds > 0 && now - lastProgressMs >= Config.StuckStopSeconds * 1000L)
            {
                StopInternal("疑似受阻，已停止");
                chatGui.Print("[暴走团] 长时间未移动，已自动停止。");
                return;
            }
        }

        var lookahead = CircleMath.ComputeLookaheadPoint(
            pos,
            activeCenter,
            Config.Radius,
            Config.Direction,
            player.Rotation);

        movement.SmoothTurnInStandardMode = Config.SmoothTurnInStandardMode;
        movement.DesiredTarget = lookahead;
        movement.DriveActive = true;

        IsPaused = false;
        RunStatusText = isStuck
            ? "疑似受阻"
            : condition[ConditionFlag.Mounted]
                ? (WalkMovement.GetGameWalkMode() ? "骑乘行走中" : "骑乘移动中")
                : (WalkMovement.GetGameWalkMode() ? "行走中" : "跑步中");
    }

    private string? GetPauseReason()
    {
        if (condition[ConditionFlag.BetweenAreas] || condition[ConditionFlag.BetweenAreas51])
            return "过图中，已暂停";

        if (!Config.PauseWhenBusy)
            return null;

        if (condition[ConditionFlag.TradeOpen])
            return "交易中，已暂停";
        if (condition[ConditionFlag.InCombat])
            return "战斗中，已暂停";
        if (condition[ConditionFlag.OccupiedInCutSceneEvent] ||
            condition[ConditionFlag.WatchingCutscene] ||
            condition[ConditionFlag.WatchingCutscene78])
            return "过场中，已暂停";
        if (condition[ConditionFlag.Unconscious])
            return "无法战斗，已暂停";

        return null;
    }
}
