using System.Text.Json;
using UpsWatch.Core;

namespace UpsWatch.App;

internal static class AppPaths
{
    public static readonly string Dir =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "UpsWatch");
    public static readonly string Settings = Path.Combine(Dir, "settings.json");
    public static readonly string State = Path.Combine(Dir, "state.json");
    public static readonly string Log = Path.Combine(Dir, "upswatch.log");
}

internal static class AppLog
{
    private static readonly object Lk = new();
    public static void Line(string s)
    {
        lock (Lk)
        {
            try
            {
                Directory.CreateDirectory(AppPaths.Dir);
                File.AppendAllText(AppPaths.Log, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {s}\n");
            }
            catch { /* logging must never throw */ }
        }
    }
}

/// <summary>settings.json: user config (with EngineSettings inside). Clamp is
/// applied on load and adjusted values are logged, never silently discarded.</summary>
internal sealed class AppSettings
{
    public int VendorId { get; set; } = 0x075D;
    public int ProductId { get; set; } = 0x0300;
    public bool Autostart { get; set; } = true;
    public EngineSettings Engine { get; set; } = new();

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(AppPaths.Settings))
            {
                var s = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(AppPaths.Settings));
                if (s != null)
                {
                    foreach (var a in s.Engine.Clamp()) AppLog.Line("config clamp: " + a);
                    return s;
                }
            }
        }
        catch (Exception ex) { AppLog.Line("settings load failed: " + ex.Message); }
        var def = new AppSettings();
        def.Save();
        return def;
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(AppPaths.Dir);
            File.WriteAllText(AppPaths.Settings, JsonSerializer.Serialize(this, Json));
        }
        catch (Exception ex) { AppLog.Line("settings save failed: " + ex.Message); }
    }
}

/// <summary>state.json: episode origin + postpone count (engine format), atomic
/// via temp+Move so a crash mid-write can't corrupt the resume record.</summary>
internal sealed class JsonStateStore : IStateStore
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    public PersistedState? Load()
    {
        try
        {
            if (File.Exists(AppPaths.State))
                return JsonSerializer.Deserialize<PersistedState>(File.ReadAllText(AppPaths.State));
        }
        catch (Exception ex) { AppLog.Line("state load failed: " + ex.Message); }
        return null;
    }

    public void Save(PersistedState state)
    {
        try
        {
            Directory.CreateDirectory(AppPaths.Dir);
            string tmp = AppPaths.State + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(state, Json));
            File.Move(tmp, AppPaths.State, overwrite: true);
        }
        catch (Exception ex) { AppLog.Line("state save failed: " + ex.Message); }
    }
}
