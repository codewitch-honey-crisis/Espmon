using HWKit;

namespace Espmon.Service;

/// <summary>
/// Wraps one HWKit provider and whether it is started. The provider list and
/// started state persist in providers.json.
/// </summary>
public sealed class ProviderController
{
    public PortController Parent { get; }
    public IHardwareInfoProvider Provider { get; }
    public ulong Revision { get; internal set; }
    public bool IsStarted { get; private set; }

    public string Identifier => Provider.Identifier;
    public string Name => Provider.DisplayName;
    public string Description => Provider.Description;

    internal ProviderController(PortController parent, IHardwareInfoProvider provider)
    {
        Parent = parent;
        Provider = provider;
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

    public static JsonArray ToJson(IEnumerable<ProviderController> providers)
    {
        var result = new JsonArray();
        foreach (var provider in providers)
        {
            var obj = new JsonObject();
            obj.Add("type", $"{provider.Provider.GetType().FullName}, HWKit.dll");
            obj.Add("is_started", provider.IsStarted);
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
            if (!obj.TryGetValue("type", out var type) || type is not string typeName)
            {
                throw new ArgumentException("Providers contains a provider descriptor entry without a type", nameof(json));
            }
            var isStarted = false;
            if (obj.TryGetValue("is_started", out var started))
            {
                isStarted = started as bool? ?? throw new ArgumentException("Providers contains a provider descriptor entry with an invalid is_started value", nameof(json));
            }
            result.Add((new ProviderController(parent, CreateProvider(typeName)), isStarted));
        }
        return result;
    }
}
