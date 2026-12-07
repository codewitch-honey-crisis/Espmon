using System;
using System.Collections.ObjectModel;

namespace Espmon;

/// <summary>
/// Turns the service's flash progress events (action, percent) into the
/// running log the devices page shows. A negative percent means "still
/// working" and adds a dot to the current line.
/// </summary>
internal sealed class FlashLog
{
    readonly ObservableCollection<string> _log;

    public FlashLog(ObservableCollection<string> log)
    {
        _log = log;
    }

    public void Report(string action, int progress)
    {
        var last = _log.Count == 0 ? null : _log[^1];
        var sameAction = last != null && last.StartsWith(action, StringComparison.Ordinal);
        if (progress < 0)
        {
            if (sameAction) _log[^1] = last + ".";
            else _log.Add(action);
            return;
        }
        var line = progress == 0 ? action : $"{action} {progress}%";
        // Percent updates for the same action replace the line instead of piling up.
        if (sameAction && progress > 0) _log[^1] = line;
        else _log.Add(line);
    }
}
