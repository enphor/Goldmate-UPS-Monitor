// DeepProbe — full-data analysis probe for the GoldenMate USB UPS (VID_075D PID_0300).
//
// What it does, in order:
//   1. Enumerates HID interfaces, picks the UPS (all its collection interfaces).
//   2. Fetches the RAW report descriptor (IOCTL, registry-cache fallback) and parses it
//      completely: every Input/Output/Feature FIELD with its bit offset, size, logical/
//      physical range, units + unit exponent, and its full collection path
//      (UPS > Input > Voltage etc). This is what lets us tell input.voltage apart from
//      output.voltage even though both are usage 0x84:0x30.
//   3. Reads every FEATURE report id the descriptor declares (thread-guarded control
//      transfers; rude ids are marked and skipped) + string descriptors.
//   4. Samples continuously for N seconds (arg, default 90): drains the interrupt pipe
//      (all input reports), polls every working feature id once per second, and polls
//      GetSystemPowerStatus once per second. Every decoded field value is logged on
//      change and stored in a time series.
//   5. Prints a per-field summary (samples, min/max/last in engineering units, whether
//      the field EVER changes) and writes raw.csv + fieldmap.json + the text report
//      next to the exe.
//
// Usage:  DeepProbe.exe [seconds]
// Mid-run the probe asks you to unplug the UPS from the wall for ~10 s and plug it
// back, so both mains and battery states get sampled.
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;

namespace DeepProbe;

internal static class Program
{
    static StreamWriter _file = null!;
    static readonly List<string[]> CsvRows = [];
    static readonly List<string> ChangeLog = [];
    static readonly Dictionary<string, FieldStat> Stats = [];
    static double _t0; // seconds offset applied to field keys seen during phase A

