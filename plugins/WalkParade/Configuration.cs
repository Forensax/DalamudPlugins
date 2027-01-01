using Dalamud.Configuration;

namespace WalkParade;

public enum CenterMode
{
    AutoBigCrystal = 0,
    SelectedAetheryte = 1,
    CurrentTarget = 2,
    CustomPoint = 3,
}

public enum WalkDirection
{
    Clockwise = 0,
    CounterClockwise = 1,
}

public enum UserInputBehavior
{
    Yield = 0,
    Stop = 1,
}

[Serializable]
public sealed class Configuration : IPluginConfiguration
{
    public const float MinRadius = 2.0f;
    public const float MaxRadius = 40.0f;

    public int Version { get; set; } = 1;

    // 路径设置
    public CenterMode CenterMode { get; set; } = CenterMode.AutoBigCrystal;
    public uint SelectedAetheryteBaseId { get; set; }
    public float CustomCenterX { get; set; }
    public float CustomCenterY { get; set; }
    public float CustomCenterZ { get; set; }
    public bool HasCustomCenter { get; set; }

    public float Radius { get; set; } = 8.0f;
    public WalkDirection Direction { get; set; } = WalkDirection.Clockwise;

    // 行走与控制
    public bool ForceWalkMode { get; set; } = true;
    public bool RestoreWalkOnStop { get; set; } = true;
    public bool SmoothTurnInStandardMode { get; set; } = true;
    public UserInputBehavior OnUserInput { get; set; } = UserInputBehavior.Yield;

    // 安全与辅助
    public bool StopOnZoneChange { get; set; } = true;
    public bool PauseWhenBusy { get; set; } = true;
    public int StuckStopSeconds { get; set; } = 0; // 0 = 仅提示，不自动停止
    public bool ShowRingPreview { get; set; } = true;

    public void Sanitize()
    {
        if (!Enum.IsDefined(CenterMode))
            CenterMode = CenterMode.AutoBigCrystal;
        if (!Enum.IsDefined(Direction))
            Direction = WalkDirection.Clockwise;
        if (!Enum.IsDefined(OnUserInput))
            OnUserInput = UserInputBehavior.Yield;

        Radius = float.IsFinite(Radius)
            ? Math.Clamp(Radius, MinRadius, MaxRadius)
            : 8.0f;

        if (!float.IsFinite(CustomCenterX)) CustomCenterX = 0f;
        if (!float.IsFinite(CustomCenterY)) CustomCenterY = 0f;
        if (!float.IsFinite(CustomCenterZ)) CustomCenterZ = 0f;

        StuckStopSeconds = Math.Clamp(StuckStopSeconds, 0, 60);
    }
}
