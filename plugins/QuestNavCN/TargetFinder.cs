using System.Numerics;
using Dalamud.Game.ClientState.Objects.Enums;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using Lumina.Excel.Sheets;
using NativeQuestLink = FFXIVClientStructs.FFXIV.Client.UI.Agent.QuestLinkMarker;

namespace QuestNavCN;

internal sealed record Destination(Vector3 Position, string Name, ushort QuestId = 0);

internal sealed class TargetFinder(IClientState client, IObjectTable objects, IDataManager data)
{
    internal unsafe Destination? Quest(Vector3 origin, out bool otherMap)
    {
        otherMap = false;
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
            var remote = false;
            var pending = false;
            var objectives = quest.Objectives;
            objectives = objectives[..Math.Clamp(quest.ObjectivesCount, 0, objectives.Length)];
            // A current objective on another map takes precedence over local siblings.
            var current = quest.CurrentObjective;
            if (current >= 0 && current < objectives.Length && !objectives[current].IsTodoChecked)
                objectives = objectives.Slice(current, 1);

            foreach (ref var objective in objectives)
            {
                if (objective.IsTodoChecked)
                    continue;

                pending = true;
                if (IsOtherMap(objective.TerritoryTypeId, objective.MapId))
                {
                    remote = true;
                    continue;
                }

                foreach (var entry in objective.LevelEntries)
                    AddLevel(entry.LevelId);
            }

            // Quest links identify the quest, but cannot override a known objective map.
            if (!remote && nearest == null && map->CurrentMapId == client.MapId)
                ReadLinks(map->MiniMapQuestLinkContainer.Markers, map->MiniMapQuestLinkContainer.MarkerCount);
            if (!remote && nearest == null && map->SelectedMapId == client.MapId)
                ReadLinks(map->MapQuestLinkContainer.Markers, map->MapQuestLinkContainer.MarkerCount);
            if (nearest != null)
                return nearest;
            if (pending || remote)
            {
                otherMap = remote;
                return null;
            }

            void ReadLinks(Span<NativeQuestLink> links, int count)
            {
                foreach (ref var link in links[..Math.Min(count, links.Length)])
                {
                    if (link.Valid == 0 || link.QuestId != questId ||
                        (link.SourceMapId != 0 && link.SourceMapId != client.MapId))
                        continue;
                    if (link.TargetMapId != 0 && link.TargetMapId != client.MapId)
                    {
                        remote = true;
                        continue;
                    }
                    AddLevel(link.LevelId);
                }
            }

            void AddLevel(uint levelId)
            {
                if (levelId == 0 || !levels.TryGetRow(levelId, out var level))
                    return;
                if (IsOtherMap(level.Territory.RowId, level.Map.RowId))
                {
                    remote = true;
                    return;
                }
                if (level.Territory.RowId == 0 || level.Map.RowId == 0)
                    return;

                var point = LivePosition(level) ?? new Vector3(level.X, level.Y, level.Z);
                var distance = Vector3.DistanceSquared(origin, point);
                if (!float.IsFinite(distance) || distance >= nearestDistance)
                    return;

                nearestDistance = distance;
                nearest = new Destination(point, name, questId);
            }
        }

        return null;
    }

    private bool IsOtherMap(uint territory, uint map) =>
        (territory != 0 && territory != client.TerritoryType) || (map != 0 && map != client.MapId);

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
}
