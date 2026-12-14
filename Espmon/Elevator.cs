using Espmon.Elevation;

using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Threading.Tasks;

using Microsoft.Win32.SafeHandles;

namespace Espmon;

/// <summary>
/// Runs Espmon.Elevation with a UAC prompt and asks it to install/start the
/// service. One helper process per call; it exits when the pipe closes.
/// </summary>
static partial class Elevator
{
    /// <summary>
    /// Starts Espmon.Service (installing it first if it isn't installed).
    /// Throws <see cref="OperationCanceledException"/> if the user declines the UAC prompt.
    /// </summary>
    public static Task StartServiceAsync() => RunAsync(ElevatedCommand.StartService, new StartRequest());

    /// <summary>
    /// Runs a downloaded Installer.exe elevated. Returns once the installer has started
    /// (it doesn't wait for it); the app should exit then, so its files can be replaced.
    /// Throws <see cref="OperationCanceledException"/> if the user declines the UAC prompt.
    /// </summary>
    /// <param name="installerPath">Full path of the downloaded file.</param>
    /// <param name="sha256">Its SHA-256 as hex; the helper refuses to run a file that doesn't match.</param>
    public static Task RunInstallerAsync(string installerPath, string sha256)
    {
        // The protocol carries at most 1024 characters; a truncated path would point elsewhere.
        if (installerPath.Length > 1024) throw new PathTooLongException("The installer's path is too long.");
        return RunAsync(ElevatedCommand.RunInstaller, new RunInstallerRequest { Path = installerPath, Sha256 = sha256 });
    }

    /// <summary>
    /// Adds a provider plugin: the helper copies the DLL into the install folder's providers
    /// folder and has the service load it (the service only takes that from an administrator).
    /// Throws <see cref="OperationCanceledException"/> if the user declines the UAC prompt.
    /// </summary>
    /// <param name="dllPath">Full path of the plugin DLL the user picked.</param>
    public static Task AddProviderAsync(string dllPath)
    {
        if (dllPath.Length > 1024) throw new PathTooLongException("The provider's path is too long.");
        return RunAsync(ElevatedCommand.AddProvider, new AddProviderRequest { Path = dllPath });
    }

    static async Task RunAsync<T>(ElevatedCommand command, T request) where T : struct
    {
        // A fresh pipe name per run, and our identity, so the helper serves only this process
        // (see Espmon.Elevation's Program for the checks it makes).
        var pipeName = "Espmon.Elevation." + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
        var userSid = WindowsIdentity.GetCurrent().User?.Value
            ?? throw new InvalidOperationException("Could not determine the current user.");
        Process? helper;
        try
        {
            helper = Process.Start(new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "Espmon.Elevation.exe"))
            {
                Verb = "runas",
                UseShellExecute = true,
                WorkingDirectory = AppContext.BaseDirectory,
                // No spaces or quotes in any of these, so plain joining is safe.
                Arguments = $"--pipe {pipeName} --sid {userSid} --pid {Environment.ProcessId}"
            });
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223) // ERROR_CANCELLED: UAC declined
        {
            throw new OperationCanceledException("Administrator permission was not given.", ex);
        }
        using var helperProcess = helper;
        if (helper is null) throw new InvalidOperationException("Espmon.Elevation could not be started.");

        await using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        // The elevated process needs a moment to start and create its pipe.
        await pipe.ConnectAsync(15000);
        // Make sure we reached the helper we just started, not a pipe someone else made under that name.
        if (!GetNamedPipeServerProcessId(pipe.SafePipeHandle, out var serverPid) || serverPid != (uint)helper.Id)
            throw new InvalidOperationException("Espmon.Elevation's pipe belongs to a different process.");

        byte[] payload = request switch
        {
            StartRequest r => Serialize(r.SizeOfStruct, b => r.TryWrite(b, out _)),
            InstallRequest r => Serialize(r.SizeOfStruct, b => r.TryWrite(b, out _)),
            RunInstallerRequest r => Serialize(r.SizeOfStruct, b => r.TryWrite(b, out _)),
            AddProviderRequest r => Serialize(r.SizeOfStruct, b => r.TryWrite(b, out _)),
            _ => throw new ArgumentException("Unsupported request", nameof(request))
        };
        await WriteAsync(pipe, (byte)command, payload);
        var (_, response) = await ReadAsync(pipe);
        await WriteAsync(pipe, (byte)ElevatedCommand.Shutdown, null);
        if (!RequestResponse.TryRead(response, out var result, out _))
        {
            throw new InvalidDataException("Espmon.Elevation sent an unreadable response.");
        }
        if (!result.Succeeded)
        {
            throw new InvalidOperationException(string.IsNullOrEmpty(result.Message) ? "The operation failed." : result.Message);
        }
    }

    static byte[] Serialize(int size, Func<byte[], bool> write)
    {
        var buffer = new byte[size];
        if (!write(buffer)) throw new InvalidDataException("Could not serialize the request.");
        return buffer;
    }

    static async Task<(byte Cmd, byte[] Payload)> ReadAsync(PipeStream pipe)
    {
        var header = new byte[5];
        await pipe.ReadExactlyAsync(header);
        var len = BitConverter.ToInt32(header, 1);
        var buf = new byte[Math.Max(0, len)];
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

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint serverProcessId);
}
