using System.Numerics;
using Dalamud.Game.ClientState.Objects.Enums;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using Lumina.Excel.Sheets;
using NativeQuestLink = FFXIVClientStructs.FFXIV.Client.UI.Agent.QuestLinkMarker;

namespace QuestNavCN;

internal sealed record Destination(Vector3 Position, string Name, ushort QuestId = 0, float Radius = 0);

internal sealed class TargetFinder(IClientState client, IObjectTable objects, IDataManager data)
{
    internal unsafe Destination? Quest(Vector3 origin, out bool otherMap, Destination? previous = null)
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
            var areas = new List<Destination>();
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
                {
                    if (entry.Radius > 1 && float.IsFinite(entry.Radius))
                    {
                        var center = new Vector3(entry.X, entry.Y, entry.Z);
                        if (entry.LevelId != 0 && levels.TryGetRow(entry.LevelId, out var row))
                        {
                            if (IsOtherMap(row.Territory.RowId, row.Map.RowId))
                            {
                                remote = true;
                                continue;
                            }
                            if (row.Territory.RowId == client.TerritoryType && row.Map.RowId == client.MapId)
                            {
                                AddArea(center == Vector3.Zero ? new(row.X, row.Y, row.Z) : center, entry.Radius);
                                continue;
                            }
                        }
                        if (objective.TerritoryTypeId == client.TerritoryType && objective.MapId == client.MapId)
                            AddArea(center, entry.Radius);
                        continue;
                    }
                    AddLevel(entry.LevelId);
                }
            }

            // Some search areas exist only in the active quest's map overlay.
            if (!remote && nearest == null && areas.Count == 0 && (pending || objectives.Length == 0))
            {
                var overlay = FFXIVClientStructs.FFXIV.Client.Game.UI.Map.Instance();
                if (overlay != null)
                {
                    foreach (ref var group in overlay->QuestMarkers)
                    {
                        if (group.ObjectiveId != questId && group.ObjectiveId != 0x10000u + questId)
                            continue;
                        foreach (var marker in group.MarkerData)
                        {
                            if (marker.TerritoryTypeId == client.TerritoryType && marker.MapId == client.MapId &&
                                (marker.Flags & 1) == 0 && marker.Radius > 1)
                                AddArea(marker.Position, marker.Radius);
                        }
                    }
                }
            }

            // Quest links identify the quest, but cannot override a known objective map.
            if (!remote && nearest == null && areas.Count == 0 && map->CurrentMapId == client.MapId)
                ReadLinks(map->MiniMapQuestLinkContainer.Markers, map->MiniMapQuestLinkContainer.MarkerCount);
            if (!remote && nearest == null && areas.Count == 0 && map->SelectedMapId == client.MapId)
                ReadLinks(map->MapQuestLinkContainer.Markers, map->MapQuestLinkContainer.MarkerCount);
            if (areas.Count > 0)
            {
                // Keep game order stable when cycling, even after the player moves.
                var index = previous?.QuestId == questId
                    ? areas.FindIndex(a => a.Position == previous.Position) : -1;
                if (index < 0)
                    index = areas.IndexOf(areas.MinBy(a => Vector3.DistanceSquared(origin, a.Position))!);
                else
                    index = (index + 1) % areas.Count;
                return areas[index] with { Name = $"{name} · 搜索范围 {index + 1}/{areas.Count}" };
            }
            if (nearest != null)
                return nearest;
            if (remote)
            {
                otherMap = true;
                continue;
            }
            if (pending)
            {
                otherMap = false;
                return null;
            }

            void AddArea(Vector3 center, float radius)
            {
                if (!float.IsFinite(radius) || !float.IsFinite(Vector3.DistanceSquared(origin, center)) ||
                    center == Vector3.Zero || areas.Any(a => a.Position == center))
                    return;
                areas.Add(new Destination(center, name, questId, radius));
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

                // Only range markers use Level.Radius as a search radius. Other
                // Level types also store unrelated values in this column.
                if (level.Type == 40 && level.Radius > 1)
                {
                    AddArea(new(level.X, level.Y, level.Z), level.Radius);
                    return;
                }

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
