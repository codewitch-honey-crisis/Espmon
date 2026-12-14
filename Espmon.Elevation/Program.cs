using Espmon;
using Espmon.Elevation;

using System.Diagnostics;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;

// Espmon.Elevation: started elevated (UAC) by the application when the
// service needs installing or starting, an update needs installing, or a
// provider plugin is being added. Serves one connection, from the app process
// that started it, then exits, so it never outlives that app (even if it crashes).
//
// The app passes three arguments:
//   --pipe Espmon.Elevation.<32 hex>   a pipe name it made up for this one run
//   --sid  <its user SID>              only this user may open the pipe
//   --pid  <its process id>            only this process is served
// Anyone can read a process's command line, so the name is not the protection:
// the ACL and the process check are. Without valid arguments the helper does nothing.
static partial class Program
{
    static async Task Main(string[] args)
    {
        try
        {
            if (!ElevationArgs.TryParse(args, out var launch)) return;

            // Only the user who started us (and SYSTEM, and this elevated process); never
            // over the network. Not Authenticated Users: another signed-in user could
            // otherwise connect first and have us run their installer or plugin elevated.
            var security = new PipeSecurity();
            security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null),
                PipeAccessRights.FullControl, AccessControlType.Deny));
            security.AddAccessRule(new PipeAccessRule(launch.UserSid,
                PipeAccessRights.ReadWrite, AccessControlType.Allow));
            security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
                PipeAccessRights.FullControl, AccessControlType.Allow));
            security.AddAccessRule(new PipeAccessRule(WindowsIdentity.GetCurrent().User!,
                PipeAccessRights.FullControl, AccessControlType.Allow));

            using var pipe = NamedPipeServerStreamAcl.Create(
                launch.PipeName,
                PipeDirection.InOut,
                1,
                PipeTransmissionMode.Byte,
                // FirstPipeInstance: fail rather than join a pipe someone else already created under this name.
                PipeOptions.Asynchronous | PipeOptions.FirstPipeInstance,
                0, 0,
                security);

            // If the app never connects (e.g. it was closed during the UAC prompt), don't linger.
            using var wait = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            await pipe.WaitForConnectionAsync(wait.Token);

            // Serve only the process that launched us. Checked before reading a single byte.
            if (!GetNamedPipeClientProcessId(pipe.SafePipeHandle, out var clientPid) || clientPid != launch.ProcessId)
                return;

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

    [System.Runtime.InteropServices.LibraryImport("kernel32.dll", SetLastError = true)]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static partial bool GetNamedPipeClientProcessId(Microsoft.Win32.SafeHandles.SafePipeHandle pipe, out uint clientProcessId);
}

/// <summary>What the app passed on the command line, validated.</summary>
readonly record struct ElevationArgs(string PipeName, SecurityIdentifier UserSid, uint ProcessId)
{
    public const string PipePrefix = "Espmon.Elevation.";

    public static bool TryParse(string[] args, out ElevationArgs result)
    {
        result = default;
        string? pipe = null, sid = null, pid = null;
        for (var i = 0; i + 1 < args.Length; i += 2)
        {
            switch (args[i])
            {
                case "--pipe": pipe = args[i + 1]; break;
                case "--sid": sid = args[i + 1]; break;
                case "--pid": pid = args[i + 1]; break;
                default: return false;
            }
        }
        if (pipe is null || sid is null || pid is null) return false;
        if (pipe.Length != PipePrefix.Length + 32 || !pipe.StartsWith(PipePrefix, StringComparison.Ordinal)) return false;
        foreach (var c in pipe.AsSpan(PipePrefix.Length))
        {
            if (!char.IsAsciiHexDigitLower(c)) return false;
        }
        if (!uint.TryParse(pid, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var processId)
            || processId == 0) return false;
        SecurityIdentifier userSid;
        try { userSid = new SecurityIdentifier(sid); }
        catch (ArgumentException) { return false; }
        // A person's account (local, Microsoft or domain: S-1-5-21-..., or Entra ID: S-1-12-1-...),
        // never a group or a well-known identity like Everyone that would open the pipe to others.
        if (!userSid.IsAccountSid() && !userSid.Value.StartsWith("S-1-12-1-", StringComparison.Ordinal)) return false;
        result = new ElevationArgs(pipe, userSid, processId);
        return true;
    }
}
