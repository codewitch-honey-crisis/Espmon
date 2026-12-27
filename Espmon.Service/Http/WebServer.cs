using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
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
///   pair.html         the form to enter the code (paired browsers are sent on to the start page)
///   pair?code=NNNNNN  pairs this browser and sets its cookie
///   api/paired        204 if this browser is paired, 401 if not
/// An unpaired browser opening any other page is sent to pair.html; anything else answers 401.
///
/// For a paired browser:
///   ws                the WebSocket: the service protocol, as the application speaks it over
///                     the pipe, limited to what <see cref="RequestHandler"/> allows browsers
///   lib/...           the page's scripts, the protocol code and libespmon (WebAssembly)
///   any other page    index.html, the web UI, which reads the path itself: "Traffic" and
///                     "screens/Traffic" are the screen Traffic (devices/ comes later)
/// So a screen named like one of these (screens, devices, lib, api, pair, pair.html, ws,
/// index.html) is reached with screens/ in front of its name.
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
    readonly IBrowserSessions _browsers;
    readonly object _signalSync = new();
    TaskCompletionSource _settingsChanged = NewSignal();
    // Cancelled when every browser is forgotten, to drop the connected ones
    CancellationTokenSource _forgotten = new();
    WebFile? _indexPage;

    public WebServer(IConfiguration config, ILogger<WebServer> log, ServiceSettings settings, BrowserPairing pairing, IBrowserSessions browsers)
    {
        _log = log;
        _settings = settings;
        _pairing = pairing;
        _browsers = browsers;
        _pairing.Forgotten += () =>
        {
            var old = Interlocked.Exchange(ref _forgotten, new CancellationTokenSource());
            old.Cancel();
        };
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

            // Before Url, so the first link shown already has it
            void UpdateLink() => _pairing.LinkUrl = FindLanAddress() is { } ip ? MakeAddress(ip.ToString(), run.Port) : null;
            async void OnAddressChanged(object? sender, EventArgs e)
            {
                try
                {
                    UpdateLink();
                    await Task.Delay(3000); // the gateway can appear a moment after the address
                    UpdateLink();
                }
                catch (Exception ex) { _log.LogDebug("Could not update the web UI address: {Message}", ex.Message); }
            }
            NetworkChange.NetworkAddressChanged += OnAddressChanged;
            UpdateLink();
            _pairing.Url = run.Address;
            using (var running = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken))
            {
                // Stop listening when switched off; any other change leaves it running.
                _ = changed.ContinueWith(_ => { if (!_settings.Current.WebEnabled) running.Cancel(); }, TaskScheduler.Default);
                await AcceptLoopAsync(run.Listener, running.Token);
            }
            NetworkChange.NetworkAddressChanged -= OnAddressChanged;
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
                _ = Task.Run(() => HandleAsync(context, ct), CancellationToken.None);
            }
        }
    }

    string MakeAddress(string host, int port) =>
        port == 80 ? $"http://{host}/{_path}/" : $"http://{host}:{port}/{_path}/";

    /// <summary>
    /// This PC's IPv4 address on the local network, or null. Only adapters with a gateway count,
    /// which leaves out virtual switches. With several, wired and Wi-Fi come before anything else
    /// (a VPN, say), then the one Windows would use to reach the internet.
    /// </summary>
    static IPAddress? FindLanAddress()
    {
        IPAddress? preferred = null;
        try
        {
            // Connecting a UDP socket only picks a route; nothing is sent
            using var probe = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            probe.Connect(new IPAddress([192, 0, 2, 1]), 9);
            preferred = (probe.LocalEndPoint as IPEndPoint)?.Address;
        }
        catch (SocketException) { }

        var found = new List<(IPAddress Address, bool IsLan)>();
        try
        {
            foreach (var adapter in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (adapter.OperationalStatus != OperationalStatus.Up
                    || adapter.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;
                IPInterfaceProperties properties;
                try { properties = adapter.GetIPProperties(); }
                catch (NetworkInformationException) { continue; }
                if (!properties.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any))) continue;
                var isLan = adapter.NetworkInterfaceType is NetworkInterfaceType.Ethernet or NetworkInterfaceType.GigabitEthernet or NetworkInterfaceType.Wireless80211;
                foreach (var unicast in properties.UnicastAddresses)
                {
                    var bytes = unicast.Address.GetAddressBytes();
                    if (bytes.Length != 4 || (bytes[0] == 169 && bytes[1] == 254)) continue; // IPv6, or no DHCP answer
                    found.Add((unicast.Address, isLan));
                }
            }
        }
        catch (NetworkInformationException) { }
        return found.OrderByDescending(f => f.IsLan).ThenByDescending(f => f.Address.Equals(preferred)).FirstOrDefault().Address;
    }

    (HttpListener Listener, string Address, int Port)? TryStart(int port)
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
        // Windows answers mDNS lookups of <name>.local itself, so this doesn't depend on the router's DNS
        var host = Dns.GetHostName().Split('.')[0].ToLowerInvariant() + ".local";
        var address = MakeAddress(host, port);
        _log.LogInformation("Web UI listening on {Prefix} ({Address})", prefix, address);
        return (listener, address, port);
    }

    async Task HandleAsync(HttpListenerContext context, CancellationToken ct)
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
            // A page is anything the browser navigates to (as opposed to a script or image it loads)
            var isPage = request.AcceptTypes?.Any(t => t.StartsWith("text/html", StringComparison.OrdinalIgnoreCase)) == true;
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

            if (relative.Equals("ws", StringComparison.OrdinalIgnoreCase))
            {
                await ServeWebSocketAsync(context, ct);
                return;
            }

            WebFile? file;
            if (isPage)
            {
                if (paired) SetCookie(response, root, token!); // keeps it from expiring while in use
                // Every page but pair.html is the web UI, which reads the path itself
                file = isPairPage && WebResources.TryGet(relative, out var pairPage) ? pairPage : IndexPage(root);
            }
            else if (!WebResources.TryGet(relative, out file))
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
            if (request.HttpMethod == "GET") await response.OutputStream.WriteAsync(file.Data, ct);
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

    /// <summary>
    /// index.html with its base address filled in, so its relative links work from any
    /// path (/espmon/Traffic, /espmon/screens/Traffic, ...).
    /// </summary>
    WebFile IndexPage(string root)
    {
        if (_indexPage is { } page) return page;
        if (!WebResources.TryGet("index.html", out var index)) throw new InvalidProgramException("index.html is not embedded");
        var html = System.Text.Encoding.UTF8.GetString(index.Data).Replace("%BASE%", root + "/", StringComparison.Ordinal);
        var data = System.Text.Encoding.UTF8.GetBytes(html);
        var etag = "\"" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(data), 0, 16).ToLowerInvariant() + "\"";
        return _indexPage = new WebFile("index.html", data, index.ContentType, etag);
    }

    /// <summary>
    /// The browser's live connection. Already known to be paired (the cookie came with
    /// the upgrade request); checked here to come from our own page, since browsers send
    /// cookies with WebSocket requests from any site.
    /// </summary>
    async Task ServeWebSocketAsync(HttpListenerContext context, CancellationToken ct)
    {
        var request = context.Request;
        var response = context.Response;
        if (!request.IsWebSocketRequest)
        {
            response.StatusCode = 400;
            return;
        }
        var origin = request.Headers["Origin"];
        var host = request.Headers["Host"];
        if (string.IsNullOrEmpty(origin) || string.IsNullOrEmpty(host)
            || !string.Equals(origin, "http://" + host, StringComparison.OrdinalIgnoreCase))
        {
            _log.LogWarning("Refused a WebSocket from {Origin} (expected http://{Host})", origin, host);
            response.StatusCode = 403;
            return;
        }
        if (!_browsers.IsReady)
        {
            response.StatusCode = 503; // the service is still starting; the page retries
            return;
        }
        var socket = await context.AcceptWebSocketAsync(subProtocol: null, keepAliveInterval: TimeSpan.FromSeconds(20));
        var name = $"Browser ({request.RemoteEndPoint?.Address})";
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _forgotten.Token);
        await using var stream = new WebSocketFrameStream(socket.WebSocket);
        try
        {
            await _browsers.ServeBrowserAsync(stream, name, linked.Token);
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Net.WebSockets.WebSocketException)
        {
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
