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
    // The name's tooltip: "Not plugged in" for a remembered device; otherwise the port
    // with its bridge badge and, once the firmware has answered, the board model it reported.
    public Visibility OfflineVisibility => IsOffline ? Visibility.Visible : Visibility.Collapsed;
    public Visibility PortToolTipVisibility => !IsOffline ? Visibility.Visible : Visibility.Collapsed;
    public string PortToolTipText => $"Port: {PortName}";
    public Visibility ToolTipBridgeVisibility => !IsOffline && Bridge.IsKnown ? Visibility.Visible : Visibility.Collapsed;
    public string ModelToolTipText => $"{DisplayName.Trim()}";
    public Visibility ModelToolTipVisibility => !IsOffline && DisplayName.Trim().Length > 0 ? Visibility.Visible : Visibility.Collapsed;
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
    // Inside a badge: the chip's name, or the USB symbol for native USB. Whether the
    // badge itself shows is up to the badge (BridgeVisibility, ToolTipBridgeVisibility).
    public Visibility BridgeTextVisibility => Bridge.IsKnown && !Bridge.IsNative ? Visibility.Visible : Visibility.Collapsed;
    public Visibility BridgeGlyphVisibility => Bridge.IsKnown && Bridge.IsNative ? Visibility.Visible : Visibility.Collapsed;
    public string BridgeLabel => Bridge.Label;
}
