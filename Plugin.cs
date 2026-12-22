using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.ClientState.Objects.SubKinds;
using Dalamud.Game.Command;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.Control;

namespace QuestNavCN;

public sealed class Plugin : IDalamudPlugin
{
    private const string Command = "/qnav";
    private readonly IDalamudPluginInterface pi;
    private readonly ICommandManager commands;
    private readonly IFramework framework;
    private readonly IClientState client;
    private readonly IObjectTable objects;
    private readonly ICondition conditions;
    private readonly IChatGui chat;
    private readonly IPluginLog log;
    private readonly Configuration config;
    private readonly TargetFinder finder;
    private readonly Navmesh nav;
    private bool settingsOpen;
    private Session? active;
    private long nextUpdate;

    private sealed class Session(Destination target, uint territory, uint map, float range, long now)
    {
        public Destination Target { get; } = target;
        public uint Territory { get; } = territory;
        public uint Map { get; } = map;
        public float Range { get; } = range;
        public long Deadline { get; } = now + 300_000;
        public long MountUntil { get; set; }
        public long PlanUntil { get; set; }
        public byte? QuestSequence { get; init; }
        public long LastProgress { get; set; }
        public Vector3 ProgressPosition { get; set; }
        public bool Fly { get; set; }
        public bool Retried { get; set; }
        public CancellationTokenSource? Cancellation { get; set; }
        public Task<List<Vector3>>? Plan { get; set; }
        public Vector3? Endpoint { get; set; }
    }

    public Plugin(IDalamudPluginInterface pi, ICommandManager commands, IFramework framework,
        IClientState client, IObjectTable objects, ICondition conditions, IDataManager data,
        IChatGui chat, IPluginLog log)
    {
        this.pi = pi;
        this.commands = commands;
        this.framework = framework;
        this.client = client;
        this.objects = objects;
        this.conditions = conditions;
        this.chat = chat;
        this.log = log;
        config = pi.GetPluginConfig() as Configuration ?? new Configuration();
        config.StopDistance = float.IsFinite(config.StopDistance) ? Math.Clamp(config.StopDistance, 1, 10) : 3;
        finder = new TargetFinder(client, objects, data);
        nav = new Navmesh(pi);

        if (!commands.AddHandler(Command, new CommandInfo(HandleCommand)
            { HelpMessage = "前往任务目标。flag 前往旗标，stop 停止，config 设置。" }))
            throw new InvalidOperationException("无法注册 /qnav。");
        framework.Update += Update;
        pi.UiBuilder.Draw += DrawSettings;
        pi.UiBuilder.OpenConfigUi += OpenSettings;
        pi.UiBuilder.OpenMainUi += OpenSettings;
    }

    private void HandleCommand(string command, string arguments)
    {
        try
        {
            switch (arguments.Trim().ToLowerInvariant())
            {
                case "":
                case "quest":
                    Start(false);
                    break;
                case "flag":
                    Start(true);
                    break;
                case "stop":
                    var wasActive = active != null;
                    Stop();
                    Say(wasActive ? "已停止导航。" : "当前没有导航。");
                    break;
                case "config":
                    OpenSettings();
                    break;
                default:
                    Say("/qnav 前往任务目标，/qnav flag 前往旗标，/qnav stop 停止，/qnav config 设置。");
                    break;
            }
        }
        catch (Exception ex)
        {
            Fail(ex);
        }
    }

    private void Start(bool flag)
    {
        var player = objects.LocalPlayer;
        if (player == null || !CanNavigate() || conditions[ConditionFlag.Casting] || client.MapId == 0)
        {
            Say("当前角色状态无法开始导航。");
            return;
        }

        if (flag && !finder.HasLocalFlag())
        {
            Say("请在当前地图放置旗标。");
            return;
        }

        if (!nav.Ready)
        {
            Say("vnavmesh 寻路网格尚未就绪。");
            return;
        }

        Destination? target = flag
            ? nav.FlagPoint() is { } point ? new Destination(point, "地图旗标") : null
            : finder.Quest(player.Position);
        if (target == null)
        {
            Say(flag ? "旗标附近没有可用的寻路位置。" : "当前地图未找到任务目标，可追踪任务或放置旗标后再试。");
            return;
        }

        Stop();
        if (nav.Busy)
        {
            Say("vnavmesh 正在执行其他导航。");
            return;
        }

        var now = Environment.TickCount64;
        var session = new Session(target, client.TerritoryType, client.MapId, config.StopDistance, now)
        {
            QuestSequence = ReadQuestSequence(target.QuestId),
        };
        if (HasArrived(session, player.Position))
        {
            Say($"已在目标附近 · {target.Name}");
            return;
        }

        active = session;
        if (config.AutoMount && !conditions[ConditionFlag.Mounted] &&
            !conditions[ConditionFlag.Swimming] && !conditions[ConditionFlag.Diving] &&
            Vector3.DistanceSquared(player.Position, target.Position) > 35 * 35 &&
            TryAction(ActionType.GeneralAction, 9))
            session.MountUntil = now + 7_000;

        Status($"前往 · {target.Name}");
    }

