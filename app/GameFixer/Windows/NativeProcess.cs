using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace GameFixer.Windows;

/// <summary>
/// Exit codes of games we didn't start. A <see cref="System.Diagnostics.Process"/>
/// from Process.GetProcesses() opens no handle, so when the game is gone by the
/// next check its exit code is lost ("Process was not started by this object").
/// That hid a Windows loader error (our DLLs refused) in a real PEAK report.
/// Opening a query handle as soon as the game is seen keeps the code readable.
/// </summary>
internal static class NativeProcess
{
    private const uint ProcessQueryLimitedInformation = 0x1000;
    private const uint Synchronize = 0x00100000;
    private const uint StillActive = 259;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeProcessHandle OpenProcess(uint access, bool inherit, int pid);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetExitCodeProcess(SafeProcessHandle process, out uint exitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(SafeProcessHandle handle, uint milliseconds);

    /// <summary>A handle that can read the exit code later, or null (logged by the caller).</summary>
    public static SafeProcessHandle? Open(int pid, out int error)
    {
        var h = OpenProcess(ProcessQueryLimitedInformation | Synchronize, false, pid);
        error = h.IsInvalid ? Marshal.GetLastWin32Error() : 0;
        if (!h.IsInvalid) return h;
        h.Dispose();
        return null;
    }

    public static bool HasExited(SafeProcessHandle h) => WaitForSingleObject(h, 0) == 0;

    /// <summary>The exit code once the process has ended, else null.</summary>
    public static int? ExitCode(SafeProcessHandle h) =>
        GetExitCodeProcess(h, out var code) && (code != StillActive || HasExited(h)) ? unchecked((int)code) : null;
}
