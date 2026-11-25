// UpsProbe — M0 diagnostic for UPS Monitor project.
// Dumps: GetSystemPowerStatus, WMI Win32_Battery, all HID devices (VID/PID/strings),
// HIDP value/button capability tables (descriptor-free), registry-cached descriptor
// forensics, GET_INPUT_REPORT / GET_FEATURE attempts and a live change-triggered
// input-report capture with HidP decoding. Uses System.Management (NuGet) for WMI only.
using System.Runtime.InteropServices;
using System.Text;
using System.Diagnostics;
using Microsoft.Win32;

namespace UpsProbe;

internal static class Program
{
    static void Main()
    {
        Console.OutputEncoding = Encoding.UTF8;
        // Belt-and-braces: also tee all output (stdout+stderr) to a file next to the exe.
        try
        {
            var tee = new StreamWriter(Path.Combine(AppContext.BaseDirectory, "UpsProbeReport_native.txt"), false, Encoding.UTF8) { AutoFlush = true };
            Console.SetOut(new TeeWriter(Console.Out, tee));
            Console.SetError(new TeeWriter(Console.Error, tee));
        }
        catch { /* console-only is fine */ }
        try { Run(); }
        catch (Exception ex)
        {
            Console.WriteLine($"\n!!! FATAL: {ex}");
            Console.WriteLine("Send this file back anyway.");
        }
    }

    static void Run()
    {
        Console.WriteLine($"UpsProbe v8 {DateTime.Now:yyyy-MM-dd HH:mm:ss} (UTC {DateTime.UtcNow:yyyy-MM-dd HH:mm:ss})");
        Console.WriteLine(new string('=', 70));
        Console.WriteLine("!! A PROMPT WILL ASK YOU TO UNPLUG THE UPS — it appears at the");
        Console.WriteLine("!! top of this run, in the UPS device section (UPS is listed first).");
        Console.WriteLine("!! Briefly pull the UPS power cord from the WALL (~5 s), then plug it back.");
        Console.WriteLine("!! (UPS keeps the PC powered — this is safe and it is how we catch the");
        Console.WriteLine("!! live on-battery / back-on-AC telemetry reports.)");

        DumpSystemPowerStatus();
        DumpWmi();
        DumpHidDevices();
        DumpSystemPowerStatus();

        Console.WriteLine("\nDone. Send this whole file back.");
    }

    // ---------- WMI Tier 1 ----------
    static void DumpWmi()
    {
        Console.WriteLine("\n[WMI Win32_Battery — all properties]");
        try
        {
            using var searcher = new System.Management.ManagementObjectSearcher("SELECT * FROM Win32_Battery");
            int n = 0;
            foreach (System.Management.ManagementObject mo in searcher.Get())
            {
                n++;
                Console.WriteLine($"  --- instance {n}: {mo.Path.Path}");
                foreach (var p in mo.Properties)
                    Console.WriteLine($"    {p.Name,-28} = {p.Value}");
            }
            if (n == 0) Console.WriteLine("  (no Win32_Battery instances)");
        }
        catch (Exception ex) { Console.WriteLine($"  WMI failed: {ex.GetType().Name}: {ex.Message}"); }
    }

    // ---------- Tier 1: GetSystemPowerStatus ----------
    [StructLayout(LayoutKind.Sequential)]
    struct SYSTEM_POWER_STATUS
    {
        public byte ACLineStatus;      // 0 offline(battery) 1 online 255 unknown
        public byte BatteryFlag;       // bit0 high, bit1 low, bit2 critical, bit3 charging, bit7 nobattery
        public byte BatteryLifePercent;// 0-100, 255 unknown
        public byte SystemStatusFlag;  // 1 = power saver on
        public int BatteryLifeTime;    // seconds, -1 unknown
        public int BatteryFullLifeTime;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool GetSystemPowerStatus(out SYSTEM_POWER_STATUS s);

    static void DumpSystemPowerStatus()
    {
        Console.WriteLine("\n[GetSystemPowerStatus]");
        if (!GetSystemPowerStatus(out var s))
        {
            Console.WriteLine($"  FAILED, win32 error {Marshal.GetLastWin32Error()}");
            return;
        }
        Console.WriteLine($"  ACLineStatus       : {s.ACLineStatus} {(s.ACLineStatus == 1 ? "(ON LINE / mains)" : s.ACLineStatus == 0 ? "(OFF BATTERY)" : "(unknown)")}");
        Console.WriteLine($"  BatteryFlag        : 0x{s.BatteryFlag:X2}  [{FlagBits(s.BatteryFlag)}]");
        Console.WriteLine($"  BatteryLifePercent : {(s.BatteryLifePercent == 255 ? "unknown" : s.BatteryLifePercent + "%")}");
        Console.WriteLine($"  BatteryLifeTime    : {(s.BatteryLifeTime < 0 ? "unknown" : s.BatteryLifeTime + " s")}");
        Console.WriteLine($"  BatteryFullLifeTime: {(s.BatteryFullLifeTime < 0 ? "unknown" : s.BatteryFullLifeTime + " s")}");
        Console.WriteLine($"  SystemStatusFlag   : {s.SystemStatusFlag}");
    }

    static string FlagBits(byte f)
    {
        var parts = new List<string>();
        if ((f & 0x01) != 0) parts.Add("high");
        if ((f & 0x02) != 0) parts.Add("LOW");
        if ((f & 0x04) != 0) parts.Add("CRITICAL");
        if ((f & 0x08) != 0) parts.Add("charging");
        if ((f & 0x80) != 0) parts.Add("no battery");
        if (parts.Count == 0) parts.Add("none");
        return string.Join(", ", parts);
    }

    // ---------- HID enumeration ----------
    [StructLayout(LayoutKind.Sequential)]
    struct HIDD_ATTRIBUTES
    {
        public int Size;
        public ushort VendorID, ProductID, VersionNumber;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct HIDP_CAPS
    {
        public ushort Usage, UsagePage;
        public ushort InputReportByteLength, OutputReportByteLength, FeatureReportByteLength;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 17)]
        public ushort[] Reserved;
        public ushort NumberLinkCollectionNodes, NumberInputButtonCaps, NumberInputValueCaps,
            NumberInputDataIndices, NumberOutputButtonCaps, NumberOutputValueCaps,
            NumberOutputDataIndices, NumberFeatureButtonCaps, NumberFeatureValueCaps,
            NumberFeatureDataIndices;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct SP_DEVICE_INTERFACE_DATA
    {
        public int cbSize;
        public Guid InterfaceClassGuid;
        public int Flags;
        public nint Reserved;
    }

