using System.Numerics;
using Dalamud.Game.ClientState.Objects.Enums;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using Lumina.Excel.Sheets;
using GameObject = FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject;
using NativeQuestLink = FFXIVClientStructs.FFXIV.Client.UI.Agent.QuestLinkMarker;

namespace QuestNavCN;

internal sealed record Destination(Vector3 Position, string Name, ushort QuestId = 0);

internal sealed class TargetFinder(IClientState client, IObjectTable objects, IDataManager data)
{
    private HashSet<uint>? questIcons;

    internal unsafe Destination? Quest(Vector3 origin)
    {
        var ui = UIState.Instance();
        var map = AgentMap.Instance();
        if (ui == null || map == null)
            return null;

        var levels = data.GetExcelSheet<Level>();
        ref var tracked = ref ui->QuestTodoList.Todo.TrackedQuests;
        // The journal orders tracked quests the same way as the duty list.
        for (var i = 0; i < Math.Min(tracked.Count, 30); i++)
        {
            ref var quest = ref tracked[i];
            if (quest.QuestId == 0)
                continue;

            var name = quest.Name.ToString();
            var questId = quest.QuestId;
            var nearestDistance = float.PositiveInfinity;
            Destination? nearest = null;
            var objectives = quest.Objectives;
            objectives = objectives[..Math.Clamp(quest.ObjectivesCount, 0, objectives.Length)];
            if (quest.CurrentObjective >= 0 && quest.CurrentObjective < objectives.Length)
                ReadObjective(ref objectives[quest.CurrentObjective]);
            if (nearest != null)
                return nearest;

            foreach (ref var objective in objectives)
                ReadObjective(ref objective);

            if (nearest == null && map->CurrentMapId == client.MapId)
                ReadLinks(map->MiniMapQuestLinkContainer.Markers, map->MiniMapQuestLinkContainer.MarkerCount);
            if (nearest == null && map->SelectedMapId == client.MapId)
                ReadLinks(map->MapQuestLinkContainer.Markers, map->MapQuestLinkContainer.MarkerCount);
            if (nearest != null)
                return nearest;

            void ReadObjective(ref QuestTodoList.TrackedQuest.QuestObjective objective)
            {
                if (objective.IsTodoChecked)
                    return;

                foreach (var entry in objective.LevelEntries)
                    AddLevel(entry.LevelId);
            }

            void ReadLinks(Span<NativeQuestLink> links, int count)
            {
                foreach (ref var link in links[..Math.Min(count, links.Length)])
                    if (link.Valid != 0 && link.QuestId == questId &&
                        (link.SourceMapId == 0 || link.SourceMapId == client.MapId) &&
                        (link.TargetMapId == 0 || link.TargetMapId == client.MapId))
                        AddLevel(link.LevelId);
            }

            void AddLevel(uint levelId)
            {
                if (levelId == 0 || !levels.TryGetRow(levelId, out var level) ||
                    level.Territory.RowId != client.TerritoryType || level.Map.RowId != client.MapId)
                    return;

                var point = LivePosition(level) ?? new Vector3(level.X, level.Y, level.Z);
                var distance = Vector3.DistanceSquared(origin, point);
                if (!float.IsFinite(distance) || distance >= nearestDistance)
                    return;

                nearestDistance = distance;
                nearest = new Destination(point, name, questId);
            }
        }

        return NearbyQuestObject(origin);
    }

    internal unsafe bool HasLocalFlag()
    {
        var map = AgentMap.Instance();
        return map != null && map->FlagMarkerCount != 0 &&
            map->FlagMapMarkers[0].TerritoryId == client.TerritoryType &&
            map->FlagMapMarkers[0].MapId == client.MapId;
    }

    private Vector3? LivePosition(Level level)
    {
        var point = new Vector3(level.X, level.Y, level.Z);
        var rowId = level.Object.RowId;
        if (rowId == 0)
            return null;

        var kind = ObjectKind.EventNpc;
        var secondaryId = 0u;
        if (level.Object.TryGetValue<EObj>(out var eventObject))
        {
            kind = ObjectKind.EventObj;
            secondaryId = eventObject.Data.RowId;
        }

        Vector3? nearest = null;
        var best = 20f * 20f;
        foreach (var obj in objects)
        {
            if (!obj.IsTargetable || obj.ObjectKind != kind ||
                (obj.BaseId != rowId && (secondaryId == 0 || obj.BaseId != secondaryId)))
                continue;

            var distance = Vector3.DistanceSquared(point, obj.Position);
            if (distance < best)
            {
                best = distance;
                nearest = obj.Position;
            }
        }

        return nearest;
    }

    private unsafe Destination? NearbyQuestObject(Vector3 origin)
    {
        questIcons ??= GetQuestIcons();
        Destination? nearest = null;
        var best = 60f * 60f;
        foreach (var obj in objects)
        {
            if (!obj.IsTargetable || obj.ObjectKind is not (ObjectKind.EventNpc or ObjectKind.EventObj) ||
                obj.Address == 0 || !questIcons.Contains(((GameObject*)obj.Address)->NamePlateIconId))
                continue;

            var distance = Vector3.DistanceSquared(origin, obj.Position);
            if (distance < best)
            {
                best = distance;
                nearest = new Destination(obj.Position, obj.Name.TextValue);
            }
        }

        return nearest;
    }

    private HashSet<uint> GetQuestIcons()
    {
        var ids = data.GetExcelSheet<Lumina.Excel.Sheets.Quest>()
            .Select(q => q.EventIconType.RowId).Where(id => id != 0).ToHashSet();
        var icons = new HashSet<uint>();
        foreach (var style in data.GetExcelSheet<EventIconType>())
        {
            if (!ids.Contains(style.RowId) || style.NpcIconAvailable == 0)
                continue;

            for (var offset = 0u; offset < style.IconRange; offset++)
                icons.Add(style.NpcIconAvailable + offset);
        }

        foreach (var style in data.GetExcelSheet<EventIconType>())
            icons.Remove(style.NpcIconInvalid);
        return icons;
    }
}
