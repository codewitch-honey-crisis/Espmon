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

public sealed partial class SessionEntry
{
    public Color TextColor => IsOpen ? Colors.White : Colors.LightGray;
    public Visibility ReadyVisibility => IsReady ? Visibility.Visible : Visibility.Collapsed;
    public Visibility WaitingVisibility => !IsReady ? Visibility.Visible : Visibility.Collapsed;
    public Visibility DeleteVisibility => HasDevice ? Visibility.Visible : Visibility.Collapsed;
    public Visibility CanFlashVisibility => CanFlash ? Visibility.Visible : Visibility.Collapsed;
}
