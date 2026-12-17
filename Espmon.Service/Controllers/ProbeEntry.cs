using System.Buffers.Binary;
using System.Reflection;
using System.Text;

namespace Espmon.Service;

/// <summary>
/// A probe firmware from the embedded probes.json / probes.zip: flashed to a device
/// only to find out which board it is (see espmon-probes\README.md). One per chip.
/// The probes are a separate build (build-probes.ps1); when they weren't built there
/// are none, and autodetect isn't offered.
/// </summary>
/// <param name="Target">The chip the probe is built for, as ESP-IDF names it ("esp32s3").</param>
public sealed record ProbeEntry(string Target, FirmwareOffsets Offsets)
{
    internal const string JsonResource = "Espmon.Service.Firmware.probes.json";
    internal const string ZipResource = "Espmon.Service.Firmware.probes.zip";

    static ProbeEntry[]? _entries;

    public static ProbeEntry[] GetProbeEntries() => _entries ??= Load();

    static ProbeEntry[] Load()
    {
        var assembly = Assembly.GetExecutingAssembly();
        using var stm = assembly.GetManifestResourceStream(JsonResource);
        if (stm == null) return [];
        // Without the binaries there's nothing to flash, whatever the list says.
        using (var zip = assembly.GetManifestResourceStream(ZipResource))
        {
            if (zip == null) return [];
        }
        using var reader = new StreamReader(stm, Encoding.UTF8);
        if (JsonObject.ReadFrom(reader) is not JsonObject doc
            || !doc.TryGetValue("probes", out var probes) || probes is not JsonArray probesArray)
        {
            throw new InvalidProgramException("The probes resource is invalid");
        }
        var result = new List<ProbeEntry>(probesArray.Count);
        foreach (var probe in probesArray)
        {
            if (probe is not JsonObject obj
                || !obj.TryGetValue("target", out var targeto) || targeto is not string target
                || !obj.TryGetValue("offsets", out var offsetso) || offsetso is not JsonObject offsets
                || !offsets.TryGetValue("bootloader", out var bootloader) || bootloader is not double bl
                || !offsets.TryGetValue("partitions", out var partitions) || partitions is not double pt
                || !offsets.TryGetValue("firmware", out var firmware) || firmware is not double fw)
            {
                throw new InvalidProgramException("The probes resource is invalid");
            }
            result.Add(new ProbeEntry(ChipTarget.Normalize(target), new FirmwareOffsets((uint)bl, (uint)pt, (uint)fw)));
        }
        return result.ToArray();
    }

    public static ProbeEntry? Find(string target)
        => target.Length == 0 ? null : Array.Find(GetProbeEntries(), e => e.Target.Equals(target, StringComparison.OrdinalIgnoreCase));

    public static bool HasProbe(string target) => Find(target) != null;
}

/// <summary>The probe's side of the serial link. Mirrors espmon-probes\probe_protocol.h.</summary>
static class ProbeProtocol
{
    /// <summary>PROBE_CMD: the request (empty) and the reply use the same command.</summary>
    public const byte Command = 100;
    /// <summary>PROBE_PROTOCOL_VERSION: the oldest reply layout this service reads.</summary>
    public const byte Version = 1;
    /// <summary>PROBE_BOARD_UNKNOWN</summary>
    public const int UnknownBoard = 0;

    /// <summary>The board id in a reply (0 if the probe couldn't tell), or null if it isn't one.</summary>
    public static int? ReadBoardId(ReadOnlySpan<byte> payload)
    {
        // [0..1] int16 LE board id, [2] protocol version
        if (payload.Length < 3 || payload[2] < Version) return null;
        return BinaryPrimitives.ReadInt16LittleEndian(payload);
    }
}