    const int DIGCF_PRESENT = 0x02, DIGCF_DEVICEINTERFACE = 0x10;
    const uint GENERIC_READ = 0x80000000, FILE_SHARE_READ = 1, FILE_SHARE_WRITE = 2, OPEN_EXISTING = 3;

    [DllImport("hid.dll")] static extern void HidD_GetHidGuid(out Guid g);
    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern nint SetupDiGetClassDevsW(ref Guid g, string? e, nint w, int f);
    [DllImport("setupapi.dll", SetLastError = true)]
    static extern bool SetupDiEnumDeviceInterfaces(nint set, nint dev, ref Guid g, int idx, ref SP_DEVICE_INTERFACE_DATA d);
    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool SetupDiGetDeviceInterfaceDetailW(nint set, ref SP_DEVICE_INTERFACE_DATA d, nint detail, int detailSize, out int reqSize, nint devInfo);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern nint CreateFileW(string path, uint access, uint share, nint sa, uint disp, uint flags, nint template);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(nint h);
    [DllImport("hid.dll", SetLastError = true)] static extern bool HidD_GetAttributes(nint h, ref HIDD_ATTRIBUTES a);
    [DllImport("hid.dll", SetLastError = true)] static extern bool HidD_GetProductString(nint h, byte[] buf, int len);
    [DllImport("hid.dll", SetLastError = true)] static extern bool HidD_GetManufacturerString(nint h, byte[] buf, int len);
    [DllImport("hid.dll", SetLastError = true)] static extern bool HidD_GetSerialNumberString(nint h, byte[] buf, int len);
    [DllImport("hid.dll", SetLastError = true)] static extern bool HidD_GetPreparsedData(nint h, out nint data);
    [DllImport("hid.dll")] static extern bool HidD_FreePreparsedData(nint data);
    [DllImport("hid.dll")] static extern int HidP_GetCaps(nint data, out HIDP_CAPS caps);
    const int HIDP_STATUS_SUCCESS = 0x00110000;
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool DeviceIoControl(nint h, uint io, byte[]? inBuf, int inLen, byte[] outBuf, int outLen, out int ret, nint ov);
    const uint IOCTL_HID_GET_REPORT_DESCRIPTOR = 0x000B0409; // CTL_CODE(FILE_DEVICE_KEYBOARD,0x102,METHOD_OUT_DIRECT,FILE_ANY_ACCESS)
    [DllImport("hid.dll", SetLastError = true)] static extern bool HidD_GetFeature(nint h, byte[] buf, int len);
    [DllImport("hid.dll", SetLastError = true)] static extern bool HidD_GetInputReport(nint h, byte[] buf, int len);

    // ---------- HIDP capability API (works from preparsed data; no raw descriptor needed) ----------
    // Win10 SDK hidpi.h layout — sizeof = 72 for BOTH of these (verified against
    // winsdk-10 shared/hidpi.h). v6/v7 assumed 40/36 and overrun the caps buffer.
    [StructLayout(LayoutKind.Sequential)]
    struct HIDP_VALUE_CAPS
    {
        public ushort UsagePage;        // 0
        public byte ReportID;           // 2
        public byte IsAlias;            // 3
        public ushort BitField;         // 4
        public ushort LinkCollection;   // 6
        public ushort LinkUsage;        // 8
        public ushort LinkUsagePage;    // 10
        public byte IsRange;            // 12
        public byte IsStringRange;      // 13
        public byte IsDesignatorRange;  // 14
        public byte IsAbsolute;         // 15
        public byte HasNull;            // 16
        public ushort BitSize;          // 18
        public ushort ReportCount;      // 20
        public uint UnitsExp;           // 32
        public uint Units;              // 36
        public int LogicalMin, LogicalMax;   // 40, 44
        public int PhysicalMin, PhysicalMax; // 48, 52
        public ushort UsageMin, UsageMax;    // 56, 58 (union.Range)
        public ushort StringMin, StringMax;  // 60, 62
        public ushort DesignatorMin, DesignatorMax; // 64, 66
        public ushort DataIndexMin, DataIndexMax;   // 68, 70
    }

    [StructLayout(LayoutKind.Sequential)]
    struct HIDP_BUTTON_CAPS
    {
        public ushort UsagePage;        // 0
        public byte ReportID;           // 2
        public byte IsAlias;            // 3
        public ushort BitField;         // 4
        public ushort LinkCollection;   // 6
        public ushort LinkUsage;        // 8
        public ushort LinkUsagePage;    // 10
        public byte IsRange;            // 12
        public byte IsStringRange;      // 13
        public byte IsDesignatorRange;  // 14
        public byte IsAbsolute;         // 15
        public ushort UsageMin, UsageMax;    // 56, 58 (union.Range; 16..55 reserved)
        public ushort StringMin, StringMax;  // 60, 62
        public ushort DesignatorMin, DesignatorMax; // 64, 66
        public ushort DataIndexMin, DataIndexMax;   // 68, 70
    }

    [DllImport("hid.dll")] static extern int HidP_GetUsageValue(int reportType, ushort usagePage, ushort usage, byte[] report, ushort reportLen, nint pp, out int value);
    [DllImport("hid.dll")] static extern int HidP_GetScaledUsageValue(int reportType, ushort usagePage, ushort usage, byte[] report, ushort reportLen, nint pp, out int value);
    [DllImport("hid.dll")] static extern int HidP_MaxUsageListLength(int reportType, int usageDataType, nint pp);
    [DllImport("hid.dll")] static extern int HidP_GetUsages(int reportType, int usageDataType, ushort usagePage, [Out] ushort[] usageList, ref uint listLen, nint pp, byte[] report, uint reportLen);
    const int REPORT_INPUT = 0, REPORT_FEATURE = 2, USAGE_DATA_ARRAY = 1;

