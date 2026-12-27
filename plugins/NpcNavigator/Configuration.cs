using Dalamud.Configuration;

namespace NpcNavigator;

public sealed class Configuration : IPluginConfiguration
{
    public int Version { get; set; } = 1;

    /// <summary>
    /// 对应 Navex.Core.Navigation.Enums.NavigationMode：0 = 混合，1 = 仅地面，2 = 仅飞行。
    /// </summary>
    public int NavigationMode { get; set; }

    public float StopDistance { get; set; } = 3.0f;

    public bool IncludeEventObj { get; set; } = true;

    public bool IncludeBattleNpc { get; set; }

    public bool OnlyTargetable { get; set; } = true;

    public bool HideUnloadedNearby { get; set; } = true;

    public bool DeduplicateByName { get; set; }

    public bool AutoTargetOnArrival { get; set; } = true;

    public bool ShowInfoInList { get; set; } = true;

    public bool PrintChatStatus { get; set; } = true;
}
