using System.Runtime.InteropServices;

namespace UpsWatch.App;

internal static class Win32
{
    // ---- HID ----
    [DllImport("hid.dll")] internal static extern void HidD_GetHidGuid(out Guid hidGuid);
    [DllImport("hid.dll")] internal static extern bool HidD_GetFeature(nint h, byte[] buf, int len);
    [DllImport("hid.dll")] internal static extern bool HidD_GetInputReport(nint h, byte[] buf, int len);

    internal const uint GENERIC_READ = 0x80000000, GENERIC_WRITE = 0x40000000;
    internal const uint FILE_SHARE_READ = 1, FILE_SHARE_WRITE = 2;
    internal const uint OPEN_EXISTING = 3;

    [DllImport("kernel32", SetLastError = true, CharSet = CharSet.Unicode)]
    internal static extern nint CreateFileW(string name, uint access, uint share, nint sec,
        uint disp, uint flags, nint attrs);

    [DllImport("kernel32", SetLastError = true)] internal static extern bool CloseHandle(nint h);

    // ---- SetupAPI enumeration ----
    internal const uint DIGCF_PRESENT = 2, DIGCF_DEVICEINTERFACE = 0x10;

    [StructLayout(LayoutKind.Sequential)]
    internal struct SP_DEVICE_INTERFACE_DATA { public int cbSize; public Guid InterfaceClassGuid; public int Flags; public nint DeviceInterfaceDetailData; }

    [DllImport("setupapi.dll", SetLastError = true)]
    internal static extern nint SetupDiGetClassDevsW(ref Guid cls, string? enumFilter, nint parent, uint flags);
    [DllImport("setupapi.dll", SetLastError = true)]
    internal static extern bool SetupDiEnumDeviceInterfaces(nint set, nint el, ref Guid cls, int idx, ref SP_DEVICE_INTERFACE_DATA ifd);
    [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    internal static extern bool SetupDiGetDeviceInterfaceDetailW(nint set, ref SP_DEVICE_INTERFACE_DATA ifd,
        nint detail, int detailSize, out int reqSize, nint devInfoData);
    [DllImport("setupapi.dll")] internal static extern bool SetupDiDestroyDeviceInfoList(nint set);

    // ---- OS power status ----
    [StructLayout(LayoutKind.Sequential)]
    internal struct SYSTEM_POWER_STATUS
    {
        public byte ACLineStatus;      // 0 offline, 1 online, 255 unknown
        public byte BatteryFlag;       // bit3 (8) = critical, bit7 (128) = no battery
        public byte BatteryLifePercent;// 255 unknown
        public byte SystemStatusClub;  // reserved
        public int BatteryLifeTime, BatteryFullLifeTime; // -1 unknown
    }
    [DllImport("kernel32", SetLastError = true)]
    internal static extern bool GetSystemPowerStatus(out SYSTEM_POWER_STATUS s);

    // ---- power broadcasts (message-only window) ----
    internal const int WM_POWERBROADCAST = 0x0218;
    internal const int PBT_APMPOWERSTATUSCHANGE = 0x0004;
    internal const int PBT_APMQUERYSUSPEND = 0x0000;
    internal const int PBT_APMRESUMEAUTOMATIC = 0x0012;
    internal const int WM_DEVICECHANGE = 0x0219;
    internal const int DBT_DEVICEARRIVAL = 0x8000, DBT_DEVICEREMOVECOMPLETE = 0x8004;

    // ---- shutdown ----
    [DllImport("advapi32", SetLastError = true, CharSet = CharSet.Unicode)]
    internal static extern bool InitiateSystemShutdownExW(string? machine, string? msg,
        uint seconds, bool forceClose, bool reboot, uint reason);
    [DllImport("advapi32", SetLastError = true, CharSet = CharSet.Unicode)]
    internal static extern bool AbortSystemShutdownW(string? machine);

    internal const uint SHTDN_REASON_FLAG_PLANNED = 0x80000000;
    internal const uint SHTDN_REASON_MAJOR_APPLICATION = 0x00040000;

    [StructLayout(LayoutKind.Sequential)] internal struct LUID { public uint LowPart; public int HighPart; }
    [StructLayout(LayoutKind.Sequential)]
    internal struct LUID_AND_ATTRIBUTES { public LUID Luid; public uint Attributes; }
    [StructLayout(LayoutKind.Sequential)]
    internal struct TOKEN_PRIVILEGES { public uint Count; public LUID_AND_ATTRIBUTES LuidAttributes; }

    internal const uint SE_PRIVILEGE_ENABLED = 0x02;
    internal const uint TOKEN_ADJUST = 0x20, TOKEN_QUERY = 0x08;

    [DllImport("kernel32")] internal static extern nint GetCurrentProcess();
    [DllImport("advapi32", SetLastError = true)]
    internal static extern bool OpenProcessToken(nint proc, uint access, out nint token);
    [DllImport("advapi32", SetLastError = true, CharSet = CharSet.Unicode)]
    internal static extern bool LookupPrivilegeValueW(string? sys, string name, out LUID luid);
    [DllImport("advapi32", SetLastError = true)]
    internal static extern bool AdjustTokenPrivileges(nint token, bool disableAll,
        ref TOKEN_PRIVILEGES newState, int bufLen, nint prev, nint retLen);

    // ---- cross-process postpone (menu/CLI -> running tray instance) ----
    [DllImport("user32", SetLastError = true, CharSet = CharSet.Unicode)]
    internal static extern uint RegisterWindowMessageW(string msg);
    [DllImport("user32", SetLastError = true, CharSet = CharSet.Unicode)]
    internal static extern nint SendMessageTimeoutW(nint hwnd, uint msg, nint w, nint l,
        uint flags, uint ms, out nint res);
}
