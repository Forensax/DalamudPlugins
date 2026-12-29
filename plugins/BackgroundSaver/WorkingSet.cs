using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace BackgroundSaver;

internal static class WorkingSet
{
    internal static string TrimOnce()
    {
        using var process = Process.GetCurrentProcess();
        var before = process.WorkingSet64;
        if (!EmptyWorkingSet(process.SafeHandle))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Windows 工作集修剪失败");

        process.Refresh();
        var after = process.WorkingSet64;
        const double mib = 1024.0 * 1024;
        return $"已修剪一次工作集：{before / mib:N1} MiB → {after / mib:N1} MiB。";
    }

    [DllImport("psapi.dll", SetLastError = true, ExactSpelling = true)]
    private static extern bool EmptyWorkingSet(SafeProcessHandle process);
}
