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
    uint SecondaryBaseId,
    uint EntityId,
    ushort ObjectIndex,
    nint Address,
    Vector3 Position,
    Vector2? MapCoord,
    float Distance,
    bool IsLoaded,
    bool IsTargetable,
    ObjectKind Kind)
{
    public string RowKey => IsLoaded
        ? $"o:{ObjectIndex}:{BaseId}:{Address:X}"
        : $"m:{(int)Kind}:{BaseId}:{Position.X:F1}:{Position.Y:F1}:{Position.Z:F1}";
}

internal sealed record StaticEntryInfo(
    uint BaseId,
    uint SecondaryBaseId,
    string Name,
    string Title,
    Vector3 Position,
    Vector2? MapCoord,
    ObjectKind Kind);

internal sealed class NpcCatalog(IClientState client, IObjectTable objects, IDataManager data)
{
    /// <summary>
    /// FFXIV 中本地静态 EventNpc/EventObj 共享哨兵 EntityId = 0xE0000000，不可用于唯一标识。
    /// </summary>
    private const uint LocalEntityIdSentinel = 0xE0000000u;

    private const float UnloadedHideRadius = 55f;

    private (uint Territory, uint Map) cachedKey;
    private List<StaticEntryInfo> cachedMapEntries = [];
    private readonly Dictionary<uint, (string Name, string Title)> residentCache = [];
    private readonly Dictionary<uint, string> eobjNameCache = [];
    private uint cachedMapRowId;
    private Map? cachedMapSheetRow;

    internal void InvalidateCache()
    {
        cachedKey = default;
        cachedMapEntries = [];
        cachedMapRowId = 0;
        cachedMapSheetRow = null;
    }

    internal List<NpcEntry> GetNearbyNpcs(Vector3 playerPos, Configuration config, string filter)
    {
        var list = new List<(NpcEntry Entry, int Score)>();
        var map = GetCurrentMap();
        var trimmed = filter.Trim();
        var hasFilter = trimmed.Length > 0;

        foreach (var obj in objects)
        {
            var isEventNpc = obj.ObjectKind == ObjectKind.EventNpc;
            var isEventObj = obj.ObjectKind == ObjectKind.EventObj;
            var isBattleNpc = obj.ObjectKind == ObjectKind.BattleNpc;

            if (!isEventNpc &&
                !(config.IncludeEventObj && isEventObj) &&
                !(config.IncludeBattleNpc && isBattleNpc))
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

            var score = hasFilter ? FuzzyMatcher.Score(trimmed, name, title) : 1;
            if (score <= 0)
                continue;

            var pos = obj.Position;
            var dist = Vector3.Distance(playerPos, pos);
            list.Add((new NpcEntry(
                Name: name,
                Title: title,
                BaseId: obj.BaseId,
                SecondaryBaseId: 0,
                EntityId: SanitizeEntityId(obj.EntityId),
                ObjectIndex: obj.ObjectIndex,
                Address: obj.Address,
                Position: pos,
                MapCoord: ToMapCoord(pos, map),
                Distance: dist,
                IsLoaded: true,
                IsTargetable: obj.IsTargetable,
                Kind: obj.ObjectKind), score));
        }

        return FinalizeResults(list, hasFilter, config.DeduplicateByName);
    }

