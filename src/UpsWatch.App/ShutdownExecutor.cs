using System.Runtime.InteropServices;
using UpsWatch.Core;

namespace UpsWatch.App;

/// <summary>Real shutdown via InitiateSystemShutdownExW: an OS-owned countdown,
/// so a crash of UpsWatch after arming can never strand the PC on a dying UPS
/// (dead-man design). Abort = AbortSystemShutdownW (works during the countdown).</summary>
internal sealed class ShutdownExecutor : IShutdownExecutor
{
    public void ArmShutdown(int seconds, string reason, bool force)
    {
        EnableShutdownPrivilege();
        string msg = $"UpsWatch: {reason}.";
        bool ok = Win32.InitiateSystemShutdownExW(null, msg, (uint)seconds, force, false,
            Win32.SHTDN_REASON_FLAG_PLANNED | Win32.SHTDN_REASON_MAJOR_APPLICATION);
        AppLog.Line($"ArmShutdown({seconds}s, force={force}, '{reason}') -> {(ok ? "armed" : "FAILED err=" + Marshal.GetLastWin32Error())}");
    }

    public void Abort()
    {
        bool ok = Win32.AbortSystemShutdownW(null);
        if (!ok) AppLog.Line($"AbortSystemShutdown -> no countdown was active (err {Marshal.GetLastWin32Error()})");
    }

    private static void EnableShutdownPrivilege()
    {
        if (!Win32.OpenProcessToken(Win32.GetCurrentProcess(), Win32.TOKEN_ADJUST | Win32.TOKEN_QUERY, out nint tok))
        { AppLog.Line("OpenProcessToken failed err=" + Marshal.GetLastWin32Error()); return; }
        try
        {
            if (!Win32.LookupPrivilegeValueW(null, "SeShutdownPrivilege", out var luid))
            { AppLog.Line("LookupPrivilegeValue(SeShutdownPrivilege) failed"); return; }
            var tp = new Win32.TOKEN_PRIVILEGES
            {
                Count = 1,
                LuidAttributes = new Win32.LUID_AND_ATTRIBUTES { Luid = luid, Attributes = Win32.SE_PRIVILEGE_ENABLED },
            };
            if (!Win32.AdjustTokenPrivileges(tok, false, ref tp, 0, 0, 0))
                AppLog.Line("AdjustTokenPrivileges failed err=" + Marshal.GetLastWin32Error());
            else if (Marshal.GetLastWin32Error() == 1307) // ERROR_NOT_ALL_ASSIGNED
                AppLog.Line("SeShutdownPrivilege NOT assigned to this token");
        }
        finally { Win32.CloseHandle(tok); }
    }
}

internal sealed class DryRunExecutor : IShutdownExecutor
{
    public void ArmShutdown(int seconds, string reason, bool force) =>
        AppLog.Line($"[DRY RUN] would InitiateSystemShutdown({seconds}s, force={force}): {reason}");
    public void Abort() => AppLog.Line("[DRY RUN] would AbortSystemShutdown");
}
