using System.Numerics;
using Dalamud.Game.ClientState.Objects.Enums;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Plugin.Services;
using Dalamud.Utility;
using Lumina.Excel.Sheets;

namespace NpcNavigator;

internal sealed record NpcEntry(
    string Name,
    string Title,
    uint BaseId,
    uint EntityId,
    Vector3 Position,
    Vector2? MapCoord,
    float Distance,
    bool IsLoaded,
    bool IsTargetable,
    ObjectKind Kind)
{
    public string RowKey => EntityId != 0 ? $"e:{EntityId}" : $"m:{BaseId}:{Position.X:F1}:{Position.Y:F1}:{Position.Z:F1}";
}

internal sealed record StaticNpcInfo(
    uint BaseId,
    string Name,
    string Title,
    Vector3 Position,
    Vector2? MapCoord);

internal sealed class NpcCatalog(IClientState client, IObjectTable objects, IDataManager data)
{
    private const float UnloadedHideRadius = 55f;

    private (uint Territory, uint Map) cachedKey;
    private List<StaticNpcInfo> cachedMapNpcs = [];
    private readonly Dictionary<uint, (string Name, string Title)> residentCache = [];
    private uint cachedMapRowId;
    private Map? cachedMapSheetRow;

    internal void InvalidateCache()
    {
        cachedKey = default;
        cachedMapNpcs = [];
        cachedMapRowId = 0;
        cachedMapSheetRow = null;
    }

    internal List<NpcEntry> GetNearbyNpcs(Vector3 playerPos, Configuration config, string filter)
    {
        var list = new List<NpcEntry>();
        var map = GetCurrentMap();
        var trimmed = filter.Trim();

        foreach (var obj in objects)
        {
            var isEventNpc = obj.ObjectKind == ObjectKind.EventNpc;
            var isBattleNpc = obj.ObjectKind == ObjectKind.BattleNpc;
            if (!isEventNpc && !(config.IncludeBattleNpc && isBattleNpc))
                continue;

            if (config.OnlyTargetable && !obj.IsTargetable)
                continue;

            var name = obj.Name.TextValue;
            if (string.IsNullOrWhiteSpace(name))
                continue;

            var title = string.Empty;
            if (isEventNpc && obj.BaseId != 0)
            {
                var resident = GetResident(obj.BaseId);
                title = resident.Title;
            }

            if (trimmed.Length > 0 &&
                !name.Contains(trimmed, StringComparison.OrdinalIgnoreCase) &&
                !title.Contains(trimmed, StringComparison.OrdinalIgnoreCase))
                continue;

            var pos = obj.Position;
            var dist = Vector3.Distance(playerPos, pos);
            list.Add(new NpcEntry(
                Name: name,
                Title: title,
                BaseId: obj.BaseId,
                EntityId: obj.EntityId,
                Position: pos,
                MapCoord: ToMapCoord(pos, map),
                Distance: dist,
                IsLoaded: true,
                IsTargetable: obj.IsTargetable,
                Kind: obj.ObjectKind));
        }

        list.Sort((a, b) => a.Distance.CompareTo(b.Distance));

        if (config.DeduplicateByName)
            return Deduplicate(list);

        return list;
    }

    internal List<NpcEntry> GetMapNpcs(Vector3 playerPos, Configuration config, string filter)
    {
        var key = (client.TerritoryType, client.MapId);
        if (key != cachedKey)
        {
            cachedKey = key;
            cachedMapNpcs = BuildMapCache(key.Item1, key.Item2);
        }

        var trimmed = filter.Trim();
        var liveByBaseId = new Dictionary<uint, List<IGameObject>>();
        foreach (var obj in objects)
        {
            if (obj.ObjectKind != ObjectKind.EventNpc || obj.BaseId == 0)
                continue;

            if (!liveByBaseId.TryGetValue(obj.BaseId, out var bucket))
            {
                bucket = [];
                liveByBaseId[obj.BaseId] = bucket;
            }
            bucket.Add(obj);
        }

        var list = new List<NpcEntry>(cachedMapNpcs.Count);
        foreach (var info in cachedMapNpcs)
        {
            if (trimmed.Length > 0 &&
                !info.Name.Contains(trimmed, StringComparison.OrdinalIgnoreCase) &&
                !info.Title.Contains(trimmed, StringComparison.OrdinalIgnoreCase))
                continue;

            IGameObject? matchedLive = null;
            if (liveByBaseId.TryGetValue(info.BaseId, out var candidates))
            {
                var bestDistSq = 18f * 18f;
                foreach (var c in candidates)
                {
                    var dSq = Vector3.DistanceSquared(info.Position, c.Position);
                    if (dSq < bestDistSq)
                    {
                        bestDistSq = dSq;
                        matchedLive = c;
                    }
                }
            }

            if (matchedLive != null && config.OnlyTargetable && !matchedLive.IsTargetable)
                continue;

            var pos = matchedLive?.Position ?? info.Position;
            var dist = Vector3.Distance(playerPos, pos);
            if (matchedLive == null && config.HideUnloadedNearby && dist <= UnloadedHideRadius)
                continue;

            list.Add(new NpcEntry(
                Name: info.Name,
                Title: info.Title,
                BaseId: info.BaseId,
                EntityId: matchedLive?.EntityId ?? 0,
                Position: pos,
                MapCoord: info.MapCoord,
                Distance: dist,
                IsLoaded: matchedLive != null,
                IsTargetable: matchedLive?.IsTargetable ?? true,
                Kind: ObjectKind.EventNpc));
        }

        list.Sort((a, b) => a.Distance.CompareTo(b.Distance));

        if (config.DeduplicateByName)
            return Deduplicate(list);

        return list;
    }