    static void Main(string[] args)
    {
        double duration = 90;
        if (args.Length > 0 && double.TryParse(args[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var d) && d >= 5)
            duration = Math.Min(d, 3600);

        Console.OutputEncoding = Encoding.UTF8;
        string dir = AppContext.BaseDirectory;
        string stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
        try
        {
            _file = new StreamWriter(Path.Combine(dir, $"DeepProbe_{stamp}.txt"), false, Encoding.UTF8) { AutoFlush = true };
            Console.SetOut(new TeeWriter(Console.Out, _file));
            Console.SetError(new TeeWriter(Console.Error, _file));
        }
        catch { }
        CsvRows.Add(["t_s", "type", "id", "raw_hex"]);

        try { Run(duration, dir, stamp); }
        catch (Exception ex) { Console.WriteLine($"\n!!! FATAL: {ex}"); }
        _file?.Flush();
    }

    static void Log(string s) => Console.WriteLine(s);

    // ============================ main flow ============================
    static void Run(double duration, string dir, string stamp)
    {
        Log($"DeepProbe v3.2 {DateTime.Now:yyyy-MM-dd HH:mm:ss} (duration {duration:F0}s)");
        Log(new string('=', 78));

        var (path, h, pp, caps) = OpenUps();
        if (h == -1) { Log("UPS not found - connect it and rerun."); return; }
        try
        {
            DescribeStrings(h);

            byte[]? desc = GetRawDescriptor(h);
            desc ??= DescriptorFromRegistry(path);
            if (desc == null && path.Contains("vid_075d&pid_0300", StringComparison.OrdinalIgnoreCase))
            {
                desc = BuiltinDescriptor;
                Log("   using BUILT-IN 270-byte descriptor (from NUT usbhid idowell debug log for 075d:0300;");
                Log("   v8 caps on this unit match this variant: FEATURE 0x01=20B, INPUT 0x02=7B, INPUT 0x06=33B)");
            }
            if (desc == null) { Log("!! could not obtain report descriptor; falling back to caps-only decode"); }

            List<Field> fields = [];
            if (desc != null)
            {
                fields = DescriptorParser.Parse(desc, Log);
                // vendor lies about the voltage unit exponent (+5); raw/100 matches Win32_Battery (221 -> 2.21 V).
                foreach (var f in fields) if (f.Units == 0x00F0D121 && f.UnitExp > 0) f.UnitExp = -2;
                Log($"\nDescriptor parsed: {fields.Count(f => f.Type == MainItem.Input)} input fields, " +
                    $"{fields.Count(f => f.Type == MainItem.Feature)} feature fields, " +
                    $"{fields.Count(f => f.Type == MainItem.Output)} output fields");
                DumpFieldMap(fields);
                WriteJson(Path.Combine(dir, $"DeepProbe_{stamp}_fieldmap.json"), fields, desc);
                Coverage(fields, caps);
            }

            // ---- one-shot pass: every feature id, then HidP cross-check ----
            // Blind-probe 0x01..0x0A as well: on this firmware GET_FEATURE for 0x01 works even
            // when no descriptor was obtainable, and reads of 0x09/0x0A are safe (only writes to
            // them hang the MCU - v8 verified).
            var featIds = fields.Where(f => f.Type == MainItem.Feature).Select(f => f.Id)
                                .Concat(Enumerable.Range(1, 10)).Distinct().OrderBy(x => x).ToList();
            var workingFeat = new List<byte>();
            Log($"\n[Feature reports declared by descriptor: {string.Join(", ", featIds.Select(x => "0x" + x.ToString("X2")))}]");
            foreach (byte id in featIds.Select(x => (byte)x))
            {
                byte[] buf = new byte[Math.Max((int)caps.FeatureReportByteLength, 2)];
                buf[0] = id;
                var (ok, err) = GuardedControl($"GetFeature 0x{id:X2}", b => HidD_GetFeature(h, b, b.Length), buf, 1500);
                if (ok)
                {
                    workingFeat.Add(id);
                    Log($"  FEATURE 0x{id:X2}: {Hex(buf)}");
                    Log("    " + DecodeStandard(id, pp, buf, REPORT_FEATURE));
                    if (id == 0x01) Log("    " + DecodeIddFrame(buf));
                    Log("    strings: " + StringCells(buf));
                }
                else Log($"  FEATURE 0x{id:X2}: FAILED err={err}");
            }

            // ---- live sampling ----
            Log($"\n>>> SAMPLING {duration:F0}s. At the PROMPT (t=3s) unplug the UPS from the WALL for ~10 s, then plug back. <<<");
            var samples = SampleLoop(h, pp, caps, fields, workingFeat, duration);

            // ---- one guarded HidD_GetInputReport per declared input id (safe at the end) ----
            var inIds = fields.Where(f => f.Type == MainItem.Input).Select(f => f.Id).Distinct().OrderBy(x => x).DefaultIfEmpty(0);
            Log("\n[GetInputReport per declared id (end of run, after live sampling)]");
            foreach (byte id in inIds.Select(x => (byte)x))
            {
                byte[] buf = new byte[Math.Max((int)caps.InputReportByteLength, 2)];
                buf[0] = id;
                var (ok, err) = GuardedControl($"GetInputReport 0x{id:X2}", b => HidD_GetInputReport(h, b, b.Length), buf, 1500);
                Log(ok ? $"  INPUT 0x{id:X2}: {Hex(buf)}   ({DecodeStandard(id, pp, buf, REPORT_INPUT)}){ExtraInputDecode(id, buf)}"
                       : $"  INPUT 0x{id:X2}: FAILED err={err} (normal: live data arrives on the interrupt pipe)");
            }

            Summarize(samples, fields);
            WriteCsv(Path.Combine(dir, $"DeepProbe_{stamp}_raw.csv"));
            Log("\nDone. Send the DeepProbe_*.txt / _raw.csv / _fieldmap.json files back (all next to the exe).");
        }
        finally { CloseHandle(h); if (pp != 0) HidD_FreePreparsedData(pp); }
    }

    // ============================ sampling ============================
    static List<(double t, int type, int id, byte[] data)> SampleLoop(
        nint h, nint pp, HIDP_CAPS caps, List<Field> fields, List<byte> workingFeat, double duration)
    {
        var samples = new List<(double, int, int, byte[])>();
        var sw = System.Diagnostics.Stopwatch.StartNew();
        string path = _upsPath;
        nint oh = CreateFileW(path, GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_WRITE, 0, OPEN_EXISTING, FILE_FLAG_OVERLAPPED, 0);
        bool promptShown = false;
        double nextFeat = 0, nextOs = 0;
        int ctrlStuck = 0;
        try
        {
            while (sw.Elapsed.TotalSeconds < duration)
            {
                double t = sw.Elapsed.TotalSeconds;
                if (!promptShown && t >= 3)
                {
                    promptShown = true;
                    Log($"\n[{t:F0}s] >>>>>> UNPLUG THE UPS FROM THE WALL NOW - wait ~10 s - plug back in <<<<<<\n");
                }

                // drain the interrupt pipe in 250 ms slices
                if (oh != -1)
                {
                    byte[] buf = new byte[Math.Max((int)caps.InputReportByteLength, 1)];
                    nint ev = CreateEventW(0, true, false, null);
                    var ov = new OVERLAPPED { hEvent = ev };
                    bool ok = ReadFile(oh, buf, buf.Length, out _, ref ov);
                    uint wait = ok ? 0u : WaitForSingleObject(ev, 250);
                    if (!ok && wait == WAIT_TIMEOUT) { CancelIoEx(oh, 0); WaitForSingleObject(ev, 200); }
                    CloseHandle(ev);
                    if (ok || wait == 0)
                    {
                        byte id = buf[0];
                        Log($"[{t:F1}s] INPUT 0x{id:X2}: {Hex(buf)}{ExtraInputDecode(id, buf)}");
                        Log("        " + DecodeStandard(id, pp, buf, REPORT_INPUT));
                        Record("INPUT", id, t, buf, fields, samples);
                    }
                }

                if (t >= nextFeat)
                {
                    nextFeat = t + 1.0;
                    foreach (byte id in workingFeat)
                    {
                        if (Volatile.Read(ref ctrlStuck) != 0) break;
                        byte[] fr = new byte[Math.Max((int)caps.FeatureReportByteLength, 2)];
                        fr[0] = id;
                        var (okf, errf) = GuardedControl($"GetFeature 0x{id:X2}", b => HidD_GetFeature(h, b, b.Length), fr, 1500);
                        if (!okf)
                        {
                            if (errf == -2) { Volatile.Write(ref ctrlStuck, 1); Log($"[{t:F1}s] control endpoint stuck at FEATURE 0x{id:X2} - feature polling stopped"); }
                            break;
                        }
                        if (id == 0x01)
                        {
                            Log($"[{t:F1}s] FEATURE 0x01: {Hex(fr)}");
                            Log("        " + DecodeIddFrame(fr));
                        }
                        Record("FEATURE", id, t, fr, fields, samples);
                    }
                    foreach (byte iid in new byte[] { 0x02, 0x06 })
                    {
                        if (Volatile.Read(ref ctrlStuck) != 0) break;
                        byte[] ib = new byte[Math.Max((int)caps.InputReportByteLength, 2)];
                        ib[0] = iid;
                        var (oki, _) = GuardedControl($"GetInputReport 0x{iid:X2}", b => HidD_GetInputReport(h, b, b.Length), ib, 1500);
                        if (oki) Record("INPUT", iid, t, ib, fields, samples);
                    }
                }

                if (t >= nextOs)
                {
                    nextOs = t + 1.0;
                    if (GetSystemPowerStatus(out var sps))
                        Log($"[{t:F1}s] OS: AC={sps.ACLineStatus} flag=0x{sps.BatteryFlag:X2} pct={(sps.BatteryLifePercent == 255 ? "?" : sps.BatteryLifePercent + "%")} life={sps.BatteryLifeTime}s");
                }
            }
        }
        finally { if (oh != -1) { CancelIoEx(oh, 0); CloseHandle(oh); } }
        Log("\n[INPUT 0x06 ASCII across run]");
        var six = samples.Where(s => s.Item2 == MainItem.Input && s.Item3 == 0x06)
                         .Select(s => (t: s.Item1, txt: System.Text.Encoding.ASCII.GetString(s.Item4, 1, Math.Min(s.Item4.Length - 1, 32)))).ToList();
        if (six.Count == 0) Log("  (no samples)");
        foreach (var g in six.GroupBy(x => x.txt))
            Log($"  x{g.Count(),3}: \"{g.Key}\"  (first at t={six.First(x => x.txt == g.Key).t:F1}s)");
        Log("[INPUT 0x02 seq/pct/runtime across run]");
        var two = samples.Where(s => s.Item2 == MainItem.Input && s.Item3 == 0x02).Select(s => (t: s.Item1, d: s.Item4)).ToList();
        if (two.Count == 0) Log("  (no samples)");
        foreach (var g in two.GroupBy(x => $"{x.d[2]}/{BitConverter.ToUInt32(x.d, 3)}"))
            Log($"  x{g.Count(),3}: seq {g.First().d[1]:X2}->{g.Last().d[1]:X2} pct={g.First().d[2]} runtime={BitConverter.ToUInt32(g.First().d, 3)}s  (first at t={g.First().t:F1}s)");
        return samples;
    }

    // decode all descriptor fields for one received report; log changes; keep stats
    static void Record(string kind, int id, double t, byte[] rep, List<Field> fields,
                       List<(double, int, int, byte[])> samples)
    {
        int type = kind == "INPUT" ? MainItem.Input : MainItem.Feature;
        lock (samples) samples.Add((t, type, id, (byte[])rep.Clone()));
        CsvRows.Add([t.ToString("F1", CultureInfo.InvariantCulture), kind, "0x" + id.ToString("X2"), Hex(rep)]);

        foreach (var f in fields)
        {
            if (f.Type != type || f.Id != id || f.Usages.Count == 0) continue;
            if (!ExtractBits(rep, f.BitOffset, f.BitSize, out long raw)) continue;
            double eng = ToEng(f, raw);
            string key = f.Path;
            var st = Stats.TryGetValue(key, out var s) ? s : (Stats[key] = new FieldStat(f));
            bool first = st.N == 0;
            if (!first && raw != st.LastRaw)
            {
                string msg = $"[{t:F1}s] CHANGE {key}: {Fmt(st.LastRaw, st.LastEng)} -> {Fmt(raw, eng)}";
                ChangeLog.Add(msg);
                Log("        " + msg);
            }
            st.N++; st.Min = first ? eng : Math.Min(st.Min, eng); st.Max = first ? eng : Math.Max(st.Max, eng);
            st.MinRaw = first ? raw : Math.Min(st.MinRaw, raw); st.MaxRaw = first ? raw : Math.Max(st.MaxRaw, raw);
            st.LastRaw = raw; st.LastEng = eng; st.LastT = t;
        }
    }

    // ============================ summaries ============================
    static void Summarize(List<(double t, int type, int id, byte[] data)> samples, List<Field> fields)
    {
        Log("\n" + new string('=', 78));
        Log("FIELD SUMMARY (engineering units; from the descriptor's logical/physical/unit scaling)");
        Log(new string('-', 78));
        Log($"{"field",-44} {"n",5} {"min",10} {"max",10} {"last",10}  unit  changes?");
        foreach (var (key, st) in Stats.OrderBy(kv => kv.Key))
        {
            string chg = st.MinRaw != st.MaxRaw ? "YES" : "no";
            Log($"{key,-44} {st.N,5} {st.Min,10:F2} {st.Max,10:F2} {st.LastEng,10:F2}  {st.Unit,-5} {chg}");
        }
        var unseen = fields.Where(f => f.Usages.Count > 0 && !Stats.ContainsKey(f.Path)).ToList();
        if (unseen.Count > 0)
        {
            Log("\nFields declared but never sampled (their report id never arrived / read failed):");
            foreach (var f in unseen) Log($"  {f.Path}  ({(f.Type == MainItem.Input ? "INPUT" : "FEATURE")} 0x{f.Id:X2})");
        }
        if (ChangeLog.Count > 0)
        {
            Log($"\nCHANGE LOG ({ChangeLog.Count} events):");
            foreach (var c in ChangeLog) Log("  " + c);
        }
        int inp = samples.Count(s => s.type == MainItem.Input), fet = samples.Count(s => s.type == MainItem.Feature);
        Log($"\nSamples: {inp} input reports, {fet} feature polls.");
    }

    // ============================ decoding helpers ============================
    static bool ExtractBits(byte[] rep, int bitOffset, int bitSize, out long raw)
    {
        raw = 0;
        if (bitSize <= 0 || bitSize > 63) return false;
        for (int i = 0; i < bitSize; i++)
        {
            int bit = bitOffset + i;
            int byteIdx = 1 + (bit >> 3); // byte 0 is the report id
            if (byteIdx >= rep.Length) return false;
            raw |= (long)((rep[byteIdx] >> (bit & 7)) & 1) << i;
        }
        return true;
    }

    static double ToEng(Field f, long raw)
    {
        if (f.LogMin < 0 && (raw & (1L << (f.BitSize - 1))) != 0) raw -= 1L << f.BitSize; // sign-extend
        if (f.PhysMin != 0 || f.PhysMax != 0)
            return f.PhysMin + (raw - f.LogMin) * (double)(f.PhysMax - f.PhysMin) / Math.Max(1, f.LogMax - f.LogMin);
        int exp = f.UnitExp; // parser already stores the signed value (do NOT re-mask the nibble)
        if (f.Units != 0 && exp != 0) return raw * Math.Pow(10, exp);
        return raw;
    }

    // engineering unit from the usage name + descriptor units
    static string EngUnit(Field f)
    {
        string u = f.Usages.Count > 0 ? UName(f.Usages[0].page, f.Usages[0].usage) : "";
        return u switch
        {
            "Voltage" => "V", "Current" => "A", "Frequency" => "Hz", "ActivePower" => "W",
            "ApparentPower" => "VA", "PercentLoad" => "%", "Temperature" => "C",
            "ConfigVoltage" => "V", "ConfigCurrent" => "A", "ConfigFrequency" => "Hz",
            "ConfigActivePower" => "W", "ConfigApparentPower" => "VA",
            "RunTimeToEmpty" or "AverageTimeToEmpty" or "AverageTimeToFull" or "AtRateTimeToFull" => "s",
            "RemainingCapacity" or "FullChargeCapacity" or "DesignCapacity" => f.CapacityIsPct ? "%" : "mAh",
            "CellVoltage" => "V", "RemainingCapacityLimit" => "%",
            _ => ""
        };
    }

    static string Fmt(long raw, double eng) => $"{eng:0.####} (raw {raw})";

    // HidP cross-check (usage lookup; can't distinguish same-usage collections, so the
    // descriptor decode above is primary and this is secondary evidence).
    static string DecodeStandard(int id, nint pp, byte[] rep, int reportType)
    {
        if (pp == 0) return "(no preparsed data)";
        var parts = new List<string>();
        foreach (var (page, usage) in SuspectUsages)
        {
            int st = HidP_GetScaledUsageValue(reportType, page, usage, rep, (ushort)rep.Length, pp, out int val);
            if (st == HIDP_STATUS_SUCCESS && val != 0)
                parts.Add($"{UName(page, usage)}(0x{page:X2}:0x{usage:X2})={val}");
        }
        return parts.Count == 0 ? "no nonzero HidP INPUT-typed values" : string.Join("; ", parts);
    }

    static readonly (ushort page, ushort usage)[] SuspectUsages =
    [
        (0x84,0x30),(0x84,0x31),(0x84,0x32),(0x84,0x33),(0x84,0x34),(0x84,0x35),(0x84,0x36),
        (0x84,0x40),(0x84,0x41),(0x84,0x42),(0x84,0x43),(0x84,0x44),(0x84,0x53),(0x84,0x54),
        (0x85,0x60),(0x85,0x61),(0x85,0x62),(0x85,0x63),(0x85,0x64),(0x85,0x66),(0x85,0x67),
        (0x85,0x68),(0x85,0x69),(0x85,0x6A),(0x85,0x83),(0x85,0x87),(0x85,0x8B),
    ];

    // Known iDowell/GoldMate feature-0x01 frame (NUT idowell 270-byte-variant offsets,
    // incl. the leading report-id byte). Kept as a cross-check against the descriptor decode.
    // vendor-specific decode for the two input reports HidP cannot see (const-flagged or usage-less items)
    static string ExtraInputDecode(byte id, byte[] b)
    {
        if (b.Length < 2) return "";
        if (id == 0x02 && b.Length >= 7)
        {
            uint rt = BitConverter.ToUInt32(b, 3);
            return $"\n        INPUT02: seq={b[1]} pct={b[2]}% runtime={(rt >= 125040 ? rt + "s (placeholder=unknown)" : rt + "s")}";
        }
        if (id == 0x06)
        {
            string s = System.Text.Encoding.ASCII.GetString(b, 1, Math.Min(b.Length - 1, 32));
            if (s.Length == 32 && s.All(char.IsDigit))
            {
                static int D(string x) => int.TryParse(x, out int v) ? v : -1;
                int cur = D(s[..4]), k900 = D(s[4..8]), outV = D(s[8..12]), pct = D(s[12..16]);
                string flag = s[16..18]; int batt = D(s[18..24]), inv = D(s[24..28]);
                string mode = flag == "00" ? "ON-BATTERY" : flag == "99" ? "ON-AC" : $"flag:{flag}";
                return $"\n        INPUT06: [battery_current={cur / 10.0:F1}A{(cur > 999 ? " (n/a)" : "")}] [0900={k900 / 10.0}] " +
                       $"[output={outV / 10.0:F1} VAC] [battery_pct={pct / 10.0:F1}%] [{mode}] " +
                       $"[battery_voltage={batt / 10000.0:F4}V] [inverter={(inv >= 1000 ? "RUNNING" : "off")}] [tail={s[28..]}]";
            }
        }
        return "";
    }

    static string DecodeIddFrame(byte[] f)
    {
        if (f.Length < 20) return "(feature < 20 B)";
        uint runtime = BitConverter.ToUInt32(f, 11);
        int cfgV = BitConverter.ToUInt16(f, 15);
        int volt = BitConverter.ToUInt16(f, 17);
        byte st = f[19];
        string[] names = { "ACPresent", "Charging", "Discharging", "BelowRemCapLimit", "Good", "BatteryPresent", "ShutdownImminent" };
        var active = new List<string>();
        for (int b = 0; b < 7; b++) if ((st & (1 << b)) != 0) active.Add(names[b]);
        return $"IDDFRAME: present={f[6] & 1} capMode={f[7]} design={f[8]} full={f[9]} REMAIN={f[10]}% " +
               $"runtime={runtime / 60.0:F1}min cfgV={cfgV * 0.01:F2}V volt={volt * 0.01:F2}V status=0x{st:X2}[{string.Join(",", active)}]";
    }

    // print any 4+ char printable runs in a report (ASCII or UTF-16LE) - date/code/model strings
    static string StringCells(byte[] rep)
    {
        var found = new List<string>();
        var sb = new StringBuilder();
        foreach (byte b in rep.Skip(1))
        {
            if (b >= 0x20 && b < 0x7F) sb.Append((char)b);
            else { if (sb.Length >= 4) found.Add(sb.ToString()); sb.Clear(); }
        }
        if (sb.Length >= 4) found.Add(sb.ToString());
        sb.Clear();
        for (int i = 1; i + 1 < rep.Length; i += 2)
        {
            char c = (char)(rep[i] | (rep[i + 1] << 8));
            if (c >= 0x20 && c < 0x7F) sb.Append(c);
            else { if (sb.Length >= 4) found.Add("u16:" + sb); sb.Clear(); }
        }
        if (sb.Length >= 4) found.Add("u16:" + sb);
        return found.Count == 0 ? "(none)" : string.Join(" | ", found.Distinct());
    }

    // ============================ stats ============================
    sealed class FieldStat(Field f)
    {
        public int N;
        public double Min, Max, LastEng;
        public long MinRaw, MaxRaw, LastRaw;
        public double LastT;
        public string Unit = EngUnit(f);
    }

    // ============================ JSON (fieldmap) ============================
    static void WriteJson(string path, List<Field> fields, byte[] desc)
    {
        var sb = new StringBuilder();
        sb.Append("{\n  \"descriptor_bytes\": ").Append(desc.Length).Append(",\n  \"fields\": [\n");
        for (int i = 0; i < fields.Count; i++)
        {
            var f = fields[i];
            string us = string.Join(",", f.Usages.Select(u => $"\"{u.page:X4}:{u.usage:X4}({UName(u.page, u.usage)})\""));
            sb.Append($"    {{\"type\": \"{(f.Type == MainItem.Input ? "Input" : f.Type == MainItem.Output ? "Output" : "Feature")}\", \"id\": {f.Id}, \"bitOffset\": {f.BitOffset}, \"bitSize\": {f.BitSize}, \"count\": {f.Count}, \"logMin\": {f.LogMin}, \"logMax\": {f.LogMax}, \"physMin\": {f.PhysMin}, \"physMax\": {f.PhysMax}, \"units\": {f.Units}, \"unitExp\": {f.UnitExp}, \"path\": \"{Escape(f.Path)}\", \"usages\": [{us}]}}");
            sb.Append(i < fields.Count - 1 ? ",\n" : "\n");
        }
        sb.Append("  ]\n}\n");
        File.WriteAllText(path, sb.ToString());
    }
    static string Escape(string s) => s.Replace("\\", "\\\\").Replace("\"", "\\\"");

    static void WriteCsv(string path)
    {
        File.WriteAllLines(path, CsvRows.Select(r => string.Join(",", r)));
    }

    static void DumpFieldMap(List<Field> fields)
    {
        Log($"\n{"FIELD MAP",-44} {"rpt",9} {"bits",8} {"logical",14} {"physical",14} units");
        foreach (var f in fields)
        {
            string kind = f.Type == MainItem.Input ? "IN " : f.Type == MainItem.Output ? "OUT" : "FTR";
            Log($"{f.Path,-44} {kind} {f.Id,2} {f.BitOffset,5}+{f.BitSize} {f.LogMin}..{f.LogMax} {f.PhysMin}..{f.PhysMax} u={f.Units:X} e={f.UnitExp & 0xF}");
        }
    }

    static void Coverage(List<Field> fields, HIDP_CAPS caps)
    {
        // show which bytes of each input/feature report are NOT claimed by any field
        foreach (var (type, len, name) in new[] { (MainItem.Input, caps.InputReportByteLength, "INPUT"), (MainItem.Feature, caps.FeatureReportByteLength, "FEATURE") })
        {
            if (len <= 1) continue;
            bool[] claimed = new bool[len];
            claimed[0] = true;
            foreach (var f in fields.Where(f => f.Type == type))
                for (int b = f.BitOffset / 8; b < (f.BitOffset + f.BitSize * f.Count + 7) / 8; b++)
                    if (1 + b < len) claimed[1 + b] = true;
            var un = new List<int>();
            for (int i = 1; i < len; i++) if (!claimed[i]) un.Add(i);
            Log($"\nUnclaimed bytes in {name} report (length {len}): {(un.Count == 0 ? "none - every byte is described" : string.Join(",", un))}");
        }
    }

    // ============================ device open / native ============================
    static string _upsPath = "";

    static (string, nint, nint, HIDP_CAPS) OpenUps()
    {
        HidD_GetHidGuid(out var hidGuid);
        var set = SetupDiGetClassDevsW(ref hidGuid, null, 0, DIGCF_PRESENT | DIGCF_DEVICEINTERFACE);
        if (set == -1) return ("", -1, 0, default);
        var paths = new List<string>();
        for (int i = 0; ; i++)
        {
            var ifd = new SP_DEVICE_INTERFACE_DATA { cbSize = Marshal.SizeOf<SP_DEVICE_INTERFACE_DATA>() };
            if (!SetupDiEnumDeviceInterfaces(set, 0, ref hidGuid, i, ref ifd)) break;
            SetupDiGetDeviceInterfaceDetailW(set, ref ifd, 0, 0, out int req, 0);
            if (req <= 0) continue;
            nint buf = Marshal.AllocHGlobal(req);
            try
            {
                Marshal.WriteInt32(buf, nint.Size == 8 ? 8 : 4);
                if (!SetupDiGetDeviceInterfaceDetailW(set, ref ifd, buf, req, out _, 0)) continue;
                paths.Add(Marshal.PtrToStringUni(buf + 4) ?? "");
            }
            finally { Marshal.FreeHGlobal(buf); }
        }
        var ups = paths.Where(p => p.Contains("vid_075d&pid_0300", StringComparison.OrdinalIgnoreCase)).ToList();
        Log($"\nUPS collection interfaces found: {ups.Count}");
        foreach (var p in ups)
        {
            nint h = CreateFileW(p, GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_WRITE, 0, OPEN_EXISTING, 0, 0);
            if (h == -1) { Log($"  {p} - open failed {Marshal.GetLastWin32Error()}"); continue; }
            if (!HidD_GetPreparsedData(h, out var pp) || pp == 0 || HidP_GetCaps(pp, out var caps) != HIDP_STATUS_SUCCESS)
            { CloseHandle(h); continue; }
            Log($"  {p}\n    caps: usage page 0x{caps.UsagePage:X4} usage 0x{caps.Usage:X4}  in={caps.InputReportByteLength}B out={caps.OutputReportByteLength}B feat={caps.FeatureReportByteLength}B");
            if (caps.UsagePage == 0x84) { HidD_FreePreparsedData(pp); HidD_GetPreparsedData(h, out pp); HidP_GetCaps(pp, out caps); _upsPath = p; return (p, h, pp, caps); }
            HidD_FreePreparsedData(pp); CloseHandle(h);
        }
        // fall back to first 0x84-capable, else first ups path regardless of collection
        foreach (var p in ups)
        {
            nint h = CreateFileW(p, GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_WRITE, 0, OPEN_EXISTING, 0, 0);
            if (h == -1) continue;
            HidD_GetPreparsedData(h, out var pp);
            HidP_GetCaps(pp, out var caps);
            _upsPath = p;
            return (p, h, pp, caps);
        }
        return ("", -1, 0, default);
    }

    static void DescribeStrings(nint h)
    {
        Log($"\nManufacturer: {ReadWStr(h, HidD_GetManufacturerString)}");
        Log($"Product     : {ReadWStr(h, HidD_GetProductString)}");
        Log($"Serial      : {ReadWStr(h, HidD_GetSerialNumberString)}");
    }

    static byte[]? GetRawDescriptor(nint h)
    {
        byte[] outBuf = new byte[4096];
        var (ok, err) = GuardedControl("GetReportDescriptor",
            _ => DeviceIoControl(h, IOCTL_HID_GET_REPORT_DESCRIPTOR, null, 0, outBuf, outBuf.Length, out int got, 0) && got > 0 ? (Save(got)) : false, outBuf, 2000);
        if (!ok) { Log($"  raw descriptor via IOCTL failed (err={err})"); return null; }
        return outBuf[.._gotLen];
        bool Save(int n) { _gotLen = n; return true; }
    }
    static int _gotLen;

    static (bool ok, int err) GuardedControl(string what, Func<byte[], bool> call, byte[] buf, int timeoutMs)
    {
        bool ok = false; int err = 0; string? thrown = null;
        var t = new Thread(() =>
        {
            try { ok = call(buf); if (!ok) err = Marshal.GetLastWin32Error(); }
            catch (Exception ex) { err = -1; thrown = ex.GetType().Name; }
        }) { IsBackground = true };
        t.Start();
        if (!t.Join(timeoutMs)) { return (false, -2); }
        if (thrown != null) err = -3;
        return (ok, err);
    }

    static byte[]? DescriptorFromRegistry(string ifacePath)
    {
        try
        {
            var parts = ifacePath.Split('#');
            if (parts.Length < 4) return null;
            using var parent = Microsoft.Win32.Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Enum\HID\{parts[1]}");
            if (parent == null) { Log($"  registry: no HKLM\\...\\Enum\\HID\\{parts[1]} key"); return null; }
            foreach (var sub in parent.GetSubKeyNames())
            {
                if (!sub.StartsWith(parts[2], StringComparison.OrdinalIgnoreCase)) continue;
                using var dp = parent.OpenSubKey(sub + @"\Device Parameters");
                if (dp == null) { Log($"  registry: {sub}\\Device Parameters absent"); continue; }
                if (dp.GetValue("Device Descriptor") is not byte[] dd)
                {
                    Log($"  registry: {sub}\\Device Parameters has: [{string.Join(", ", dp.GetValueNames())}] - no cached descriptor blob");
                    continue;
                }
                Log($"  registry: cached 'Device Descriptor' blob {dd.Length}B, first bytes: {Convert.ToHexString(dd, 0, Math.Min(dd.Length, 16)).ToLowerInvariant()}");
                // standard hidclass layout: 6B header, [0x22, wLen LE, report-descriptor...]
                foreach (int typeOff in new[] { 6, 0, 9 })
                {
                    if (dd.Length <= typeOff + 3 || dd[typeOff] != 0x22) continue;
                    int rdLen = dd[typeOff + 1] | (dd[typeOff + 2] << 8);
                    int dataOff = typeOff + 3;
                    if (rdLen <= 0 || dataOff + rdLen > dd.Length) continue;
                    var cand = dd.AsSpan(dataOff, rdLen).ToArray();
                    try
                    {
                        var probe = DescriptorParser.Parse(cand, _ => { });
                        if (probe.Count >= 5)
                        {
                            Log($"  registry: descriptor recovered at offset {typeOff} ({rdLen}B, {probe.Count} fields parse clean)");
                            return cand;
                        }
                    }
                    catch { }
                }
            }
        }
        catch (Exception ex) { Log($"  registry: {ex.GetType().Name}: {ex.Message}"); }
        return null;
    }

    // 270-byte report descriptor for 075d:0300 captured from `usbhid-ups -DDDDDD` debug log
    // (NUT issue #3015, GoldenMate 1500VA) — matches this unit's caps exactly. Used only when
    // neither the runtime IOCTL nor the registry cache yields one.
    static readonly byte[] BuiltinDescriptor = Convert.FromHexString(
        "05840904A1010924A100058485010925091F750495021500250FB10309FD790175089501150026FF00B10309FE790" +
        "2B12309FF7902B12305850989B122058509D1098B250175019502B1A29506B1830585092C750825FF9501B18309832" +
        "564B1820967B1820966B183096875205500150027FFFFFF756601109501B183058409406721D1F0005505751095012" +
        "7FFFF0000B18309309501B18305840902A102058509D0094409450942096109D1096965005500250175019507B1839" +
        "501B1A3C0058409578509752015FF27FFFFFF7F660110B1820956850AB182850275089501818305850966150025647" +
        "508950181A30968660110550075209501150027FFFFFF7F81838506750895208183C0C0");

    static string ReadWStr(nint h, Func<nint, byte[], int, bool> getter)
    {
        byte[] buf = new byte[512];
        return getter(h, buf, buf.Length) ? Encoding.Unicode.GetString(buf).TrimEnd('\0') : "(none)";
    }

    static string Hex(byte[] b) => Convert.ToHexString(b).ToLowerInvariant();

    // ---------- usage names ----------
    static string UName(ushort page, ushort usage)
    {
        var tbl = page switch { 0x84 => P84, 0x85 => P85, _ => null };
        return tbl != null && tbl.TryGetValue(usage, out var n) ? n : $"0x{usage:X2}";
    }
    static Dictionary<ushort, string> T(string s) =>
        s.Split(';', StringSplitOptions.RemoveEmptyEntries).Select(kv => kv.Split(' '))
         .ToDictionary(a => Convert.ToUInt16(a[0], 16), a => a[1]);
    static readonly Dictionary<ushort, string> P84 = T(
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
    static readonly Dictionary<ushort, string> P85 = T(
        "0x29 RemainingCapacityLimit;0x2A RemainingTimeLimit;0x2B AtRate;0x2C CapacityMode;0x40 TerminateCharge;" +
        "0x41 TerminateDischarge;0x42 BelowRemainingCapacityLimit;0x43 RemainingTimeLimitExpired;0x44 Charging;" +
        "0x45 Discharging;0x46 FullyCharged;0x47 FullyDischarged;0x4A SmartBatteryErrorCode;0x4B NeedReplacement;" +
        "0x60 AtRateTimeToFull;0x61 AtRateTimeToEmpty;0x62 AverageCurrent;0x63 MaxError;0x64 RelativeStateOfCharge;" +
        "0x65 AbsoluteStateOfCharge;0x66 RemainingCapacity;0x67 FullChargeCapacity;0x68 RunTimeToEmpty;" +
        "0x69 AverageTimeToEmpty;0x6A AverageTimeToFull;0x80 BatteryPackModelLevel;0x81 InternalChargeController;" +
        "0x82 PrimaryBatterySupport;0x83 DesignCapacity;0x84 SpecificationInfo;0x85 BatteryDate;0x86 CellChemistry;" +
        "0x87 CellVoltage;0x8B DesignVoltage?");

    // ---------- P/Invoke ----------
    [StructLayout(LayoutKind.Sequential)]
    struct HIDP_CAPS
    {
        public ushort Usage, UsagePage;
        public ushort InputReportByteLength, OutputReportByteLength, FeatureReportByteLength;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 17)] public ushort[] Reserved;
        public ushort NumberLinkCollectionNodes, NumberInputButtonCaps, NumberInputValueCaps,
            NumberInputDataIndices, NumberOutputButtonCaps, NumberOutputValueCaps,
            NumberOutputDataIndices, NumberFeatureButtonCaps, NumberFeatureValueCaps, NumberFeatureDataIndices;
    }
    [StructLayout(LayoutKind.Sequential)] struct SP_DEVICE_INTERFACE_DATA { public int cbSize; public Guid InterfaceClassGuid; public int Flags; public nint Reserved; }
    [StructLayout(LayoutKind.Sequential)] struct OVERLAPPED { public nint Internal, InternalHigh, Offset, OffsetHigh, hEvent; }

