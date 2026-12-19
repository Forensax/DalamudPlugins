#nullable enable
using System;
using System.Linq;
using System.Collections.Generic;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Game.Command;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.ClientState.Objects.Enums;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game.Control;
using FFXIVClientStructs.FFXIV.Client.Game.UI;
using GameObject = FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject;
using Lumina.Data.Files;
using Lumina.Data.Parsing.Layer;
using Lumina.Excel.Sheets;
using static Lumina.Data.Parsing.Layer.LayerCommon;

namespace CityAether;

public sealed class Plugin : IDalamudPlugin
{
    private const string Command = "/cityaether";
    private readonly IDalamudPluginInterface pi;
    private readonly ICommandManager commands;
    private readonly IFramework framework;
    private readonly IClientState client;
    private readonly IObjectTable objects;
    private readonly ICondition condition;
    private readonly IDataManager data;
    private readonly IChatGui chat;
    private readonly IPluginLog log;
    private record Point(uint Id, uint Zone, Vector3 Pos, string Name, uint Next = 0);
    private readonly List<Point> points = new();
    private readonly HashSet<Point> failed = new();
    private Point? target;
    private uint zone;
    private bool active, moving, interacting;
    private long nextTick, deadline, lastMove;
    private Vector3 lastPos;
    private CancellationTokenSource? cancel;
    private Task<List<Vector3>>? route;
    private static long Now => Environment.TickCount64;

    public Plugin(IDalamudPluginInterface pi, ICommandManager commands, IFramework framework,
        IClientState client, IObjectTable objects, ICondition condition, IDataManager data,
        IChatGui chat, IPluginLog log)
    {
        this.pi = pi;
        this.commands = commands;
        this.framework = framework;
        this.client = client;
        this.objects = objects;
        this.condition = condition;
        this.data = data;
        this.chat = chat;
        this.log = log;
        commands.AddHandler(Command, new CommandInfo(Run) { HelpMessage = "开启本城晶体。list 查看进度，stop 停止。" });
        framework.Update += Update;
    }

    private void Say(string message) => chat.Print("[城内以太之晶] " + message);
    private static unsafe bool Open(uint id) => UIState.Instance()->IsAetheryteUnlocked(id);
    private bool Nav(string key) => pi.GetIpcSubscriber<bool>("vnavmesh." + key).InvokeFunc();
    private bool Busy() => Nav("Path.IsRunning") || Nav("SimpleMove.PathfindInProgress");

    private void LoadCity()
    {
        points.Clear();
        failed.Clear();
        zone = client.TerritoryType;
        ReadMap(data.GetExcelSheet<Aetheryte>(), path => data.GetFile<LgbFile>(path));
    }

    private void ReadMap(IEnumerable<Aetheryte> sheet, Func<string, LgbFile?> load)
    {
        var rows = sheet
            .Where(a => a.AethernetGroup != 0 && !a.IsAetheryte && !a.Invisible).ToArray();
        var group = rows.FirstOrDefault(a => a.Territory.RowId == zone);
        if (group.RowId == 0) return;
        var city = rows.Where(a => a.AethernetGroup == group.AethernetGroup).ToDictionary(a => a.RowId);
        var zones = city.Values.Select(a => a.Territory.RowId).ToHashSet();
        foreach (var area in city.Values.GroupBy(a => a.Territory.RowId))
        {
            var bg = area.First().Territory.Value.Bg.ExtractText();
            var map = load("bg/" + bg[..bg.LastIndexOf('/')] + "/planmap.lgb")
                ?? throw new InvalidOperationException(bg);
            foreach (var item in map.Layers.SelectMany(l => l.InstanceObjects))
            {
                var v = item.Transform.Translation;
                var pos = new Vector3(v.X, v.Y, v.Z);
                if (item.Object is AetheryteInstanceObject crystal &&
                    city.TryGetValue(crystal.ParentData.BaseId, out var row) && row.Territory.RowId == area.Key)
                    points.Add(new(row.RowId, area.Key, pos, row.AethernetName.Value.Name.ExtractText()));
                if (item.Object is ExitRangeInstanceObject exit && exit.ExitType == ExitType.ZoneLine &&
                    exit.TerritoryType != area.Key && zones.Contains(exit.TerritoryType))
                    points.Add(new(0, area.Key, pos, "分区通道", exit.TerritoryType));
            }
        }
        if (!city.Keys.All(id => points.Any(p => p.Id == id)))
            throw new InvalidOperationException("地图晶体数据不完整");
    }

