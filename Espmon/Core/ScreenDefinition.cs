using Espmon.Service;

using System;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;

namespace Espmon;

/// <summary>
/// Base for the editable models: raises PropertyChanged, and Edited for
/// changes made by the user (not while a definition is being loaded).
/// </summary>
public abstract class EditableModel : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>Raised after the user changes any value in this model or below it.</summary>
    public event EventHandler? Edited;

    internal bool IsLoading { get; set; }

    protected bool Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (Equals(field, value)) return false;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        if (!IsLoading) Edited?.Invoke(this, EventArgs.Empty);
        return true;
    }

    protected void OnChildEdited(object? sender, EventArgs e)
    {
        if (!IsLoading) Edited?.Invoke(this, EventArgs.Empty);
    }

    protected void Notify([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

/// <summary>
/// An editable copy of a screen definition (the *.screen.json format). The
/// application edits this locally; expressions are plain text and are
/// validated by the service when the screen is saved or previewed.
/// </summary>
public sealed class ScreenDefinition : EditableModel
{
    int _interval = 1000;

    public ScreenDefinition()
    {
        Top = new ScreenRowDefinition();
        Bottom = new ScreenRowDefinition();
        Top.Edited += OnChildEdited;
        Bottom.Edited += OnChildEdited;
    }

    /// <summary>Update interval in milliseconds: 100, 200 or 1000.</summary>
    public int Interval { get => _interval; set => Set(ref _interval, value); }
    public ScreenRowDefinition Top { get; }
    public ScreenRowDefinition Bottom { get; }

    /// <summary>Replaces every value from JSON without raising Edited.</summary>
    public void Load(string json)
    {
        using var reader = new StringReader(json);
        var obj = JsonObject.ReadFrom(reader) as JsonObject ?? throw new InvalidDataException("The screen JSON must be an object.");
        SetLoading(true);
        try
        {
            Interval = obj.TryGetValue("interval", out var i) && i is double d ? (int)d : 1000;
            Top.Load(obj.TryGetValue("top", out var t) ? t as JsonObject : null);
            Bottom.Load(obj.TryGetValue("bottom", out var b) ? b as JsonObject : null);
        }
        finally { SetLoading(false); }
    }

    public string ToJson()
    {
        var json = new JsonObject();
        if (Interval != 1000) json.Add("interval", Interval);
        json.Add("top", Top.ToJson());
        json.Add("bottom", Bottom.ToJson());
        using var writer = new StringWriter();
        json.WriteTo(writer, true);
        return writer.ToString();
    }

    void SetLoading(bool loading)
    {
        IsLoading = loading;
        Top.SetLoading(loading);
        Bottom.SetLoading(loading);
    }
}

/// <summary>One row of a screen: a label, its color and two values.</summary>
public sealed class ScreenRowDefinition : EditableModel
{
    string _label = string.Empty;
    int _color = -1;

    public ScreenRowDefinition()
    {
        Value1.Edited += OnChildEdited;
        Value2.Edited += OnChildEdited;
    }

    public string Label { get => _label; set => Set(ref _label, value ?? string.Empty); }
    /// <summary>ARGB. -1 (white) is the default and isn't written to JSON.</summary>
    public int Color { get => _color; set => Set(ref _color, value); }
    public ScreenValueDefinition Value1 { get; } = new();
    public ScreenValueDefinition Value2 { get; } = new();

    internal void SetLoading(bool loading)
    {
        IsLoading = loading;
        Value1.IsLoading = loading;
        Value2.IsLoading = loading;
    }

    internal void Load(JsonObject? json)
    {
        Label = json != null && json.TryGetValue("label", out var l) && l is string s ? s : string.Empty;
        Color = ScreenDefinitionJson.ReadColor(json);
        Value1.Load(json != null && json.TryGetValue("value1", out var v1) ? v1 as JsonObject : null);
        Value2.Load(json != null && json.TryGetValue("value2", out var v2) ? v2 as JsonObject : null);
    }

    internal JsonObject ToJson()
    {
        var json = new JsonObject();
        json.Add("label", Label);
        if (Color != -1) json.Add("color", ScreenColors.ToJsonString(Color));
        json.Add("value1", Value1.ToJson());
        json.Add("value2", Value2.ToJson());
        return json;
    }
}

/// <summary>One displayed value: value/min/max expressions, a bar color and a gradient flag.</summary>
public sealed class ScreenValueDefinition : EditableModel
{
    string _value = string.Empty;
    string _min = "0";
    string _max = string.Empty;
    int _color = -1;
    bool _hasGradient;

    /// <summary>HWKit expression text. May be invalid while the user types.</summary>
    public string Value { get => _value; set => Set(ref _value, value ?? string.Empty); }
    public string Min { get => _min; set => Set(ref _min, value ?? string.Empty); }
    public string Max { get => _max; set => Set(ref _max, value ?? string.Empty); }
    public int Color { get => _color; set => Set(ref _color, value); }
    public bool HasGradient { get => _hasGradient; set => Set(ref _hasGradient, value); }

    internal void Load(JsonObject? json)
    {
        Value = ScreenDefinitionJson.ReadExpression(json, "value", string.Empty);
        Max = ScreenDefinitionJson.ReadExpression(json, "max", string.Empty);
        Min = ScreenDefinitionJson.ReadExpression(json, "min", "0");
        Color = ScreenDefinitionJson.ReadColor(json);
        HasGradient = json != null && json.TryGetValue("has_gradient", out var g) && g is bool b && b;
    }

    internal JsonObject ToJson()
    {
        var json = new JsonObject();
        json.Add("value", Value);
        json.Add("max", Max);
        json.Add("min", Min);
        if (Color != -1) json.Add("color", ScreenColors.ToJsonString(Color));
        if (HasGradient) json.Add("has_gradient", true);
        return json;
    }
}

static class ScreenDefinitionJson
{
    /// <summary>Expressions are strings, or plain numbers for literals; a missing one gets a default.</summary>
    public static string ReadExpression(JsonObject? json, string name, string missing)
    {
        if (json == null || !json.TryGetValue(name, out var value)) return missing;
        return value switch
        {
            string s => s,
            double d => d.ToString("R", CultureInfo.InvariantCulture),
            _ => string.Empty
        };
    }

    public static int ReadColor(JsonObject? json)
    {
        if (json == null || !json.TryGetValue("color", out var color)) return -1;
        if (color is string s && ScreenColors.TryParse(s, out var c)) return c;
        if (color is double d) return (int)d;
        return -1;
    }
}
