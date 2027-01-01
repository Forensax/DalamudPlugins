using System.Numerics;
using Dalamud.Game.ClientState.Objects.Enums;
using Dalamud.Plugin.Services;
using Lumina.Excel.Sheets;

namespace WalkParade;

internal readonly record struct CrystalEntry(
    ulong EntityId,
    uint BaseId,
    string Name,
    Vector3 Position,
    float Distance,
    bool IsBigCrystal);

internal readonly record struct ResolvedCenter(
    bool Found,
    Vector3 Position,
    string Label,
    string Error);

internal sealed class CrystalFinder(
    IObjectTable objectTable,
    ITargetManager targetManager,
    IDataManager dataManager)
{
    private readonly Dictionary<uint, (string Name, bool IsBig)> crystalMeta = BuildMetaCache(dataManager);

    private static Dictionary<uint, (string Name, bool IsBig)> BuildMetaCache(IDataManager dataManager)
    {
        var dict = new Dictionary<uint, (string, bool)>();
        var sheet = dataManager.GetExcelSheet<Aetheryte>();
        if (sheet == null)
            return dict;

        foreach (var row in sheet)
        {
            if (row.RowId == 0)
                continue;

            var placeName = row.PlaceName.ValueNullable?.Name.ExtractText() ?? string.Empty;
            var netName = row.AethernetName.ValueNullable?.Name.ExtractText() ?? string.Empty;
            var name = row.IsAetheryte
                ? (!string.IsNullOrWhiteSpace(placeName) ? placeName : netName)
                : (!string.IsNullOrWhiteSpace(netName) ? netName : placeName);

            dict[row.RowId] = (name.Trim(), row.IsAetheryte);
        }

        return dict;
    }

    public List<CrystalEntry> GetNearbyCrystals()
    {
        var list = new List<CrystalEntry>();
        var player = objectTable.LocalPlayer;
        if (player == null)
            return list;

        var playerPos = player.Position;
        foreach (var obj in objectTable)
        {
            if (obj.ObjectKind != ObjectKind.Aetheryte)
                continue;

            var isBig = false;
            var name = string.Empty;
            if (crystalMeta.TryGetValue(obj.BaseId, out var meta))
            {
                isBig = meta.IsBig;
                name = meta.Name;
            }

            if (string.IsNullOrWhiteSpace(name))
            {
                var objName = obj.Name.TextValue;
                name = string.IsNullOrWhiteSpace(objName) ? $"以太之晶 #{obj.BaseId}" : objName;
            }

            var dist = CircleMath.HorizontalDistance(playerPos, obj.Position);
            list.Add(new CrystalEntry(obj.EntityId, obj.BaseId, name, obj.Position, dist, isBig));
        }

        // 大水晶优先，其次按水平距离由近到远
        list.Sort((a, b) =>
        {
            var bigCmp = b.IsBigCrystal.CompareTo(a.IsBigCrystal);
            return bigCmp != 0 ? bigCmp : a.Distance.CompareTo(b.Distance);
        });
        return list;
    }

    public ResolvedCenter Resolve(Configuration config)
    {
        switch (config.CenterMode)
        {
            case CenterMode.AutoBigCrystal:
            {
                var crystals = GetNearbyCrystals();
                if (crystals.Count == 0)
                    return new ResolvedCenter(false, Vector3.Zero, "未找到", "附近未检测到水晶，请靠近大水晶或切换圆心模式");

                var picked = crystals[0];
                var prefix = picked.IsBigCrystal ? "[大]" : "[小]";
                return new ResolvedCenter(true, picked.Position, $"{prefix} {picked.Name}", string.Empty);
            }

            case CenterMode.SelectedAetheryte:
            {
                var crystals = GetNearbyCrystals();
                if (crystals.Count == 0)
                    return new ResolvedCenter(false, Vector3.Zero, "未找到", "附近未检测到水晶");

                if (config.SelectedAetheryteBaseId == 0)
                    return new ResolvedCenter(false, Vector3.Zero, "未选择", "请在「圆心」页选择一颗水晶");

                foreach (var c in crystals)
                {
                    if (c.BaseId == config.SelectedAetheryteBaseId)
                    {
                        var prefix = c.IsBigCrystal ? "[大]" : "[小]";
                        return new ResolvedCenter(true, c.Position, $"{prefix} {c.Name}", string.Empty);
                    }
                }

                return new ResolvedCenter(false, Vector3.Zero, "不在范围内", "所选水晶未在当前加载范围内");
            }

            case CenterMode.CurrentTarget:
            {
                var target = targetManager.Target;
                if (target == null)
                    return new ResolvedCenter(false, Vector3.Zero, "无目标", "请先选中一个目标作为圆心");

                var name = string.IsNullOrWhiteSpace(target.Name.TextValue) ? "当前目标" : target.Name.TextValue;
                return new ResolvedCenter(true, target.Position, name, string.Empty);
            }

            case CenterMode.CustomPoint:
            {
                if (!config.HasCustomCenter)
                    return new ResolvedCenter(false, Vector3.Zero, "未标定", "请在「圆心」页点击「设为当前位置」");

                var pos = new Vector3(config.CustomCenterX, config.CustomCenterY, config.CustomCenterZ);
                return new ResolvedCenter(true, pos, $"自定义 ({pos.X:F1}, {pos.Z:F1})", string.Empty);
            }

            default:
                return new ResolvedCenter(false, Vector3.Zero, "未知模式", "圆心模式无效");
        }
    }
}
