using HWKit;

using System.Reflection;
using System.Text;

namespace Espmon.Service;

/// <summary>
/// A screen definition (*.screen.json): a refresh interval and two rows
/// ("top" and "bottom") of two values each. Screens are only changed through
/// <see cref="PortController"/>, which persists them and bumps their revision.
/// </summary>
public sealed class ScreenController
{
    public PortController Parent { get; }
    public string Name { get; internal set; }
    public ulong Revision { get; internal set; }
    public int Interval { get; private set; } = 1000;
    public ScreenValuesController Top { get; private set; }
    public ScreenValuesController Bottom { get; private set; }

    ScreenController(PortController parent, string name)
    {
        Parent = parent;
        Name = name;
        Top = new ScreenValuesController(this);
        Bottom = new ScreenValuesController(this);
    }

    /// <summary>The (format, data) pair a device would be sent for this screen.</summary>
    public ScreenFormat GetFormat(int index)
    {
        byte flags = 0;
        if (Top.Value1.HasGradient) flags |= 1 << 0;
        if (Top.Value2.HasGradient) flags |= 1 << 1;
        if (Bottom.Value1.HasGradient) flags |= 1 << 2;
        if (Bottom.Value2.HasGradient) flags |= 1 << 3;
        return new ScreenFormat
        {
            Index = index,
            Flags = flags,
            Top = Top.GetFormat(),
            Bottom = Bottom.GetFormat()
        };
    }

    public ScreenData GetData() => new() { Top = Top.GetData(), Bottom = Bottom.GetData() };

    /// <summary>
    /// The units of the four values, in wire order, as of the last <see cref="GetData"/>.
    /// These become the suffixes in <see cref="GetFormat"/>; compare two of these to
    /// tell whether a device's unit labels have gone stale.
    /// </summary>
    internal (string, string, string, string) GetUnits() =>
        (Top.Value1.Unit, Top.Value2.Unit, Bottom.Value1.Unit, Bottom.Value2.Unit);

    // ---- JSON ------------------------------------------------------------

    public static ScreenController FromJson(PortController parent, string name, JsonObject json)
    {
        var result = new ScreenController(parent, name);
        if (json.TryGetValue("interval", out var interval))
        {
            if (interval is double d && (d == 100 || d == 200 || d == 1000))
            {
                result.Interval = (int)d;
            }
            else
            {
                throw new ScreenParseException($"Invalid interval value: {interval}. It must be 100, 200 or 1000.");
            }
        }
        result.Top = ScreenValuesController.FromJson(result, RequireObject(json, "top", "Screen"));
        result.Bottom = ScreenValuesController.FromJson(result, RequireObject(json, "bottom", "Screen"));
        return result;
    }

    public static ScreenController FromJson(PortController parent, string name, string json)
    {
        object? parsed;
        try
        {
            using var reader = new StringReader(json);
            parsed = JsonObject.ReadFrom(reader);
        }
        catch (Exception ex)
        {
            throw new ScreenParseException($"The screen JSON is not valid: {ex.Message}");
        }
        if (parsed is not JsonObject obj) throw new ScreenParseException("The screen JSON must be an object.");
        return FromJson(parent, name, obj);
    }

    public static ScreenController CreateDefault(PortController parent, string name)
    {
        using var stm = Assembly.GetExecutingAssembly().GetManifestResourceStream("Espmon.Service.default.screen.json")
            ?? throw new InvalidProgramException("Default screen not found in executable resources");
        using var reader = new StreamReader(stm, Encoding.UTF8);
        return FromJson(parent, name, reader.ReadToEnd());
    }

    public JsonObject ToJson()
    {
        var json = new JsonObject();
        if (Interval != 1000) json.Add("interval", Interval);
        json.Add("top", Top.ToJson());
        json.Add("bottom", Bottom.ToJson());
        return json;
    }

    public string ToJsonString(bool minimized = true)
    {
        using var writer = new StringWriter();
        ToJson().WriteTo(writer, minimized);
        return writer.ToString();
    }

    internal static JsonObject RequireObject(JsonObject json, string field, string owner)
    {
        if (!json.TryGetValue(field, out var value)) throw new ScreenParseException($"{owner} must have a \"{field}\" entry.");
        return value as JsonObject ?? throw new ScreenParseException($"{owner} \"{field}\" field must be a JSON object.");
    }

    internal static int ParseColor(JsonObject json)
    {
        if (!json.TryGetValue("color", out var color)) return -1; // white
        if (color is string str && ScreenColors.TryParse(str, out var icol)) return icol;
        if (color is double d && d == (int)d) return (int)d;
        throw new ScreenParseException($"Invalid color value: {color}");
    }
}

/// <summary>One row of a screen: a label, a color and two values.</summary>
public sealed class ScreenValuesController
{
    public ScreenController Parent { get; }
    public string Label { get; private set; } = string.Empty;
    public int Color { get; private set; } = -1;
    public ScreenValueController Value1 { get; private set; }
    public ScreenValueController Value2 { get; private set; }

    internal ScreenValuesController(ScreenController parent)
    {
        Parent = parent;
        Value1 = new ScreenValueController(this);
        Value2 = new ScreenValueController(this);
    }

