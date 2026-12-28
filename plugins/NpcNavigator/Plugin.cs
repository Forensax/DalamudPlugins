using System.Numerics;
using Dalamud.Game.Command;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using DalamudPlugins.Shared.Navex;

namespace NpcNavigator;

public sealed class Plugin : IDalamudPlugin
{
    private const string Command = "/npcnav";

    private readonly IDalamudPluginInterface pi;
    private readonly ICommandManager commands;
    private readonly IFramework framework;
    private readonly IClientState client;
    private readonly IObjectTable objects;
    private readonly ITargetManager targets;
    private readonly IChatGui chat;
    private readonly IPluginLog log;

    private readonly NpcCatalog catalog;
    private readonly NavexIpc navex;
    private readonly MainWindow window;

    private ActiveNavigation? active;
    private long nextPollTick;
    private long nextStatusTick;
    private uint lastTerritory;
    private uint lastMapId;

    public Configuration Config { get; }
    internal NavexStatus LastNavexStatus { get; private set; } = NavexStatus.Unavailable;
    internal string ActiveTargetName => active?.Entry.Name ?? string.Empty;
    internal string ActiveTargetKey => active?.Entry.RowKey ?? string.Empty;
    internal string ActiveStatusText { get; private set; } = string.Empty;

    private sealed class ActiveNavigation(
        NpcEntry entry,
        Vector3 destination,
        Vector3 planTarget,
        ulong planId,
        uint territory,
        int mode,
        float tolerance,
        float startDistance,
        long planDeadline,
        bool retriedGround,
        bool retriedPartial)
    {
        public NpcEntry Entry { get; } = entry;
        public Vector3 Destination { get; } = destination;
        public Vector3 PlanTarget { get; } = planTarget;
        public ulong PlanId { get; } = planId;
        public uint Territory { get; } = territory;
        public int Mode { get; } = mode;
        public float Tolerance { get; } = tolerance;
        public float StartDistance { get; } = startDistance;
        public long PlanDeadline { get; } = planDeadline;
        public bool RetriedGround { get; } = retriedGround;
        public bool RetriedPartial { get; } = retriedPartial;
        public bool Executed { get; set; }
        public int LastPathStatus { get; set; } = -1;
        public int LastStep { get; set; }
        public int LastTotalSteps { get; set; }
        public Vector3? LastPlanDestination { get; set; }
    }

    public Plugin(
        IDalamudPluginInterface pi,
        ICommandManager commands,
        IFramework framework,
        IClientState client,
        IObjectTable objects,
        ITargetManager targets,
        IDataManager data,
        IChatGui chat,
        IPluginLog log)
    {
        this.pi = pi;
        this.commands = commands;
        this.framework = framework;
        this.client = client;
        this.objects = objects;
        this.targets = targets;
        this.chat = chat;
        this.log = log;

        Config = pi.GetPluginConfig() as Configuration ?? new Configuration();
        Config.StopDistance = float.IsFinite(Config.StopDistance) ? Math.Clamp(Config.StopDistance, 1f, 10f) : 3f;
        Config.NavigationMode = Math.Clamp(Config.NavigationMode, 0, 2);

        catalog = new NpcCatalog(client, objects, data);
        navex = new NavexIpc(pi);
        window = new MainWindow(this);

        commands.AddHandler(Command, new CommandInfo(HandleCommand)
        {
            HelpMessage = "打开 NPC 导航列表。子指令：stop 停止，config 设置，go <名称> 寻路。"
        });

        framework.Update += OnFrameworkUpdate;
        client.TerritoryChanged += OnTerritoryChanged;
        pi.UiBuilder.Draw += window.Draw;
        pi.UiBuilder.OpenMainUi += OpenMain;
        pi.UiBuilder.OpenConfigUi += OpenConfig;

        lastTerritory = client.TerritoryType;
        lastMapId = client.MapId;
    }

    internal void SaveConfig() => pi.SavePluginConfig(Config);

    internal List<NpcEntry> QueryNearbyNpcs(string filter)
    {
        var playerPos = GetPlayerPosition() ?? Vector3.Zero;
        return catalog.GetNearbyNpcs(playerPos, Config, filter);
    }

    internal List<NpcEntry> QueryMapNpcs(string filter)
    {
        var playerPos = GetPlayerPosition() ?? Vector3.Zero;
        return catalog.GetMapNpcs(playerPos, Config, filter);
    }

