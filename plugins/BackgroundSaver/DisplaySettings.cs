using System.Runtime.InteropServices;

namespace BackgroundSaver;

[StructLayout(LayoutKind.Sequential)]
public struct WindowPlacement
{
    public int Length, Flags, Show;
    public int MinX, MinY, MaxX, MaxY, Left, Top, Right, Bottom;
}

public sealed class Snapshot
{
    public Dictionary<string, uint> Settings { get; set; } = new();
    public string? MonitorDevice { get; set; }
    public WindowPlacement Placement { get; set; }
    public int ClientWidth { get; set; }
    public int ClientHeight { get; set; }
}

internal interface IGameDisplay
{
    bool TryRead(string key, out uint value);
    void Write(string key, uint value);
    uint Allowed(string key, uint value);
    bool Busy { get; }
    Snapshot ForRestoreMonitor(Snapshot original, string preference);
    string MonitorDevice { get; }
    bool OnOriginalMonitor(Snapshot snapshot);
    void MoveToOriginalMonitor(Snapshot snapshot);
    WindowPlacement Placement { get; set; }
    (int Width, int Height) Size { get; }
    void ChangeMode(uint mode, int width, int height, uint refresh);
}
