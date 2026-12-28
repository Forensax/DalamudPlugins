using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.ClientState.Objects.SubKinds;
using Dalamud.Game.Command;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using DalamudPlugins.Shared.Navex;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.Control;
using FFXIVClientStructs.FFXIV.Client.Game.UI;
using Lumina.Excel.Sheets;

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
    private readonly IDataManager data;
    private readonly IChatGui chat;
    private readonly IPluginLog log;
    private readonly Configuration config;
    private readonly TargetFinder finder;
    private readonly NavexIpc nav;
    private readonly Dictionary<uint, string> mountNames = new();
    private List<(uint Id, string Name)> unlockedMounts = [];
    private string mountSearch = string.Empty;
    private bool settingsOpen;
    private Session? active;
    private Destination? lastArea;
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
        public ulong PlanId { get; set; }
        public bool Moving { get; set; }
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
        this.data = data;
        this.chat = chat;
        this.log = log;
        config = pi.GetPluginConfig() as Configuration ?? new Configuration();
        config.StopDistance = float.IsFinite(config.StopDistance) ? Math.Clamp(config.StopDistance, 1, 10) : 3;
        finder = new TargetFinder(client, objects, data);
        nav = new NavexIpc(pi);
        LoadMountNames();

        if (!commands.AddHandler(Command, new CommandInfo(HandleCommand)
            { HelpMessage = "前往任务目标。next 下一个搜索圈，flag 前往旗标，stop 停止，config 设置。" }))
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
                case "next":
                    Start(false, true);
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
                    Say("/qnav 前往任务目标，/qnav next 下一个搜索圈，/qnav flag 前往旗标，/qnav stop 停止，/qnav config 设置。");
                    break;
            }
        }
        catch (Exception ex)
        {
            Fail(ex);
        }
    }

    private void Start(bool flag, bool next = false)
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

        Destination? target = null;
        if (!flag)
        {
            target = finder.Quest(player.Position, out var otherMap, next ? lastArea : null);
            if (target == null)
            {
                Stop(otherMap
                    ? "当前任务目标在其他地图，请换区或切换楼层后再导航。"
                    : "无法定位当前任务目标，请确认任务追踪或使用 /qnav flag。");
                return;
            }
        }

        if (next && target?.Radius == 0)
        {
            Say("当前任务没有搜索范围。");
            return;
        }

        if (!nav.IsReady)
        {
            Say("Navex 寻路网格尚未就绪。");
            return;
        }

        if (target == null)
        {
            if (nav.ResolveFlag() is not { } point)
            {
                Say("旗标附近没有可用的寻路位置。");
                return;
            }
            target = new Destination(point, "地图旗标");
        }

        Stop();
        if (nav.CurrentPlanId != 0)
        {
            Say("Navex 正在执行其他导航。");
            return;
        }

        var range = config.StopDistance;
        if (target.Radius > 0)
        {
            lastArea = target;
            var extent = target.Radius * 0.6f;
            if (nav.GroundReady && nav.NearestGround(target.Position, new(extent, 30, extent)) is { } ground)
            {
                var offset = new Vector2(ground.X - target.Position.X, ground.Z - target.Position.Z).Length();
                if (offset <= extent)
                {
                    range = Math.Min(range, target.Radius - offset);
                    target = target with { Position = ground };
                }
            }
            range = Math.Min(range, target.Radius * 0.8f);
        }
        else
            lastArea = null;

        var now = Environment.TickCount64;
        var session = new Session(target, client.TerritoryType, client.MapId, range, now)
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
            TrySummonMount())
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

        if (session.Moving)
        {
            TrackMovement(session, player.Position, now);
            return;
        }

        if (session.PlanId == 0)
        {
            BeginPlan(session, player.Position, now);
            return;
        }

        var info = nav.GetPlanInfo(session.PlanId);
        var state = info.State;
        var destination = info.Destination;
        if (state == NavexPlanState.Planning)
        {
            if (now >= session.PlanUntil)
                Retry(session, "计算路径超时。");
            return;
        }

        if (state is NavexPlanState.Canceled or NavexPlanState.UserCanceled or NavexPlanState.Invalid)
        {
            Stop("Navex 导航计划已取消或失效。");
            return;
        }

        if (state != NavexPlanState.Ready || destination is not { } endpoint || !HasArrived(session, endpoint))
        {
            Retry(session, "没有找到可到达目标的完整路径。");
            return;
        }

        if (nav.CurrentPlanId != 0)
        {
            Stop("Navex 正在执行其他导航。");
            return;
        }

        if (!nav.ExecutePlan(session.PlanId))
        {
            Retry(session, "Navex 未能开始移动。");
            return;
        }

        session.Moving = true;
        session.ProgressPosition = player.Position;
        session.LastProgress = now;
        if (config.UseSpeedActions && !conditions[ConditionFlag.Mounted] && !session.Fly)
            UseSpeedAction(player);
    }

    private void TrackMovement(Session session, Vector3 position, long now)
    {
        var current = nav.CurrentPlanId;
        if (current == session.PlanId)
        {
            if (Vector3.DistanceSquared(session.ProgressPosition, position) >= 1)
            {
                session.ProgressPosition = position;
                session.LastProgress = now;
            }

            if (now - session.LastProgress < 8_000)
                return;

            if (nav.GetPlanInfo(session.PlanId).State == NavexPlanState.Paused)
            {
                session.LastProgress = now;
                return;
            }

            Retry(session, "移动中断或角色卡住。");
            return;
        }

        if (current != 0)
        {
            Stop("Navex 已由其他导航接管。");
            return;
        }

        var state = nav.GetPlanInfo(session.PlanId).State;
        if (state is NavexPlanState.Canceled or NavexPlanState.UserCanceled or NavexPlanState.Invalid)
        {
            Stop("Navex 导航计划已取消或失效。");
            return;
        }

        Retry(session, state == NavexPlanState.Arrived ? "角色停在设定距离之外。" : "移动中断或角色卡住。");
    }

    private unsafe void BeginPlan(Session session, Vector3 origin, long now)
    {
        if (nav.CurrentPlanId != 0)
        {
            Stop("Navex 正在执行其他导航。");
            return;
        }

        var airborne = conditions[ConditionFlag.InFlight];
        session.Fly = config.AllowFlight && conditions[ConditionFlag.Mounted] && Control.CanFly &&
            (!session.Retried || airborne) && nav.FlightReady;
        if (airborne && !session.Fly)
        {
            Stop("角色正在飞行，请确认已开启飞行导航且 Navex 飞行网格已就绪，或落地后重试。");
            return;
        }

        if (!session.Fly && !nav.GroundReady)
        {
            Stop("Navex 地面寻路网格尚未就绪。");
            return;
        }

        // Keep the chosen endpoint slightly inside the requested stop distance.
        session.PlanId = nav.CreatePlan(origin, session.Target.Position, session.Fly ? NavexMoveMode.Flight : NavexMoveMode.Ground, Math.Max(0, session.Range - 0.5f));
        if (session.PlanId == 0)
        {
            Retry(session, "Navex 未能创建导航计划。");
            return;
        }

        session.PlanUntil = now + 20_000;
    }

    private void Retry(Session session, string reason)
    {
        if (!config.RetryWhenStuck || session.Retried)
        {
            Stop(reason);
            return;
        }

        ReleasePlan(session);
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

    private void LoadMountNames()
    {
        var sheet = data.GetExcelSheet<Mount>();
        foreach (var row in sheet)
        {
            if (row.RowId == 0 || row.Order < 0)
                continue;
            var name = row.Singular.ExtractText();
            if (!string.IsNullOrWhiteSpace(name))
                mountNames[row.RowId] = name;
        }
    }

    private unsafe void RefreshUnlockedMounts()
    {
        var list = new List<(uint Id, string Name, short Order)>();
        var state = client.IsLoggedIn ? PlayerState.Instance() : null;
        if (state != null)
        {
            var sheet = data.GetExcelSheet<Mount>();
            foreach (var row in sheet)
            {
                if (row.RowId == 0 || row.Order < 0 || !state->IsMountUnlocked(row.RowId))
                    continue;
                if (!mountNames.TryGetValue(row.RowId, out var name))
                    continue;
                list.Add((row.RowId, name, row.Order));
            }
        }
        list.Sort((a, b) =>
        {
            var orderCmp = a.Order.CompareTo(b.Order);
            return orderCmp != 0 ? orderCmp : string.Compare(a.Name, b.Name, StringComparison.CurrentCulture);
        });
        unlockedMounts = list.ConvertAll(x => (x.Id, x.Name));
    }

    private string GetMountLabel(uint mountId) =>
        mountId == 0
            ? "随机坐骑"
            : mountNames.TryGetValue(mountId, out var name) ? name : $"未知坐骑 (#{mountId})";

    private unsafe bool TrySummonMount()
    {
        if (config.MountId == 0)
            return TryAction(ActionType.GeneralAction, 9);

        var state = PlayerState.Instance();
        if (state != null && state->IsMountUnlocked(config.MountId) &&
            TryAction(ActionType.Mount, config.MountId))
            return true;

        Status($"无法召唤指定坐骑「{GetMountLabel(config.MountId)}」，已改为随机坐骑。");
        return TryAction(ActionType.GeneralAction, 9);
    }

    private static unsafe bool TryAction(ActionType type, uint id)
    {
        var actions = ActionManager.Instance();
        return actions != null && actions->GetActionStatus(type, id) == 0 && actions->UseAction(type, id);
    }

    private void ReleasePlan(Session session)
    {
        var planId = session.PlanId;
        session.PlanId = 0;
        session.Moving = false;
        if (planId != 0)
            nav.ReleasePlan(planId);
    }

    private void Stop(string? message = null)
    {
        var session = active;
        active = null;
        if (session != null)
            ReleasePlan(session);

        if (message != null)
            Say(message);
    }

    private void Fail(Exception ex)
    {
        log.Error(ex, "QuestNavCN navigation failed");
        try { Stop(); }
        catch (Exception cleanup) { log.Error(cleanup, "QuestNavCN cleanup failed"); }
        Say("导航失败，请确认 Navex 已启用并兼容，详情见 /xllog。");
    }

    private void Say(string text) => chat.Print("[任务导航] " + text);
    private void Status(string text)
    {
        if (config.PrintStatus)
            Say(text);
    }

    private void OpenSettings()
    {
        settingsOpen = true;
        RefreshUnlockedMounts();
    }

    private void DrawSettings()
    {
        if (!settingsOpen)
            return;

        ImGui.SetNextWindowSize(new Vector2(400, 290), ImGuiCond.FirstUseEver);
        if (ImGui.Begin("任务导航设置###QuestNavCNConfig", ref settingsOpen, ImGuiWindowFlags.NoCollapse))
        {
            Toggle("自动上坐骑", config.AutoMount, value => config.AutoMount = value);
            if (config.AutoMount)
            {
                ImGui.Indent();
                DrawMountSelector();
                ImGui.Unindent();
            }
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

    private void DrawMountSelector()
    {
        var label = GetMountLabel(config.MountId);
        ImGui.SetNextItemWidth(220);
        if (!ImGui.BeginCombo("坐骑", label))
            return;

        if (ImGui.IsWindowAppearing())
            RefreshUnlockedMounts();

        ImGui.SetNextItemWidth(-1);
        ImGui.InputTextWithHint("##MountSearch", "搜索坐骑名称", ref mountSearch, 64);
        ImGui.Separator();

        var isRandom = config.MountId == 0;
        if (ImGui.Selectable("随机坐骑", isRandom))
        {
            config.MountId = 0;
            pi.SavePluginConfig(config);
        }
        if (isRandom)
            ImGui.SetItemDefaultFocus();

        if (!client.IsLoggedIn)
        {
            ImGui.TextDisabled("登录后可选择已解锁坐骑");
        }
        else if (unlockedMounts.Count == 0)
        {
            ImGui.TextDisabled("未读取到已解锁坐骑");
        }
        else
        {
            var query = mountSearch.Trim();
            foreach (var (id, name) in unlockedMounts)
            {
                if (query.Length > 0 && !name.Contains(query, StringComparison.OrdinalIgnoreCase))
                    continue;
                var selected = config.MountId == id;
                if (ImGui.Selectable($"{name}##mount_{id}", selected))
                {
                    config.MountId = id;
                    pi.SavePluginConfig(config);
                }
                if (selected)
                    ImGui.SetItemDefaultFocus();
            }
        }

        ImGui.EndCombo();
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
