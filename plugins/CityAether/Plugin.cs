#nullable enable
using System;
using System.Linq;
using System.Collections.Generic;
using System.Numerics;
using Dalamud.Game.Command;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.ClientState.Objects.Enums;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using DalamudPlugins.Shared.Navex;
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
    private readonly NavexIpc navex;
    private record Point(uint Id, uint Zone, Vector3 Pos, string Name, uint Next = 0, uint EventId = 0);
    private readonly List<Point> points = new();
    private readonly HashSet<Point> failed = new();
    private Point? target;
    private uint zone;
    private bool wind;
    private string Complete => wind ? "本区野外风脉泉已全部开启，任务奖励另计。" : "本城晶体已全部开启。";
    private bool active, moving, interacting;
    private long nextTick, deadline, lastMove;
    private Vector3 lastPos;
    private ulong planId;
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
        navex = new NavexIpc(pi);
        commands.AddHandler(Command, new CommandInfo(Run) { HelpMessage = "城内开启晶体，野外开启风脉泉。list 查看进度，stop 停止。" });
        framework.Update += Update;
    }

    private void Say(string message) => chat.Print("[城内以太之晶] " + message);
    private static unsafe bool Open(Point p) => p.EventId != 0
        ? FFXIVClientStructs.FFXIV.Client.Game.UI.PlayerState.Instance()->IsAetherCurrentUnlocked(p.Id)
        : UIState.Instance()->IsAetheryteUnlocked(p.Id);
    private bool Busy() => navex.CurrentPlanIdSafe() != 0UL;

    private void LoadArea()
    {
        points.Clear();
        failed.Clear();
        zone = client.TerritoryType;
        var set = data.GetExcelSheet<AetherCurrentCompFlgSet>().FirstOrDefault(s => s.Territory.RowId == zone);
        wind = set.RowId != 0;
        if (wind)
        {
            ReadCurrents(set, data.GetExcelSheet<Level>());
            return;
        }
        ReadMap(data.GetExcelSheet<Aetheryte>(), path => data.GetFile<LgbFile>(path));
    }

    private void ReadCurrents(AetherCurrentCompFlgSet set, IEnumerable<Level> levels)
    {
        // The unlock flag uses AetherCurrent.RowId, while the live object uses EObj.RowId.
        var remaining = new HashSet<uint>();
        foreach (var current in set.AetherCurrents)
            if (current.RowId != 0 && current.Value.Quest.RowId == 0)
                remaining.Add(current.RowId);
        if (remaining.Count == 0) return;

        foreach (var level in levels)
        {
            if (level.Type != 45 || level.Territory.RowId != zone ||
                !level.Object.TryGetValue<EObj>(out var obj) || !remaining.Remove(obj.Data.RowId)) continue;
            var map = Dalamud.Utility.MapUtil.WorldToMap(new Vector2(level.X, level.Z), level.Map.Value);
            points.Add(new(obj.Data.RowId, zone, new(level.X, level.Y, level.Z),
                $"风脉泉 (X {map.X:F1}, Y {map.Y:F1})", EventId: obj.RowId));
            if (remaining.Count == 0) return;
        }
        throw new InvalidOperationException("风脉泉地图数据不完整");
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

    private Point[] Pending() => points.Where(p => p.Id != 0 && !Open(p)).ToArray();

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
            if (!active) LoadArea();
            if (points.Count == 0) { Say(wind ? "本区没有可直接共鸣的野外风脉泉。" : "此处没有可开启的晶体或风脉泉。"); return; }
            var left = Pending();
            if (left.Length == 0) { Say(Complete); return; }
            if (args.Trim().Equals("list", StringComparison.OrdinalIgnoreCase))
            {
                foreach (var area in left.GroupBy(p => p.Zone))
                    Say((area.Key == client.TerritoryType ? "本区" : "其他分区") + "待开启 · " +
                        string.Join("、", area.Select(p => p.Name)));
                return;
            }
            if (!navex.GetStatus().Available) { Say("未检测到 Navex 插件，请确认已安装并启用 Navex。"); return; }
            if (Busy()) { Say("Navex 正在执行其他导航。"); return; }
            active = true;
            deadline = Now + 90000;
            nextTick = 0;
            Say((wind ? $"本区还有 {left.Length} 个野外风脉泉。" : $"本城还有 {left.Length} 个晶体。") +
                "输入 /cityaether stop 停止。");
        }
        catch (Exception e) { Error(e); }
    }

    private void ResetPath()
    {
        var id = planId;
        planId = 0UL;
        moving = false;
        if (id != 0UL)
            navex.ReleasePlan(id);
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
        catch (Exception ex) { log.Error(ex, "停止寻路失败"); Say("请检查 Navex 是否仍在移动。"); }
        if (message != null) Say(message);
    }

    private void Error(Exception e)
    {
        log.Error(e, "城内以太之晶运行失败");
        Stop("运行失败，请检查 Navex 和 /xllog。");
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
        if (target is { Id: > 0 } done && Open(done))
        {
            Say($"已开启「{done.Name}」。");
            Finish();
            return;
        }
        if (!condition[ConditionFlag.NormalConditions] || condition[ConditionFlag.Casting] ||
            condition[ConditionFlag.OccupiedInEvent] || condition[ConditionFlag.OccupiedInQuestEvent] ||
            condition[ConditionFlag.WatchingCutscene] || condition[ConditionFlag.Occupied])
        {
            if (moving || planId != 0UL) { Stop("角色忙碌，已停止。"); return; }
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
            if (left.Length == 0) { Stop(Complete); return; }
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
            var status = navex.GetStatus();
            if (!status.Available) { Stop("未检测到 Navex 插件，已停止。"); return; }
            if (!status.IsReady && !status.GroundReady) return;
            if (Busy()) { Stop("Navex 正在执行其他导航。"); return; }
            target = pick;
            Say($"前往「{pick.Name}」。");
            var tolerance = pick.Next != 0 ? 0.5f : 1.5f;
            planId = navex.CreatePlan(pos, pick.Pos, NavexMoveMode.Ground, tolerance);
            if (planId == 0UL) { Finish(true); return; }
            deadline = Now + 30000;
            return;
        }
        var p = target;
        if (p.Id != 0 && Vector3.Distance(pos, p.Pos) < 5)
        {
            var obj = objects.FirstOrDefault(o =>
                (p.EventId != 0 ? o.ObjectKind == ObjectKind.EventObj && o.BaseId == p.EventId
                                : o.ObjectKind == ObjectKind.Aetheryte && o.BaseId == p.Id) &&
                o.IsTargetable && Vector3.Distance(pos, o.Position) < 3.3f);
            if (obj != null)
            {
                if (moving || planId != 0UL) { ResetPath(); nextTick = Now + 400; return; }
                interacting = true;
                deadline = Now + 15000;
                TargetSystem.Instance()->InteractWithObject((GameObject*)obj.Address, false);
                return;
            }
        }
        if (planId == 0UL) return;
        if (!moving)
        {
            var info = navex.GetPlanInfo(planId);
            switch (info.State)
            {
                case NavexPlanState.Planning:
                    return;
                case NavexPlanState.Ready:
                    if (info.TotalSteps <= 0) { Finish(true); return; }
                    if (Busy()) { Stop("Navex 正在执行其他导航。"); return; }
                    if (!navex.ExecutePlan(planId)) { Finish(true); return; }
                    moving = true;
                    lastPos = pos;
                    lastMove = Now;
                    deadline = Now + (wind ? 600000 : 180000);
                    return;
                case NavexPlanState.Canceled:
                case NavexPlanState.UserCanceled:
                    Stop("Navex 导航已取消。");
                    return;
                default:
                    Finish(true);
                    return;
            }
        }
        var current = navex.CurrentPlanId;
        if (current == planId)
        {
            if (Vector3.Distance(pos, lastPos) > 1) { lastPos = pos; lastMove = Now; }
            if (Now - lastMove > 10000)
            {
                if (navex.GetPlanInfo(planId).State == NavexPlanState.Paused)
                {
                    lastMove = Now;
                    return;
                }
                Finish(true);
            }
            return;
        }
        if (current != 0UL) { Stop("Navex 已由其他导航接管。"); return; }
        var state = navex.GetPlanInfo(planId).State;
        if (state is NavexPlanState.Canceled or NavexPlanState.UserCanceled)
        {
            Stop("Navex 导航已取消。");
            return;
        }
        if (state == NavexPlanState.Arrived)
        {
            ResetPath();
            deadline = Now + 3000;
            return;
        }
        Finish(true);
    }

    public void Dispose()
    {
        framework.Update -= Update;
        commands.RemoveHandler(Command);
        Stop();
    }
}