    static void DumpHidDevices()
    {
        Console.WriteLine("\n[HID device enumeration]");
        HidD_GetHidGuid(out var hidGuid);
        var set = SetupDiGetClassDevsW(ref hidGuid, null, 0, DIGCF_PRESENT | DIGCF_DEVICEINTERFACE);
        if (set == -1) { Console.WriteLine("  SetupDiGetClassDevs failed"); return; }

        // Collect all interface paths first, then put the UPS FIRST so the unplug
        // prompt appears within the first seconds of the run (it was #25 in v6 and
        // a silent death before it meant the user never saw it).
        var paths = new List<string>();
        for (int i = 0; ; i++)
        {
            var ifd = new SP_DEVICE_INTERFACE_DATA { cbSize = Marshal.SizeOf<SP_DEVICE_INTERFACE_DATA>() };
            if (!SetupDiEnumDeviceInterfaces(set, 0, ref hidGuid, i, ref ifd)) break;

            SetupDiGetDeviceInterfaceDetailW(set, ref ifd, 0, 0, out int req, 0);
            if (req <= 0) continue;
            IntPtr detailBuf = Marshal.AllocHGlobal(req);
            try
            {
                // SP_DEVICE_INTERFACE_DETAIL_DATA: cbSize (4 on x86, 8 on x64) then TCHAR path[1]
                Marshal.WriteInt32(detailBuf, nint.Size == 8 ? 8 : 4);
                if (!SetupDiGetDeviceInterfaceDetailW(set, ref ifd, detailBuf, req, out _, 0)) continue;
                paths.Add(Marshal.PtrToStringUni(detailBuf + 4) ?? "");
            }
            finally { Marshal.FreeHGlobal(detailBuf); }
        }
        paths.Sort((a, b) => UpsRank(a).CompareTo(UpsRank(b)));
        int idx = 0;
        foreach (var path in paths)
        {
            var h = CreateFileW(path, GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_WRITE, 0, OPEN_EXISTING, 0, 0);
            Console.WriteLine($"\n--- #{idx++} {path}");
            if (h == -1)
            {
                Console.WriteLine($"  CreateFile failed ({Marshal.GetLastWin32Error()}) — try running as admin");
                continue;
            }
            try { DumpOneHidDevice(h, path); }
            catch (Exception ex) { Console.WriteLine($"  !!! device dump failed: {ex.GetType().Name}: {ex.Message}"); }
            finally { CloseHandle(h); }
        }
    }

    // Known UPS first; then any power/battery usage device; everything else after.
    static int UpsRank(string p) =>
        p.Contains("vid_075d&pid_0300", StringComparison.OrdinalIgnoreCase) ? 0 : 1;

    static void DumpOneHidDevice(nint h, string path)
    {
        var attr = new HIDD_ATTRIBUTES { Size = Marshal.SizeOf<HIDD_ATTRIBUTES>() };
        if (HidD_GetAttributes(h, ref attr))
            Console.WriteLine($"  VID_{attr.VendorID:X4} PID_{attr.ProductID:X4} ver {attr.VersionNumber:X4}");

        Console.WriteLine($"  Manufacturer: {ReadWStr(h, HidD_GetManufacturerString)}");
        Console.WriteLine($"  Product     : {ReadWStr(h, HidD_GetProductString)}");
        Console.WriteLine($"  Serial      : {ReadWStr(h, HidD_GetSerialNumberString)}");

        if (!HidD_GetPreparsedData(h, out var pp) || pp == 0) { Console.WriteLine("  no preparsed data"); return; }
        try
        {
            if (HidP_GetCaps(pp, out var caps) != HIDP_STATUS_SUCCESS) return;
            Console.WriteLine($"  UsagePage 0x{caps.UsagePage:X4} Usage 0x{caps.Usage:X4}  " +
                $"in={caps.InputReportByteLength}B out={caps.OutputReportByteLength}B feat={caps.FeatureReportByteLength}B");
            if (caps.UsagePage != 0x84 && caps.UsagePage != 0x85) return; // only power/battery devices below

            UpsDeepProbe(h, path, pp, caps, attr);
            Console.WriteLine("  [device section end]");
        }
        finally { HidD_FreePreparsedData(pp); }
    }

    // ---------- Deep probe for the UPS ----------
    static void Step(string m) => Console.WriteLine($"    ..step: {m}");

