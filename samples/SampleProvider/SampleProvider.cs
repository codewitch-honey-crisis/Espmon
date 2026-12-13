using HWKit;
using HWKit.Plugins;

using System.Diagnostics;
using System.Runtime.InteropServices;

namespace SampleProvider;

/// <summary>
/// A minimal HWKit provider plugin, as Espmon loads them. It publishes two values:
///   /sample/uptime   seconds since the provider started
///   /sample/wave     a sine wave between 0 and 100, for testing screens
/// </summary>
sealed class SampleProvider : HardwareInfoProviderBase
{
    Stopwatch? _clock;

    protected override string GetIdentifier() => "sample";
    protected override string GetDisplayName() => "Sample plugin";
    protected override string GetDescription() => "An example provider loaded from a plugin DLL. Publishes an uptime counter and a test wave.";
    protected override HardwareInfoProviderStatus GetState() => _clock != null ? HardwareInfoProviderStatus.Started : HardwareInfoProviderStatus.Stopped;

    protected override void OnStart()
    {
        var clock = _clock = Stopwatch.StartNew();
        Publish("/uptime", "sec", () => (float)clock.Elapsed.TotalSeconds);
        Publish("/wave", "%", () => (float)(50 + 50 * Math.Sin(clock.Elapsed.TotalSeconds / 5)));
    }

    protected override void OnStop()
    {
        Revoke("/uptime");
        Revoke("/wave");
        _clock = null;
    }

    static readonly object _waveKey = new();

    public override HardwareInfoSuggestion[] GetSuggestions(HardwareInfoSuggestionContext context)
    {
        if ((context.Expression == null || context.Expression.IsEmpty) && context.ParseException == null)
        {
            return [new HardwareInfoSuggestion(_waveKey, "Test wave", "A value that moves between 0 and 100", null)];
        }
        return [];
    }

    public override HardwareInfoExpression? ApplySuggestion(HardwareInfoSuggestionContext context, object key)
        => key == _waveKey ? HardwareInfoExpression.Parse("/sample/wave") : null;
}

/// <summary>The one function a host looks for in the DLL.</summary>
public static unsafe class Exports
{
    [UnmanagedCallersOnly(EntryPoint = ProviderAbi.CreateEntryPoint)]
    public static int Create(ProviderHostApi* host, ProviderApi* provider)
        => ProviderExport.Create(host, provider, () => new SampleProvider());
}