    const int DIGCF_PRESENT = 0x02, DIGCF_DEVICEINTERFACE = 0x10;
    const uint GENERIC_READ = 0x80000000, FILE_SHARE_READ = 1, FILE_SHARE_WRITE = 2, OPEN_EXISTING = 3, FILE_FLAG_OVERLAPPED = 0x40000000;
    const uint WAIT_TIMEOUT = 0x102, IOCTL_HID_GET_REPORT_DESCRIPTOR = 0x000B0409;
    const int HIDP_STATUS_SUCCESS = 0x00110000, REPORT_INPUT = 0, REPORT_FEATURE = 2;

    [DllImport("hid.dll")] static extern void HidD_GetHidGuid(out Guid g);
    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern nint SetupDiGetClassDevsW(ref Guid g, string? e, nint w, int f);
    [DllImport("setupapi.dll", SetLastError = true)] static extern bool SetupDiEnumDeviceInterfaces(nint set, nint dev, ref Guid g, int idx, ref SP_DEVICE_INTERFACE_DATA d);
    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern bool SetupDiGetDeviceInterfaceDetailW(nint set, ref SP_DEVICE_INTERFACE_DATA d, nint detail, int detailSize, out int reqSize, nint devInfo);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern nint CreateFileW(string path, uint access, uint share, nint sa, uint disp, uint flags, nint template);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(nint h);
    [DllImport("hid.dll", SetLastError = true)] static extern bool HidD_GetProductString(nint h, byte[] buf, int len);
    [DllImport("hid.dll", SetLastError = true)] static extern bool HidD_GetManufacturerString(nint h, byte[] buf, int len);
    [DllImport("hid.dll", SetLastError = true)] static extern bool HidD_GetSerialNumberString(nint h, byte[] buf, int len);
    [DllImport("hid.dll", SetLastError = true)] static extern bool HidD_GetPreparsedData(nint h, out nint data);
    [DllImport("hid.dll")] static extern bool HidD_FreePreparsedData(nint data);
    [DllImport("hid.dll")] static extern int HidP_GetCaps(nint data, out HIDP_CAPS caps);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool DeviceIoControl(nint h, uint io, byte[]? inBuf, int inLen, byte[] outBuf, int outLen, out int ret, nint ov);
    [DllImport("hid.dll", SetLastError = true)] static extern bool HidD_GetFeature(nint h, byte[] buf, int len);
    [DllImport("hid.dll", SetLastError = true)] static extern bool HidD_GetInputReport(nint h, byte[] buf, int len);
    [DllImport("hid.dll")] static extern int HidP_GetScaledUsageValue(int reportType, ushort usagePage, ushort usage, byte[] report, ushort reportLen, nint pp, out int value);
    [DllImport("kernel32.dll", SetLastError = true)] static extern nint CreateEventW(nint sa, bool manual, bool initial, string? name);
    [DllImport("kernel32.dll")] static extern uint WaitForSingleObject(nint h, uint ms);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool ReadFile(nint h, byte[] buf, int len, out int read, ref OVERLAPPED ov);
    [DllImport("kernel32.dll")] static extern bool CancelIoEx(nint h, nint ov);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool GetSystemPowerStatus(out SYSTEM_POWER_STATUS s);
    [StructLayout(LayoutKind.Sequential)]
    struct SYSTEM_POWER_STATUS { public byte ACLineStatus, BatteryFlag, BatteryLifePercent, SystemStatusFlag; public int BatteryLifeTime, BatteryFullLifeTime; }

