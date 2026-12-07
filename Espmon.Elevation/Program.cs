using Espmon;
using Espmon.Elevation;

using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;

// Espmon.Elevation: started elevated (UAC) by the application when the
// service needs installing or starting. Serves one connection on the
// Espmon.Elevation pipe, then exits, so it never outlives the app that
// started it (even if that app crashes).
static class Program
{
    static async Task Main()
    {
        try
        {
            // Local, signed-in users only; never over the network.
            var security = new PipeSecurity();
            security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null),
                PipeAccessRights.FullControl, AccessControlType.Deny));
            security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null),
                PipeAccessRights.ReadWrite, AccessControlType.Allow));
            security.AddAccessRule(new PipeAccessRule(WindowsIdentity.GetCurrent().User!,
                PipeAccessRights.FullControl, AccessControlType.Allow));

            using var pipe = NamedPipeServerStreamAcl.Create(
                "Espmon.Elevation",
                PipeDirection.InOut,
                1,
                PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous,
                0, 0,
                security);

            // If the app never connects (e.g. it was closed during the UAC prompt), don't linger.
            using var wait = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            await pipe.WaitForConnectionAsync(wait.Token);

            while (pipe.IsConnected)
            {
                (byte Cmd, byte[] Payload) request;
                try { request = await ReadAsync(pipe); }
                catch (EndOfStreamException) { break; }
                if (request.Cmd == (byte)ElevatedCommand.Shutdown) break;
                var response = await Dispatch(request.Cmd, request.Payload);
                await WriteAsync(pipe, response.Cmd, response.Payload);
            }
        }
        catch
        {
            // Nothing useful to report from an invisible elevated helper; the app sees the pipe close.
        }
    }

    static string ServiceExePath => Path.Combine(AppContext.BaseDirectory, "Espmon.Service.exe");

    static async Task<(byte Cmd, byte[] Payload)> Dispatch(byte cmd, byte[] payload)
    {
        var resp = new RequestResponse { Succeeded = true };
        try
        {
            switch ((ElevatedCommand)cmd)
            {
                case ElevatedCommand.InstallService:
                    if (!WindowsServiceManager.IsInstalled) await WindowsServiceManager.InstallAsync(ServiceExePath);
                    break;

                case ElevatedCommand.UninstallService:
                    if (WindowsServiceManager.IsInstalled) await WindowsServiceManager.UninstallAsync();
                    break;

                case ElevatedCommand.StartService:
                    // Normally the installer has set the service up, but if it's missing
                    // (a development build, a damaged install) put it back first.
                    if (!WindowsServiceManager.IsInstalled) await WindowsServiceManager.InstallAsync(ServiceExePath);
                    await WindowsServiceManager.StartAsync();
                    break;

                case ElevatedCommand.StopService:
                    await WindowsServiceManager.StopAsync();
                    break;

                // Fixed: these two used to report "Could not deserialize" whenever the
                // answer was yes, because their else branch was attached to the wrong if.
                case ElevatedCommand.StartedCheck:
                    resp.Succeeded = WindowsServiceManager.IsStarted;
                    break;

                case ElevatedCommand.InstalledCheck:
                    resp.Succeeded = WindowsServiceManager.IsInstalled;
                    break;

                default:
                    throw new InvalidDataException($"Unknown command {cmd}.");
            }
        }
        catch (Exception ex)
        {
            resp.Succeeded = false;
            resp.ErrorCode = 1; // reserved
            resp.Message = ex.Message;
        }

        var data = new byte[resp.SizeOfStruct];
        if (resp.TryWrite(data, out _)) return (cmd, data);
        throw new IOException("Could not serialize response");
    }

    static async Task<(byte Cmd, byte[] Payload)> ReadAsync(PipeStream pipe)
    {
        // 1 byte command, 4 byte length, then the payload
        var header = new byte[5];
        await pipe.ReadExactlyAsync(header);
        var len = BitConverter.ToInt32(header, 1);
        if (len < 0 || len > 1024 * 1024) throw new InvalidDataException("Invalid frame length");
        var buf = new byte[len];
        if (len > 0) await pipe.ReadExactlyAsync(buf);
        return (header[0], buf);
    }

    static async Task WriteAsync(PipeStream pipe, byte cmd, byte[]? payload)
    {
        byte[] header = [cmd, .. BitConverter.GetBytes(payload?.Length ?? 0)];
        await pipe.WriteAsync(header);
        if (payload is { Length: > 0 }) await pipe.WriteAsync(payload);
        await pipe.FlushAsync();
    }
}