    internal IGameObject? FindLiveObject(uint entityId, uint baseId, Vector3 fallbackPos)
    {
        if (entityId != 0)
        {
            foreach (var obj in objects)
            {
                if (obj.EntityId == entityId && obj.IsTargetable)
                    return obj;
            }
        }

        if (baseId == 0)
            return null;

        IGameObject? nearest = null;
        var bestSq = 25f * 25f;
        foreach (var obj in objects)
        {
            if (obj.ObjectKind != ObjectKind.EventNpc || obj.BaseId != baseId || !obj.IsTargetable)
                continue;

            var dSq = Vector3.DistanceSquared(fallbackPos, obj.Position);
            if (dSq < bestSq)
            {
                bestSq = dSq;
                nearest = obj;
            }
        }

        return nearest;
    }

    private List<StaticNpcInfo> BuildMapCache(uint territoryId, uint mapId)
    {
        var result = new List<StaticNpcInfo>();
        if (territoryId == 0)
            return result;

        var levels = data.GetExcelSheet<Level>();
        if (levels == null)
            return result;

        var map = GetCurrentMap();
        var exactMatches = new List<Level>();
        var fallbackMatches = new List<Level>();

        foreach (var level in levels)
        {
            if (level.Territory.RowId != territoryId)
                continue;

            if (level.Object.RowId == 0 || !level.Object.TryGetValue<ENpcBase>(out _))
                continue;

            if (level.Map.RowId == mapId)
                exactMatches.Add(level);
            else if (level.Map.RowId == 0)
                fallbackMatches.Add(level);
        }

        var source = exactMatches.Count > 0 ? exactMatches : fallbackMatches;
        var seen = new HashSet<(uint BaseId, int X, int Z)>();

        foreach (var level in source)
        {
            var baseId = level.Object.RowId;
            var pos = new Vector3(level.X, level.Y, level.Z);
            var key = (baseId, (int)MathF.Round(pos.X), (int)MathF.Round(pos.Z));
            if (!seen.Add(key))
                continue;

            var resident = GetResident(baseId);
            if (string.IsNullOrWhiteSpace(resident.Name))
                continue;

            result.Add(new StaticNpcInfo(
                BaseId: baseId,
                Name: resident.Name,
                Title: resident.Title,
                Position: pos,
                MapCoord: ToMapCoord(pos, map)));
        }

        return result;
    }

    private (string Name, string Title) GetResident(uint baseId)
    {
        if (residentCache.TryGetValue(baseId, out var cached))
            return cached;

        var sheet = data.GetExcelSheet<ENpcResident>();
        if (sheet != null && sheet.TryGetRow(baseId, out var row))
        {
            var info = (row.Singular.ExtractText(), row.Title.ExtractText());
            residentCache[baseId] = info;
            return info;
        }

        var empty = (string.Empty, string.Empty);
        residentCache[baseId] = empty;
        return empty;
    }

    private Map? GetCurrentMap()
    {
        var mapId = client.MapId;
        if (mapId == 0)
            return null;

        if (mapId == cachedMapRowId)
            return cachedMapSheetRow;

        var sheet = data.GetExcelSheet<Map>();
        cachedMapRowId = mapId;
        cachedMapSheetRow = sheet != null && sheet.TryGetRow(mapId, out var row) ? row : null;
        return cachedMapSheetRow;
    }

    private static Vector2? ToMapCoord(Vector3 worldPos, Map? map)
    {
        if (map is not { SizeFactor: > 0 } m)
            return null;

        var x = MapUtil.ConvertWorldCoordXZToMapCoord(worldPos.X, m.SizeFactor, m.OffsetX);
        var y = MapUtil.ConvertWorldCoordXZToMapCoord(worldPos.Z, m.SizeFactor, m.OffsetY);
        return new Vector2(x, y);
    }

    private static List<NpcEntry> Deduplicate(List<NpcEntry> sorted)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var deduped = new List<NpcEntry>(sorted.Count);
        foreach (var entry in sorted)
        {
            if (seen.Add(entry.Name))
                deduped.Add(entry);
        }
        return deduped;
    }
}