    // HidD feature/input-report requests can hang the control transfer forever on rude
    // firmware; run each on its own thread (correct Win32 error) and detach if it times out.
    static (bool ok, int err) HidCall(string what, Func<byte[], bool> call, byte[] buf, int timeoutMs)
    {
        bool ok = false; int err = 0; int fin = 0; string? thrown = null;
        var t = new Thread(() =>
        {
            try { ok = call(buf); if (!ok) err = Marshal.GetLastWin32Error(); }
            catch (Exception ex) { err = -1; thrown = ex.GetType().Name; }
            Volatile.Write(ref fin, 1);
        })
        { IsBackground = true };
        t.Start();
        if (!t.Join(timeoutMs)) { Step($"{what}: TIMEOUT after {timeoutMs} ms (control transfer may be stuck now)"); return (false, -2); }
        if (thrown != null) Step($"{what}: {thrown} thrown");
        return (ok, err);
    }
    static void UpsDeepProbe(nint h, string path, nint pp, HIDP_CAPS caps, HIDD_ATTRIBUTES attr)
    {
        // v7 order: LIVE CAPTURE + UNPLUG PROMPT FIRST. The v6 run died in the CLR
        // array-marshaler cleanup after HidP_GetValueCaps(FEATURE) (fail-fast AV),
        // before the prompt could print. Capability tables come later, read via raw
        // native buffers (no marshaler). HidD_GetInputReport is dropped entirely —
        // Microsoft warns it can make devices unresponsive; we know from NUT research
        // that live data is in FEATURE 0x01 and change events in INPUT 0x02.
        int inLen = caps.InputReportByteLength;
        int featLen = caps.FeatureReportByteLength;
        var captures = new List<(double t, byte[] rep)>();
        var featSnaps = new List<(double t, byte[] rep)>();
        var sw = Stopwatch.StartNew();

        Console.WriteLine($"\n  [{sw.Elapsed.TotalSeconds:F0}s] >>>>>> UNPLUG THE UPS FROM THE WALL OUTLET NOW — wait ~5 s — plug back in <<<<<<");
        Step("capture phase start");
        var deadline = TimeSpan.FromSeconds(20);
        nint oh = -1;
        if (inLen > 0)
        {
            oh = CreateFileW(path, GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_WRITE, 0, OPEN_EXISTING, FILE_FLAG_OVERLAPPED, 0);
            if (oh == -1) Console.WriteLine($"  (capture: overlapped open failed {Marshal.GetLastWin32Error()})");
        }
        bool ctrlStuck = false;
        try
        {
            while (sw.Elapsed < deadline)
            {
                // 1-second slice on the interrupt pipe
                if (oh != -1)
                {
                    byte[] buf = new byte[inLen];
                    var ev = CreateEventW(0, true, false, null);
                    var ov = new OVERLAPPED { hEvent = ev };
                    bool ok = ReadFile(oh, buf, inLen, out _, ref ov);
                    uint wait = ok ? 0u : WaitForSingleObject(ev, 1000);
                    if (!ok && wait == WAIT_TIMEOUT)
                    {
                        CancelIoEx(oh, 0); WaitForSingleObject(ev, 300);
                    }
                    CloseHandle(ev);
                    if (ok || wait == 0 /*WAIT_OBJECT_0*/)
                    {
                        lock (captures) captures.Add((sw.Elapsed.TotalSeconds, buf));
                        Console.WriteLine($"  [{sw.Elapsed.TotalSeconds:F1}s] INPUT REPORT (id=0x{buf[0]:X2}): {Hex(buf)}");
                        if (buf[0] == 0x02 && buf.Length >= 7)
                            Console.WriteLine($"        => change-event report: remaining={buf[2]}% runtime={BitConverter.ToUInt32(buf, 3)} s");
                    }
                }
                else Thread.Sleep(1000);

                // interleaved FEATURE 0x01 poll (~every 2 s) + OS power status
                if (!ctrlStuck && featLen >= 20)
                {
                    byte[] fr = new byte[featLen]; fr[0] = 0x01;
                    var (okf, errf) = HidCall("GetFeature id=1", b => HidD_GetFeature(h, b, b.Length), fr, 2000);
                    if (okf)
                    {
                        lock (featSnaps) featSnaps.Add((sw.Elapsed.TotalSeconds, (byte[])fr.Clone()));
                        Console.WriteLine($"  [{sw.Elapsed.TotalSeconds:F1}s] FEATURE 0x01: {Hex(fr)}");
                        Console.WriteLine(DecodeFeature01(fr));
                    }
                    else
                    {
                        Console.WriteLine($"  [{sw.Elapsed.TotalSeconds:F1}s] GetFeature id=1 failed (err={errf})");
                        if (errf == -2) { ctrlStuck = true; Step("control endpoint stuck — stopping feature polls"); }
                    }
                    if (GetSystemPowerStatus(out var ps))
                        Console.WriteLine($"        OS: AC={ps.ACLineStatus} flag=0x{ps.BatteryFlag:X2} pct={(ps.BatteryLifePercent == 255 ? "unknown" : ps.BatteryLifePercent + "%")}");
                }
            }
        }
        finally { if (oh != -1) { CancelIoEx(oh, 0); CloseHandle(oh); } }
        Step("capture phase end");

        // Registry forensics: find the cached descriptor blob (if any).
        DumpRegForensics(path, attr);

        // Delay timers (feature 0x09 = shutdown delay, 0x0A = startup delay): i32 LE after id.
        foreach (byte id in new byte[] { 0x09, 0x0A })
        {
            if (featLen < 5 || ctrlStuck) break;
            byte[] fr = new byte[Math.Max(featLen, 5)]; fr[0] = id;
            Step($"HidD_GetFeature id={id:X2}");
            var (ok, err) = HidCall($"GetFeature id={id:X2}", b => HidD_GetFeature(h, b, b.Length), fr, 2000);
            Console.WriteLine(ok ? $"  GetFeature id=0x{id:X2} ok: {Hex(fr)} => delay={BitConverter.ToInt32(fr, 1)} s"
                                 : $"  GetFeature id=0x{id:X2} failed (err={err})");
        }
        Step("control requests finished");

        // Capability tables via RAW native buffers (marshaler AV'd in v6).
        Step("caps: GetValueCaps(INPUT) raw");
        var inVals = GetValueCapsRaw(pp, REPORT_INPUT, caps.NumberInputValueCaps);
        Step("caps: GetButtonCaps(INPUT) raw");
        var inBtns = GetButtonCapsRaw(pp, REPORT_INPUT, caps.NumberInputButtonCaps);
        Step("caps: GetValueCaps(FEATURE) raw");
        var ftVals = GetValueCapsRaw(pp, REPORT_FEATURE, caps.NumberFeatureValueCaps);
        Step("caps: GetButtonCaps(FEATURE) raw");
        var ftBtns = GetButtonCapsRaw(pp, REPORT_FEATURE, caps.NumberFeatureButtonCaps);
        Step("caps done");

        Console.WriteLine($"\n  [INPUT value caps — {inVals.Length}]");
        foreach (var c in inVals)
            Console.WriteLine($"    rptId={c.ReportID} page 0x{c.UsagePage:X4} usage 0x{c.UsageMin:X4}..0x{c.UsageMax:X4}" +
                $" [{UName(c.UsagePage, c.UsageMin)}] count={c.ReportCount} logRange={c.LogicalMin}..{c.LogicalMax}" +
                $" physRange={c.PhysicalMin}..{c.PhysicalMax} hasNull={c.HasNull} alias={c.IsAlias} bitSize={c.BitSize} units={c.Units}/{c.UnitsExp}");
        Console.WriteLine($"  [INPUT button caps — {inBtns.Length}]");
        foreach (var c in inBtns)
            Console.WriteLine($"    rptId={c.ReportID} page 0x{c.UsagePage:X4} usage 0x{c.UsageMin:X4}..0x{c.UsageMax:X4}" +
                $" [{UName(c.UsagePage, c.UsageMin)}] isRange={c.IsRange} link=0x{c.LinkUsagePage:X4}:0x{c.LinkUsage:X4} dataIndex={c.DataIndexMin}..{c.DataIndexMax}");
        Console.WriteLine($"  [FEATURE value caps — {ftVals.Length}]");
        foreach (var c in ftVals)
            Console.WriteLine($"    rptId={c.ReportID} page 0x{c.UsagePage:X4} usage 0x{c.UsageMin:X4}..0x{c.UsageMax:X4}" +
                $" [{UName(c.UsagePage, c.UsageMin)}] count={c.ReportCount} logRange={c.LogicalMin}..{c.LogicalMax}");
        Console.WriteLine($"  [FEATURE button caps — {ftBtns.Length}]");
        foreach (var c in ftBtns)
            Console.WriteLine($"    rptId={c.ReportID} page 0x{c.UsagePage:X4} usage 0x{c.UsageMin:X4}..0x{c.UsageMax:X4} [{UName(c.UsagePage, c.UsageMin)}] isRange={c.IsRange}");


        // Cross-check decode of every captured report + feature snapshot via HidP.
        lock (captures)
        {
            Console.WriteLine($"\n  [Captured {captures.Count} input report(s) — HidP cross-check]");
            foreach (var (tsec, rep) in captures)
            {
                Console.WriteLine($"\n  --- input report @ {tsec:F1}s raw: {Hex(rep)}");
                DecodeReportWithHidP(REPORT_INPUT, pp, rep, inVals, inBtns);
            }
        }
        lock (featSnaps)
        {
            if (featSnaps.Count > 0)
            {
                var (tf, frep) = featSnaps[^1];
                Console.WriteLine($"\n  [FEATURE 0x01 last snapshot @ {tf:F1}s — HidP cross-check]");
                DecodeReportWithHidP(REPORT_FEATURE, pp, frep, ftVals, ftBtns);
            }
        }
    }

