using System.Net;
using System.Runtime.Versioning;

namespace Espmon.Service;

/// <summary>
/// Serves the browser UI (embedded resources, see <see cref="WebResources"/>)
/// over http.sys via <see cref="HttpListener"/>.
///
/// Listens on http://+:{Web:Port}/{Web:Path}/ (default http://+:80/espmon/).
/// http.sys shares port 80 between every program that uses it, so this only
/// claims the /espmon/ path, not the whole port. If the port can't be used
/// (typically a program outside http.sys already owns port 80), it retries on
/// Web:FallbackPort. The service runs as LocalSystem, so no URL ACL is needed.
/// The "web_enabled" service setting starts and stops it.
///
/// The Installer opens Web:Port and Web:FallbackPort in the firewall for
/// private networks; keep its port list in step with appsettings.json.
///
/// Only a paired browser (see <see cref="BrowserPairing"/>) gets anything but the pairing pages:
///   GET pair.html         the form to enter the code (paired browsers are sent on to the start page)
///   GET pair?code=NNNNNN  pairs this browser and sets its cookie
///   GET api/paired        204 if this browser is paired, 401 if not
/// Any other page sends an unpaired browser to pair.html; anything else answers 401.
/// </summary>
[SupportedOSPlatform("windows")]
sealed class WebServer : BackgroundService
{
    // Effectively "until forgotten": browsers cap cookie lifetimes anyway (Chrome at 400 days,
    // renewed on every visit by api/paired below).
    const int CookieMaxAgeSeconds = 400 * 24 * 60 * 60;

    readonly ILogger<WebServer> _log;
    readonly ServiceSettings _settings;
    readonly BrowserPairing _pairing;
    readonly int _port;
    readonly int _fallbackPort;
    readonly string _path;
    readonly object _signalSync = new();
    TaskCompletionSource _settingsChanged = NewSignal();

    public WebServer(IConfiguration config, ILogger<WebServer> log, ServiceSettings settings, BrowserPairing pairing)
    {
        _log = log;
        _settings = settings;
        _pairing = pairing;
        // Read by key rather than with configuration binding, which relies on reflection
        _port = ReadPort(config["Web:Port"], 80);
        _fallbackPort = ReadPort(config["Web:FallbackPort"], 8765);
        var path = (config["Web:Path"] ?? "espmon").Trim('/', ' ');
        _path = path.Length == 0 ? "espmon" : path;
        _settings.Changed += _ =>
        {
            lock (_signalSync) _settingsChanged.TrySetResult();
        };
    }

    static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    static int ReadPort(string? value, int fallback) =>
        int.TryParse(value, out var port) && port > 0 && port <= 65535 ? port : fallback;

    /// <summary>Completes the next time the settings change.</summary>
    Task NextSettingsChange()
    {
        lock (_signalSync)
        {
            if (_settingsChanged.Task.IsCompleted) _settingsChanged = NewSignal();
            return _settingsChanged.Task;
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Yield();
        while (!stoppingToken.IsCancellationRequested)
        {
            var changed = NextSettingsChange();
            if (!_settings.Current.WebEnabled)
            {
                _pairing.Url = null;
                _log.LogInformation("Web UI is switched off");
                await WaitAsync(changed, Timeout.InfiniteTimeSpan, stoppingToken);
                continue;
            }

            var started = TryStart(_port);
            if (started == null && _fallbackPort != _port) started = TryStart(_fallbackPort);
            if (started is not { } run)
            {
                _pairing.Url = null;
                _log.LogError("Web UI could not start on port {Port} or {FallbackPort}; trying again in a minute", _port, _fallbackPort);
                await WaitAsync(changed, TimeSpan.FromMinutes(1), stoppingToken);
                continue;
            }

            _pairing.Url = run.Address;
            using (var running = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken))
            {
                // Stop listening when switched off; any other change leaves it running.
                _ = changed.ContinueWith(_ => { if (!_settings.Current.WebEnabled) running.Cancel(); }, TaskScheduler.Default);
                await AcceptLoopAsync(run.Listener, running.Token);
            }
            try { run.Listener.Close(); } catch { }
            _pairing.Url = null;
        }
    }

    static async Task WaitAsync(Task signal, TimeSpan timeout, CancellationToken ct)
    {
        try { await signal.WaitAsync(timeout, ct); }
        catch (TimeoutException) { }
        catch (OperationCanceledException) { }
    }

