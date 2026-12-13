using System.Text;

namespace Espmon.Service;

/// <summary>
/// Service-wide settings, kept in settings.json in the data folder so they
/// apply whether or not the application is running. Thread-safe.
/// </summary>
public sealed class ServiceSettings
{
    readonly object _sync = new();
    readonly string _path;
    Settings _current;

    public ServiceSettings(string dataPath)
    {
        _path = Path.Combine(dataPath, "settings.json");
        _current = Load(_path);
    }

    /// <summary>Raised after a change was saved, on the thread that made it.</summary>
    public event Action<Settings>? Changed;

    public Settings Current
    {
        get { lock (_sync) return _current; }
    }

    /// <summary>Saves new settings. Raises <see cref="Changed"/> if anything differs.</summary>
    public Settings Update(Settings settings)
    {
        lock (_sync)
        {
            if (settings.DevicesEnabled == _current.DevicesEnabled && settings.WebEnabled == _current.WebEnabled
                && settings.AutoUpgradeFirmware == _current.AutoUpgradeFirmware) return _current;
            Save(_path, settings);
            _current = settings;
        }
        Changed?.Invoke(settings);
        return settings;
    }

    // Automatic firmware updates are off unless the user turns them on.
    static Settings Defaults => new() { DevicesEnabled = true, WebEnabled = true, AutoUpgradeFirmware = false };

    static Settings Load(string path)
    {
        var result = Defaults;
        try
        {
            if (!File.Exists(path)) return result;
            using var reader = new StreamReader(path, Encoding.UTF8);
            if (JsonObject.ReadFrom(reader) is not JsonObject doc) return result;
            if (doc.TryGetValue("devices_enabled", out var devices) && devices is bool d) result.DevicesEnabled = d;
            if (doc.TryGetValue("web_enabled", out var web) && web is bool w) result.WebEnabled = w;
            if (doc.TryGetValue("auto_upgrade_firmware", out var auto) && auto is bool a) result.AutoUpgradeFirmware = a;
        }
        catch (Exception ex)
        {
            // A damaged file must not stop the service; fall back to the defaults.
            Console.Error.WriteLine($"[Espmon.Service] could not read {path}: {ex.Message}");
        }
        return result;
    }

    static void Save(string path, Settings settings)
    {
        var doc = new JsonObject
        {
            { "devices_enabled", settings.DevicesEnabled },
            { "web_enabled", settings.WebEnabled },
            { "auto_upgrade_firmware", settings.AutoUpgradeFirmware }
        };
        // Write then replace, so a crash mid-write can't leave a truncated file.
        var temp = path + ".tmp";
        using (var writer = new StreamWriter(temp, false, new UTF8Encoding(false)))
        {
            doc.WriteTo(writer);
        }
        File.Move(temp, path, overwrite: true);
    }
}