    internal void SelectNpc(NpcEntry entry)
    {
        var obj = catalog.FindLiveObject(entry);
        if (obj == null)
        {
            Say($"未在附近找到 {entry.Name}。");
            return;
        }

        targets.Target = obj;
    }

    internal void NavigateTo(NpcEntry entry)
    {
        if (!client.IsLoggedIn || GetPlayerPosition() is not { } origin)
        {
            Say("请先登录游戏。");
            return;
        }

        LastNavexStatus = navex.GetStatus();
        if (!LastNavexStatus.Available)
        {
            Say("未检测到 Navex 插件，请确认已安装并启用 Navex。");
            return;
        }

        if (!LastNavexStatus.IsReady && !LastNavexStatus.GroundReady && !LastNavexStatus.FlightReady)
        {
            Say(LastNavexStatus.IsBuilding
                ? "Navex 正在构建当前地图导航数据，请稍候。"
                : "Navex 当前地图导航数据尚未就绪。");
            return;
        }

        var dest = entry.Position;
        var live = catalog.FindLiveObject(entry);
        if (live != null)
            dest = live.Position;

        var dist = Vector3.Distance(origin, dest);
        if (dist <= Config.StopDistance)
        {
            if (Config.AutoTargetOnArrival && live != null)
                targets.Target = live;
            SayStatus($"已在 {entry.Name} 附近（{dist:F1}m）。");
            return;
        }

        StopNavigation();

        if (navex.CurrentPlanIdSafe() != 0UL)
        {
            Say("Navex 正在执行其他导航，请先停止。");
            return;
        }

        StartPlan(entry, origin, dest, dest, Config.NavigationMode, retriedGround: false, retriedPartial: false);
    }

    private void StartPlan(
        NpcEntry entry,
        Vector3 origin,
        Vector3 npcDest,
        Vector3 planTarget,
        int mode,
        bool retriedGround,
        bool retriedPartial,
        float? customTolerance = null)
    {
        var npcDist = Vector3.Distance(origin, npcDest);
        var planDist = Vector3.Distance(origin, planTarget);
        var tolerance = customTolerance ?? MathF.Max(0.25f, MathF.Min(Config.StopDistance - 0.5f, planDist - 0.8f));

        try
        {
            var planId = navex.CreatePlan(origin, planTarget, mode, tolerance);
            if (planId == 0UL)
            {
                Say($"无法创建前往 {entry.Name} 的路径计划。");
                return;
            }

            active = new ActiveNavigation(
                entry,
                npcDest,
                planTarget,
                planId,
                client.TerritoryType,
                mode,
                tolerance,
                npcDist,
                Environment.TickCount64 + 15_000,
                retriedGround,
                retriedPartial);
            ActiveStatusText = $"规划路径：{entry.Name}";
            nextPollTick = Environment.TickCount64 + 100;

            log.Information(
                $"[NpcNavigator] CreatePlan id={planId} npc={entry.Name} baseId={entry.BaseId} " +
                $"from=({origin.X:F1},{origin.Y:F1},{origin.Z:F1}) to=({planTarget.X:F1},{planTarget.Y:F1},{planTarget.Z:F1}) " +
                $"dist={npcDist:F1} planDist={planDist:F1} mode={mode} tol={tolerance:F2} " +
                $"retryGround={retriedGround} retryPartial={retriedPartial}");

            if (!retriedGround && !retriedPartial)
                SayStatus($"正在规划前往 {entry.Name}（{npcDist:F1}m）。");
        }
        catch (Exception ex)
        {
            log.Error(ex, "NpcNavigator CreatePlan failed");
            Say("调用 Navex 寻路失败，详情见 /xllog。");
        }
    }

    internal void StopNavigation(string? message = null)
    {
        var current = active;
        active = null;
        ActiveStatusText = string.Empty;

        if (current != null)
            navex.ReleasePlan(current.PlanId);

        if (message != null)
            SayStatus(message);
    }