    private Point[] Pending() => points.Where(p => p.Id != 0 && !Open(p.Id)).ToArray();

    private void Run(string command, string args)
    {
        try
        {
            switch (args.Trim().ToLowerInvariant())
            {
                case "stop": Stop("已停止。"); return;
                case "list": break;
                case "": case "start":
                    if (active) { Say("正在运行，输入 /cityaether stop 停止。"); return; }
                    break;
                default: Say("/cityaether 开始，list 查看进度，stop 停止。"); return;
            }
            if (!client.IsLoggedIn || objects.LocalPlayer == null) { Say("请先登录角色。"); return; }
            if (!active) LoadCity();
            if (points.Count == 0) { Say("此处没有受支持的城内晶体。"); return; }
            var left = Pending();
            if (left.Length == 0) { Say("本城晶体已全部开启。"); return; }
            if (args.Trim().Equals("list", StringComparison.OrdinalIgnoreCase))
            {
                foreach (var area in left.GroupBy(p => p.Zone))
                    Say((area.Key == client.TerritoryType ? "本区" : "其他分区") + "待开启 · " +
                        string.Join("、", area.Select(p => p.Name)));
                return;
            }
            if (Busy()) { Say("vnavmesh 正在执行其他移动。"); return; }
            active = true;
            deadline = Now + 90000;
            nextTick = 0;
            Say($"本城还有 {left.Length} 个晶体。输入 /cityaether stop 停止。");
        }
        catch (Exception e) { Error(e); }
    }

    private void ResetPath()
    {
        cancel?.Cancel();
        cancel?.Dispose();
        cancel = null;
        route = null;
        if (!moving) return;
        moving = false;
        pi.GetIpcSubscriber<object>("vnavmesh.Path.Stop").InvokeAction();
    }

    private void Finish(bool skip = false)
    {
        ResetPath();
        if (skip && target != null)
        {
            failed.Add(target);
            Say($"未能到达或开启「{target.Name}」，暂时跳过。");
        }
        target = null;
        interacting = false;
        deadline = Now + 90000;
        nextTick = Now + 800;
    }

    private void Stop(string? message = null)
    {
        active = false;
        try { Finish(); }
        catch (Exception ex) { log.Error(ex, "停止寻路失败"); Say("请检查 vnavmesh 是否仍在移动。"); }
        if (message != null) Say(message);
    }

    private void Error(Exception e)
    {
        log.Error(e, "城内以太之晶运行失败");
        Stop("运行失败，请检查 vnavmesh 和 /xllog。");
    }

    private void Update(IFramework _)
    {
        if (!active || Now < nextTick) return;
        nextTick = Now + 200;
        try { Tick(); }
        catch (Exception e) { Error(e); }
    }