    // NUT idowell-hid 270-byte-variant layout, offsets include the leading report-id byte.
    static string DecodeFeature01(byte[] f)
    {
        if (f.Length < 20) return "        (feature report shorter than 20 B)";
        uint runtime = BitConverter.ToUInt32(f, 11);
        int cfgV = BitConverter.ToUInt16(f, 15);
        int volt = BitConverter.ToUInt16(f, 17);
        byte st = f[19];
        string[] names = { "ACPresent", "Charging", "Discharging", "BelowRemCapLimit", "Good(remap 84:61)", "BatteryPresent", "ShutdownImminent(remap 84:69)" };
        var active = new List<string>();
        for (int b = 0; b < 7; b++) if ((st & (1 << b)) != 0) active.Add(names[b]);
        string rt = runtime == 0 ? "0 (placeholder — expected on mains)"
                  : runtime > 172800 ? $"{runtime} s (placeholder?)"
                  : $"{runtime / 60.0:F1} min";
        return $"        DECODE: present={f[6] & 1} rechargeable={(f[6] >> 1) & 1} capacityMode={f[7]}" +
               $" design={f[8]} full={f[9]} REMAINING={f[10]}% runtime={rt} cfgV={cfgV * 0.01:F2}V volt={volt * 0.01:F2}V status=0x{st:X2} [{string.Join(", ", active)}]";
    }

    // ---------- Raw-buffer caps readers (no managed array marshaler — v6 AV source) ----------
    [DllImport("hid.dll", EntryPoint = "HidP_GetValueCaps")] static extern int HidP_GetValueCapsRaw(int reportType, nint capsBuf, ref ushort len, nint pp);
    [DllImport("hid.dll", EntryPoint = "HidP_GetButtonCaps")] static extern int HidP_GetButtonCapsRaw(int reportType, nint capsBuf, ref ushort len, nint pp);

    static HIDP_VALUE_CAPS[] GetValueCapsRaw(nint pp, int type, ushort count)
    {
        const int SZ = 72; // sizeof(HIDP_VALUE_CAPS) per win10 SDK hidpi.h
        if (count == 0) return Array.Empty<HIDP_VALUE_CAPS>();
        int bytes = SZ * count + 64; // slack: driver may write back a larger count
        nint buf = Marshal.AllocHGlobal(bytes);
        try
        {
            for (int i = 0; i < bytes; i += 4) Marshal.WriteInt32(buf + i, 0);
            ushort len = count;
            int st = HidP_GetValueCapsRaw(type, buf, ref len, pp);
            if (st != HIDP_STATUS_SUCCESS) { Console.WriteLine($"    HidP_GetValueCaps(type {type}) status 0x{st:X8}"); return Array.Empty<HIDP_VALUE_CAPS>(); }
            int n = Math.Min(len, (ushort)((bytes - 64) / SZ));
            var arr = new HIDP_VALUE_CAPS[n];
            for (int i = 0; i < n; i++)
            {
                nint p = buf + i * SZ;
                arr[i] = new HIDP_VALUE_CAPS
                {
                    UsagePage = (ushort)Marshal.ReadInt16(p, 0), ReportID = Marshal.ReadByte(p, 2),
                    IsAlias = Marshal.ReadByte(p, 3), BitField = (ushort)Marshal.ReadInt16(p, 4),
                    LinkCollection = (ushort)Marshal.ReadInt16(p, 6), LinkUsage = (ushort)Marshal.ReadInt16(p, 8),
                    LinkUsagePage = (ushort)Marshal.ReadInt16(p, 10), IsRange = Marshal.ReadByte(p, 12),
                    IsStringRange = Marshal.ReadByte(p, 13), IsDesignatorRange = Marshal.ReadByte(p, 14),
                    IsAbsolute = Marshal.ReadByte(p, 15), HasNull = Marshal.ReadByte(p, 16),
                    BitSize = (ushort)Marshal.ReadInt16(p, 18), ReportCount = (ushort)Marshal.ReadInt16(p, 20),
                    UnitsExp = (uint)Marshal.ReadInt32(p, 32), Units = (uint)Marshal.ReadInt32(p, 36),
                    LogicalMin = Marshal.ReadInt32(p, 40), LogicalMax = Marshal.ReadInt32(p, 44),
                    PhysicalMin = Marshal.ReadInt32(p, 48), PhysicalMax = Marshal.ReadInt32(p, 52),
                    UsageMin = (ushort)Marshal.ReadInt16(p, 56), UsageMax = (ushort)Marshal.ReadInt16(p, 58),
                    StringMin = (ushort)Marshal.ReadInt16(p, 60), StringMax = (ushort)Marshal.ReadInt16(p, 62),
                    DesignatorMin = (ushort)Marshal.ReadInt16(p, 64), DesignatorMax = (ushort)Marshal.ReadInt16(p, 66),
                    DataIndexMin = (ushort)Marshal.ReadInt16(p, 68), DataIndexMax = (ushort)Marshal.ReadInt16(p, 70),
                };
            }
            return arr;
        }
        finally { Marshal.FreeHGlobal(buf); }
    }