    sealed class TeeWriter(TextWriter a, TextWriter b) : TextWriter
    {
        public override Encoding Encoding => a.Encoding;
        public override void Write(char c) { a.Write(c); b.Write(c); }
        public override void Write(char[] buf, int index, int count) { a.Write(buf, index, count); b.Write(buf, index, count); }
        public override void Write(string? s) { a.Write(s); b.Write(s); }
        public override void Flush() { a.Flush(); b.Flush(); }
    }
}

// ===================== full report-descriptor parser =====================
// Tracks bit offsets per (reportType, reportId) and a collection-name stack so every
// field gets a unique dotted path (ups.input.voltage, ups.output.voltage, ...).
public sealed class Field
{
    public int Type, Id, BitOffset, BitSize, Count;
    public bool Const; // item had the Constant bit set (this firmware still sends live data in such items)
    public int LogMin, LogMax, PhysMin, PhysMax;
    public uint Units; public int UnitExp;
    public List<(ushort page, ushort usage)> Usages = [];
    public string Path = "";
    public bool CapacityIsPct => Path.Contains("battery") && LogMax <= 100;
}

public static class MainItem
{
    public const int Input = 8, Output = 9, Feature = 11;
}

public static class DescriptorParser
{
    public static List<Field> Parse(byte[] d, Action<string> log)
    {
        var fields = new List<Field>();
        var pageStack = new Stack<ushort>();
        var globalsStack = new Stack<Global>();
        var colStack = new Stack<string>();
        var globals = new Global();
        ushort page = 0;
        var localUsages = new List<(ushort page, ushort usage)>();
        ushort usageMin = 0, usageMax = 0; bool hasMinMax = false;
        var offsets = new Dictionary<(int type, int id), int>();

        int i = 0;
        while (i < d.Length)
        {
            byte b = d[i];
            if (b == 0xFE) { if (i + 2 >= d.Length) break; i += 2 + d[i + 1]; continue; }
            if (b == 0x00) { i++; continue; }
            int size = b & 0x03; if (size == 3) size = 4;
            int type = (b >> 2) & 0x03, tag = (b >> 4) & 0x0F, count = (b >> 2) & 0x03;
            if (i + 1 + size > d.Length) break;
            long raw = 0;
            for (int k = 0; k < size; k++) raw |= (long)d[i + 1 + k] << (8 * k);
            long val = raw; // usage/report items are unsigned; only logical+physical bounds are signed
            if (size == 1 && (val & 0x80) != 0) val -= 0x100;
            if (size == 2 && (val & 0x8000) != 0) val -= 0x10000;
            if (size == 4 && (val & 0x8000_0000L) != 0) val -= 0x1_0000_0000L;
            i += 1 + size;

            if (type == 1) // GLOBAL
            {
                switch (tag)
                {
                    case 0: page = (ushort)raw; break; // usage page — unsigned
                    case 1: globals.LogMin = (int)val; break;
                    case 2: globals.LogMax = (int)val; break;
                    case 3: globals.PhysMin = (int)val; break;
                    case 4: globals.PhysMax = (int)val; break;
                    case 5: { int e = (int)(raw & 0xF); if (e >= 8) e -= 16; globals.UnitExp = e; } break; // Unit Exponent = signed nibble
                    case 6: globals.Units = (uint)val; break;
                    case 7: globals.ReportSize = (int)raw; break;
                    case 8: globals.ReportId = (int)raw; break;
                    case 9: globals.ReportCount = (int)raw; break;
                    case 10:
                        pageStack.Push(page); globalsStack.Push(globals); globals = globals.Clone(); break;
                    case 11:
                        if (pageStack.Count > 0)
                        {
                            page = pageStack.Pop();
                            globals = globalsStack.Pop();
                        }
                        break;
                }
            }
            else if (type == 2) // LOCAL
            {
                switch (tag)
                {
                    case 0: // Usage (collection usage when followed by Collection)
                        localUsages.Add((page, (ushort)raw)); break;
                    case 1: usageMin = (ushort)raw; hasMinMax = true; break;
                    case 2: usageMax = (ushort)raw; hasMinMax = true; break;
                    case 10: break; // delimiter
                }
            }
            else if (type == 0) // MAIN
            {
                if (tag == 10) // Collection
                {
                    string name = "coll";
                    if (localUsages.Count > 0)
                    {
                        var u = localUsages[^1];
                        name = LeafName(u.page, u.usage);
                    }
                    colStack.Push(name);
                    localUsages.Clear(); usageMin = usageMax = 0; hasMinMax = false;
                }
                else if (tag == 12) // EndCollection
                {
                    if (colStack.Count > 0) colStack.Pop();
                }
                else if (tag == 8 || tag == 9 || tag == 11) // Input/Output/Feature
                {
                    int rtype = tag == 8 ? MainItem.Input : tag == 9 ? MainItem.Output : MainItem.Feature;
                    int id = globals.ReportId;
                    int key = offsets.TryGetValue((rtype, id), out var o) ? o : 0;
                    int total = globals.ReportSize * globals.ReportCount;
                    bool constant = (val & 0b001) != 0;  // bit0: 1 = Constant
                    bool variable = (val & 0b010) != 0;  // bit1: 1 = Variable, 0 = Array

                    var usages = new List<(ushort, ushort)>();
                    if (hasMinMax && usageMax >= usageMin)
                        for (int u = usageMin; u <= usageMax && u - usageMin < 256; u++) usages.Add((page, (ushort)u));
                    else usages.AddRange(localUsages);

                    // NOTE: cheap firmware (incl. this 075d:0300) flags REAL data items as
                    // Constant (b1 83 / 81 83). Only a const item with NO declared usages is
                    // treated as padding — and even that is kept as one raw block field,
                    // because e.g. INPUT 0x06 (33B, all-const) is real telemetry here.
                    if (total > 0)
                    {
                        if (constant && usages.Count == 0)
                        {
                            fields.Add(new Field
                            {
                                Type = rtype, Id = id, BitOffset = key, BitSize = total, Count = 1,
                                LogMin = globals.LogMin, LogMax = globals.LogMax,
                                PhysMin = globals.PhysMin, PhysMax = globals.PhysMax,
                                Units = globals.Units, UnitExp = globals.UnitExp, Const = true,
                                Path = MakePath(colStack, (0, 0), rtype, key),
                            });
                        }
                        else
                        {
                            int n = variable ? globals.ReportCount
                                    : usages.Count > 0 ? Math.Min(globals.ReportCount, usages.Count)
                                    : globals.ReportCount;
                            for (int f = 0; f < n; f++)
                            {
                                var fd = new Field
                                {
                                    Type = rtype, Id = id, BitOffset = key + f * globals.ReportSize,
                                    BitSize = globals.ReportSize, Count = 1, Const = constant,
                                    LogMin = globals.LogMin, LogMax = globals.LogMax,
                                    PhysMin = globals.PhysMin, PhysMax = globals.PhysMax,
                                    Units = globals.Units, UnitExp = globals.UnitExp,
                                };
                                if (usages.Count > 0) fd.Usages.Add(usages[f % usages.Count]);
                                fd.Path = MakePath(colStack, fd.Usages.Count > 0 ? fd.Usages[0] : ((ushort)0, (ushort)0), rtype, key + f * globals.ReportSize);
                                fields.Add(fd);
                            }
                        }
                    }
                    offsets[(rtype, id)] = key + total;
                    localUsages.Clear(); usageMin = usageMax = 0; hasMinMax = false;
                }
            }
        }
        return fields;
    }

