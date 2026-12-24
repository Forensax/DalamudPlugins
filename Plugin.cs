using System.Numerics;
using Dalamud.Game.ClientState.Objects.SubKinds;
using Dalamud.Game.Command;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;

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
    private readonly NavexClient navex;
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

    private sealed class ActiveNavigation(NpcEntry entry, ulong planId, uint territory)
    {
        public NpcEntry Entry { get; } = entry;
        public ulong PlanId { get; } = planId;
        public uint Territory { get; } = territory;
        public NavexPlanState LastState { get; set; } = NavexPlanState.Planning;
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
        navex = new NavexClient(pi);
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
        var obj = catalog.FindLiveObject(entry.EntityId, entry.BaseId, entry.Position);
        if (obj == null)
        {
            Say($"未在附近找到 {entry.Name}。");
            return;
        }

        targets.Target = obj;
    }

    internal void NavigateTo(NpcEntry entry)
    {
        if (!client.IsLoggedIn)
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

        StopNavigation();

        try
        {
            var dest = entry.Position;
            var live = catalog.FindLiveObject(entry.EntityId, entry.BaseId, entry.Position);
            if (live != null)
                dest = live.Position;

            var planId = navex.MoveTo(dest, Config.NavigationMode, Config.StopDistance);
            if (planId == 0UL)
            {
                Say($"无法规划前往 {entry.Name} 的路径。");
                return;
            }

            active = new ActiveNavigation(entry, planId, client.TerritoryType);
            ActiveStatusText = $"正在前往：{entry.Name}";
            nextPollTick = Environment.TickCount64 + 150;
            SayStatus($"正在前往 {entry.Name}。");
        }
        catch (Exception ex)
        {
            log.Error(ex, "NpcNavigator MoveTo failed");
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

        nextPollTick = now + 200;

        if (!client.IsLoggedIn || client.TerritoryType != active.Territory)
        {
            StopNavigation();
            return;
        }

        try
        {
            var (state, _) = navex.GetPlanInfo(active.PlanId);
            active.LastState = state;

            switch (state)
            {
                case NavexPlanState.Planning:
                    ActiveStatusText = $"规划路径：{active.Entry.Name}";
                    break;
                case NavexPlanState.Ready:
                case NavexPlanState.Moving:
                    ActiveStatusText = $"正在前往：{active.Entry.Name}";
                    break;
                case NavexPlanState.Paused:
                    ActiveStatusText = $"已暂停：{active.Entry.Name}";
                    break;
                case NavexPlanState.Arrived:
                    var arrivedEntry = active.Entry;
                    StopNavigation($"已到达 {arrivedEntry.Name}。");
                    if (Config.AutoTargetOnArrival)
                    {
                        var live = catalog.FindLiveObject(arrivedEntry.EntityId, arrivedEntry.BaseId, arrivedEntry.Position);
                        if (live != null)
                            targets.Target = live;
                    }
                    break;
                case NavexPlanState.UserCanceled:
                    StopNavigation($"已取消前往 {active.Entry.Name}。");
                    break;
                case NavexPlanState.Canceled:
                case NavexPlanState.Invalid:
                    StopNavigation();
                    break;
                case NavexPlanState.PlanFailed:
                    StopNavigation($"前往 {active.Entry.Name} 规划失败。");
                    break;
                case NavexPlanState.StuckAborted:
                    StopNavigation($"前往 {active.Entry.Name} 时卡住中止。");
                    break;
            }
        }
        catch (Exception ex)
        {
            log.Error(ex, "NpcNavigator polling failed");
            StopNavigation();
        }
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
