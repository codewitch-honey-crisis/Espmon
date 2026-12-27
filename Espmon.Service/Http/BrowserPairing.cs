using System.Security.Cryptography;
using System.Text;

namespace Espmon.Service;

/// <summary>
/// Which browsers may use the browser UI.
///
/// A browser pairs once by presenting the current code (typed in, or from the
/// QR code the application shows) and gets a random token in a cookie. Only a
/// hash of each token is stored (web_browsers.json in the data folder). A
/// paired browser stays paired until <see cref="ForgetAll"/>.
///
/// A code works once: a new one replaces it after every pairing, and after a
/// few wrong guesses so it can't be found by trying them all. Thread-safe.
/// </summary>
public sealed class BrowserPairing
{
    public const string CookieName = "espmon_pair";
    const int MaxWrongGuesses = 5;

    readonly object _sync = new();
    readonly string _path;
    readonly HashSet<string> _hashes = new(StringComparer.Ordinal);
    string _code;
    int _wrongGuesses;
    string? _url;
    string? _linkUrl;

    public BrowserPairing(string dataPath)
    {
        _path = Path.Combine(dataPath, "web_browsers.json");
        Load();
        _code = NewCode();
    }

    /// <summary>The code, the address or the number of paired browsers changed. Raised on the thread that changed it.</summary>
    public event Action? Changed;

    /// <summary>Every browser was unpaired; connected ones should be dropped.</summary>
    public event Action? Forgotten;

    /// <summary>Where the browser UI is listening (e.g. http://heavy.local/espmon/), or null when it isn't. Set by the web server.</summary>
    public string? Url
    {
        get { lock (_sync) return _url; }
        set
        {
            lock (_sync)
            {
                if (_url == value) return;
                _url = value;
            }
            Changed?.Invoke();
        }
    }

    /// <summary>
    /// The same place by IP address (e.g. http://192.168.1.5/espmon/), or null if this PC has no
    /// network. The QR code uses it because not every phone or network can look up a .local name. Set by the web server.
    /// </summary>
    public string? LinkUrl
    {
        get { lock (_sync) return _linkUrl; }
        set
        {
            lock (_sync)
            {
                if (_linkUrl == value) return;
                _linkUrl = value;
            }
            Changed?.Invoke();
        }
    }

    /// <summary>What the application shows; code and links are empty while the browser UI isn't listening.</summary>
    public WebPairing Info
    {
        get
        {
            lock (_sync)
            {
                var listening = !string.IsNullOrEmpty(_url);
                return new WebPairing
                {
                    Url = _url ?? string.Empty,
                    Code = listening ? _code : string.Empty,
                    PairUrl = listening ? $"{_linkUrl ?? _url}pair?code={_code}" : string.Empty,
                    PairedCount = (uint)_hashes.Count
                };
            }
        }
    }

    /// <summary>True if the token from a browser's cookie belongs to a paired browser.</summary>
    public bool IsPaired(string? token)
    {
        if (string.IsNullOrEmpty(token) || token.Length > 128) return false;
        var hash = Hash(token);
        lock (_sync) return _hashes.Contains(hash);
    }

    /// <summary>
    /// Checks a code a browser presented. On success returns a new token for its
    /// cookie and replaces the code.
    /// </summary>
    public bool TryPair(string? code, out string token)
    {
        token = string.Empty;
        lock (_sync)
        {
            if (string.IsNullOrEmpty(_url)) return false;
            var given = Encoding.UTF8.GetBytes((code ?? string.Empty).Trim());
            var expected = Encoding.UTF8.GetBytes(_code);
            if (!CryptographicOperations.FixedTimeEquals(given, expected))
            {
                if (++_wrongGuesses < MaxWrongGuesses) return false;
                // Too many tries: this code is done. The application shows the new one.
                _code = NewCode();
                _wrongGuesses = 0;
            }
            else
            {
                token = Base64Url(RandomNumberGenerator.GetBytes(32));
                _hashes.Add(Hash(token));
                Save();
                _code = NewCode();
                _wrongGuesses = 0;
            }
        }
        Changed?.Invoke();
        return token.Length != 0;
    }

    /// <summary>Unpairs every browser and replaces the code.</summary>
    public void ForgetAll()
    {
        lock (_sync)
        {
            _hashes.Clear();
            Save();
            _code = NewCode();
            _wrongGuesses = 0;
        }
        Forgotten?.Invoke();
        Changed?.Invoke();
    }

    static string NewCode() => RandomNumberGenerator.GetInt32(0, 1_000_000).ToString("D6");

    static string Hash(string token) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    void Load()
    {
        try
        {
            if (!File.Exists(_path)) return;
            using var reader = new StreamReader(_path, Encoding.UTF8);
            if (JsonObject.ReadFrom(reader) is not JsonObject doc
                || !doc.TryGetValue("browsers", out var browsers) || browsers is not JsonArray list) return;
            foreach (var item in list)
            {
                if (item is JsonObject browser && browser.TryGetValue("hash", out var hash) && hash is string h && h.Length == 64)
                {
                    _hashes.Add(h.ToUpperInvariant());
                }
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[Espmon.Service] could not read {_path}: {ex.Message}");
        }
    }

    // Called with _sync held.
    void Save()
    {
        var list = new JsonArray();
        foreach (var hash in _hashes) list.Add(new JsonObject { { "hash", hash } });
        var doc = new JsonObject { { "browsers", list } };
        var temp = _path + ".tmp";
        using (var writer = new StreamWriter(temp, false, new UTF8Encoding(false)))
        {
            doc.WriteTo(writer);
        }
        File.Move(temp, _path, overwrite: true);
    }
}
