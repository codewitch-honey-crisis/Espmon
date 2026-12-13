using HWKit.Plugins;

using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;

namespace Espmon.Service;

/// <summary>
/// Provider plugins: Native AOT DLLs in the "providers" folder of the install folder.
/// HWKit does the loading (HWKit.Plugins.NativeProvider); this class is Espmon's policy
/// around it: where plugins live, and which files are trusted enough to load.
///
/// The service runs as SYSTEM, so a plugin runs as SYSTEM too. Only an administrator may
/// put one there (Espmon.Elevation does the copying), and the service only loads a DLL
/// when both it and the folder are owned by, and writable only by, administrators or
/// SYSTEM. That is checked every time, not trusted from when the file was added.
/// Built-in providers are compiled into the service and never live here.
/// </summary>
[SupportedOSPlatform("windows")]
static class ProviderPlugins
{
    public const string FolderName = "providers";

    public static string FolderPath => Path.Combine(AppContext.BaseDirectory, FolderName);

    /// <summary>True for a bare file name such as "MyProvider.dll": no folders, no tricks.</summary>
    public static bool IsValidFileName(string? fileName)
        => !string.IsNullOrWhiteSpace(fileName)
           && fileName.IndexOfAny(Path.GetInvalidFileNameChars()) < 0
           && fileName == Path.GetFileName(fileName)
           && !fileName.StartsWith('.')
           && fileName.EndsWith(".dll", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Creates the folder if it's missing, locked down. If it exists and an administrator or
    /// SYSTEM owns it, its permissions are reset to the locked-down ones. A folder someone
    /// else owns is left alone, and <see cref="Load"/> will refuse everything in it.
    /// </summary>
    public static void PrepareFolder()
    {
        try
        {
            var folder = new DirectoryInfo(FolderPath);
            if (!folder.Exists)
            {
                folder.Create(SecureFolderAcl());
                return;
            }
            if (folder.Attributes.HasFlag(FileAttributes.ReparsePoint)) return;
            var acl = folder.GetAccessControl(AccessControlSections.Owner);
            if (IsTrusted(acl.GetOwner(typeof(SecurityIdentifier)) as SecurityIdentifier))
            {
                folder.SetAccessControl(SecureFolderAcl());
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[Espmon.Service] could not prepare {FolderPath}: {ex.Message}");
        }
    }

    /// <summary>SYSTEM and administrators may change it; everyone else may only read it.</summary>
    public static DirectorySecurity SecureFolderAcl()
    {
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        const InheritanceFlags inherit = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
        foreach (var sid in new[] { WellKnownSidType.LocalSystemSid, WellKnownSidType.BuiltinAdministratorsSid })
        {
            security.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(sid, null), FileSystemRights.FullControl,
                inherit, PropagationFlags.None, AccessControlType.Allow));
        }
        security.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null),
            FileSystemRights.ReadAndExecute, inherit, PropagationFlags.None, AccessControlType.Allow));
        security.SetOwner(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null));
        return security;
    }

    /// <summary>
    /// Loads a plugin from the providers folder and creates its provider, after checking that
    /// the folder and the file are trusted. The loading itself is HWKit's (<see cref="NativeProvider.Load"/>).
    /// Throws, with a message fit to show the user, if it can't.
    /// </summary>
    public static NativeProvider Load(string fileName)
    {
        if (!IsValidFileName(fileName)) throw new InvalidDataException($"\"{fileName}\" isn't a plugin file name.");
        var folder = new DirectoryInfo(FolderPath);
        var path = Path.Combine(folder.FullName, fileName);
        if (!File.Exists(path)) throw new FileNotFoundException($"{fileName} isn't in the providers folder.");

        NativeProvider provider;
        // Hold the file open while checking and loading it. Without delete sharing, nobody can
        // replace the file or rename the folder around it in the meantime.
        using (var hold = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            CheckSecure(folder, "The providers folder");
            CheckSecure(new FileInfo(path), fileName);
            provider = NativeProvider.Load(path);
        }
        // Espmon's own rule: no '.', so a plugin can never take the identifier an
        // UnavailableProvider uses (its file name).
        if (provider.Identifier.Contains('.'))
        {
            var identifier = provider.Identifier;
            provider.Dispose();
            throw new InvalidDataException($"{fileName} gave its provider an identifier Espmon can't use, \"{identifier}\" (no dots).");
        }
        return provider;
    }

    /// <summary>
    /// Deletes plugin files nothing refers to any more (removed providers). They can't be
    /// deleted while loaded, so this runs at startup, before anything is loaded.
    /// </summary>
    public static void DeleteUnused(IEnumerable<string> inUse)
    {
        try
        {
            var keep = new HashSet<string>(inUse, StringComparer.OrdinalIgnoreCase);
            var folder = new DirectoryInfo(FolderPath);
            if (!folder.Exists || folder.Attributes.HasFlag(FileAttributes.ReparsePoint)) return;
            foreach (var file in folder.EnumerateFiles())
            {
                // Plugins nothing uses, and copies Espmon.Elevation didn't finish.
                var isPlugin = file.Extension.Equals(".dll", StringComparison.OrdinalIgnoreCase);
                var isLeftover = file.Extension.Equals(".tmp", StringComparison.OrdinalIgnoreCase);
                if (!(isPlugin || isLeftover) || (isPlugin && keep.Contains(file.Name))) continue;
                try { file.Delete(); }
                catch (Exception ex) { Console.Error.WriteLine($"[Espmon.Service] could not delete unused plugin {file.Name}: {ex.Message}"); }
            }
        }
        catch { /* best effort */ }
    }

    // ---- permission checks -------------------------------------------------------

    const FileSystemRights WriteRights = FileSystemRights.WriteData | FileSystemRights.AppendData
        | FileSystemRights.WriteExtendedAttributes | FileSystemRights.WriteAttributes | FileSystemRights.DeleteSubdirectoriesAndFiles
        | FileSystemRights.Delete | FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership;

    static void CheckSecure(FileSystemInfo item, string what)
    {
        if (item.Attributes.HasFlag(FileAttributes.ReparsePoint)) throw new UnauthorizedAccessException($"{what} is a link, so it isn't trusted.");
        FileSystemSecurity acl = item is DirectoryInfo dir
            ? dir.GetAccessControl(AccessControlSections.Owner | AccessControlSections.Access)
            : ((FileInfo)item).GetAccessControl(AccessControlSections.Owner | AccessControlSections.Access);
        if (!IsTrusted(acl.GetOwner(typeof(SecurityIdentifier)) as SecurityIdentifier))
        {
            throw new UnauthorizedAccessException($"{what} isn't owned by an administrator, so it isn't trusted. Add the provider again from Espmon.");
        }
        foreach (FileSystemAccessRule rule in acl.GetAccessRules(true, true, typeof(SecurityIdentifier)))
        {
            if (rule.AccessControlType != AccessControlType.Allow) continue;
            if (rule.PropagationFlags.HasFlag(PropagationFlags.InheritOnly)) continue; // doesn't apply to this item itself
            if ((rule.FileSystemRights & WriteRights) == 0) continue;
            if (!IsTrusted(rule.IdentityReference as SecurityIdentifier))
            {
                throw new UnauthorizedAccessException($"{what} can be changed by users who aren't administrators, so it isn't trusted.");
            }
        }
    }

    static bool IsTrusted(SecurityIdentifier? sid)
    {
        if (sid == null) return false;
        if (sid.IsWellKnown(WellKnownSidType.LocalSystemSid) || sid.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid)) return true;
        // TrustedInstaller (NT SERVICE\TrustedInstaller) owns system files.
        return sid.Value == "S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464";
    }
}
