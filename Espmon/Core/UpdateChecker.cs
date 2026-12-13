using System;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace Espmon;

/// <summary>
/// A version number as Espmon's releases are tagged: major.minor.patch, no leading "v"
/// (one is tolerated anyway). Parts compare as numbers, so 5.20.1 is later than 5.5.1.
/// A pre-release suffix ("5.6.0-beta") sorts before the plain version; build metadata
/// ("+abc") is ignored.
/// </summary>
public readonly record struct SemanticVersion(int Major, int Minor, int Patch, string PreRelease) : IComparable<SemanticVersion>
{
    public static bool TryParse(string? text, out SemanticVersion version)
    {
        version = default;
        if (string.IsNullOrWhiteSpace(text)) return false;
        var s = text.Trim();
        if (s.StartsWith('v') || s.StartsWith('V')) s = s[1..];
        var plus = s.IndexOf('+');
        if (plus >= 0) s = s[..plus];
        var preRelease = string.Empty;
        var dash = s.IndexOf('-');
        if (dash >= 0)
        {
            preRelease = s[(dash + 1)..];
            s = s[..dash];
        }
        var parts = s.Split('.');
        if (parts.Length is < 1 or > 3) return false;
        Span<int> numbers = stackalloc int[3];
        for (var i = 0; i < parts.Length; i++)
        {
            if (!int.TryParse(parts[i], NumberStyles.None, CultureInfo.InvariantCulture, out numbers[i])) return false;
        }
        version = new SemanticVersion(numbers[0], numbers[1], numbers[2], preRelease);
        return true;
    }

    public bool IsPreRelease => PreRelease.Length != 0;

    public int CompareTo(SemanticVersion other)
    {
        var c = Major.CompareTo(other.Major);
        if (c != 0) return c;
        c = Minor.CompareTo(other.Minor);
        if (c != 0) return c;
        c = Patch.CompareTo(other.Patch);
        if (c != 0) return c;
        // 1.0.0-beta < 1.0.0
        if (IsPreRelease != other.IsPreRelease) return IsPreRelease ? -1 : 1;
        return string.CompareOrdinal(PreRelease, other.PreRelease);
    }

    public static bool operator >(SemanticVersion a, SemanticVersion b) => a.CompareTo(b) > 0;
    public static bool operator <(SemanticVersion a, SemanticVersion b) => a.CompareTo(b) < 0;

    public override string ToString()
        => IsPreRelease ? $"{Major}.{Minor}.{Patch}-{PreRelease}" : $"{Major}.{Minor}.{Patch}";
}

/// <summary>A release on GitHub with an installer to download.</summary>
/// <param name="Sha256">The asset's SHA-256 (hex) as GitHub reports it, or null if it doesn't.</param>
public sealed record AvailableUpdate(SemanticVersion Version, string Tag, Uri InstallerUrl, long Size, string? Sha256);

/// <summary>
/// Looks for a newer release of Espmon on GitHub and downloads its Installer.exe.
/// <para>
/// Uses GitHub's REST API without a token, which allows 60 requests an hour per IP
/// address. Espmon asks once at startup and then every <see cref="CheckInterval"/>, and
/// repeats the last ETag so an unchanged answer comes back as 304 Not Modified, which
/// GitHub doesn't count against that limit. Downloads come from the release's asset
/// link, which isn't an API call.
/// </para>
/// </summary>
public sealed class UpdateChecker : IDisposable
{
    const string Owner = "codewitch-honey-crisis";
    const string Repository = "Espmon";
    const string InstallerAssetName = "Installer.exe";
    // Enough to find the highest version even if releases were published out of order.
    static readonly Uri ReleasesUri = new($"https://api.github.com/repos/{Owner}/{Repository}/releases?per_page=20");

    public static readonly TimeSpan CheckInterval = TimeSpan.FromHours(12);

    readonly HttpClient _http;
    string? _etag;
    AvailableUpdate? _lastResult;

