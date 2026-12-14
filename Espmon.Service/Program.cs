using System.Runtime.Versioning;

namespace Espmon.Service;

[SupportedOSPlatform("windows")]
public static class Program
{
    public static void Main(string[] args)
    {
        // One code path for both modes. AddWindowsService() picks the lifetime:
        //   * launched by the SCM     -> WindowsServiceLifetime
        //   * launched from a console -> ConsoleLifetime (Ctrl-C to stop)
        var builder = Host.CreateApplicationBuilder(args);
        builder.Services.AddWindowsService(options => options.ServiceName = "Espmon Hardware Monitor Service");
        // Shared by the pipe (the application) and the web server (browsers)
        var dataPath = EspmonService.ResolveDataPath();
        builder.Services.AddSingleton(new ServiceSettings(dataPath));
        builder.Services.AddSingleton(new BrowserPairing(dataPath));
        var browsers = new BrowserSessionsHub();
        builder.Services.AddSingleton(browsers);
        builder.Services.AddSingleton<IBrowserSessions>(browsers);
        builder.Services.AddHostedService<EspmonService>();
        builder.Services.AddHostedService<WebServer>();
        builder.Build().Run();
    }
}

/// <summary>
/// Owns the controller thread, the <see cref="PortController"/> and the pipe
/// server. The service is the only process that talks to the hardware and the
/// serial ports; the application is a pipe client.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class EspmonService : BackgroundService
{
    readonly ServiceSettings _settings;
    readonly BrowserPairing _pairing;
    readonly BrowserSessionsHub _browsers;
    ControllerThread? _thread;
    PortController? _port;

    public EspmonService(ServiceSettings settings, BrowserPairing pairing, BrowserSessionsHub browsers)
    {
        _settings = settings;
        _pairing = pairing;
        _browsers = browsers;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Get off the host's start thread so a slow start can't delay the
        // service from reporting "Running" to the SCM.
        await Task.Yield();

        _thread = new ControllerThread();
        var dataPath = ResolveDataPath();
        _port = await _thread.InvokeAsync(() =>
        {
            // Before Start, so switched-off devices are never opened
            var port = new PortController(dataPath, _thread)
            {
                DevicesEnabled = _settings.Current.DevicesEnabled,
                AutoUpgradeFirmware = _settings.Current.AutoUpgradeFirmware
            };
            port.Start();
            return port;
        });
        var server = new PipeServer(_port, _thread, _settings, _pairing, new AccessPolicy(dataPath));
        _browsers.Server = server;
        try
        {
            await server.RunAsync(stoppingToken);
        }
        catch (OperationCanceledException) { }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken);
        if (_thread != null && _port != null)
        {
            var port = _port;
            try { await _thread.InvokeAsync(port.Dispose); } catch { }
            _port = null;
        }
        _thread?.Dispose();
        _thread = null;
    }

    /// <summary>
    /// providers.json, *.screen.json and *.device.json live in a "data" folder
    /// next to the service exe, so they stay with the install instead of in a
    /// user profile. ESPMON_DATA_PATH overrides it (for development and tests).
    /// </summary>
    internal static string ResolveDataPath()
    {
        var dataPath = Environment.GetEnvironmentVariable("ESPMON_DATA_PATH");
        if (string.IsNullOrWhiteSpace(dataPath)) dataPath = Path.Combine(AppContext.BaseDirectory, "data");
        Directory.CreateDirectory(dataPath);
        return dataPath;
    }
}