    static HIDP_BUTTON_CAPS[] GetButtonCapsRaw(nint pp, int type, ushort count)
    {
        const int SZ = 72; // sizeof(HIDP_BUTTON_CAPS) per win10 SDK hidpi.h
        if (count == 0) return Array.Empty<HIDP_BUTTON_CAPS>();
        int bytes = SZ * count + 64;
        nint buf = Marshal.AllocHGlobal(bytes);
        try
        {
            for (int i = 0; i < bytes; i += 4) Marshal.WriteInt32(buf + i, 0);
            ushort len = count;
            int st = HidP_GetButtonCapsRaw(type, buf, ref len, pp);
            if (st != HIDP_STATUS_SUCCESS) { Console.WriteLine($"    HidP_GetButtonCaps(type {type}) status 0x{st:X8}"); return Array.Empty<HIDP_BUTTON_CAPS>(); }
            int n = Math.Min(len, (ushort)((bytes - 64) / SZ));
            var arr = new HIDP_BUTTON_CAPS[n];
            for (int i = 0; i < n; i++)
            {
                nint p = buf + i * SZ;
                arr[i] = new HIDP_BUTTON_CAPS
                {
                    UsagePage = (ushort)Marshal.ReadInt16(p, 0), ReportID = Marshal.ReadByte(p, 2),
                    IsAlias = Marshal.ReadByte(p, 3), BitField = (ushort)Marshal.ReadInt16(p, 4),
                    LinkCollection = (ushort)Marshal.ReadInt16(p, 6), LinkUsage = (ushort)Marshal.ReadInt16(p, 8),
                    LinkUsagePage = (ushort)Marshal.ReadInt16(p, 10), IsRange = Marshal.ReadByte(p, 12),
                    IsStringRange = Marshal.ReadByte(p, 13), IsDesignatorRange = Marshal.ReadByte(p, 14),
                    IsAbsolute = Marshal.ReadByte(p, 15),
                    UsageMin = (ushort)Marshal.ReadInt16(p, 56), UsageMax = (ushort)Marshal.ReadInt16(p, 58),
                    StringMin = (ushort)Marshal.ReadInt16(p, 60), StringMax = (ushort)Marshal.ReadInt16(p, 62),
                    DesignatorMin = (ushort)Marshal.ReadInt16(p, 64), DesignatorMax = (ushort)Marshal.ReadInt16(p, 66),
                    DataIndexMin = (ushort)Marshal.ReadInt16(p, 68), DataIndexMax = (ushort)Marshal.ReadInt16(p, 70),
                };
            }
            return arr;
        }
        finally { Marshal.FreeHGlobal(buf); }
    }

    static void DecodeReportWithHidP(int reportType, nint pp, byte[] rep, HIDP_VALUE_CAPS[] valCaps, HIDP_BUTTON_CAPS[] btnCaps)
    {
        foreach (var c in valCaps)
        {
            int lo = c.UsageMin, hi = Math.Min(c.UsageMax, (ushort)(c.UsageMin + 15));
            for (int u = lo; u <= hi; u++)
            {
                int st = HidP_GetUsageValue(reportType, c.UsagePage, (ushort)u, rep, (ushort)rep.Length, pp, out int raw);
                if (st == HIDP_STATUS_SUCCESS)
                {
                    int st2 = HidP_GetScaledUsageValue(reportType, c.UsagePage, (ushort)u, rep, (ushort)rep.Length, pp, out int scaled);
                    Console.WriteLine($"    0x{c.UsagePage:X4}:0x{u:X4} {UName(c.UsagePage, (ushort)u),-24} raw={raw,-10} scaled={(st2 == HIDP_STATUS_SUCCESS ? scaled.ToString() : $"(status 0x{st2:X8})")}");
                }
            }
        }
        // boolean/array usages (status flags): one GetUsages call per page+reportId array
        foreach (var grp in btnCaps.GroupBy(c => (c.ReportID, c.UsagePage)))
        {
            uint cap = 64; ushort[] list = new ushort[cap]; uint len = cap;
            int st = HidP_GetUsages(reportType, USAGE_DATA_ARRAY, grp.Key.UsagePage, list, ref len, pp, rep, (uint)rep.Length);
            if (st == HIDP_STATUS_SUCCESS)
            {
                var names = list.Take((int)len).Select(u => $"{u:X4}:{UName(grp.Key.UsagePage, u)}");
                Console.WriteLine($"    flags page 0x{grp.Key.UsagePage:X4} rptId={grp.Key.ReportID} ACTIVE => {string.Join(", ", names)}");
            }
        }
    }

    // ---------- Registry forensics for the cached descriptor ----------
    static void DumpRegForensics(string ifacePath, HIDD_ATTRIBUTES attr)
    {
        Console.WriteLine("\n  [Registry Device Parameters dump]");
        var parts = ifacePath.Split('#');
        if (parts.Length >= 3)
            DumpRegKey($@"SYSTEM\CurrentControlSet\Enum\HID\{parts[1]}\{parts[2]}\Device Parameters");
        string usbEnvid = $"vid_{attr.VendorID:X4}&pid_{attr.ProductID:X4}".ToLowerInvariant();
        try
        {
            using var parent = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Enum\USB\{usbEnvid}");
            foreach (var inst in parent?.GetSubKeyNames() ?? Array.Empty<string>())
                DumpRegKey($@"SYSTEM\CurrentControlSet\Enum\USB\{usbEnvid}\{inst}\Device Parameters");
        }
        catch (Exception ex) { Console.WriteLine($"    USB enum: {ex.Message}"); }
    }

    static void DumpRegKey(string keyPath)
    {
        try
        {
            using var k = Registry.LocalMachine.OpenSubKey(keyPath);
            if (k == null) { Console.WriteLine($"    {keyPath}: (absent)"); return; }
            Console.WriteLine($"    {keyPath}:");
            foreach (var name in k.GetValueNames().DefaultIfEmpty("(no values)"))
            {
                if (name == "(no values)") { Console.WriteLine("      (no values)"); continue; }
                var val = k.GetValue(name);
                if (val is byte[] b)
                {
                    string hex = b.Length <= 64 ? " = " + Convert.ToHexString(b).ToLowerInvariant() : $" (first 64: {Convert.ToHexString(b, 0, 64).ToLowerInvariant()})";
                    Console.WriteLine($"      {name} REG_BINARY {b.Length}B{hex}");
                }
                else Console.WriteLine($"      {name} = {val}");
            }
        }
        catch (Exception ex) { Console.WriteLine($"    {keyPath}: {ex.GetType().Name}: {ex.Message}"); }
    }

    // ---------- Usage-name tables (page 0x84 Power Device + 0x85 Battery) ----------
    static string UName(ushort page, ushort usage)
    {
        var tbl = page switch { 0x84 => P84, 0x85 => P85, _ => null };
        return tbl != null && tbl.TryGetValue(usage, out var n) ? n : "";
    }