    // name for a value field; duplicate usages in the same report get _2, _3 suffixes
    static readonly Dictionary<string, int> _seen = new();
    static string MakePath(Stack<string> cols, (ushort page, ushort usage) u, int rtype, int bitOffset)
    {
        var parts = new List<string>(cols.Reverse());
        if (u.page != 0) parts.Add(LeafName(u.page, u.usage));
        else parts.Add($"pad@{bitOffset}");
        string path = string.Join(".", parts.Select(Clean));
        if (parts[^1].StartsWith("pad@")) return path + $"[{(rtype == MainItem.Input ? "in" : rtype == MainItem.Output ? "out" : "ftr")}]";
        // de-dupe: same path twice (two fields same usage) → suffix by bit offset
        lock (_seen)
        {
            if (!_seen.ContainsKey(path)) { _seen[path] = 1; return path; }
            return path + "_" + bitOffset;
        }
    }
    static string Clean(string s)
    {
        var sb = new StringBuilder();
        foreach (char c in s) if (char.IsLetterOrDigit(c) || c == '.' || c == '_') sb.Append(c); else if (c == ' ') sb.Append('_');
        return sb.ToString().ToLowerInvariant();
    }
    static string LeafName(ushort page, ushort usage)
    {
        if (page == 0x84) return Name84(usage);
        if (page == 0x85) return Name85(usage);
        return $"page{page:X2}_u{usage:X2}";
    }

