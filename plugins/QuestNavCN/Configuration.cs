using Dalamud.Configuration;

namespace QuestNavCN;

public sealed class Configuration : IPluginConfiguration
{
    public int Version { get; set; } = 1;
    public bool AutoMount { get; set; }
    public bool AllowFlight { get; set; }
    public bool UseSpeedActions { get; set; }
    public bool RetryWhenStuck { get; set; } = true;
    public bool PrintStatus { get; set; } = true;
    public float StopDistance { get; set; } = 3;
}