    static Dictionary<ushort, string> ParseTable(string s) =>
        s.Split(';', StringSplitOptions.RemoveEmptyEntries)
         .Select(kv => kv.Split(' '))
         .ToDictionary(a => Convert.ToUInt16(a[0], 16), a => a[1]);

    static readonly Dictionary<ushort, string> P84 = ParseTable(
        "0x01 iName;0x02 PresentStatus;0x03 ChangedStatus;0x04 UPS;0x05 PowerSupply;0x10 BatterySystem;0x11 BatterySystemId;" +
        "0x12 Battery;0x13 BatteryId;0x14 Charger;0x15 ChargerId;0x16 PowerConverter;0x17 PowerConverterId;0x18 OutletSystem;" +
        "0x19 OutletSystemId;0x1A Input;0x1B InputId;0x1C Output;0x1D OutputId;0x1E Flow;0x1F FlowId;0x20 Outlet;0x21 OutletId;" +
        "0x22 Gang;0x23 GangId;0x24 PowerSummary;0x25 PowerSummaryId;0x30 Voltage;0x31 Current;0x32 Frequency;0x33 ApparentPower;" +
        "0x34 ActivePower;0x35 PercentLoad;0x36 Temperature;0x37 Humidity;0x38 BadCount;0x40 ConfigVoltage;0x41 ConfigCurrent;" +
        "0x42 ConfigFrequency;0x43 ConfigApparentPower;0x44 ConfigActivePower;0x45 ConfigPercentLoad;0x46 ConfigTemperature;" +
        "0x47 ConfigHumidity;0x50 SwitchOnControl;0x51 SwitchOffControl;0x52 ToggleControl;0x53 LowVoltageTransfer;" +
        "0x54 HighVoltageTransfer;0x55 DelayBeforeReboot;0x56 DelayBeforeStartup;0x57 DelayBeforeShutdown;0x58 Test;" +
        "0x59 ModuleReset;0x5A AudibleAlarmControl;0x60 Present;0x61 Good;0x62 InternalFailure;0x63 VoltageOutOfRange;" +
        "0x64 FrequencyOutOfRange;0x65 Overload;0x66 OverCharged;0x67 OverTemperature;0x68 ShutdownRequested;0x69 ShutdownImminent;" +
        "0x6B SwitchOnOff;0x6C Switchable;0x6D Used;0x6E Boost;0x6F Buck;0x70 Initialized;0x71 Tested;0x72 AwaitingPower;" +
        "0x73 CommunicationLost");

    static readonly Dictionary<ushort, string> P85 = ParseTable(
        "0x29 RemainingCapacityLimit;0x2A RemainingTimeLimit;0x2B AtRate;0x2C CapacityMode;0x40 TerminateCharge;" +
        "0x41 TerminateDischarge;0x42 BelowRemainingCapacityLimit;0x43 RemainingTimeLimitExpired;0x44 Charging;" +
        "0x45 Discharging;0x46 FullyCharged;0x47 FullyDischarged;0x4A SmartBatteryErrorCode;0x4B NeedReplacement;" +
        "0x60 AtRateTimeToFull;0x61 AtRateTimeToEmpty;0x62 AverageCurrent;0x63 MaxError;0x64 RelativeStateOfCharge;" +
        "0x65 AbsoluteStateOfCharge;0x66 RemainingCapacity;0x67 FullChargeCapacity;0x68 RunTimeToEmpty;" +
        "0x69 AverageTimeToEmpty;0x6A AverageTimeToFull;0x80 BatteryPackModelLevel;0x81 InternalChargeController;" +
        "0x82 PrimaryBatterySupport;0x83 DesignCapacity;0x84 SpecificationInfo;0x85 BatteryDate;0x86 CellChemistry;" +
        "0x87 CellVoltage;0x88 ChargerConnection?;0x8B DesignVoltage?;0xD0 SMBErrorCode?");

    // ---------- Live input-report capture (overlapped so we never hang) ----------
    [StructLayout(LayoutKind.Sequential)]
    struct OVERLAPPED
    {
        public nint Internal, InternalHigh, Offset, OffsetHigh, hEvent;
    }
    [DllImport("kernel32.dll", SetLastError = true)] static extern nint CreateEventW(nint sa, bool manual, bool initial, string? name);
    [DllImport("kernel32.dll")] static extern uint WaitForSingleObject(nint h, uint ms);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool ReadFile(nint h, byte[] buf, int len, out int read, ref OVERLAPPED ov);
    [DllImport("kernel32.dll")] static extern bool CancelIoEx(nint h, nint ov);
    [DllImport("kernel32.dll")] static extern bool SetEvent(nint h);
    const uint EVENT_MODIFY_STATE = 2, SYNCHRONIZE = 0x100000, FILE_FLAG_OVERLAPPED = 0x40000000, WAIT_TIMEOUT = 0x102;

    static void CaptureInputReports(string path, int inLen)
    {
        if (inLen <= 0) return;
        var oh = CreateFileW(path, GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_WRITE, 0, OPEN_EXISTING, FILE_FLAG_OVERLAPPED, 0);
        if (oh == -1) { Console.WriteLine($"  (input capture: open failed {Marshal.GetLastWin32Error()})"); return; }
        try
        {
            Console.WriteLine($"\n  [Capturing up to 3 live input reports, {inLen}B each, 3s timeout each]");
            for (int n = 0; n < 3; n++)
            {
                byte[] buf = new byte[inLen];
                var ev = CreateEventW(0, true, false, null);
                var ov = new OVERLAPPED { hEvent = ev };
                bool ok = ReadFile(oh, buf, buf.Length, out _, ref ov);
                uint wait = ok ? 0 : WaitForSingleObject(ev, 3000);
                if (!ok && wait == WAIT_TIMEOUT)
                {
                    CancelIoEx(oh, 0); WaitForSingleObject(ev, 500);
                    Console.WriteLine($"  report {n}: TIMEOUT (device sent nothing within 3 s)");
                }
                else
                {
                    if (!ok && wait != 0) { Console.WriteLine($"  report {n}: wait failed 0x{wait:X}"); }
                    else Console.WriteLine($"  report {n}: {Hex(buf)}");
                }
                SetEvent(ev); // ensure pending IO completes so CloseHandle is safe
                CloseHandle(ev);
                Thread.Sleep(250);
            }
        }
        finally { CloseHandle(oh); }
    }

