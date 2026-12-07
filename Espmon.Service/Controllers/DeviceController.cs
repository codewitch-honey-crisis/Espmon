namespace Espmon.Service;

/// <summary>
/// A known ESP32 (*.device.json): identified by MAC address, reachable through
/// one or more USB serial numbers, with an ordered list of screens to cycle.
/// Only changed through <see cref="PortController"/>.
/// </summary>
public sealed class DeviceController
{
    public PortController Parent { get; }
    public string Name { get; internal set; }
    public ulong Revision { get; internal set; }
    public byte[] MacAddress { get; internal set; } = new byte[6];
    public string[] SerialNumbers { get; internal set; } = [];
    public List<ScreenController> Screens { get; } = [];

    /// <summary>Runtime state: the last screen shown. Persisted, but not revisioned.</summary>
    public int ScreenIndex { get; internal set; } = -1;

    internal DeviceController(PortController parent, string name)
    {
        Parent = parent;
        Name = name;
    }

    public JsonObject ToJson()
    {
        if (MacAddress.Length != 6 || MacAddress.All(b => b == 0))
        {
            throw new InvalidOperationException("Trying to serialize a device without a valid MAC address");
        }
        var json = new JsonObject();
        if (SerialNumbers.Length > 0) json.Add("serial_numbers", new JsonArray(SerialNumbers));
        json.Add("mac", FormatMac(MacAddress, ':'));
        var screens = new JsonArray();
        foreach (var screen in Screens) screens.Add(screen.Name);
        json.Add("screens", screens);
        if (ScreenIndex > 0 && ScreenIndex < Screens.Count) json.Add("screen_index", ScreenIndex);
        return json;
    }

    public string ToJsonString(bool minimized = true)
    {
        using var writer = new StringWriter();
        ToJson().WriteTo(writer, minimized);
        return writer.ToString();
    }

    /// <summary>The parsed contents of a device definition, before it is applied.</summary>
    public sealed record Definition(byte[] MacAddress, string[] SerialNumbers, string[] ScreenNames, int ScreenIndex);

    public static Definition ParseJson(string json)
    {
        object? parsed;
        try
        {
            using var reader = new StringReader(json);
            parsed = JsonObject.ReadFrom(reader);
        }
        catch (Exception ex)
        {
            throw new ScreenParseException($"The device JSON is not valid: {ex.Message}");
        }
        if (parsed is not JsonObject obj) throw new ScreenParseException("The device JSON must be an object.");
        return ParseJson(obj);
    }

    public static Definition ParseJson(JsonObject json)
    {
        var serials = Array.Empty<string>();
        if (json.TryGetValue("serial_numbers", out var serialNumbers))
        {
            if (serialNumbers is not JsonArray arr) throw new ScreenParseException("Device \"serial_numbers\" field must be an array of strings.");
            serials = arr.Select(s => s as string ?? throw new ScreenParseException("A device serial number was not a valid string")).ToArray();
        }
        if (!json.TryGetValue("mac", out var mac)) throw new ScreenParseException("Device must have a \"mac\" field.");
        if (mac is not string smac || !TryParseMac(smac, out var macBytes))
        {
            throw new ScreenParseException("Device \"mac\" field must be a MAC address like 01:23:45:67:89:AB.");
        }
        var screens = Array.Empty<string>();
        if (json.TryGetValue("screens", out var scr))
        {
            if (scr is not JsonArray arr) throw new ScreenParseException("Device \"screens\" field must be a string array.");
            screens = arr.Select(s => s as string ?? throw new ScreenParseException("A device screen entry was not a valid string")).ToArray();
        }
        var screenIndex = -1;
        if (json.TryGetValue("screen_index", out var si))
        {
            screenIndex = si switch
            {
                double d => (int)d,
                int i => i,
                _ => throw new ScreenParseException("Device \"screen_index\" field must be a number.")
            };
        }
        return new Definition(macBytes, serials, screens, screenIndex);
    }

    public static string FormatMac(byte[] mac, char separator) => string.Join(separator, mac.Select(b => b.ToString("X2")));

    static bool TryParseMac(string mac, out byte[] bytes)
    {
        bytes = new byte[6];
        var parts = mac.Split(':');
        if (parts.Length != 6) return false;
        for (var i = 0; i < 6; i++)
        {
            if (!byte.TryParse(parts[i], System.Globalization.NumberStyles.HexNumber, null, out bytes[i])) return false;
        }
        return true;
    }
}
