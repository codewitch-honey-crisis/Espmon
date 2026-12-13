using Espmon.Service;

using System.Reflection.PortableExecutable;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;

namespace Espmon.Elevation;

/// <summary>
/// Adds a provider plugin, elevated. Copies the DLL into the providers folder of the install
/// folder, locked so only administrators and SYSTEM can change it, then asks the service to
/// load it. The service takes that request only from an elevated administrator, and checks
/// the folder's and the file's permissions again itself before loading anything.
/// </summary>
static class ProviderInstaller
{
    // Must match ProviderPlugins.FolderName in Espmon.Service.
    const string FolderName = "providers";
    const long MaxPluginSize = 512L * 1024 * 1024;

    public static async Task AddAsync(string source)
    {
        if (string.IsNullOrWhiteSpace(source) || !Path.IsPathFullyQualified(source) ||
            !string.Equals(Path.GetExtension(source), ".dll", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("Pick a provider .dll file.");
        }
        var sourceFile = new FileInfo(source);
        if (!sourceFile.Exists) throw new FileNotFoundException("The provider file is missing.", source);
        if (sourceFile.Length > MaxPluginSize) throw new InvalidDataException("The provider file is too big.");

        // Read it once into memory and use only those bytes from here on, so the file the
        // user picked can't change between the checks and the copy.
        var bytes = await File.ReadAllBytesAsync(source);
        CheckIsPlugin(bytes, sourceFile.Name);

        var folder = PrepareFolder();
        var fileName = sourceFile.Name;
        var target = Path.Combine(folder.FullName, fileName);
        var copied = WriteCopy(target, bytes, fileName);
        try
        {
            await using var client = await EspmonServiceClient.ConnectAsync("Espmon.Elevation", 5000);
            await client.AddProviderAsync(fileName);
        }
        catch (TimeoutException)
        {
            if (copied) TryDelete(target);
            throw new InvalidOperationException("The Espmon service isn't running. Start it, then add the provider again.");
        }
        catch
        {
            // The service refused it or couldn't load it. If the service loaded the DLL before
            // refusing, the file is in use; it deletes unused plugins when it next starts.
            if (copied) TryDelete(target);
            throw;
        }
    }

    /// <summary>A 64-bit Windows DLL. Whether it's really an Espmon provider, the service finds out.</summary>
    static void CheckIsPlugin(byte[] bytes, string name)
    {
        try
        {
            using var pe = new PEReader(new MemoryStream(bytes, writable: false));
            var headers = pe.PEHeaders;
            if (headers.CoffHeader.Machine != Machine.Amd64) throw new InvalidDataException($"{name} isn't a 64-bit (x64) DLL.");
            if (!headers.CoffHeader.Characteristics.HasFlag(Characteristics.Dll)) throw new InvalidDataException($"{name} isn't a DLL.");
            // A managed (IL) assembly has a CLI header; a Native AOT plugin doesn't.
            if (headers.CorHeader != null) throw new InvalidDataException($"{name} is a .NET assembly. A provider has to be published with Native AOT.");
        }
        catch (BadImageFormatException)
        {
            throw new InvalidDataException($"{name} isn't a Windows DLL.");
        }
    }

    /// <summary>The providers folder, created or reset so that only administrators and SYSTEM can change it.</summary>
    static DirectoryInfo PrepareFolder()
    {
        var folder = new DirectoryInfo(Path.Combine(AppContext.BaseDirectory, FolderName));
        if (!folder.Exists)
        {
            folder.Create(FolderAcl());
            return folder;
        }
        if (folder.Attributes.HasFlag(FileAttributes.ReparsePoint))
        {
            throw new UnauthorizedAccessException($"{folder.FullName} is a link. Delete it, then add the provider again.");
        }
        try
        {
            folder.SetAccessControl(FolderAcl());
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or PrivilegeNotHeldException)
        {
            throw new UnauthorizedAccessException($"{folder.FullName} belongs to someone else. Delete it, then add the provider again.", ex);
        }
        return folder;
    }

    /// <summary>
    /// Writes the plugin to the providers folder. Returns false if an identical copy was
    /// already there, which happens when a provider is added again after being removed:
    /// the service still has it loaded, and loads the same file again. A different file of
    /// the same name is never overwritten: it may belong to a provider that is still listed.
    /// </summary>
    static bool WriteCopy(string target, byte[] bytes, string name)
    {
        if (File.Exists(target))
        {
            byte[] existing;
            try { existing = File.ReadAllBytes(target); }
            catch (IOException) { existing = []; }
            if (!CryptographicOperations.FixedTimeEquals(SHA256.HashData(existing), SHA256.HashData(bytes)))
            {
                throw new IOException($"A different {name} is already in Espmon's providers folder. Remove that provider in Espmon and restart the Espmon service, then add this one.");
            }
            new FileInfo(target).SetAccessControl(FileAcl());
            return false;
        }
        var temp = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(bytes);
            }
            new FileInfo(temp).SetAccessControl(FileAcl());
            File.Move(temp, target, overwrite: false);
        }
        catch
        {
            TryDelete(temp);
            throw;
        }
        return true;
    }

    static void TryDelete(string path)
    {
        try { File.Delete(path); } catch { }
    }

    static readonly SecurityIdentifier Administrators = new(WellKnownSidType.BuiltinAdministratorsSid, null);
    static readonly SecurityIdentifier LocalSystem = new(WellKnownSidType.LocalSystemSid, null);
    static readonly SecurityIdentifier Users = new(WellKnownSidType.BuiltinUsersSid, null);

    // Matches ProviderPlugins.SecureFolderAcl in Espmon.Service.
    static DirectorySecurity FolderAcl()
    {
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        const InheritanceFlags inherit = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
        security.AddAccessRule(new FileSystemAccessRule(LocalSystem, FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
        security.AddAccessRule(new FileSystemAccessRule(Administrators, FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
        security.AddAccessRule(new FileSystemAccessRule(Users, FileSystemRights.ReadAndExecute, inherit, PropagationFlags.None, AccessControlType.Allow));
        security.SetOwner(Administrators);
        return security;
    }

    static FileSecurity FileAcl()
    {
        var security = new FileSecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new FileSystemAccessRule(LocalSystem, FileSystemRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new FileSystemAccessRule(Administrators, FileSystemRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new FileSystemAccessRule(Users, FileSystemRights.ReadAndExecute, AccessControlType.Allow));
        security.SetOwner(Administrators);
        return security;
    }
}