    private void OnFrameworkUpdate(IFramework _)
    {
        var now = Environment.TickCount64;

        if (client.TerritoryType != lastTerritory || client.MapId != lastMapId)
        {
            lastTerritory = client.TerritoryType;
            lastMapId = client.MapId;
            catalog.InvalidateCache();
            window.ForceRefresh();
        }

        if (now >= nextStatusTick && (window.IsOpen || active != null))
        {
            nextStatusTick = now + 500;
            LastNavexStatus = navex.GetStatus();
        }

        if (active == null || now < nextPollTick)
            return;

        nextPollTick = now + 150;

        if (!client.IsLoggedIn || client.TerritoryType != active.Territory || GetPlayerPosition() is not { } playerPos)
        {
            StopNavigation();
            return;
        }

        var session = active;
        try
        {
            var info = navex.GetPlanInfo(session.PlanId);
            if (info.PathStatus >= 0)
                session.LastPathStatus = info.PathStatus;
            if (info.TotalSteps > 0)
            {
                session.LastStep = info.CurrentStep;
                session.LastTotalSteps = info.TotalSteps;
            }
            if (info.Destination != null)
                session.LastPlanDestination = info.Destination;

            switch (info.State)
            {
                case NavexPlanState.Planning:
                    if (now >= session.PlanDeadline)
                    {
                        log.Warning($"[NpcNavigator] Plan timeout id={session.PlanId} npc={session.Entry.Name}");
                        StopNavigation($"规划前往 {session.Entry.Name} 超时。");
                    }
                    else
                    {
                        ActiveStatusText = $"规划路径：{session.Entry.Name}";
                    }
                    break;

                case NavexPlanState.Ready:
                    if (!session.Executed)
                    {
                        HandlePlanReady(session, info, playerPos);
                    }
                    break;

                case NavexPlanState.Moving:
                    session.Executed = true;
                    var remain = Vector3.Distance(playerPos, session.Destination);
                    ActiveStatusText = $"正在前往：{session.Entry.Name}（{remain:F1}m）";
                    break;

                case NavexPlanState.Paused:
                    ActiveStatusText = $"已暂停：{session.Entry.Name}";
                    break;

                case NavexPlanState.Arrived:
                    HandlePlanArrived(session, playerPos);
                    break;

                case NavexPlanState.UserCanceled:
                    StopNavigation($"已取消前往 {session.Entry.Name}。");
                    break;

                case NavexPlanState.Canceled:
                case NavexPlanState.Invalid:
                    log.Information(
                        $"[NpcNavigator] Plan ended id={session.PlanId} state={info.State} " +
                        $"pathStatus={session.LastPathStatus} steps={session.LastStep}/{session.LastTotalSteps}");
                    StopNavigation();
                    break;

                case NavexPlanState.PlanFailed:
                    HandlePlanFailed(session, playerPos, "规划失败");
                    break;

                case NavexPlanState.StuckAborted:
                    log.Warning(
                        $"[NpcNavigator] Plan stuck id={session.PlanId} npc={session.Entry.Name} " +
                        $"steps={session.LastStep}/{session.LastTotalSteps}");
                    StopNavigation($"前往 {session.Entry.Name} 时卡住中止。");
                    break;
            }
        }
        catch (Exception ex)
        {
            log.Error(ex, "NpcNavigator polling failed");
            StopNavigation();
        }
    }

    private void HandlePlanReady(ActiveNavigation session, NavexPlanInfo info, Vector3 playerPos)
    {
        var destText = info.Destination is { } d ? $"({d.X:F1},{d.Y:F1},{d.Z:F1})" : "null";
        var endToNpc = info.Destination is { } end ? Vector3.Distance(end, session.Destination) : float.PositiveInfinity;
        var endToTarget = info.Destination is { } endT ? Vector3.Distance(endT, session.PlanTarget) : float.PositiveInfinity;
        var startToEnd = info.Destination is { } end2 ? Vector3.Distance(playerPos, end2) : 0f;

        log.Information(
            $"[NpcNavigator] Plan ready id={session.PlanId} npc={session.Entry.Name} mode={session.Mode} " +
            $"pathStatus={info.PathStatus} steps={info.TotalSteps} end={destText} " +
            $"startToEnd={startToEnd:F1} endToTarget={endToTarget:F1} endToNpc={endToNpc:F1}");

        if (info.TotalSteps <= 0)
        {
            HandlePlanFailed(session, playerPos, "无可用路径");
            return;
        }

        if (startToEnd <= 0.5f && endToTarget > Config.StopDistance + 1.0f)
        {
            HandlePlanFailed(session, playerPos, $"终点距目标仍有 {endToNpc:F1}m");
            return;
        }

        if (navex.CurrentPlanIdSafe() != 0UL)
        {
            StopNavigation("Navex 正在执行其他导航，请先停止。");
            return;
        }

        if (!navex.ExecutePlan(session.PlanId))
        {
            HandlePlanFailed(session, playerPos, "未能开始移动");
            return;
        }

        session.Executed = true;
        ActiveStatusText = $"正在前往：{session.Entry.Name}（{Vector3.Distance(playerPos, session.Destination):F1}m）";
    }