    private void Update(IFramework source)
    {
        var now = Environment.TickCount64;
        if (active is not { } session || now < nextUpdate)
            return;

        nextUpdate = now + 200;
        try
        {
            Advance(session, now);
        }
        catch (Exception ex)
        {
            Fail(ex);
        }
    }

    private void Advance(Session session, long now)
    {
        var player = objects.LocalPlayer;
        if (player == null || !CanNavigate() || client.TerritoryType != session.Territory || client.MapId != session.Map)
        {
            Stop("区域或角色状态变化，已停止导航。");
            return;
        }

        if (now >= session.Deadline)
        {
            Stop("导航超时。");
            return;
        }

        if (session.QuestSequence is { } sequence && ReadQuestSequence(session.Target.QuestId) != sequence)
        {
            Stop("任务步骤已变化，已停止导航。");
            return;
        }

        if (HasArrived(session, player.Position))
        {
            Stop();
            Status($"已抵达 · {session.Target.Name}");
            return;
        }

        if (session.MountUntil != 0)
        {
            if (!conditions[ConditionFlag.Mounted] && now < session.MountUntil)
                return;
            session.MountUntil = 0;
        }

        if (conditions[ConditionFlag.Casting])
        {
            Stop("角色正在施法，已停止导航。");
            return;
        }

        if (session.Endpoint is { } endpoint)
        {
            if (Vector3.DistanceSquared(session.ProgressPosition, player.Position) >= 1)
            {
                session.ProgressPosition = player.Position;
                session.LastProgress = now;
            }

            if (!nav.IsFollowing(endpoint) || now - session.LastProgress >= 8_000)
                Retry(session, "移动中断或角色卡住。");
            return;
        }

        if (session.Plan is not { } task)
        {
            BeginPlan(session, player.Position, now);
            return;
        }

        if (!task.IsCompleted)
        {
            if (now >= session.PlanUntil)
                Retry(session, "计算路径超时。");
            return;
        }

        if (task.IsCanceled)
        {
            Retry(session, "路径计算已取消。");
            return;
        }

        var route = task.GetAwaiter().GetResult();
        ReleasePlan(session);
        if (route.Count == 0 || route.Any(point => !IsFinite(point)) || !HasArrived(session, route[^1]))
        {
            Retry(session, "没有找到可到达目标的完整路径。");
            return;
        }

        if (nav.Busy)
        {
            Stop("vnavmesh 正在执行其他导航。");
            return;
        }

        var travelEndpoint = route[^1];
        nav.Move(route, session.Fly);
        session.Endpoint = travelEndpoint;
        session.ProgressPosition = player.Position;
        session.LastProgress = now;
        if (config.UseSpeedActions && !conditions[ConditionFlag.Mounted] && !session.Fly)
            UseSpeedAction(player);
    }

    private unsafe void BeginPlan(Session session, Vector3 origin, long now)
    {
        if (!nav.Ready || nav.Busy)
        {
            Stop("vnavmesh 尚未就绪或正在执行其他导航。");
            return;
        }

        session.Fly = config.AllowFlight && conditions[ConditionFlag.Mounted] && Control.CanFly &&
            (!session.Retried || conditions[ConditionFlag.InFlight]);
        if (conditions[ConditionFlag.InFlight] && !session.Fly)
        {
            Stop("角色正在飞行，请开启飞行导航或落地后重试。");
            return;
        }

        var goal = nav.Project(session.Target.Position, session.Fly, session.Range);
        if (goal is not { } projected || !HasArrived(session, projected))
        {
            Retry(session, "目标附近没有可用的寻路位置。");
            return;
        }

        var cancellation = new CancellationTokenSource();
        session.Cancellation = cancellation;
        session.PlanUntil = now + 20_000;
        session.Plan = nav.Plan(origin, projected, session.Fly, cancellation.Token);
    }

    private void Retry(Session session, string reason)
    {
        if (!config.RetryWhenStuck || session.Retried ||
            (session.Endpoint is { } endpoint && nav.Busy && !nav.IsFollowing(endpoint)))
        {
            Stop(reason);
            return;
        }

        ReleasePlan(session);
        ReleaseMovement(session);
        session.Retried = true;
        Status($"{reason} 正在重新寻路。");
    }

    private bool CanNavigate() => client.IsLoggedIn && !client.IsPvP && !client.IsGPosing &&
        !conditions[ConditionFlag.Unconscious] && !conditions[ConditionFlag.InCombat] &&
        !conditions[ConditionFlag.BetweenAreas] && !conditions[ConditionFlag.BetweenAreas51] &&
        !conditions[ConditionFlag.Occupied] && !conditions[ConditionFlag.OccupiedInEvent] &&
        !conditions[ConditionFlag.OccupiedInQuestEvent] && !conditions[ConditionFlag.OccupiedInCutSceneEvent] &&
        !conditions[ConditionFlag.WatchingCutscene] && !conditions[ConditionFlag.WatchingCutscene78] &&
        !conditions[ConditionFlag.DutyRecorderPlayback];

