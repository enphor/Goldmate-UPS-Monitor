using UpsWatch.Core;

namespace UpsWatch.App;

/// <summary>
/// Background thread that polls FEATURE report 0x01 from the UPS over HID
/// (verified protocol, probe v7/v8). Survives device removal: closes the handle,
/// keeps retrying enumeration; reports the link as lost after 3 failed polls.
/// Never blocks the UI thread: every native call runs with a timeout.
/// </summary>
internal sealed class HidPoller : IDisposable
{
    private readonly object _lk = new();
    private nint _h = -1;
    private string? _path;
    private Thread? _th;
    private volatile bool _stop, _rescan, _batteryHint;
    private FeatureReport01.Snapshot? _latest;
    private DateTime _lastOkUtc = DateTime.MinValue;
    private int _fails;

    public int Vid { get; } public int Pid { get; }

    public HidPoller(int vid, int pid) { Vid = vid; Pid = pid; }

    public void Start() => (_th = new Thread(Loop) { IsBackground = true, Name = "HidPoller" }).Start();
    public void Rescan() { _rescan = true; }
    public void SetBatteryHint(bool b) => _batteryHint = b;

    public (FeatureReport01.Snapshot? Snap, DateTime LastOkUtc, bool Lost) State
    {
        get
        {
            lock (_lk)
            {
                double ago = (DateTime.UtcNow - _lastOkUtc).TotalSeconds;
                bool lost = ago > (_batteryHint ? 6 : 12);
                return (_latest, _lastOkUtc, lost);
            }
        }
    }

    private void Loop()
    {
        while (!_stop)
        {
            try
            {
                if (_h == -1 || _rescan) Reopen();
                if (_h != -1)
                {
                    byte[] b = new byte[FeatureReport01.Size]; b[0] = FeatureReport01.ReportId;
                    var snap = TryGetFeature(_h, b, 2500) ? FeatureReport01.Decode(b) : null;
                    lock (_lk)
                    {
                        if (snap != null && snap.Present)
                        {
                            if (_fails >= 3) AppLog.Line("HID link recovered");
                            _latest = snap; _lastOkUtc = DateTime.UtcNow; _fails = 0;
                        }
                        else if (++_fails == 3)
                        {
                            AppLog.Line($"HID poll failing 3x (err {System.Runtime.InteropServices.Marshal.GetLastWin32Error()}) — reopening");
                            CloseHandle();
                        }
                    }
                }
            }
            catch (Exception ex) { AppLog.Line("poller: " + ex.Message); }
            _rescan = false;
            int sleepMs = _batteryHint ? 1500 : 5000;
            for (int i = 0; i < sleepMs / 200 && !_stop; i++) Thread.Sleep(200);
        }
        CloseHandle();
    }

    private void Reopen()
    {
        CloseHandle();
        foreach (var path in EnumerateUpsPaths(Vid, Pid))
        {
            var h = Win32.CreateFileW(path, Win32.GENERIC_READ | Win32.GENERIC_WRITE,
                Win32.FILE_SHARE_READ | Win32.FILE_SHARE_WRITE, 0, Win32.OPEN_EXISTING, 0, 0);
            if (h == -1) continue;
            byte[] b = new byte[FeatureReport01.Size]; b[0] = FeatureReport01.ReportId;
            var snap = TryGetFeature(h, b, 2500) ? FeatureReport01.Decode(b) : null;
            if (snap != null && snap.Present)
            {
                _h = h; _path = path;
                lock (_lk) { _latest = snap; _lastOkUtc = DateTime.UtcNow; _fails = 0; }
                AppLog.Line($"UPS attached: {path}");
                return;
            }
            Win32.CloseHandle(h); // wrong collection or unresponsive
        }
        AppLog.Line("UPS not found on HID — will keep retrying");
    }

    private void CloseHandle()
    {
        if (_h != -1) { Win32.CloseHandle(_h); _h = -1; _path = null; }
    }

    /// <summary>GetFeature with hard timeout — a wedged control transfer never
    /// blocks the poller loop (the orphaned task dies with the next handle close).</summary>
    private static bool TryGetFeature(nint h, byte[] b, int ms)
    {
        try
        {
            var t = Task.Run(() => Win32.HidD_GetFeature(h, b, b.Length));
            return t.Wait(ms) && t.Result;
        }
        catch { return false; }
    }

    internal static IEnumerable<string> EnumerateUpsPaths(int vid, int pid)
    {
        string needle = $"vid_{vid:x4}&pid_{pid:x4}";
        Win32.HidD_GetHidGuid(out var hidGuid);
        nint set = Win32.SetupDiGetClassDevsW(ref hidGuid, null, 0, Win32.DIGCF_PRESENT | Win32.DIGCF_DEVICEINTERFACE);
        if (set == -1) yield break;
        try
        {
            for (int i = 0; ; i++)
            {
                var ifd = new Win32.SP_DEVICE_INTERFACE_DATA { cbSize = System.Runtime.InteropServices.Marshal.SizeOf<Win32.SP_DEVICE_INTERFACE_DATA>() };
                if (!Win32.SetupDiEnumDeviceInterfaces(set, 0, ref hidGuid, i, ref ifd)) yield break;
                Win32.SetupDiGetDeviceInterfaceDetailW(set, ref ifd, 0, 0, out int req, 0);
                if (req <= 0) continue;
                nint buf = System.Runtime.InteropServices.Marshal.AllocHGlobal(req);
                try
                {
                    System.Runtime.InteropServices.Marshal.WriteInt32(buf, nint.Size == 8 ? 8 : 4);
                    if (!Win32.SetupDiGetDeviceInterfaceDetailW(set, ref ifd, buf, req, out _, 0)) continue;
                    string path = System.Runtime.InteropServices.Marshal.PtrToStringUni(buf + 4) ?? "";
                    if (path.Contains(needle, StringComparison.OrdinalIgnoreCase)) yield return path;
                }
                finally { System.Runtime.InteropServices.Marshal.FreeHGlobal(buf); }
            }
        }
        finally { Win32.SetupDiDestroyDeviceInfoList(set); }
    }

    public void Dispose() { _stop = true; _th?.Join(3000); }
}