    private void HandlePlanArrived(ActiveNavigation session, Vector3 playerPos)
    {
        var remaining = Vector3.Distance(playerPos, session.Destination);
        var remainingToPlan = Vector3.Distance(playerPos, session.PlanTarget);
        var planDest = session.LastPlanDestination is { } d ? $"({d.X:F1},{d.Y:F1},{d.Z:F1})" : "null";

        log.Information(
            $"[NpcNavigator] Plan arrived id={session.PlanId} npc={session.Entry.Name} mode={session.Mode} " +
            $"startDist={session.StartDistance:F1} remaining={remaining:F1} remainingToPlan={remainingToPlan:F1} " +
            $"retryPartial={session.RetriedPartial} pathStatus={session.LastPathStatus} " +
            $"steps={session.LastStep}/{session.LastTotalSteps} planDest={planDest}");

        var arrivedThreshold = MathF.Max(Config.StopDistance + 1.5f, 4.0f);
        if (remaining <= arrivedThreshold || (session.RetriedPartial && remainingToPlan <= 2.5f))
        {
            var arrivedEntry = session.Entry;
            var msg = session.RetriedPartial && remaining > arrivedThreshold
                ? $"已到达 {arrivedEntry.Name} 附近（距目标 {remaining:F1}m）。"
                : $"已到达 {arrivedEntry.Name}（{remaining:F1}m）。";
            StopNavigation(msg);
            if (Config.AutoTargetOnArrival)
            {
                var live = catalog.FindLiveObject(arrivedEntry);
                if (live != null)
                    targets.Target = live;
            }
            return;
        }

        if (!session.RetriedGround && session.Mode == 0 && LastNavexStatus.GroundReady)
        {
            var entry = session.Entry;
            var dest = session.Destination;
            var planTarget = session.PlanTarget;
            var retriedPartial = session.RetriedPartial;
            StopNavigation();
            SayStatus($"混合模式未接近 {entry.Name}（仍差 {remaining:F1}m），改用地面模式重试。");
            StartPlan(entry, playerPos, dest, planTarget, mode: 1, retriedGround: true, retriedPartial: retriedPartial,
                customTolerance: retriedPartial ? 0.8f : null);
            return;
        }

        StopNavigation($"导航提前结束（距 {session.Entry.Name} 仍有 {remaining:F1}m，状态={session.LastPathStatus}，步数={session.LastStep}/{session.LastTotalSteps}）。");
    }

    private void HandlePlanFailed(ActiveNavigation session, Vector3 playerPos, string reason)
    {
        var planDestText = session.LastPlanDestination is { } pd ? $"({pd.X:F1},{pd.Y:F1},{pd.Z:F1})" : "null";
        log.Warning(
            $"[NpcNavigator] Plan failed id={session.PlanId} npc={session.Entry.Name} mode={session.Mode} " +
            $"reason={reason} pathStatus={session.LastPathStatus} steps={session.LastTotalSteps} planDest={planDestText} " +
            $"retryGround={session.RetriedGround} retryPartial={session.RetriedPartial}");

        // PathfindStatus.Partial (3)：目标常位于柜台/栅栏后方，回退导航至最近可达点。
        if (!session.RetriedPartial &&
            session.LastPathStatus == 3 &&
            session.LastPlanDestination is { } partialDest)
        {
            var origDist = Vector3.Distance(playerPos, session.Destination);
            var startToPartial = Vector3.Distance(playerPos, partialDest);
            var partialToNpc = Vector3.Distance(partialDest, session.Destination);

            if (startToPartial > 1.0f && partialToNpc < origDist - 1.0f)
            {
                var entry = session.Entry;
                var dest = session.Destination;
                var mode = session.Mode;
                var retriedGround = session.RetriedGround;
                StopNavigation();
                log.Information(
                    $"[NpcNavigator] Partial fallback npc={entry.Name} mode={mode} " +
                    $"partial=({partialDest.X:F1},{partialDest.Y:F1},{partialDest.Z:F1}) " +
                    $"startToPartial={startToPartial:F1} partialToNpc={partialToNpc:F1}");
                SayStatus($"目标可能位于柜台或障碍后，正在前往最近可达点（距 {entry.Name} {partialToNpc:F1}m）。");
                StartPlan(entry, playerPos, dest, partialDest, mode, retriedGround, retriedPartial: true, customTolerance: 0.8f);
                return;
            }
        }

        if (!session.RetriedGround && session.Mode == 0 && LastNavexStatus.GroundReady)
        {
            var entry = session.Entry;
            var dest = session.Destination;
            var planTarget = session.PlanTarget;
            var retriedPartial = session.RetriedPartial;
            StopNavigation();
            SayStatus($"混合模式寻路失败（{reason}），改用地面模式重试。");
            StartPlan(entry, playerPos, dest, planTarget, mode: 1, retriedGround: true, retriedPartial: retriedPartial,
                customTolerance: retriedPartial ? 0.8f : null);
            return;
        }

        var detail = session.LastPathStatus switch
        {
            3 => "路径不完整，附近无可接近点",
            0 => "无法规划路径",
            _ => reason,
        };
        StopNavigation($"前往 {session.Entry.Name} 失败（{detail}）。");
    }

