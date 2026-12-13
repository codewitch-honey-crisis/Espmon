using Microsoft.UI;
using Microsoft.UI.Xaml;

using Windows.UI;

namespace Espmon;

// WinUI-only presentation for the entries in Core/Entries.cs.

public sealed partial class ScreenListEntry
{
    public Visibility LockedVisibility => IsLockedElsewhere ? Visibility.Visible : Visibility.Collapsed;
    public string LockToolTip => LockOwner == null ? string.Empty : $"Being edited in another Espmon window ({LockOwner})";
}

public sealed partial class ProviderEntry
{
    /// <summary>Plugins get a trash icon; built-in providers don't.</summary>
    public Visibility DeleteVisibility => IsRemovable ? Visibility.Visible : Visibility.Collapsed;
}

public sealed partial class SessionEntry
{
    public Color TextColor => IsOpen ? Colors.White : Colors.LightGray;
    /// <summary>Remembered devices that aren't plugged in are grayed out.</summary>
    public double NameOpacity => IsOffline ? 0.45 : 1.0;
    public string? NameToolTip => IsOffline ? "Not plugged in" : null;
    public Visibility ReadyVisibility => IsReady ? Visibility.Visible : Visibility.Collapsed;
    public Visibility WaitingVisibility => !IsReady ? Visibility.Visible : Visibility.Collapsed;
    public string WaitingText => IsOffline
        ? "This device isn't plugged in. Changes to its screens apply the next time it's connected."
        : AutoUpgrading ? "Updating the device's firmware..." : "Waiting for device...";
    public Visibility AutoUpgradeErrorVisibility => AutoUpgradeError.Length != 0 ? Visibility.Visible : Visibility.Collapsed;
    public Visibility DeleteVisibility => HasDevice ? Visibility.Visible : Visibility.Collapsed;
    public Visibility CanFlashVisibility => CanFlash ? Visibility.Visible : Visibility.Collapsed;

    // The bridge badge: a USB glyph for native USB, the chip's name for a bridge.
    public Visibility BridgeVisibility => ShowBridge ? Visibility.Visible : Visibility.Collapsed;
    public Visibility BridgeTextVisibility => ShowBridge && !Bridge.IsNative ? Visibility.Visible : Visibility.Collapsed;
    public Visibility BridgeGlyphVisibility => ShowBridge && Bridge.IsNative ? Visibility.Visible : Visibility.Collapsed;
    public string BridgeLabel => Bridge.Label;
}
