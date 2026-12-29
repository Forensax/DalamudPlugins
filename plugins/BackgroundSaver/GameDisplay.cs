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

    private static nint CurrentMonitor => MonitorFromWindow(Window, 2);
    public string MonitorDevice => Info(CurrentMonitor).Device;

    private static MonitorInfo Info(nint monitor)
    {
        var info = new MonitorInfo { Length = Marshal.SizeOf<MonitorInfo>() };
        if (!GetMonitorInfo(monitor, ref info)) throw new InvalidOperationException("无法读取显示器信息");
        return info;
    }

    private static nint OriginalMonitor(Snapshot snapshot)
    {
        if (snapshot.MonitorDevice is { Length: > 0 } device)
        {
            nint found = 0;
            // Do not let exceptions unwind through a native enumeration callback.
            EnumDisplayMonitors(0, 0, (handle, _, _, _) =>
            {
                var info = new MonitorInfo { Length = Marshal.SizeOf<MonitorInfo>() };
                if (!GetMonitorInfo(handle, ref info) ||
                    !string.Equals(info.Device, device, StringComparison.OrdinalIgnoreCase)) return true;
                found = handle;
                return false;
            }, 0);
            if (found != 0) return found;
            throw new InvalidOperationException($"原显示器 {device} 未连接，请接回后输入 /bgsaver off");
        }

        // Versions 1.1 and 1.2 saved only the original normal-position rectangle.
        var p = snapshot.Placement;
        var rect = new Rect { Left = p.Left, Top = p.Top, Right = p.Right, Bottom = p.Bottom };
        return MonitorFromRect(ref rect, 2);
    }

    public bool OnOriginalMonitor(Snapshot snapshot) => CurrentMonitor == OriginalMonitor(snapshot);

    public void MoveToOriginalMonitor(Snapshot snapshot)
    {
        var target = Info(OriginalMonitor(snapshot)).Work;
        var p = Placement;
        if (p.Show != 1) { p.Show = 1; p.Flags = 0; Placement = p; }
        if (!GetWindowRect(Window, out var rect)) throw new InvalidOperationException("无法读取游戏窗口边界");
        int x = target.Left + Math.Max(0, (target.Right - target.Left - (rect.Right - rect.Left)) / 2);
        int y = target.Top + Math.Max(0, (target.Bottom - target.Top - (rect.Bottom - rect.Top)) / 2);
        if (!SetWindowPos(Window, 0, x, y, 0, 0, 0x0015)) // no resize, activation or z-order change
            throw new InvalidOperationException("无法将游戏窗口移回原显示器");
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MonitorInfo
    {
        public int Length;
        public Rect Monitor, Work;
        public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Device;
    }
    private delegate bool MonitorCallback(nint monitor, nint dc, nint rect, nint data);
    [DllImport("user32")] private static extern nint MonitorFromRect(ref Rect rect, uint flags);
    [DllImport("user32")] private static extern nint MonitorFromWindow(nint window, uint flags);
    [DllImport("user32", CharSet = CharSet.Unicode)] private static extern bool GetMonitorInfo(nint monitor, ref MonitorInfo info);
    [DllImport("user32")] private static extern bool EnumDisplayMonitors(nint dc, nint clip, MonitorCallback callback, nint data);
    [DllImport("user32")] private static extern bool GetWindowRect(nint window, out Rect rect);
    [DllImport("user32")] private static extern bool SetWindowPos(nint window, nint after, int x, int y, int w, int h, uint flags);

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect { public int Left, Top, Right, Bottom; }
    [DllImport("user32")] private static extern bool GetClientRect(nint window, out Rect rect);
    [DllImport("user32")] private static extern bool GetWindowPlacement(nint window, ref WindowPlacement placement);
    [DllImport("user32")] private static extern bool SetWindowPlacement(nint window, ref WindowPlacement placement);
}