    private void OnTerritoryChanged(uint _)
    {
        lastTerritory = client.TerritoryType;
        lastMapId = client.MapId;
        catalog.InvalidateCache();
        window.ForceRefresh();
        if (active != null)
            StopNavigation();
    }

    private void HandleCommand(string command, string args)
    {
        var trimmed = args.Trim();
        if (trimmed.Length == 0)
        {
            window.Toggle();
            return;
        }

        var spaceIndex = trimmed.IndexOf(' ');
        var sub = (spaceIndex >= 0 ? trimmed[..spaceIndex] : trimmed).ToLowerInvariant();
        var rest = spaceIndex >= 0 ? trimmed[(spaceIndex + 1)..].Trim() : string.Empty;

        switch (sub)
        {
            case "stop":
                StopNavigation("已停止导航。");
                break;
            case "config":
            case "settings":
                window.Open(openSettings: true);
                break;
            case "dump":
                DumpNearbyObjects();
                break;
            case "go":
                if (rest.Length == 0)
                {
                    Say("用法：/npcnav go <NPC名称>");
                    return;
                }
                var candidates = QueryNearbyNpcs(rest);
                if (candidates.Count == 0)
                    candidates = QueryMapNpcs(rest);
                if (candidates.Count == 0)
                {
                    Say($"未找到名称包含「{rest}」的 NPC。");
                    return;
                }
                NavigateTo(candidates[0]);
                break;
            default:
                window.Open();
                break;
        }
    }

    private void DumpNearbyObjects()
    {
        if (GetPlayerPosition() is not { } playerPos)
        {
            Say("请先登录游戏。");
            return;
        }

        var count = 0;
        foreach (var obj in objects)
        {
            var dist = Vector3.Distance(playerPos, obj.Position);
            if (dist > 30f)
                continue;

            var name = obj.Name.TextValue;
            if (string.IsNullOrWhiteSpace(name))
                continue;

            count++;
            log.Information(
                $"[NpcNavigator][Dump] name={name} kind={obj.ObjectKind}({(int)obj.ObjectKind}) " +
                $"baseId={obj.BaseId} targetable={obj.IsTargetable} dist={dist:F1} " +
                $"pos=({obj.Position.X:F1},{obj.Position.Y:F1},{obj.Position.Z:F1})");
        }

        Say($"已输出 30m 内 {count} 个命名对象到 /xllog。");
    }

    private Vector3? GetPlayerPosition() =>
        objects.LocalPlayer?.Position;

    private void OpenMain() => window.Open();
    private void OpenConfig() => window.Open(openSettings: true);

    private void Say(string text) => chat.Print($"[NPC导航] {text}");

    private void SayStatus(string text)
    {
        if (Config.PrintChatStatus)
            Say(text);
    }

    public void Dispose()
    {
        framework.Update -= OnFrameworkUpdate;
        client.TerritoryChanged -= OnTerritoryChanged;
        pi.UiBuilder.Draw -= window.Draw;
        pi.UiBuilder.OpenMainUi -= OpenMain;
        pi.UiBuilder.OpenConfigUi -= OpenConfig;
        commands.RemoveHandler(Command);
        StopNavigation();
    }
}
