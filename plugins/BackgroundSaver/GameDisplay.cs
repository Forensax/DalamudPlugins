using System.Runtime.InteropServices;
using Dalamud.Game.Config;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.System.Framework;

namespace BackgroundSaver;

internal sealed unsafe class GameDisplay(IGameConfig config) : IGameDisplay
{
    private static Framework* Game => Framework.Instance();
    private static EnvironmentManager* Manager => Game != null && Game->EnvironmentManager != null
        ? Game->EnvironmentManager : throw new InvalidOperationException("显示服务未就绪");
    private static nint Window => Game != null && Game->GameWindow != null && Game->GameWindow->WindowHandle != 0
        ? Game->GameWindow->WindowHandle : throw new InvalidOperationException("游戏窗口未就绪");

    public bool TryRead(string key, out uint value) => config.System.TryGet(key, out value);
    public void Write(string key, uint value) => config.System.Set(key, value);
    public uint Allowed(string key, uint value) =>
        config.System.TryGetProperties(key, out UIntConfigProperties? limits) && limits != null
            ? Math.Clamp(value, limits.Minimum, limits.Maximum) : value;
    public bool Busy => Manager->UpdateOpCount != 0;

    public WindowPlacement Placement
    {
        get
        {
            var p = new WindowPlacement { Length = sizeof(WindowPlacement) };
            if (!GetWindowPlacement(Window, ref p)) throw new InvalidOperationException("无法读取窗口位置");
            return p;
        }
        set
        {
            value.Length = sizeof(WindowPlacement);
            if (!SetWindowPlacement(Window, ref value)) throw new InvalidOperationException("无法恢复窗口位置");
        }
    }

    public (int Width, int Height) Size
    {
        get
        {
            if (!GetClientRect(Window, out var rect)) throw new InvalidOperationException("无法读取窗口客户区");
            return (rect.Right - rect.Left, rect.Bottom - rect.Top);
        }
    }

    public void ChangeMode(uint mode, int width, int height, uint refresh)
    {
        var manager = Manager;
        manager->SetWindowMode(mode);
        if (mode == 0) manager->SetWindowModeWindowed(checked((short)width), checked((short)height));
        if (mode == 1) manager->SetWindowModeFullscreen(checked((short)width), checked((short)height), checked((short)refresh));
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect { public int Left, Top, Right, Bottom; }
    [DllImport("user32")] private static extern bool GetClientRect(nint window, out Rect rect);
    [DllImport("user32")] private static extern bool GetWindowPlacement(nint window, ref WindowPlacement placement);
    [DllImport("user32")] private static extern bool SetWindowPlacement(nint window, ref WindowPlacement placement);
}
