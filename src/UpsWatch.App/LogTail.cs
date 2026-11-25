using System.Runtime.InteropServices;
using System.Text;

namespace UpsWatch.App;

/// <summary>
/// Tail reader for upswatch.log: seeks near EOF, returns the last ≤300 lines,
/// plus per-line classification (danger / success / default) used to color
/// the live log view. Read-only and fully tolerant of a missing/locked file.
/// </summary>
internal static class LogTail
{
    public static List<string> ReadTail(string path, int maxBytes = 64 * 1024, int maxLines = 300)
    {
        var lines = new List<string>();
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            long start = Math.Max(0, fs.Length - maxBytes);
            fs.Seek(start, SeekOrigin.Begin);
            using var sr = new StreamReader(fs, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            string? line;
            while ((line = sr.ReadLine()) != null) lines.Add(line);
            if (start > 0 && lines.Count > 0) lines.RemoveAt(0);   // first line may be partial
        }
        catch { /* missing/unreadable log → nothing to show */ }
        if (lines.Count > maxLines) lines.RemoveRange(0, lines.Count - maxLines);
        return lines;
    }

    public static Color LineColor(string line)
    {
        if (IsGood(line)) return Theme.Success;
        if (IsBad(line)) return Theme.Danger;
        return Theme.LogText;
    }

    /// <summary>Lines important enough to force a scroll to the end.</summary>
    public static bool IsAlert(string line) => IsBad(line) || ContainsAny(line, "warn");

    // "shutdown cancelled" / "ac restored" read as recoveries → check good first.
    private static bool IsGood(string line) =>
        ContainsAny(line, "cancel", "abort", "restored", "recovered", "ac ok", "normal");

    private static bool IsBad(string line) =>
        ContainsAny(line, "shutdown", "critical", "emergency", "imminent", "fail", "error", "lost");