    static string Name84(ushort u) => u switch
    {
        0x04 => "ups", 0x10 => "battery_system", 0x12 => "battery", 0x14 => "charger", 0x1A => "input",
        0x1C => "output", 0x20 => "outlet", 0x24 => "power_summary", 0x30 => "voltage", 0x31 => "current",
        0x32 => "frequency", 0x33 => "apparent_power", 0x34 => "active_power", 0x35 => "percent_load",
        0x36 => "temperature", 0x37 => "humidity", 0x38 => "bad_count", 0x40 => "config_voltage",
        0x41 => "config_current", 0x42 => "config_frequency", 0x43 => "config_apparent_power",
        0x44 => "config_active_power", 0x45 => "config_percent_load", 0x46 => "config_temperature",
        0x50 => "switch_on", 0x51 => "switch_off", 0x52 => "toggle", 0x53 => "low_voltage_transfer",
        0x54 => "high_voltage_transfer", 0x55 => "delay_before_reboot", 0x56 => "delay_before_startup",
        0x57 => "delay_before_shutdown", 0x58 => "test", 0x5A => "audible_alarm_control",
        0x60 => "present", 0x61 => "good", 0x62 => "internal_failure", 0x63 => "voltage_out_of_range",
        0x64 => "frequency_out_of_range", 0x65 => "overload", 0x66 => "over_charged", 0x67 => "over_temperature",
        0x68 => "shutdown_requested", 0x69 => "shutdown_imminent", 0x6B => "switch_on_off", 0x6C => "switchable",
        0x6D => "used", 0x6E => "boost", 0x6F => "buck", 0x70 => "initialized", 0x71 => "tested",
        0x72 => "awaiting_power", 0x73 => "communication_lost", _ => $"u84_{u:X2}"
    };
    static string Name85(ushort u) => u switch
    {
        0x29 => "remaining_capacity_limit", 0x2A => "remaining_time_limit", 0x2B => "at_rate", 0x2C => "capacity_mode",
        0x40 => "terminate_charge", 0x41 => "terminate_discharge", 0x42 => "below_remaining_capacity_limit",
        0x43 => "remaining_time_limit_expired", 0x44 => "charging", 0x45 => "discharging", 0x46 => "fully_charged",
        0x47 => "fully_discharged", 0x4A => "smart_battery_error_code", 0x4B => "need_replacement",
        0x60 => "at_rate_time_to_full", 0x61 => "at_rate_time_to_empty", 0x62 => "average_current", 0x63 => "max_error",
        0x64 => "relative_state_of_charge", 0x65 => "absolute_state_of_charge", 0x66 => "remaining_capacity",
        0x67 => "full_charge_capacity", 0x68 => "runtime_to_empty", 0x69 => "average_time_to_empty",
        0x6A => "average_time_to_full", 0x81 => "internal_charge_controller", 0x82 => "primary_battery_support",
        0x83 => "design_capacity", 0x84 => "specification_info", 0x85 => "battery_date", 0x86 => "cell_chemistry",
        0x87 => "cell_voltage", 0x8B => "design_voltage", _ => $"u85_{u:X2}"
    };

    sealed class Global
    {
        public int LogMin, LogMax, PhysMin, PhysMax, ReportSize, ReportCount, ReportId;
        public uint Units; public int UnitExp;
        public Global Clone() => (Global)MemberwiseClone();
    }
}