    async Task AcceptLoopAsync(HttpListener listener, CancellationToken ct)
    {
        using (ct.Register(() => { try { listener.Stop(); } catch { } }))
        {
            while (!ct.IsCancellationRequested)
            {
                HttpListenerContext context;
                try
                {
                    context = await listener.GetContextAsync();
                }
                catch when (ct.IsCancellationRequested)
                {
                    break;
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
                catch (HttpListenerException ex)
                {
                    _log.LogWarning("Web UI accept failed: {Message}", ex.Message);
                    continue;
                }
                _ = Task.Run(() => Handle(context), CancellationToken.None);
            }
        }
    }

    (HttpListener Listener, string Address)? TryStart(int port)
    {
        var prefix = $"http://+:{port}/{_path}/";
        var listener = new HttpListener();
        listener.Prefixes.Add(prefix);
        try
        {
            listener.Start();
        }
        catch (HttpListenerException ex)
        {
            // 32: the port belongs to a program outside http.sys; 183: another program registered this URL;
            // 5: access denied (not elevated, e.g. a debug run outside the service)
            _log.LogWarning("Web UI could not listen on {Prefix}: {Message} ({Code})", prefix, ex.Message, ex.ErrorCode);
            try { listener.Close(); } catch { }
            return null;
        }
        var host = Environment.MachineName.ToLowerInvariant();
        var address = port == 80 ? $"http://{host}/{_path}/" : $"http://{host}:{port}/{_path}/";
        _log.LogInformation("Web UI listening on {Prefix} ({Address})", prefix, address);
        return (listener, address);
    }

    void Handle(HttpListenerContext context)
    {
        var request = context.Request;
        var response = context.Response;
        try
        {
            response.Headers["X-Content-Type-Options"] = "nosniff";
            if (request.HttpMethod != "GET" && request.HttpMethod != "HEAD")
            {
                response.StatusCode = 405;
                response.AddHeader("Allow", "GET, HEAD");
                return;
            }

            var root = "/" + _path;
            var absolute = request.Url?.AbsolutePath ?? "/";
            if (absolute.Equals(root, StringComparison.OrdinalIgnoreCase))
            {
                // The page uses relative URLs, so it must be loaded from the folder form
                response.Redirect(root + "/");
                return;
            }
            if (!absolute.StartsWith(root + "/", StringComparison.OrdinalIgnoreCase))
            {
                response.StatusCode = 404;
                return;
            }
            var relative = absolute.Substring(root.Length + 1);

            if (relative.Equals("pair", StringComparison.OrdinalIgnoreCase))
            {
                Pair(request, response, root);
                return;
            }
            var token = request.Cookies[BrowserPairing.CookieName]?.Value;
            var paired = _pairing.IsPaired(token);
            if (relative.Equals("api/paired", StringComparison.OrdinalIgnoreCase))
            {
                if (paired) SetCookie(response, root, token!); // keeps it from expiring while in use
                response.StatusCode = paired ? 204 : 401;
                response.Headers["Cache-Control"] = "no-store";
                return;
            }
            var isPage = relative.Length == 0 || relative.EndsWith('/') || relative.EndsWith(".html", StringComparison.OrdinalIgnoreCase);
            var isPairPage = relative.Equals("pair.html", StringComparison.OrdinalIgnoreCase);
            if (!paired && !isPairPage)
            {
                response.Headers["Cache-Control"] = "no-store";
                if (isPage) response.Redirect(root + "/pair.html");
                else response.StatusCode = 401;
                return;
            }
            if (paired && isPairPage)
            {
                response.Headers["Cache-Control"] = "no-store";
                response.Redirect(root + "/");
                return;
            }
            if (paired && isPage) SetCookie(response, root, token!); // keeps it from expiring while in use

            if (!WebResources.TryGet(relative, out var file))
            {
                response.StatusCode = 404;
                return;
            }
            response.ContentType = file.ContentType;
            // Revalidate every time; the ETag makes that a 304 unless the service was updated
            response.Headers["Cache-Control"] = "no-cache";
            response.Headers["ETag"] = file.ETag;
            if (request.Headers["If-None-Match"] == file.ETag)
            {
                response.StatusCode = 304;
                return;
            }
            response.ContentLength64 = file.Data.Length;
            if (request.HttpMethod == "GET") response.OutputStream.Write(file.Data);
        }
        catch (Exception ex)
        {
            // Mostly the browser going away mid-response
            _log.LogDebug("Web UI request {Url} failed: {Message}", request.Url, ex.Message);
        }
        finally
        {
            try { response.Close(); } catch { }
        }
    }

    /// <summary>pair?code=NNNNNN: on success sets the cookie and goes to the start page, otherwise back to the form.</summary>
    void Pair(HttpListenerRequest request, HttpListenerResponse response, string root)
    {
        response.Headers["Cache-Control"] = "no-store";
        var code = request.QueryString["code"];
        if (string.IsNullOrWhiteSpace(code))
        {
            response.Redirect(root + "/pair.html");
        }
        else if (_pairing.TryPair(code, out var token))
        {
            _log.LogInformation("Paired a browser from {Address}", request.RemoteEndPoint?.Address);
            SetCookie(response, root, token);
            response.Redirect(root + "/");
        }
        else
        {
            response.Redirect(root + "/pair.html?wrong=1");
        }
    }

    static void SetCookie(HttpListenerResponse response, string root, string token)
    {
        // HttpOnly: page scripts never see it. SameSite=Lax: sent when opening the page from a
        // QR code or a link, but not on other sites' requests. No Secure: this is plain http
        // on the local network.
        response.AppendHeader("Set-Cookie",
            $"{BrowserPairing.CookieName}={token}; Path={root}/; Max-Age={CookieMaxAgeSeconds}; HttpOnly; SameSite=Lax");
    }
}