    static string ReadWStr(nint h, Func<nint, byte[], int, bool> getter)
    {
        byte[] buf = new byte[512];
        return getter(h, buf, buf.Length) ? Encoding.Unicode.GetString(buf).TrimEnd('\0') : "(none)";
    }

    // Fallback: hidclass caches the full HID descriptor ("Device Descriptor" blob)
    // under HKLM\SYSTEM\CurrentControlSet\Enum\HID\<envid>\<inst>\Device Parameters.
    // Layout: bLength, bType, bcdHID(2), bCountry, bNumDesc=1, [0x22, wLen(2), report-desc bytes...]
    static byte[]? DescriptorFromRegistry(string ifacePath)
    {
        try
        {
            // \\?\hid#vid_075d&pid_0300#9&3b6b711f&0&0000#{guid}
            var parts = ifacePath.Split('#');
            if (parts.Length < 4) return null;
            string envid = parts[1], inst = parts[2];
            using var parent = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(
                $@"SYSTEM\CurrentControlSet\Enum\HID\{envid}");
            if (parent == null) return null;
            foreach (var sub in parent.GetSubKeyNames())
            {
                if (!sub.Equals(inst, StringComparison.OrdinalIgnoreCase) &&
                    !sub.StartsWith(inst + "&", StringComparison.OrdinalIgnoreCase)) continue;
                using var dp = parent.OpenSubKey(sub + @"\Device Parameters");
                if (dp?.GetValue("Device Descriptor") is byte[] dd && dd.Length > 9 && dd[6] == 0x22)
                {
                    int rdLen = dd[7] | (dd[8] << 8);
                    if (rdLen > 0 && 9 + rdLen <= dd.Length)
                        return dd.AsSpan(9, rdLen).ToArray();
                }
            }
            return null;
        }
        catch { return null; }
    }

    // ---------- Report-descriptor mini-parser ----------
    // Emits every Input/Output/Feature field with its usages + logical range.
    static void DecodeDescriptor(byte[] d)
    {
        ushort page = 0;
        int reportSize = 0, reportCount = 0, logMin = 0, logMax = 0, reportId = 0;
        var usages = new List<(ushort page, ushort usage)>();
        var usageStack = new Stack<(ushort, ushort)>(); // collections
        var globalStack = new Stack<(ushort p, int rs, int rc, int lmin, int lmax, int rid)>();

        int i = 0;
        while (i < d.Length)
        {
            byte b = d[i];
            if (b == 0xFE) // long item
            {
                if (i + 2 >= d.Length) break;
                i += 2 + d[i + 1];
                continue;
            }
            if (b == 0x00) { i++; continue; } // padding
            int size = b & 0x03; if (size == 3) size = 4;
            int tag = (b >> 4) & 0x0F;
            int count = (b >> 2) & 0x03;
            if (i + 1 + size > d.Length) break;
            long val = 0;
            for (int k = 0; k < size; k++) val |= (long)d[i + 1 + k] << (8 * k);
            if (size == 1 && (val & 0x80) != 0) val -= 0x100;
            if (size == 2 && (val & 0x8000) != 0) val -= 0x10000;
            if (size == 4 && (val & 0x80000000L) != 0) val -= 0x100000000L;
            i += 1 + size;

            if (tag <= 7) // global
            {
                switch (tag)
                {
                    case 0: page = (ushort)val; break;
                    case 1: logMin = (int)val; break;
                    case 2: logMax = (int)val; break;
                    case 7: reportSize = (int)val; break;
                    case 8: reportId = (int)val; break;
                    case 9: reportCount = (int)val; break;
                    case 10:
                        globalStack.Push((page, reportSize, reportCount, logMin, logMax, reportId)); break;
                    case 11:
                        if (globalStack.Count > 0)
                        {
                            var g = globalStack.Pop();
                            page = g.p; reportSize = g.rs; reportCount = g.rc; logMin = g.lmin; logMax = g.lmax; reportId = g.rid;
                        }
                        break;
                }
            }
            else // local (tag 8..15)
            {
                if (tag == 0) // Usage
                {
                    if (count == 2) usageStack.Push((page, (ushort)val)); // usage w/ collection
                    else usages.Add((page, (ushort)val));
                    continue;
                }
                if (tag == 1) { usages.Add((page, (ushort)val)); continue; } // UsageMin marker (rough)
                if (tag == 2) { usages.Add((page, (ushort)val)); continue; } // UsageMax (rough: emit as usage)

                if (tag == 10) // Collection
                {
                    var u = usageStack.Count > 0 ? usageStack.Pop() : (page, (ushort)0);
                    Console.WriteLine($"  COLLECTION {CollectionName((int)val, u)}");
                    continue;
                }
                if (tag == 12) { Console.WriteLine("  END COLLECTION"); continue; }

                if (tag == 8 || tag == 9 || tag == 11) // Input/Output/Feature
                {
                    string kind = tag == 8 ? "INPUT" : tag == 9 ? "OUTPUT" : "FEATURE";
                    if (usages.Count == 0)
                        Console.WriteLine($"  {kind,-7} id={reportId,-3} {reportCount}x{reportSize}b  (constant/padding)");
                    else
                        foreach (var (up, uu) in usages)
                            Console.WriteLine($"  {kind,-7} id={reportId,-3} {reportCount}x{reportSize}b  page 0x{up:X4} usage 0x{uu:X4}  range {logMin}..{logMax}");
                    usages.Clear();
                }
            }
        }
    }

    static string CollectionName(int type, (ushort page, ushort usage) u)
    {
        string t = type switch
        {
            0x00 => "Physical", 0x01 => "Application", 0x02 => "Logical", 0x80 => "BatterySystem",
            0x81 => "BatterySystem", 0x82 => "ChargerSystem", _ => $"0x{type:X2}"
        };
        return $"{t} (page 0x{u.page:X4} usage 0x{u.usage:X4})";
    }

    static string Hex(byte[] b) => Convert.ToHexString(b).ToLowerInvariant();

    sealed class TeeWriter : TextWriter
    {
        readonly TextWriter a, b;
        public TeeWriter(TextWriter a, TextWriter b) { this.a = a; this.b = b; }
        public override Encoding Encoding => a.Encoding;
        public override void Write(char c) { a.Write(c); b.Write(c); }
        public override void Write(char[] buf, int index, int count) { a.Write(buf, index, count); b.Write(buf, index, count); }
        public override void Write(string? s) { a.Write(s); b.Write(s); }
        public override void Flush() { a.Flush(); b.Flush(); }
    }
}