    internal ScreenEntryFormat GetFormat() => new()
    {
        Label = Label,
        Color = unchecked((uint)Color),
        Value1 = Value1.GetFormat(),
        Value2 = Value2.GetFormat()
    };

    internal ScreenValuePair GetData() => new() { Value1 = Value1.Sample(), Value2 = Value2.Sample() };

    internal JsonObject ToJson()
    {
        var json = new JsonObject();
        json.Add("label", Label);
        if (Color != -1) json.Add("color", ScreenColors.ToJsonString(Color));
        json.Add("value1", Value1.ToJson());
        json.Add("value2", Value2.ToJson());
        return json;
    }

    internal static ScreenValuesController FromJson(ScreenController parent, JsonObject json)
    {
        var result = new ScreenValuesController(parent) { Color = ScreenController.ParseColor(json) };
        if (!json.TryGetValue("label", out var label)) throw new ScreenParseException("Screen entry must have a \"label\" field.");
        result.Label = label as string ?? throw new ScreenParseException("Screen entry \"label\" field must be a string.");
        result.Value1 = ScreenValueController.FromJson(result, ScreenController.RequireObject(json, "value1", "Screen value entry"));
        result.Value2 = ScreenValueController.FromJson(result, ScreenController.RequireObject(json, "value2", "Screen value entry"));
        return result;
    }
}

/// <summary>A single displayed value: value/min/max expressions, a color and a gradient flag.</summary>
public sealed class ScreenValueController
{
    public ScreenValuesController Parent { get; }
    public int Color { get; private set; } = -1;
    public bool HasGradient { get; private set; }
    public HardwareInfoExpression ValueExpression { get; private set; } = new HardwareInfoEmptyExpression();
    public HardwareInfoExpression MinExpression { get; private set; } = new HardwareInfoLiteralExpression(0);
    public HardwareInfoExpression MaxExpression { get; private set; } = new HardwareInfoEmptyExpression();

    internal ScreenValueController(ScreenValuesController parent)
    {
        Parent = parent;
    }

    PortController Port => Parent.Parent.Parent;

    string? _sampledUnit;

    /// <summary>
    /// The unit of the current value, falling back to the expression's base unit.
    /// After a <see cref="Sample"/> this is the unit of the sampled value, which can
    /// change from sample to sample (e.g. when alt() switches to its other operand).
    /// </summary>
    public string Unit => _sampledUnit ?? ResolveUnit(Port.EvaluateFirstUnit(ValueExpression));

    string ResolveUnit(string unit) => string.IsNullOrEmpty(unit) ? Port.GetUnit(ValueExpression) : unit;

    /// <summary>Evaluates value, min and max once each and returns (value, scaled).</summary>
    public ScreenValue Sample()
    {
        var (value, unit) = Port.EvaluateFirst(ValueExpression);
        _sampledUnit = ResolveUnit(unit);
        var min = Port.EvaluateFirstValue(MinExpression);
        var max = Port.EvaluateFirstValue(MaxExpression);
        return new ScreenValue { Value = value, Scaled = (value - min) / (max - min) };
    }

    internal ScreenValueFormat GetFormat() => new() { Color = unchecked((uint)Color), Suffix = Unit };

    internal JsonObject ToJson()
    {
        var json = new JsonObject();
        AddExpression(json, "value", ValueExpression);
        AddExpression(json, "max", MaxExpression);
        AddExpression(json, "min", MinExpression);
        if (Color != -1) json.Add("color", ScreenColors.ToJsonString(Color));
        if (HasGradient) json.Add("has_gradient", true);
        return json;
    }

    internal static ScreenValueController FromJson(ScreenValuesController parent, JsonObject json)
    {
        var result = new ScreenValueController(parent)
        {
            Color = ScreenController.ParseColor(json),
            ValueExpression = ParseExpression(json, "value", new HardwareInfoEmptyExpression()),
            MaxExpression = ParseExpression(json, "max", new HardwareInfoEmptyExpression()),
            MinExpression = ParseExpression(json, "min", new HardwareInfoLiteralExpression(0)),
        };
        if (json.TryGetValue("has_gradient", out var hasGradient))
        {
            result.HasGradient = hasGradient as bool?
                ?? throw new ScreenParseException("Screen value entry \"has_gradient\" field must be true or false.");
        }
        return result;
    }

    static void AddExpression(JsonObject json, string name, HardwareInfoExpression expr)
    {
        // Empty expressions are written as "" (not omitted) so a missing "min"
        // still means 0 while an explicitly empty one stays empty.
        if (expr is HardwareInfoLiteralExpression lit) json.Add(name, (double)lit.Value);
        else json.Add(name, expr.ToString());
    }

    static HardwareInfoExpression ParseExpression(JsonObject json, string name, HardwareInfoExpression missing)
    {
        if (!json.TryGetValue(name, out var value)) return missing;
        if (value is double d) return new HardwareInfoLiteralExpression((float)d);
        if (value is string s && !string.IsNullOrWhiteSpace(s))
        {
            try { return HardwareInfoExpression.Parse(s); }
            catch (Exception ex) { throw new ScreenParseException($"Invalid \"{name}\" expression: {ex.Message}"); }
        }
        return new HardwareInfoEmptyExpression();
    }
}

public sealed class ScreenParseException : Exception
{
    public ScreenParseException(string message) : base(message) { }
}
