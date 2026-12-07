using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.IO;
using System.Linq;

namespace Espmon;

/// <summary>
/// An editable copy of a device definition (the *.device.json format). The
/// application only edits the screen list; the MAC address and serial numbers
/// are carried through unchanged.
/// </summary>
public sealed class DeviceDefinition : EditableModel
{
    JsonObject _source = new();

    public DeviceDefinition()
    {
        ScreenNames.CollectionChanged += ScreenNames_CollectionChanged;
    }

    /// <summary>The screens the device cycles through, in order.</summary>
    public ObservableCollection<string> ScreenNames { get; } = [];

    public int ScreenIndex { get; private set; } = -1;

    void ScreenNames_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e) => OnChildEdited(this, EventArgs.Empty);

    /// <summary>Replaces the definition from JSON without raising Edited.</summary>
    public void Load(string json)
    {
        using var reader = new StringReader(json);
        _source = JsonObject.ReadFrom(reader) as JsonObject ?? throw new InvalidDataException("The device JSON must be an object.");
        IsLoading = true;
        try
        {
            ScreenNames.Clear();
            if (_source.TryGetValue("screens", out var screens) && screens is JsonArray arr)
            {
                foreach (var item in arr)
                {
                    if (item is string name) ScreenNames.Add(name);
                }
            }
            ScreenIndex = _source.TryGetValue("screen_index", out var si) && si is double d ? (int)d : (ScreenNames.Count > 0 ? 0 : -1);
            Notify(nameof(ScreenIndex));
        }
        finally { IsLoading = false; }
    }

    public string ToJson()
    {
        var json = new JsonObject();
        foreach (var kvp in _source)
        {
            if (kvp.Key != "screens") json.Add(kvp.Key, kvp.Value);
        }
        json["screens"] = new JsonArray(ScreenNames.ToArray());
        using var writer = new StringWriter();
        json.WriteTo(writer, true);
        return writer.ToString();
    }

    /// <summary>Takes everything but the screen list from a newer saved version.</summary>
    public void RefreshSource(string json)
    {
        using var reader = new StringReader(json);
        if (JsonObject.ReadFrom(reader) is JsonObject obj) _source = obj;
    }

    /// <summary>A screen was renamed elsewhere: follow it so a draft doesn't refer to a missing screen.</summary>
    public void RenameScreen(string oldName, string newName)
    {
        IsLoading = true;
        try
        {
            for (var i = 0; i < ScreenNames.Count; i++)
            {
                if (ScreenNames[i].Equals(oldName, StringComparison.OrdinalIgnoreCase)) ScreenNames[i] = newName;
            }
        }
        finally { IsLoading = false; }
    }

    /// <summary>A screen was deleted elsewhere: drop it from the list.</summary>
    public void RemoveScreen(string name)
    {
        IsLoading = true;
        try
        {
            for (var i = ScreenNames.Count - 1; i >= 0; i--)
            {
                if (ScreenNames[i].Equals(name, StringComparison.OrdinalIgnoreCase)) ScreenNames.RemoveAt(i);
            }
        }
        finally { IsLoading = false; }
    }

    public static IEnumerable<string> ReadScreenNames(string json)
    {
        var def = new DeviceDefinition();
        def.Load(json);
        return def.ScreenNames;
    }
}
