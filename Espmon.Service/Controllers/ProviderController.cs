using HWKit;
using HWKit.Plugins;

namespace Espmon.Service;

/// <summary>
/// Wraps one HWKit provider and whether it is started. The provider list and
/// started state persist in providers.json.
///
/// A provider is either built in (compiled into the service from HWKit, listed by
/// "type") or a plugin (a DLL in the providers folder of the install folder, listed by
/// "plugin"; see <see cref="ProviderPlugins"/>). Only plugins can be removed.
/// </summary>
public sealed class ProviderController
{
    // For a plugin that couldn't be loaded: whether providers.json asked for it to be started,
    // so saving the list doesn't switch it off while it's missing or broken.
    readonly bool _requestedStarted;

    public PortController Parent { get; }
    public IHardwareInfoProvider Provider { get; }
    public ulong Revision { get; internal set; }
    public bool IsStarted { get; private set; }

    public string Identifier => Provider.Identifier;
    public string Name => Provider.DisplayName;
    public string Description => Provider.Description;

    /// <summary>The description last sent to clients; a provider can add why it isn't working.</summary>
    internal string? ReportedDescription { get; set; }

    /// <summary>The plugin's file name in the providers folder, or null for a built-in provider.</summary>
    public string? PluginFile { get; }

    /// <summary>Only plugins can be removed. Built-in providers can only be switched off.</summary>
    public bool IsRemovable => PluginFile != null;

    /// <summary>A plugin that couldn't be loaded; its description says why.</summary>
    public bool IsUnavailable => Provider is UnavailableProvider;

    internal ProviderController(PortController parent, IHardwareInfoProvider provider, string? pluginFile = null, bool requestedStarted = false)
    {
        Parent = parent;
        Provider = provider;
        PluginFile = pluginFile;
        _requestedStarted = requestedStarted;
    }

    internal void Start()
    {
        if (IsStarted) return;
        Provider.Start();
        IsStarted = true;
    }

    internal void Stop()
    {
        if (!IsStarted) return;
        try { Provider.Stop(); }
        finally { IsStarted = false; }
    }

    static IHardwareInfoProvider CreateProvider(string typeName)
    {
        // "HWKit.Win32Provider, HWKit.dll" or just "HWKit.Win32Provider".
        // Only HWKit's own providers can be loaded (the service runs as SYSTEM).
        var idx = typeName.IndexOf(',');
        if (idx > -1)
        {
            if (!typeName[(idx + 1)..].Trim().StartsWith("HWKit.dll", StringComparison.OrdinalIgnoreCase))
            {
                throw new NotSupportedException("The providers cannot be external");
            }
            typeName = typeName[..idx].TrimEnd();
        }
        return typeName switch
        {
            "HWKit.Win32Provider" => new Win32Provider(),
            "HWKit.CoreTempCpuProvider" => new CoreTempCpuProvider(),
            "HWKit.DxgiProvider" => new DxgiProvider(),
            "HWKit.AmdAdlGpuProvider" => new AmdAdlGpuProvider(),
            "HWKit.NvidiaNvmlGpuProvider" => new NvidiaNvmlGpuProvider(),
            _ => throw new NotSupportedException($"The type {typeName} cannot be dynamically loaded")
        };
    }

    /// <summary>
    /// Loads a plugin. A plugin that can't be loaded still gets a controller, around an
    /// <see cref="UnavailableProvider"/>, so it stays listed (and in providers.json) and
    /// can be removed.
    /// </summary>
    internal static ProviderController ForPlugin(PortController parent, string fileName, bool requestedStarted, Func<string, bool> isIdentifierTaken)
    {
        IHardwareInfoProvider provider;
        try
        {
            var loaded = ProviderPlugins.Load(fileName);
            if (isIdentifierTaken(loaded.Identifier))
            {
                var identifier = loaded.Identifier;
                loaded.Dispose();
                throw new InvalidDataException($"another provider already uses the identifier \"{identifier}\".");
            }
            provider = loaded;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[Espmon.Service] plugin {fileName}: {ex.Message}");
            provider = new UnavailableProvider(fileName, ex.Message);
        }
        return new ProviderController(parent, provider, fileName, requestedStarted);
    }

    public static JsonArray ToJson(IEnumerable<ProviderController> providers)
    {
        var result = new JsonArray();
        foreach (var provider in providers)
        {
            var obj = new JsonObject();
            if (provider.PluginFile != null)
            {
                obj.Add("plugin", provider.PluginFile);
                obj.Add("is_started", provider.IsUnavailable ? provider._requestedStarted : provider.IsStarted);
            }
            else
            {
                obj.Add("type", $"{provider.Provider.GetType().FullName}, HWKit.dll");
                obj.Add("is_started", provider.IsStarted);
            }
            result.Add(obj);
        }
        return result;
    }

    /// <summary>Returns the providers and whether each should be started.</summary>
    public static List<(ProviderController Provider, bool IsStarted)> FromJson(PortController parent, JsonArray json)
    {
        var result = new List<(ProviderController, bool)>(json.Count);
        foreach (var item in json)
        {
            if (item is not JsonObject obj) throw new ArgumentException("Providers contains an invalid provider descriptor entry", nameof(json));
            var isStarted = false;
            if (obj.TryGetValue("is_started", out var started))
            {
                isStarted = started as bool? ?? throw new ArgumentException("Providers contains a provider descriptor entry with an invalid is_started value", nameof(json));
            }
            if (obj.TryGetValue("plugin", out var plugin))
            {
                if (plugin is not string fileName || !ProviderPlugins.IsValidFileName(fileName))
                {
                    Console.Error.WriteLine($"[Espmon.Service] skipping a provider entry with an invalid plugin file name");
                    continue;
                }
                if (result.Any(r => string.Equals(r.Item1.PluginFile, fileName, StringComparison.OrdinalIgnoreCase))) continue;
                result.Add((ForPlugin(parent, fileName, isStarted,
                    id => result.Any(r => r.Item1.Identifier.Equals(id, StringComparison.OrdinalIgnoreCase))), isStarted));
                continue;
            }
            if (!obj.TryGetValue("type", out var type) || type is not string typeName)
            {
                throw new ArgumentException("Providers contains a provider descriptor entry without a type", nameof(json));
            }
            IHardwareInfoProvider builtIn;
            try { builtIn = CreateProvider(typeName); }
            catch (NotSupportedException ex)
            {
                // Skip just this entry. Throwing would make the service start over with the default
                // list, which would drop every plugin too.
                Console.Error.WriteLine($"[Espmon.Service] skipping provider entry: {ex.Message}");
                continue;
            }
            result.Add((new ProviderController(parent, builtIn), isStarted));
        }
        return result;
    }
}
