using System.Reflection;
using System.Text;

namespace Espmon.Service;

public readonly record struct FirmwareOffsets(uint Bootloader, uint Partitions, uint Firmware);

/// <summary>A flashable board from the embedded boards.json / boards.zip.</summary>
/// <param name="Id">The board's id in boards.json: what the firmware reports in its ident, and what a probe reports.</param>
/// <param name="Target">The chip the firmware is built for, as ESP-IDF names it ("esp32", "esp32s3", ...); empty if boards.json doesn't say.</param>
public sealed record FirmwareEntry(int Id, string DisplayName, string Slug, string Target, FirmwareOffsets Offsets)
{
    static FirmwareEntry[]? _entries;

    public static FirmwareEntry[] GetFirmwareEntries() => _entries ??= Load();

    static FirmwareEntry[] Load()
    {
        using var stm = Assembly.GetExecutingAssembly().GetManifestResourceStream("Espmon.Service.Firmware.boards.json")
            ?? throw new InvalidProgramException("The boards resource could not be found");
        using var reader = new StreamReader(stm, Encoding.UTF8);
        if (JsonObject.ReadFrom(reader) is not JsonObject doc
            || !doc.TryGetValue("boards", out var boards) || boards is not JsonArray boardsArray)
        {
            throw new InvalidProgramException("The boards resource is invalid");
        }
        var result = new List<FirmwareEntry>(boardsArray.Count);
        foreach (var board in boardsArray)
        {
            if (board is not JsonObject obj
                || !obj.TryGetValue("id", out var ido) || ido is not double id
                || !obj.TryGetValue("name", out var name) || name is not string displayName
                || !obj.TryGetValue("slug", out var sluggo) || sluggo is not string slug
                || !obj.TryGetValue("offsets", out var offsetso) || offsetso is not JsonObject offsets
                || !offsets.TryGetValue("bootloader", out var bootloader) || bootloader is not double bl
                || !offsets.TryGetValue("partitions", out var partitions) || partitions is not double pt
                || !offsets.TryGetValue("firmware", out var firmware) || firmware is not double fw)
            {
                throw new InvalidProgramException("The boards resource is invalid");
            }
            var target = obj.TryGetValue("target", out var targeto) && targeto is string t ? ChipTarget.Normalize(t) : string.Empty;
            result.Add(new FirmwareEntry((int)id, displayName, slug, target, new FirmwareOffsets((uint)bl, (uint)pt, (uint)fw)));
        }
        return result.ToArray();
    }

    public static FirmwareEntry? Find(string slug)
        => Array.Find(GetFirmwareEntries(), e => e.Slug.Equals(slug, StringComparison.OrdinalIgnoreCase));

    public static FirmwareEntry? FindById(int id)
        => id <= 0 ? null : Array.Find(GetFirmwareEntries(), e => e.Id == id);
}

/// <summary>ESP-IDF chip target names ("esp32s3"), and reading them from what esptool prints.</summary>
public static class ChipTarget
{
    // Every chip esptool knows, longest first so "esp32c61" wins over "esp32c6" and
    // "esp32s3" over "esp32" when matching a prefix.
    static readonly string[] Known =
    [
        "esp32c61", "esp32c2", "esp32c3", "esp32c5", "esp32c6", "esp32h2", "esp32h4", "esp32h21",
        "esp32p4", "esp32s2", "esp32s3", "esp8266", "esp32"
    ];

    static ChipTarget() => Array.Sort(Known, (a, b) => b.Length.CompareTo(a.Length));

    static readonly string[] ChipLinePrefixes = ["Chip is ", "Chip type:", "Connected to "];

    /// <summary>"ESP32-S3" or "esp32s3" -> "esp32s3": lower case, letters and digits only.</summary>
    public static string Normalize(string name)
    {
        var sb = new StringBuilder(name.Length);
        foreach (var c in name) if (char.IsAsciiLetterOrDigit(c)) sb.Append(char.ToLowerInvariant(c));
        return sb.ToString();
    }

    /// <summary>
    /// The target a chip name esptool printed belongs to: "ESP32-S3 (QFN56)" -> "esp32s3",
    /// "ESP32-D0WD-V3" (esptool names the original ESP32 by its package) -> "esp32".
    /// Empty if it isn't one.
    /// </summary>
    public static string FromChipName(string chipName)
    {
        // Only the name itself: "(QFN56) (revision v0.2)" and the like follow it.
        var paren = chipName.IndexOf('(');
        var name = Normalize(paren < 0 ? chipName : chipName[..paren]);
        foreach (var known in Known)
        {
            if (name.StartsWith(known, StringComparison.Ordinal)) return known;
        }
        return string.Empty;
    }

    /// <summary>
    /// The target from esptool's output, empty if it doesn't say. esptool 4 and 5 both
    /// print "Detecting chip type... ESP32-S3" (sometimes after a failed first try), and
    /// then "Chip is ESP32-S3 (QFN56) (revision v0.2)" (v4) or "Connected to ESP32-S3 on
    /// COM3:" and "Chip type: ..." (v5).
    /// </summary>
    public static string FromEsptoolOutput(string output)
    {
        string detected = string.Empty, chip = string.Empty;
        foreach (var raw in output.Split('\n'))
        {
            var line = raw.Trim();
            const string Detecting = "Detecting chip type...";
            if (line.StartsWith(Detecting, StringComparison.OrdinalIgnoreCase))
            {
                var t = FromChipName(line[Detecting.Length..]);
                if (t.Length > 0) detected = t; // the last one that named a chip
            }
            else if (chip.Length == 0)
            {
                foreach (var prefix in ChipLinePrefixes)
                {
                    if (line.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    {
                        chip = FromChipName(line[prefix.Length..]);
                        break;
                    }
                }
            }
        }
        return detected.Length > 0 ? detected : chip;
    }
}
