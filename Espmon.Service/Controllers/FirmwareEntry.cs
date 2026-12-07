using System.Reflection;
using System.Text;

namespace Espmon.Service;

public readonly record struct FirmwareOffsets(uint Bootloader, uint Partitions, uint Firmware);

/// <summary>A flashable board from the embedded boards.json / boards.zip.</summary>
public sealed record FirmwareEntry(string DisplayName, string Slug, FirmwareOffsets Offsets)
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
                || !obj.TryGetValue("name", out var name) || name is not string displayName
                || !obj.TryGetValue("slug", out var sluggo) || sluggo is not string slug
                || !obj.TryGetValue("offsets", out var offsetso) || offsetso is not JsonObject offsets
                || !offsets.TryGetValue("bootloader", out var bootloader) || bootloader is not double bl
                || !offsets.TryGetValue("partitions", out var partitions) || partitions is not double pt
                || !offsets.TryGetValue("firmware", out var firmware) || firmware is not double fw)
            {
                throw new InvalidProgramException("The boards resource is invalid");
            }
            result.Add(new FirmwareEntry(displayName, slug, new FirmwareOffsets((uint)bl, (uint)pt, (uint)fw)));
        }
        return result.ToArray();
    }

    public static FirmwareEntry? Find(string slug)
        => Array.Find(GetFirmwareEntries(), e => e.Slug.Equals(slug, StringComparison.OrdinalIgnoreCase));
}
