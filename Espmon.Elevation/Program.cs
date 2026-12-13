using Espmon;
using Espmon.Elevation;

using System.Diagnostics;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;

// Espmon.Elevation: started elevated (UAC) by the application when the
// service needs installing or starting, an update needs installing, or a
// provider plugin is being added. Serves one connection on the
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

                case ElevatedCommand.RunInstaller:
                    if (!RunInstallerRequest.TryRead(payload, out var run, out _))
                        throw new InvalidDataException("Could not read the installer request.");
                    RunInstaller(run.Path, run.Sha256);
                    break;

                case ElevatedCommand.AddProvider:
                    if (!AddProviderRequest.TryRead(payload, out var add, out _))
                        throw new InvalidDataException("Could not read the add provider request.");
                    await ProviderInstaller.AddAsync(add.Path);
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

    // ---- updates ----------------------------------------------------------------

    // Copies of downloaded installers live in %ProgramData%\Espmon-Update-<random>, each
    // locked down so only administrators and SYSTEM can write to it. Directly under
    // %ProgramData% on purpose: ordinary users can create folders there but can't delete
    // or rename folders they don't own, so nobody can swap the file before it runs.
    const string UpdateFolderPrefix = "Espmon-Update-";

    /// <summary>
    /// Runs a downloaded Installer.exe elevated. The file comes from a folder the user
    /// can write to, so it is copied somewhere only administrators can write, and the copy
    /// has to hash to <paramref name="sha256"/> (which the app checked against GitHub).
    /// Doesn't wait: the installer replaces this helper's own folder, so this process has
    /// to be gone (and so does the app) by the time the user clicks Install.
    /// </summary>
    static void RunInstaller(string path, string sha256)
    {
        if (string.IsNullOrWhiteSpace(path) || !System.IO.Path.IsPathFullyQualified(path) ||
            !string.Equals(System.IO.Path.GetExtension(path), ".exe", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("The installer path isn't valid.");
        if (sha256.Length != 64 || !sha256.All(Uri.IsHexDigit))
            throw new ArgumentException("The installer's SHA-256 isn't valid.");
        if (!File.Exists(path)) throw new FileNotFoundException("The downloaded installer is missing.", path);

        var programData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
        RemoveOldUpdateFolders(programData);

        var folder = new DirectoryInfo(System.IO.Path.Combine(programData, UpdateFolderPrefix + Guid.NewGuid().ToString("N")));
        if (folder.Exists) throw new IOException("The update folder already exists.");
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        foreach (var sid in new[] { WellKnownSidType.BuiltinAdministratorsSid, WellKnownSidType.LocalSystemSid })
        {
            security.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(sid, null), FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        }
        folder.Create(security);

        var copy = System.IO.Path.Combine(folder.FullName, "Installer.exe");
        File.Copy(path, copy);
        string actual;
        using (var stream = File.OpenRead(copy)) actual = Convert.ToHexString(SHA256.HashData(stream));
        if (!actual.Equals(sha256, StringComparison.OrdinalIgnoreCase))
        {
            try { folder.Delete(recursive: true); } catch { /* removed next time */ }
            throw new InvalidDataException("The downloaded installer doesn't match the release. Try the update again.");
        }

        var start = new ProcessStartInfo(copy)
        {
            // Already elevated: CreateProcess hands the installer our admin token, no second prompt.
            UseShellExecute = false,
            WorkingDirectory = folder.FullName
        };
        // Tick "Launch Espmon after install": the app closes itself for the update, so bring
        // it back. The installer starts it unelevated, through Explorer.
        start.ArgumentList.Add("--launch");
        // Suggest the current install folder. Only when this is an installed copy (the
        // payload ships Uninstall.exe), never a development build's bin folder, which the
        // installer would clear. Installers that don't read these just ignore them.
        var installDir = System.IO.Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);
        if (File.Exists(System.IO.Path.Combine(installDir, "Uninstall.exe"))) start.ArgumentList.Add(installDir);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("The installer could not be started.");
    }

    // Earlier updates' copies (their installers have finished by now). Best effort.
    static void RemoveOldUpdateFolders(string programData)
    {
        try
        {
            foreach (var dir in new DirectoryInfo(programData).EnumerateDirectories(UpdateFolderPrefix + "*"))
            {
                try
                {
                    // Never follow a junction someone else planted.
                    if (dir.Attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
                    dir.Delete(recursive: true);
                }
                catch { /* still running, or not ours to delete */ }
            }
        }
        catch { }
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
