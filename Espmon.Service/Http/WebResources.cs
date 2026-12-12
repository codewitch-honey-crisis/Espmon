using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Security.Cryptography;

namespace Espmon.Service;

/// <summary>An embedded web file, loaded once and kept in memory (the whole site is well under 1 MB).</summary>
sealed record WebFile(string Path, byte[] Data, string ContentType, string ETag);

/// <summary>
/// The browser UI's files, embedded by Espmon.Service.csproj as
/// "Espmon.Service.Web.&lt;path&gt;" (Web\** plus ..\wasm\libespmon.js/.wasm).
/// Maps URL paths onto those resources. No reflection beyond manifest
/// resources, so it is fine under NativeAOT.
/// </summary>
static class WebResources
{
    const string Prefix = "Espmon.Service.Web.";
    const string DefaultDocument = "index.html";

    static Dictionary<string, string>? _byPath;
    static readonly ConcurrentDictionary<string, WebFile> _cache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Every served path ("index.html", "protocol/buffers.js", ...), for diagnostics.</summary>
    public static IEnumerable<string> Paths => Map.Keys;

    static Dictionary<string, string> Map => _byPath ??= Load();

    static Dictionary<string, string> Load()
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in Assembly.GetExecutingAssembly().GetManifestResourceNames())
        {
            if (!name.StartsWith(Prefix, StringComparison.Ordinal)) continue;
            // %(RecursiveDir) puts Windows separators into the logical name
            var path = name.Substring(Prefix.Length).Replace('\\', '/');
            result[path] = name;
        }
        return result;
    }

    /// <summary>
    /// Finds the file for a path relative to the site root, such as "/",
    /// "/index.html" or "/protocol/buffers.js". Returns false for anything not
    /// embedded, including any path that tries to climb with "..".
    /// </summary>
    public static bool TryGet(string relativeUrlPath, [NotNullWhen(true)] out WebFile? file)
    {
        file = null;
        var path = Uri.UnescapeDataString(relativeUrlPath ?? "").TrimStart('/');
        int query = path.IndexOfAny(['?', '#']);
        if (query >= 0) path = path.Substring(0, query);
        if (path.Length == 0 || path.EndsWith('/')) path += DefaultDocument;
        if (path.Contains("..", StringComparison.Ordinal) || path.Contains('\\')) return false;
        if (!Map.TryGetValue(path, out var name)) return false;
        // Keyed by the resource name, so the cache can't grow past the number of embedded files
        file = _cache.GetOrAdd(name, static (n, p) => LoadFile(n, p), path);
        return true;
    }

    static WebFile LoadFile(string resourceName, string path)
    {
        using var stm = Assembly.GetExecutingAssembly().GetManifestResourceStream(resourceName)
            ?? throw new InvalidProgramException($"Web resource {resourceName} could not be opened");
        using var ms = new MemoryStream();
        stm.CopyTo(ms);
        var data = ms.ToArray();
        var etag = "\"" + Convert.ToHexString(SHA256.HashData(data), 0, 16).ToLowerInvariant() + "\"";
        return new WebFile(path, data, GetContentType(path), etag);
    }

    public static string GetContentType(string path)
    {
        var ext = Path.GetExtension(path).ToLowerInvariant();
        return ext switch
        {
            ".html" or ".htm" => "text/html; charset=utf-8",
            ".js" or ".mjs" => "text/javascript; charset=utf-8",
            ".css" => "text/css; charset=utf-8",
            ".json" => "application/json; charset=utf-8",
            // must be exactly this for WebAssembly.instantiateStreaming
            ".wasm" => "application/wasm",
            ".svg" => "image/svg+xml",
            ".png" => "image/png",
            ".ico" => "image/x-icon",
            ".txt" => "text/plain; charset=utf-8",
            _ => "application/octet-stream",
        };
    }
}