    internal List<NpcEntry> GetMapNpcs(Vector3 playerPos, Configuration config, string filter)
    {
        var key = (client.TerritoryType, client.MapId);
        if (key != cachedKey)
        {
            cachedKey = key;
            cachedMapEntries = BuildMapCache(key.Item1, key.Item2);
        }

        var trimmed = filter.Trim();
        var liveByKey = new Dictionary<(ObjectKind Kind, uint BaseId), List<IGameObject>>();
        foreach (var obj in objects)
        {
            if (obj.ObjectKind is not (ObjectKind.EventNpc or ObjectKind.EventObj) || obj.BaseId == 0)
                continue;

            var dictKey = (obj.ObjectKind, obj.BaseId);
            if (!liveByKey.TryGetValue(dictKey, out var bucket))
            {
                bucket = [];
                liveByKey[dictKey] = bucket;
            }
            bucket.Add(obj);
        }

        var list = new List<(NpcEntry Entry, int Score)>(cachedMapEntries.Count + 16);
        var matchedAddresses = new HashSet<nint>();
        var hasFilter = trimmed.Length > 0;
        foreach (var info in cachedMapEntries)
        {
            if (info.Kind == ObjectKind.EventObj && !config.IncludeEventObj)
                continue;

            var matchedLive = MatchLive(liveByKey, info);
            if (matchedLive != null)
                matchedAddresses.Add(matchedLive.Address);

            var score = hasFilter ? FuzzyMatcher.Score(trimmed, info.Name, info.Title) : 1;
            if (score <= 0)
                continue;

            if (matchedLive != null && config.OnlyTargetable && !matchedLive.IsTargetable)
                continue;

            var pos = matchedLive?.Position ?? info.Position;
            var dist = Vector3.Distance(playerPos, pos);
            if (matchedLive == null && config.HideUnloadedNearby && dist <= UnloadedHideRadius)
                continue;

            list.Add((new NpcEntry(
                Name: info.Name,
                Title: info.Title,
                BaseId: info.BaseId,
                SecondaryBaseId: info.SecondaryBaseId,
                EntityId: matchedLive != null ? SanitizeEntityId(matchedLive.EntityId) : 0u,
                ObjectIndex: matchedLive?.ObjectIndex ?? 0,
                Address: matchedLive?.Address ?? 0,
                Position: pos,
                MapCoord: info.MapCoord,
                Distance: dist,
                IsLoaded: matchedLive != null,
                IsTargetable: matchedLive?.IsTargetable ?? true,
                Kind: info.Kind), score));
        }

        // 合并当前已加载但未出现在静态 Level 表中的动态 NPC / 互动点（例如脚本生成的任务互动点、MapId=0 记录等）
        var map = GetCurrentMap();
        foreach (var obj in objects)
        {
            if (matchedAddresses.Contains(obj.Address))
                continue;

            var isEventNpc = obj.ObjectKind == ObjectKind.EventNpc;
            var isEventObj = obj.ObjectKind == ObjectKind.EventObj;
            if (!isEventNpc && !(config.IncludeEventObj && isEventObj))
                continue;

            if (config.OnlyTargetable && !obj.IsTargetable)
                continue;

            var name = obj.Name.TextValue;
            if (string.IsNullOrWhiteSpace(name))
                continue;

            var title = isEventNpc && obj.BaseId != 0 ? GetResident(obj.BaseId).Title : string.Empty;
            var score = hasFilter ? FuzzyMatcher.Score(trimmed, name, title) : 1;
            if (score <= 0)
                continue;

            var pos = obj.Position;
            var dist = Vector3.Distance(playerPos, pos);
            list.Add((new NpcEntry(
                Name: name,
                Title: title,
                BaseId: obj.BaseId,
                SecondaryBaseId: 0,
                EntityId: SanitizeEntityId(obj.EntityId),
                ObjectIndex: obj.ObjectIndex,
                Address: obj.Address,
                Position: pos,
                MapCoord: ToMapCoord(pos, map),
                Distance: dist,
                IsLoaded: true,
                IsTargetable: obj.IsTargetable,
                Kind: obj.ObjectKind), score));
        }

        return FinalizeResults(list, hasFilter, config.DeduplicateByName);
    }

    internal IGameObject? FindLiveObject(NpcEntry entry)
    {
        // 1. 若有真实网络 EntityId（非 0xE0000000），优先按 EntityId + BaseId 精确匹配
        if (entry.EntityId != 0 && entry.EntityId != LocalEntityIdSentinel)
        {
            foreach (var obj in objects)
            {
                if (obj.EntityId == entry.EntityId &&
                    obj.BaseId == entry.BaseId &&
                    obj.ObjectKind == entry.Kind &&
                    obj.IsTargetable)
                    return obj;
            }
        }

        // 2. 按 ObjectIndex + Address + BaseId + Kind 精确匹配当前已加载实体
        if (entry.IsLoaded && entry.ObjectIndex < objects.Length)
        {
            var indexed = objects[entry.ObjectIndex];
            if (indexed != null &&
                indexed.IsTargetable &&
                indexed.ObjectKind == entry.Kind &&
                indexed.BaseId == entry.BaseId &&
                (entry.Address == 0 || indexed.Address == entry.Address) &&
                string.Equals(indexed.Name.TextValue, entry.Name, StringComparison.Ordinal))
                return indexed;
        }

        // 3. 回退：按 Kind + BaseId（含 EObj DataId 兜底或名称兜底）选取距记录坐标最近的实体
        IGameObject? nearest = null;
        var bestSq = 25f * 25f;
        foreach (var obj in objects)
        {
            if (obj.ObjectKind != entry.Kind || !obj.IsTargetable)
                continue;

            var matchedId = entry.BaseId != 0
                ? obj.BaseId == entry.BaseId || (entry.SecondaryBaseId != 0 && obj.BaseId == entry.SecondaryBaseId)
                : string.Equals(obj.Name.TextValue, entry.Name, StringComparison.Ordinal);

            if (!matchedId)
                continue;

            var dSq = Vector3.DistanceSquared(entry.Position, obj.Position);
            if (dSq < bestSq)
            {
                bestSq = dSq;
                nearest = obj;
            }
        }

        return nearest;
    }

    private static IGameObject? MatchLive(
        Dictionary<(ObjectKind Kind, uint BaseId), List<IGameObject>> liveByKey,
        StaticEntryInfo info)
    {
        IGameObject? best = null;
        var bestDistSq = 18f * 18f;

        TryCandidates((info.Kind, info.BaseId));
        if (info.SecondaryBaseId != 0 && info.SecondaryBaseId != info.BaseId)
            TryCandidates((info.Kind, info.SecondaryBaseId));

        return best;

        void TryCandidates((ObjectKind Kind, uint BaseId) key)
        {
            if (!liveByKey.TryGetValue(key, out var candidates))
                return;

            foreach (var c in candidates)
            {
                var dSq = Vector3.DistanceSquared(info.Position, c.Position);
                if (dSq < bestDistSq)
                {
                    bestDistSq = dSq;
                    best = c;
                }
            }
        }
    }

