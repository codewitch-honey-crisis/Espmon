using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;

namespace Espmon.Setup;

/// <summary>
/// The premade screens (espmon.screens.json) published with each release from 5.8.3 on.
/// On a fresh install the installer offers to download the ones from its own release and
/// write them into the data folder, where the service loads them when it starts.
/// <para>
/// Found the same way Espmon finds updates (see Espmon\Core\UpdateChecker.cs): GitHub's
/// REST API, without a token, for the release's asset link and SHA-256. If the API can't
/// be reached (it allows 60 requests an hour per IP address), the release's plain
/// download link is used instead, without the hash check.
/// </para>
/// </summary>
internal static class DefaultScreens
{
    private const string Owner = "codewitch-honey-crisis";
    private const string Repository = "Espmon";
    public const string AssetName = "espmon.screens.json";
    // The real file is a few KB; anything this big isn't it.
    private const int MaxSize = 4 * 1024 * 1024;

    /// <summary>The release page for <paramref name="tag"/>, to point people at if the download fails.</summary>
    public static string ReleasePage(string tag) =>
        "https://github.com/" + Owner + "/" + Repository + "/releases/tag/" + Uri.EscapeDataString(tag);

    /// <summary>
    /// Downloads espmon.screens.json from the release tagged <paramref name="tag"/>. Throws
    /// if it can't be downloaded or doesn't match the SHA-256 GitHub published for it.
    /// </summary>
    public static byte[] Download(string tag, string userAgentVersion)
    {
        using var http = new HttpClient(new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            // Asset downloads redirect from github.com to its download host.
            AllowAutoRedirect = true,
        })
        { Timeout = TimeSpan.FromSeconds(30) };
        // GitHub rejects API requests without a User-Agent.
        http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("Espmon-Installer", userAgentVersion));

        Uri url = new("https://github.com/" + Owner + "/" + Repository + "/releases/download/" +
                      Uri.EscapeDataString(tag) + "/" + AssetName);
        string? sha256 = null;
        try
        {
            (Uri Url, string? Sha256)? found = FindAsset(http, tag);
            if (found is { } f) (url, sha256) = f;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or InvalidDataException)
        {
            // The API is only for the hash; the plain link still works without it.
        }

        using var response = http.Send(new HttpRequestMessage(HttpMethod.Get, url), HttpCompletionOption.ResponseHeadersRead);
        if (response.StatusCode == HttpStatusCode.NotFound)
            throw new InvalidDataException("Release " + tag + " doesn't include " + AssetName + ".");
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength > MaxSize)
            throw new InvalidDataException(AssetName + " is unexpectedly large.");

        using var body = response.Content.ReadAsStream();
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int read;
        while ((read = body.Read(chunk, 0, chunk.Length)) > 0)
        {
            buffer.Write(chunk, 0, read);
            if (buffer.Length > MaxSize) throw new InvalidDataException(AssetName + " is unexpectedly large.");
        }
        byte[] bytes = buffer.ToArray();

        if (sha256 != null && !Convert.ToHexString(SHA256.HashData(bytes)).Equals(sha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The downloaded " + AssetName + " doesn't match the one GitHub published.");
        return bytes;
    }

    // The asset's download link and SHA-256 (null for assets uploaded before GitHub
    // published digests), or null if the release or the asset isn't there.
    private static (Uri Url, string? Sha256)? FindAsset(HttpClient http, string tag)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get,
            "https://api.github.com/repos/" + Owner + "/" + Repository + "/releases/tags/" + Uri.EscapeDataString(tag));
        request.Headers.Accept.ParseAdd("application/vnd.github+json");
        request.Headers.Add("X-GitHub-Api-Version", "2022-11-28");
        using var response = http.Send(request);
        if (!response.IsSuccessStatusCode) return null;

        using var stream = response.Content.ReadAsStream();
        using var doc = JsonDocument.Parse(stream);
        if (doc.RootElement.ValueKind != JsonValueKind.Object
            || !doc.RootElement.TryGetProperty("assets", out var assets)
            || assets.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("GitHub sent an unexpected answer.");

        foreach (var asset in assets.EnumerateArray())
        {
            if (asset.ValueKind != JsonValueKind.Object) continue;
            if (!asset.TryGetProperty("name", out var name) || name.ValueKind != JsonValueKind.String
                || !AssetName.Equals(name.GetString(), StringComparison.OrdinalIgnoreCase)) continue;
            if (!asset.TryGetProperty("browser_download_url", out var link) || link.ValueKind != JsonValueKind.String
                || !Uri.TryCreate(link.GetString(), UriKind.Absolute, out var url) || url.Scheme != Uri.UriSchemeHttps) continue;
            // "sha256:<hex>" on assets uploaded since mid 2025.
            string? sha = asset.TryGetProperty("digest", out var digest) && digest.ValueKind == JsonValueKind.String
                && digest.GetString() is string d && d.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase)
                ? d["sha256:".Length..] : null;
            return (url, sha);
        }
        return null;
    }

    /// <summary>
    /// Writes each screen in an export file ([{ "name", "definition" }, ...], what the app's
    /// Export all and Open use) to <paramref name="dataDir"/> as &lt;name&gt;.screen.json, the
    /// way the service saves them. Entries without a usable name or definition are skipped;
    /// a name that's already taken gets a number added, as importing in the app does.
    /// Returns the names written.
    /// </summary>
    public static List<string> WriteTo(byte[] json, string dataDir)
    {
        using var doc = JsonDocument.Parse(json, new JsonDocumentOptions
        {
            AllowTrailingCommas = true,
            CommentHandling = JsonCommentHandling.Skip,
        });
        if (doc.RootElement.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException(AssetName + " isn't a list of screens.");

        Directory.CreateDirectory(dataDir);
        string root = Path.GetFullPath(dataDir).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var taken = new HashSet<string>(
            Directory.EnumerateFiles(dataDir, "*.screen.json").Select(f => Path.GetFileName(f)[..^".screen.json".Length]),
            StringComparer.OrdinalIgnoreCase);
        var written = new List<string>();

        foreach (var entry in doc.RootElement.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.Object
                || !entry.TryGetProperty("name", out var n) || n.ValueKind != JsonValueKind.String
                || !entry.TryGetProperty("definition", out var definition) || definition.ValueKind != JsonValueKind.Object)
                continue;
            string? baseName = ValidName(n.GetString());
            if (baseName == null) continue;
            string name = baseName;
            for (int i = 2; taken.Contains(name); i++) name = baseName + " " + i;
            if (ValidName(name) == null) continue; // the number pushed it past the length limit

            string path = Path.GetFullPath(Path.Combine(dataDir, name + ".screen.json"));
            if (!path.StartsWith(root, StringComparison.OrdinalIgnoreCase)) continue;
            // Write then replace, as the service does, so a failure can't leave half a file.
            string temp = path + ".tmp";
            File.WriteAllText(temp, definition.GetRawText(), new UTF8Encoding(false));
            File.Move(temp, path, overwrite: true);
            taken.Add(name);
            written.Add(name);
        }
        return written;
    }

    // The service's rules for a screen name (PortController.ValidateName); null if it breaks one.
    private static string? ValidName(string? name)
    {
        name = name?.Trim() ?? "";
        if (name.Length == 0 || Encoding.UTF8.GetByteCount(name) > 127 || name.EndsWith('.')) return null;
        if (name.IndexOfAny(Path.GetInvalidFileNameChars()) > -1 || name.IndexOfAny(['\\', '/', ':', '*', '?', '"', '<', '>', '|']) > -1)
            return null;
        return name;
    }
}
