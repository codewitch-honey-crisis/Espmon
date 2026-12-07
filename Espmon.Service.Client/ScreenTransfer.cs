namespace Espmon.Service;

/// <summary>
/// Screen import/export in the same file formats as before. This runs in the
/// application because the files belong to the user, not to the service
/// (which runs as SYSTEM and can't see the user's documents).
/// </summary>
public static class ScreenTransfer
{
    /// <summary>
    /// Imports either an export file (an array of { "name", "definition" })
    /// or a single *.screen.json, named after <paramref name="fileName"/>.
    /// Clashing names get a number appended. Returns the screens created.
    /// Entries that are not valid screens are skipped.
    /// </summary>
    public static async Task<List<ScreenInfo>> ImportAsync(EspmonServiceClient client, TextReader reader, string? fileName = null, CancellationToken cancellationToken = default)
    {
        var json = JsonObject.ReadFrom(reader);
        var toImport = new List<(string Name, JsonObject Definition)>();
        if (json is JsonArray array)
        {
            foreach (var item in array)
            {
                if (item is JsonObject entry && entry.TryGetValue("name", out var n) && n is string name
                    && entry.TryGetValue("definition", out var d) && d is JsonObject definition)
                {
                    toImport.Add((name, definition));
                }
            }
        }
        else if (json is JsonObject obj)
        {
            if (fileName == null && reader is StreamReader { BaseStream: FileStream fs }) fileName = fs.Name;
            if (fileName == null) throw new ArgumentException("A file name is required to import a single screen.", nameof(fileName));
            var name = Path.GetFileName(fileName);
            if (name.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) name = name[..^5];
            if (name.EndsWith(".screen", StringComparison.OrdinalIgnoreCase)) name = name[..^7];
            toImport.Add((name, obj));
        }

        var names = new HashSet<string>((await client.GetScreensAsync(cancellationToken)).Select(s => s.Name), StringComparer.OrdinalIgnoreCase);
        var created = new List<ScreenInfo>();
        foreach (var (baseName, definition) in toImport)
        {
            var name = baseName;
            for (var i = 2; names.Contains(name); i++) name = $"{baseName} {i}";
            try
            {
                created.Add(await client.CreateScreenAsync(name, ToString(definition), cancellationToken));
                names.Add(name);
            }
            catch (EspmonServiceException ex) when (ex.Result is ServiceResult.ResultInvalid or ServiceResult.ResultAlreadyExists)
            {
                // skip it, as the old importer did
            }
        }
        return created;
    }

    /// <summary>Writes every screen as [{ "name", "definition" }, ...].</summary>
    public static async Task ExportAllAsync(EspmonServiceClient client, TextWriter writer, CancellationToken cancellationToken = default)
    {
        var root = new JsonArray();
        foreach (var summary in await client.GetScreensAsync(cancellationToken))
        {
            var screen = await client.GetScreenAsync(summary.Name, cancellationToken);
            var entry = new JsonObject();
            entry.Add("name", screen.Name);
            entry.Add("definition", Parse(screen.Json));
            root.Add(entry);
        }
        root.WriteTo(writer);
        await writer.FlushAsync(cancellationToken);
    }

    /// <summary>Writes one screen in *.screen.json format.</summary>
    public static async Task ExportAsync(EspmonServiceClient client, string name, TextWriter writer, CancellationToken cancellationToken = default)
    {
        var screen = await client.GetScreenAsync(name, cancellationToken);
        Parse(screen.Json).WriteTo(writer);
        await writer.FlushAsync(cancellationToken);
    }

    static JsonObject Parse(string json)
    {
        using var reader = new StringReader(json);
        return JsonObject.ReadFrom(reader) as JsonObject ?? new JsonObject();
    }

    static string ToString(IJsonElement json)
    {
        using var writer = new StringWriter();
        json.WriteTo(writer, true);
        return writer.ToString();
    }
}