    private unsafe void Tick()
    {
        if (!client.IsLoggedIn || condition[ConditionFlag.LoggingOut] || condition[ConditionFlag.InCombat] ||
            condition[ConditionFlag.Unconscious] || condition[ConditionFlag.Mounted] || client.IsPvP)
        { Stop("角色状态不允许寻路，已停止。"); return; }
        if (condition[ConditionFlag.BetweenAreas] || condition[ConditionFlag.BetweenAreas51] ||
            objects.LocalPlayer is not { } player)
        {
            ResetPath();
            if (Now > deadline) Stop("切换区域超时。");
            return;
        }
        if (client.TerritoryType != zone)
        {
            if (target?.Next != client.TerritoryType) { Stop("已离开预定路线。"); return; }
            zone = client.TerritoryType;
            Finish();
            return;
        }
        if (target is { Id: > 0 } done && Open(done.Id))
        {
            Say($"已开启「{done.Name}」。");
            Finish();
            return;
        }
        if (!condition[ConditionFlag.NormalConditions] || condition[ConditionFlag.Casting] ||
            condition[ConditionFlag.OccupiedInEvent] || condition[ConditionFlag.OccupiedInQuestEvent] ||
            condition[ConditionFlag.WatchingCutscene] || condition[ConditionFlag.Occupied])
        {
            if (moving || route != null) { Stop("角色忙碌，已停止。"); return; }
            if (Now > deadline) Stop("等待角色空闲超时。");
            return;
        }
        if (Now > deadline)
        {
            if (target == null) Stop("等待导航网格超时。");
            else Finish(true);
            return;
        }
        if (interacting) return;
        var pos = player.Position;
        if (target == null)
        {
            var left = Pending();
            if (left.Length == 0) { Stop("本城晶体已全部开启。"); return; }
            var local = left.Where(p => p.Zone == zone && !failed.Contains(p));
            var exits = points.Where(p => p.Zone == zone && p.Next != 0 && !failed.Contains(p)
                && left.Any(q => q.Zone == p.Next && !failed.Contains(q)));
            var pick = local.MinBy(p => Vector3.DistanceSquared(pos, p.Pos)) ??
                exits.MinBy(p => Vector3.DistanceSquared(pos, p.Pos));
            if (pick == null)
            {
                Stop($"剩余 {left.Length} 个。请用 /cityaether list 查看，换区或靠近后重新启动。");
                return;
            }
            if (!Nav("Nav.IsReady")) return;
            if (Busy()) { Stop("其他寻路任务正在运行。"); return; }
            target = pick;
            Say($"前往「{pick.Name}」。");
            cancel = new();
            route = pi.GetIpcSubscriber<Vector3, Vector3, bool, CancellationToken, Task<List<Vector3>>>(
                "vnavmesh.Nav.PathfindCancelable").InvokeFunc(pos, pick.Pos, false, cancel.Token);
            deadline = Now + 30000;
            return;
        }
        var p = target;
        if (p.Id != 0 && Vector3.Distance(pos, p.Pos) < 5)
        {
            var obj = objects.FirstOrDefault(o => o.ObjectKind == ObjectKind.Aetheryte &&
                o.BaseId == p.Id && o.IsTargetable && Vector3.Distance(pos, o.Position) < 3.3f);
            if (obj != null)
            {
                if (moving || route != null) { ResetPath(); nextTick = Now + 400; return; }
                interacting = true;
                deadline = Now + 15000;
                TargetSystem.Instance()->InteractWithObject((GameObject*)obj.Address, false);
                return;
            }
        }
        if (route != null)
        {
            if (!route.IsCompleted) return;
            if (!route.IsCompletedSuccessfully || route.Result.Count == 0)
            {
                if (route.Exception != null) log.Warning(route.Exception, "寻路失败");
                Finish(true);
                return;
            }
            if (Busy()) { Stop("其他寻路任务正在运行。"); return; }
            pi.GetIpcSubscriber<List<Vector3>, bool, object>("vnavmesh.Path.MoveTo").InvokeAction(route.Result, false);
            route = null;
            moving = true;
            lastPos = pos;
            lastMove = Now;
            deadline = Now + 180000;
            return;
        }
        if (Vector3.Distance(pos, lastPos) > 1) { lastPos = pos; lastMove = Now; }
        if (Now - lastMove > 10000) { Finish(true); return; }
        if (moving && !Nav("Path.IsRunning"))
        {
            moving = false;
            deadline = Now + 3000;
        }
    }

    public void Dispose()
    {
        framework.Update -= Update;
        commands.RemoveHandler(Command);
        Stop();
    }
}
