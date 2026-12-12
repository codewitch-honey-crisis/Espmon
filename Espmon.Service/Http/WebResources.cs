using System.Diagnostics.CodeAnalysis;
using System.Reflection;

namespace Espmon.Service;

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
    /// Opens the resource for a URL path such as "/", "/index.html" or
    /// "/protocol/buffers.js". Returns false for anything not embedded,
    /// including any path that tries to climb with "..".
    /// </summary>
    public static bool TryOpen(string urlPath, [NotNullWhen(true)] out Stream? stream, [NotNullWhen(true)] out string? contentType)
    {
        stream = null;
        contentType = null;
        var path = Uri.UnescapeDataString(urlPath ?? "").TrimStart('/');
        int query = path.IndexOfAny(['?', '#']);
        if (query >= 0) path = path.Substring(0, query);
        if (path.Length == 0 || path.EndsWith('/')) path += DefaultDocument;
        if (path.Contains("..", StringComparison.Ordinal) || path.Contains('\\')) return false;
        if (!Map.TryGetValue(path, out var name)) return false;
        stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(name);
        if (stream == null) return false;
        contentType = GetContentType(path);
        return true;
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