    private static bool IsFinite(Vector3 point) =>
        float.IsFinite(point.X) && float.IsFinite(point.Y) && float.IsFinite(point.Z);

    private static bool HasArrived(Session session, Vector3 position) =>
        Vector3.DistanceSquared(position, session.Target.Position) <= session.Range * session.Range;

    private static unsafe byte? ReadQuestSequence(ushort id)
    {
        var manager = QuestManager.Instance();
        return id != 0 && manager != null && manager->IsQuestAccepted(id) ? QuestManager.GetQuestSequence(id) : null;
    }

    private static void UseSpeedAction(IPlayerCharacter player)
    {
        if (player.StatusList.Any(status => status.StatusId is 50 or 1199))
            return;
        // Peloton is a physical ranged role action.
        if (player.ClassJob.RowId is 23 or 31 or 38 && TryAction(ActionType.Action, 7557))
            return;
        TryAction(ActionType.GeneralAction, 4);
    }

    private static unsafe bool TryAction(ActionType type, uint id)
    {
        var actions = ActionManager.Instance();
        return actions != null && actions->GetActionStatus(type, id) == 0 && actions->UseAction(type, id);
    }

    private static void ReleasePlan(Session session)
    {
        var task = session.Plan;
        session.Plan = null;
        var cancellation = session.Cancellation;
        session.Cancellation = null;
        if (cancellation == null)
            return;
        if (task == null || task.IsCompleted)
        {
            _ = task?.Exception;
            cancellation.Dispose();
            return;
        }

        cancellation.Cancel();
        _ = task.ContinueWith(completed =>
        {
            _ = completed.Exception;
            cancellation.Dispose();
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    private void ReleaseMovement(Session session)
    {
        var endpoint = session.Endpoint;
        session.Endpoint = null;
        if (endpoint is { } owned && nav.IsFollowing(owned))
            nav.Stop();
    }

    private void Stop(string? message = null)
    {
        var session = active;
        active = null;
        if (session != null)
        {
            try { ReleasePlan(session); }
            finally { ReleaseMovement(session); }
        }

        if (message != null)
            Say(message);
    }

    private void Fail(Exception ex)
    {
        log.Error(ex, "QuestNavCN navigation failed");
        try { Stop(); }
        catch (Exception cleanup) { log.Error(cleanup, "QuestNavCN cleanup failed"); }
        Say("导航失败，请确认 vnavmesh CN 已启用并兼容，详情见 /xllog。");
    }

    private void Say(string text) => chat.Print("[任务导航] " + text);
    private void Status(string text)
    {
        if (config.PrintStatus)
            Say(text);
    }

    private void OpenSettings() => settingsOpen = true;

    private void DrawSettings()
    {
        if (!settingsOpen)
            return;

        ImGui.SetNextWindowSize(new Vector2(380, 245), ImGuiCond.FirstUseEver);
        if (ImGui.Begin("任务导航设置###QuestNavCNConfig", ref settingsOpen, ImGuiWindowFlags.NoCollapse))
        {
            Toggle("自动使用随机坐骑", config.AutoMount, value => config.AutoMount = value);
            Toggle("允许飞行", config.AllowFlight, value => config.AllowFlight = value);
            Toggle("自动使用冲刺或速行", config.UseSpeedActions, value => config.UseSpeedActions = value);
            Toggle("卡住或寻路失败时重试一次", config.RetryWhenStuck, value => config.RetryWhenStuck = value);
            Toggle("在聊天框显示导航进度", config.PrintStatus, value => config.PrintStatus = value);
            var distance = config.StopDistance;
            if (ImGui.SliderFloat("停止距离", ref distance, 1, 10, "%.1f"))
            {
                config.StopDistance = Math.Clamp(MathF.Round(distance * 2) / 2, 1, 10);
                pi.SavePluginConfig(config);
            }
        }
        ImGui.End();
    }

    private void Toggle(string label, bool value, Action<bool> setter)
    {
        if (!ImGui.Checkbox(label, ref value))
            return;
        setter(value);
        pi.SavePluginConfig(config);
    }

    public void Dispose()
    {
        framework.Update -= Update;
        pi.UiBuilder.Draw -= DrawSettings;
        pi.UiBuilder.OpenConfigUi -= OpenSettings;
        pi.UiBuilder.OpenMainUi -= OpenSettings;
        commands.RemoveHandler(Command);
        try { Stop(); }
        catch (Exception ex) { log.Error(ex, "QuestNavCN cleanup failed during unload"); }
    }
}