    private static bool ContainsAny(string s, params string[] needles)
    {
        foreach (var n in needles)
            if (s.Contains(n, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }
}

/// <summary>
/// Read-only RichTextBox that tails AppPaths.Log: initial fill from the last
/// 64 KB, then incremental appends whenever the file grows (byte-offset
/// tracked, partial trailing lines deferred), re-tail on shrink/rotation.
/// Per-line colors via <see cref="LogTail.LineColor"/>, capped at 300 lines,
/// auto-scroll only when the viewport was already at the bottom or an alert
/// line arrives. Redraw is frozen during batch edits to avoid flicker.
/// </summary>
internal sealed class LogTailView : RichTextBox
{
    private const int MaxLines = 300;
    private const int WM_SETREDRAW = 0x000B;
    private const int SB_VERT = 1;

    private string _path = "";
    private long _len;
    private DateTime _writeUtc = DateTime.MinValue;
    private bool _loaded;

    [DllImport("user32.dll")]
    private static extern nint SendMessage(nint hWnd, int msg, nint wParam, nint lParam);

    [DllImport("user32.dll")]
    private static extern bool GetScrollInfo(nint hwnd, int bar, ref SCROLLINFO info);

    [StructLayout(LayoutKind.Sequential)]
    private struct SCROLLINFO
    {
        public uint cbSize; public uint fMask;
        public int nMin; public int nMax; public uint nPage;
        public int nPos; public int nTrackPos;
    }

    public LogTailView()
    {
        ReadOnly = true;
        BackColor = Theme.Inset;
        ForeColor = Theme.LogText;
        Font = new Font("Consolas", 8.25f);
        BorderStyle = BorderStyle.None;
        WordWrap = false;
        // Host (StatusWindow.ArrangeMonitor) sets bounds manually — Dock here
        // fought those bounds and let text spill past the card border (v0.2.3).
        DetectUrls = false;
        HideSelection = false;
        ScrollBars = RichTextBoxScrollBars.Vertical;   // no always-visible light gutters
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        // Win11 themed (dark) scrollbars for this control; harmless no-op if unavailable.
        try { SetWindowTheme(Handle, "DarkMode_Explorer", null); } catch { /* cosmetic only */ }
    }

    [DllImport("uxtheme.dll", CharSet = CharSet.Unicode)]
    private static extern int SetWindowTheme(IntPtr hWnd, string? pszSubAppName, string? pszSubIdList);

    /// <summary>Cheap poll (2 Hz): no-ops unless the log file actually changed.</summary>
    public void RefreshFrom(string path)
    {
        _path = path;
        try
        {
            if (!_loaded) { Reload(); return; }
            var fi = new FileInfo(path);
            if (!fi.Exists) return;
            if (fi.Length < _len || fi.LastWriteTimeUtc < _writeUtc ||
                (fi.Length == _len && fi.LastWriteTimeUtc != _writeUtc))
            {
                Reload();          // truncated/rotated/rewritten → re-tail
                return;
            }
            if (fi.Length == _len) return;
            AppendGrowth(fi);
        }
        catch { /* a broken tail must never take down the UI */ }
    }

    private void Reload()
    {
        var lines = LogTail.ReadTail(_path);
        Freeze(true);
        ReadOnly = false;
        Clear();
        AppendLines(lines.ToArray(), scrollToEnd: true);
        ReadOnly = true;
        Freeze(false);
        try
        {
            var fi = new FileInfo(_path);
            _len = fi.Exists ? fi.Length : 0;
            _writeUtc = fi.LastWriteTimeUtc;
        }
        catch { _len = 0; _writeUtc = DateTime.MinValue; }
        _loaded = true;
    }

    private void AppendGrowth(FileInfo fi)
    {
        long avail = fi.Length - _len;
        if (avail > 4 * 1024 * 1024) { Reload(); return; }   // runaway growth → re-tail

        var buf = new byte[avail];
        int read = 0;
        using (var fs = new FileStream(_path, FileMode.Open, FileAccess.Read,
                   FileShare.ReadWrite | FileShare.Delete))
        {
            fs.Seek(_len, SeekOrigin.Begin);
            while (read < buf.Length)
            {
                int n = fs.Read(buf, read, buf.Length - read);
                if (n <= 0) break;
                read += n;
            }
        }

        string text = Encoding.UTF8.GetString(buf, 0, read);
        int cut = text.LastIndexOf('\n');
        if (cut < 0) return;                                  // no complete line yet
        string consumed = text[..(cut + 1)];
        _len += Encoding.UTF8.GetByteCount(consumed);
        _writeUtc = fi.LastWriteTimeUtc;

        var newLines = consumed.Replace("\r", "").Split('\n', StringSplitOptions.RemoveEmptyEntries);
        if (newLines.Length == 0) return;

        bool atBottom = IsAtBottom();
        bool alert = false;
        foreach (var l in newLines) if (LogTail.IsAlert(l)) { alert = true; break; }

        Freeze(true);
        ReadOnly = false;
        AppendLines(newLines, scrollToEnd: atBottom || alert);
        ReadOnly = true;
        Freeze(false);
    }

    private void AppendLines(string[] lines, bool scrollToEnd)
    {
        Select(TextLength, 0);
        foreach (var line in lines)
        {
            SelectionColor = LogTail.LineColor(line);
            SelectedText = line + "\n";
        }
        SelectionColor = ForeColor;

        int over = Lines.Length - MaxLines;
        if (over > 0)
        {
            int cutIdx = GetFirstCharIndexFromLine(over);
            if (cutIdx > 0) { Select(0, cutIdx); SelectedText = string.Empty; }
        }

        if (scrollToEnd)
        {
            Select(TextLength, 0);
            ScrollToCaret();
        }
    }

    private bool IsAtBottom()
    {
        if (!IsHandleCreated) return true;
        var si = new SCROLLINFO { cbSize = (uint)Marshal.SizeOf<SCROLLINFO>(), fMask = 0x17 /*SIF_ALL*/ };
        if (!GetScrollInfo(Handle, SB_VERT, ref si)) return true;
        return si.nPos + (int)si.nPage >= si.nMax - 3;
    }

    private void Freeze(bool on)
    {
        if (!IsHandleCreated) return;
        SendMessage(Handle, WM_SETREDRAW, on ? 0 : 1, 0);
        if (!on) { Invalidate(); Update(); }
    }
}