    public UpdateChecker()
    {
        _http = new HttpClient(new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            // Asset downloads redirect from github.com to its download host.
            AllowAutoRedirect = true
        })
        { Timeout = TimeSpan.FromSeconds(30) };
        // GitHub rejects API requests without a User-Agent.
        _http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("Espmon", CurrentVersion.ToString()));
    }

    /// <summary>The running version, from EspmonVersion in Directory.Build.props.</summary>
    public static SemanticVersion CurrentVersion { get; } = SemanticVersion.TryParse(
        System.Reflection.CustomAttributeExtensions
            .GetCustomAttribute<System.Reflection.AssemblyInformationalVersionAttribute>(typeof(UpdateChecker).Assembly)?.InformationalVersion,
        out var v) ? v : default;

    /// <summary>
    /// The highest published (not draft, not pre-release) version that is later than this
    /// one and has an Installer.exe, or null if there isn't one. Throws on network errors
    /// and when GitHub refuses (rate limited, say); callers just try again later.
    /// </summary>
    public async Task<AvailableUpdate?> CheckAsync(CancellationToken cancel = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, ReleasesUri);
        request.Headers.Accept.ParseAdd("application/vnd.github+json");
        request.Headers.Add("X-GitHub-Api-Version", "2022-11-28");
        // Sent back exactly as GitHub gave it (often a weak W/"..." tag).
        if (_etag != null) request.Headers.TryAddWithoutValidation("If-None-Match", _etag);

        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancel);
        if (response.StatusCode == HttpStatusCode.NotModified) return _lastResult;
        response.EnsureSuccessStatusCode();

        string json = await response.Content.ReadAsStringAsync(cancel);
        var result = FindUpdate(json);
        _etag = response.Headers.ETag?.ToString();
        _lastResult = result;
        return result;
    }

    static AvailableUpdate? FindUpdate(string json)
    {
        if (JsonArray.Parse(json) is not JsonArray releases) throw new InvalidDataException("GitHub sent an unexpected answer.");
        AvailableUpdate? best = null;
        foreach (var item in releases)
        {
            if (item is not JsonObject release) continue;
            if (Get(release, "draft") is true || Get(release, "prerelease") is true) continue;
            if (!SemanticVersion.TryParse(Get(release, "tag_name") as string, out var version) || version.IsPreRelease) continue;
            if (!(version > CurrentVersion)) continue;
            if (best != null && !(version > best.Version)) continue;
            if (Get(release, "assets") is not JsonArray assets) continue;
            foreach (var a in assets)
            {
                if (a is not JsonObject asset) continue;
                if (!InstallerAssetName.Equals(Get(asset, "name") as string, StringComparison.OrdinalIgnoreCase)) continue;
                if (!Uri.TryCreate(Get(asset, "browser_download_url") as string, UriKind.Absolute, out var url) || url.Scheme != Uri.UriSchemeHttps) continue;
                var size = Get(asset, "size") is double d ? (long)d : -1;
                // "sha256:<hex>" on assets uploaded since mid 2025; older ones have none.
                string? sha = Get(asset, "digest") is string digest && digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase)
                    ? digest["sha256:".Length..] : null;
                best = new AvailableUpdate(version, (string)Get(release, "tag_name")!, url, size, sha);
                break;
            }
        }
        return best;
    }

    static object? Get(JsonObject obj, string key) => obj.TryGetValue(key, out var value) ? value : null;

    /// <summary>
    /// Downloads the update's Installer.exe to a folder in the user's temp folder and
    /// checks it against the SHA-256 GitHub published, when there is one.
    /// </summary>
    /// <param name="progress">0 to 1 as it downloads (only when GitHub gave a size).</param>
    /// <returns>The file and its SHA-256 (hex), for Espmon.Elevation to check again.</returns>
    public async Task<(string Path, string Sha256)> DownloadAsync(AvailableUpdate update, IProgress<double>? progress, CancellationToken cancel = default)
    {
        var folder = Path.Combine(Path.GetTempPath(), "Espmon-Update", update.Version.ToString());
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, InstallerAssetName);

        using var response = await _http.GetAsync(update.InstallerUrl, HttpCompletionOption.ResponseHeadersRead, cancel);
        response.EnsureSuccessStatusCode();
        var total = response.Content.Headers.ContentLength ?? update.Size;

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        await using (var source = await response.Content.ReadAsStreamAsync(cancel))
        await using (var file = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
        {
            var buffer = new byte[81920];
            long done = 0;
            int read;
            // Downloads time out on inactivity rather than on the whole transfer.
            while ((read = await ReadWithTimeoutAsync(source, buffer, cancel)) > 0)
            {
                await file.WriteAsync(buffer.AsMemory(0, read), cancel);
                hash.AppendData(buffer, 0, read);
                done += read;
                if (total > 0) progress?.Report(Math.Min(1.0, (double)done / total));
            }
            if (total > 0 && done != total) throw new IOException("The download was cut short. Try again.");
        }

        var sha = Convert.ToHexString(hash.GetHashAndReset());
        if (update.Sha256 != null && !sha.Equals(update.Sha256, StringComparison.OrdinalIgnoreCase))
        {
            try { File.Delete(path); } catch { }
            throw new InvalidDataException("The downloaded installer doesn't match the one GitHub published. Try again later.");
        }
        return (path, sha);
    }

    static async Task<int> ReadWithTimeoutAsync(Stream source, byte[] buffer, CancellationToken cancel)
    {
        using var idle = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        idle.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            return await source.ReadAsync(buffer, idle.Token);
        }
        catch (OperationCanceledException) when (!cancel.IsCancellationRequested)
        {
            throw new TimeoutException("The download stopped responding.");
        }
    }

    public void Dispose() => _http.Dispose();
}