    private static uint SanitizeEntityId(uint entityId) =>
        entityId == LocalEntityIdSentinel ? 0u : entityId;

    private List<StaticEntryInfo> BuildMapCache(uint territoryId, uint mapId)
    {
        var result = new List<StaticEntryInfo>();
        if (territoryId == 0)
            return result;

        var levels = data.GetExcelSheet<Level>();
        if (levels == null)
            return result;

        var map = GetCurrentMap();
        var exactMatches = new List<(Level Level, ObjectKind Kind, uint SecondaryId)>();
        var fallbackMatches = new List<(Level Level, ObjectKind Kind, uint SecondaryId)>();

        foreach (var level in levels)
        {
            if (level.Territory.RowId != territoryId || level.Object.RowId == 0)
                continue;

            ObjectKind kind;
            uint secondaryId = 0;
            if (level.Object.TryGetValue<ENpcBase>(out _))
            {
                kind = ObjectKind.EventNpc;
            }
            else if (level.Object.TryGetValue<EObj>(out var eobj))
            {
                kind = ObjectKind.EventObj;
                secondaryId = eobj.Data.RowId;
            }
            else
            {
                continue;
            }

            if (level.Map.RowId == mapId)
                exactMatches.Add((level, kind, secondaryId));
            else if (level.Map.RowId == 0)
                fallbackMatches.Add((level, kind, secondaryId));
        }

        var source = exactMatches.Count > 0 ? exactMatches : fallbackMatches;
        // 仅在单地图区域（Map.RowId==0 不会跨层混入）额外补入未标记 MapId 的 EObj/ENpc 记录
        var includeUnmapped = exactMatches.Count > 0 && fallbackMatches.Count > 0 && IsSingleMapTerritory(territoryId);
        var combined = includeUnmapped ? [.. exactMatches, .. fallbackMatches] : source;
        var seen = new HashSet<(ObjectKind Kind, uint BaseId, int X, int Z)>();

        foreach (var (level, kind, secondaryId) in combined)
        {
            var baseId = level.Object.RowId;
            var pos = new Vector3(level.X, level.Y, level.Z);
            var key = (kind, baseId, (int)MathF.Round(pos.X), (int)MathF.Round(pos.Z));
            if (!seen.Add(key))
                continue;

            string name;
            var title = string.Empty;
            if (kind == ObjectKind.EventNpc)
            {
                var resident = GetResident(baseId);
                name = resident.Name;
                title = resident.Title;
            }
            else
            {
                name = GetEObjName(baseId);
                if (string.IsNullOrWhiteSpace(name) && secondaryId != 0)
                    name = GetEObjName(secondaryId);
            }

            if (string.IsNullOrWhiteSpace(name))
                continue;

            result.Add(new StaticEntryInfo(
                BaseId: baseId,
                SecondaryBaseId: secondaryId,
                Name: name,
                Title: title,
                Position: pos,
                MapCoord: ToMapCoord(pos, map),
                Kind: kind));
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

    private bool IsSingleMapTerritory(uint territoryId)
    {
        var maps = data.GetExcelSheet<Map>();
        if (maps == null)
            return false;

        var count = 0;
        foreach (var m in maps)
        {
            if (m.TerritoryType.RowId == territoryId && ++count > 1)
                return false;
        }
        return count <= 1;
    }

    private string GetEObjName(uint baseId)
    {
        if (eobjNameCache.TryGetValue(baseId, out var cached))
            return cached;

        var sheet = data.GetExcelSheet<EObjName>();
        var name = sheet != null && sheet.TryGetRow(baseId, out var row)
            ? row.Singular.ExtractText()
            : string.Empty;

        eobjNameCache[baseId] = name;
        return name;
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

    private static List<NpcEntry> FinalizeResults(List<(NpcEntry Entry, int Score)> scored, bool sortByScore, bool deduplicate)
    {
        if (sortByScore)
        {
            scored.Sort((a, b) =>
            {
                var cmp = b.Score.CompareTo(a.Score);
                return cmp != 0 ? cmp : a.Entry.Distance.CompareTo(b.Entry.Distance);
            });
        }
        else
        {
            scored.Sort((a, b) => a.Entry.Distance.CompareTo(b.Entry.Distance));
        }

        var result = new List<NpcEntry>(scored.Count);
        if (deduplicate)
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (entry, _) in scored)
            {
                if (seen.Add(entry.Name))
                    result.Add(entry);
            }
        }
        else
        {
            foreach (var (entry, _) in scored)
                result.Add(entry);
        }

        return result;
    }
}
