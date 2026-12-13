using HWKit;

namespace Espmon.Service;

/// <summary>
/// Stands in for a plugin listed in providers.json that couldn't be loaded, so it still shows
/// in the Providers list (with the reason) and can be removed. It never starts.
/// </summary>
sealed class UnavailableProvider : IHardwareInfoProvider
{
    readonly string _error;

    public UnavailableProvider(string fileName, string error)
    {
        FileName = fileName;
        _error = error;
    }

    public string FileName { get; }

    // Never raised.
    public event EventHandler<HardwareInfoProviderPublishedEventArgs>? Published { add { } remove { } }
    public event EventHandler<HardwareInfoProviderRevokedEventArgs>? Revoked { add { } remove { } }
    public event EventHandler<EventArgs>? StateChanged { add { } remove { } }

    // The file name, which no loaded plugin's identifier can be (ProviderPlugins refuses a '.').
    public string Identifier => FileName;
    public string DisplayName => FileName;
    public string Description => $"This provider could not be loaded: {_error}";
    public HardwareInfoProviderStatus Status => HardwareInfoProviderStatus.Stopped;
    public void Start() => throw new InvalidOperationException(_error);
    public void Stop() { }
    public HardwareInfoSuggestion[] GetSuggestions(HardwareInfoSuggestionContext context) => [];
    public HardwareInfoExpression? ApplySuggestion(HardwareInfoSuggestionContext context, object key) => null;
    public void Dispose() { }
}
