using Microsoft.Win32;

using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;

namespace Espmon.Setup;

/// <summary>How the installed copy decides who may edit (see Espmon.Service's AccessPolicy).</summary>
internal enum AccessMode
{
    /// <summary>Nothing is installed, or a version from before access levels (everyone edits).</summary>
    None,
    /// <summary>The editors' group holds Authenticated Users: everyone on the PC edits.</summary>
    Everyone,
    /// <summary>The editors' group lists people: they edit, everyone else views.</summary>
    PerUser,
}

/// <summary>
/// Who may edit Espmon, and the Programs list entries that go with it. Shared by the
/// installer and the uninstaller (linked into Uninstall.csproj).
/// <list type="bullet">
/// <item>Editors are the direct members of the local group <see cref="GroupName"/>. The
/// service finds it through data\access.json (by SID, so renaming it is harmless).</item>
/// <item>HKLM\SOFTWARE\Espmon records the install: AccessMode, Version, InstallLocation, and
/// an UninstallEntry subkey with the Programs list values. Everyone mode uses one entry for
/// the whole PC; per-user mode gives each editor their own (HKCU), which the app also keeps
/// in step (Espmon\Core\ProgramsEntry.cs).</item>
/// </list>
/// Everything that changes something needs administrator rights, except reading.
/// </summary>
internal static unsafe partial class AccessSetup
{
    public const string GroupName = "Espmon Users";
    const string GroupComment = "People who can change Espmon's screens, devices and settings. Everyone else can only view.";
    public const string AccessFileName = "access.json";
    public const string InstallKey = @"SOFTWARE\Espmon";
    public const string TemplateSubkey = "UninstallEntry";
    public const string EntryKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\Espmon";

    public static readonly SecurityIdentifier AuthenticatedUsers = new(WellKnownSidType.AuthenticatedUserSid, null);

    // ---- what's installed --------------------------------------------------------

    /// <summary>The mode recorded by the installer, or None if there's no record.</summary>
    public static AccessMode ReadMode()
    {
        using var key = Registry.LocalMachine.OpenSubKey(InstallKey);
        return (key?.GetValue("AccessMode") as string) switch
        {
            "Everyone" => AccessMode.Everyone,
            "PerUser" => AccessMode.PerUser,
            _ => AccessMode.None,
        };
    }

    public static string? ReadInstalledVersion()
    {
        using var key = Registry.LocalMachine.OpenSubKey(InstallKey);
        return key?.GetValue("Version") as string;
    }

    public static string? ReadInstallLocation()
    {
        using var key = Registry.LocalMachine.OpenSubKey(InstallKey);
        return key?.GetValue("InstallLocation") as string;
    }

    /// <summary>The editors' group named in installDir\data\access.json, if it still exists.</summary>
    public static SecurityIdentifier? ReadGroupSid(string dataDir)
    {
        try
        {
            string path = Path.Combine(dataDir, AccessFileName);
            if (!File.Exists(path)) return null;
            using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllBytes(path));
            var sid = new SecurityIdentifier(doc.RootElement.GetProperty("editorsGroupSid").GetString() ?? "");
            return TryGroupName(sid) != null ? sid : null;
        }
        catch { return null; }
    }

    /// <summary>
    /// True if <paramref name="user"/> may edit the copy whose data folder is <paramref name="dataDir"/>:
    /// a direct member of its group, or anyone in everyone mode. False if it can't be told.
    /// </summary>
    public static bool IsEditor(string dataDir, SecurityIdentifier user)
    {
        try
        {
            var group = ReadGroupSid(dataDir);
            if (group == null) return false;
            var members = GetMembers(group);
            return members.Contains(AuthenticatedUsers) || members.Contains(user);
        }
        catch { return false; }
    }

    // ---- the group (administrators only) ----------------------------------------

    /// <summary>
    /// Finds or creates the editors' group and records it in dataDir\access.json. Reuses the
    /// group access.json already names, else one called <see cref="GroupName"/>.
    /// </summary>
    public static SecurityIdentifier EnsureGroup(string dataDir)
    {
        var sid = ReadGroupSid(dataDir) ?? TryLookupGroup(GroupName);
        if (sid == null)
        {
            var info = new LOCALGROUP_INFO_1();
            fixed (char* name = GroupName)
            fixed (char* comment = GroupComment)
            {
                info.lgrpi1_name = name;
                info.lgrpi1_comment = comment;
                uint r = NetLocalGroupAdd(null, 1, &info, out _);
                if (r != 0 && r != NERR_GroupExists && r != ERROR_ALIAS_EXISTS)
                    throw new InvalidOperationException("Could not create the \"" + GroupName + "\" group (error " + r + ").");
            }
            sid = TryLookupGroup(GroupName)
                ?? throw new InvalidOperationException("The \"" + GroupName + "\" group was created but can't be found.");
        }
        Directory.CreateDirectory(dataDir);
        File.WriteAllText(Path.Combine(dataDir, AccessFileName),
            "{\n  \"editorsGroupSid\": \"" + sid.Value + "\"\n}\n");
        return sid;
    }

    public static HashSet<SecurityIdentifier> GetMembers(SecurityIdentifier group)
    {
        string name = TryGroupName(group) ?? throw new InvalidOperationException("The editors' group no longer exists.");
        var members = new HashSet<SecurityIdentifier>();
        nuint resume = 0;
        uint r;
        do
        {
            r = NetLocalGroupGetMembers(null, name, 0, out nint buffer, uint.MaxValue, out uint read, out _, ref resume);
            if (r != 0 && r != ERROR_MORE_DATA)
                throw new InvalidOperationException("Could not list the members of \"" + name + "\" (error " + r + ").");
            try
            {
                var entries = (nint*)buffer;
                for (int i = 0; i < read; i++) members.Add(new SecurityIdentifier(entries[i]));
            }
            finally { if (buffer != 0) NetApiBufferFree(buffer); }
        } while (r == ERROR_MORE_DATA);
        return members;
    }

    public static void AddMember(SecurityIdentifier group, SecurityIdentifier member)
    {
        uint r = ChangeMember(group, member, add: true);
        if (r != 0 && r != ERROR_MEMBER_IN_ALIAS)
            throw new InvalidOperationException("Could not add to the \"" + GroupName + "\" group (error " + r + ").");
    }

    public static void RemoveMember(SecurityIdentifier group, SecurityIdentifier member)
    {
        uint r = ChangeMember(group, member, add: false);
        if (r != 0 && r != ERROR_MEMBER_NOT_IN_ALIAS)
            throw new InvalidOperationException("Could not remove from the \"" + GroupName + "\" group (error " + r + ").");
    }

    public static void DeleteGroup(SecurityIdentifier group)
    {
        string? name = TryGroupName(group);
        if (name != null) NetLocalGroupDel(null, name); // best effort
    }

    static uint ChangeMember(SecurityIdentifier group, SecurityIdentifier member, bool add)
    {
        string name = TryGroupName(group) ?? throw new InvalidOperationException("The editors' group no longer exists.");
        var bytes = new byte[member.BinaryLength];
        member.GetBinaryForm(bytes, 0);
        fixed (byte* p = bytes)
        {
            nint info = (nint)p; // one LOCALGROUP_MEMBERS_INFO_0: a PSID
            return add ? NetLocalGroupAddMembers(null, name, 0, &info, 1) : NetLocalGroupDelMembers(null, name, 0, &info, 1);
        }
    }

    static SecurityIdentifier? TryLookupGroup(string name)
    {
        try { return (SecurityIdentifier)new NTAccount(Environment.MachineName, name).Translate(typeof(SecurityIdentifier)); }
        catch { return null; }
    }

    static string? TryGroupName(SecurityIdentifier sid)
    {
        try
        {
            string account = ((NTAccount)sid.Translate(typeof(NTAccount))).Value; // "PC\Espmon Users"
            int slash = account.IndexOf('\\');
            return slash < 0 ? account : account[(slash + 1)..];
        }
        catch { return null; }
    }

    // ---- install folder ----------------------------------------------------------

    /// <summary>
    /// The service runs as SYSTEM from the install folder, so only administrators and SYSTEM
    /// may change anything in it, wherever it is; everyone else may read and run. Without
    /// this, installing under a user's profile would let that user replace the service.
    /// </summary>
    public static void ProtectInstallFolder(string root)
    {
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        const InheritanceFlags inherit = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
        foreach (var sid in new[] { new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null) })
            security.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
        foreach (var sid in new[] { new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null), new SecurityIdentifier("S-1-15-2-1") /* ALL APPLICATION PACKAGES */ })
            security.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.ReadAndExecute, inherit, PropagationFlags.None, AccessControlType.Allow));
        security.SetOwner(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null));
        new DirectoryInfo(root).SetAccessControl(security);
    }

    // ---- registry (administrators only, except the current user's own entry) -------

    /// <summary>Records the install and the Programs list values the per-user entries copy.</summary>
    public static void WriteInstallRecord(string installDir, string version, AccessMode mode)
    {
        using var key = Registry.LocalMachine.CreateSubKey(InstallKey);
        key.SetValue("AccessMode", mode == AccessMode.PerUser ? "PerUser" : "Everyone");
        key.SetValue("Version", version);
        key.SetValue("InstallLocation", installDir);
        using var entry = key.CreateSubKey(TemplateSubkey);
        WriteEntryValues(entry, installDir, version);

        if (mode == AccessMode.PerUser)
        {
            Registry.LocalMachine.DeleteSubKeyTree(EntryKey, throwOnMissingSubKey: false);
        }
        else
        {
            using var machine = Registry.LocalMachine.CreateSubKey(EntryKey);
            WriteEntryValues(machine, installDir, version);
            // Per-user entries belong to per-user mode; clear the ones that can be reached.
            DeleteUserEntriesInLoadedHives();
        }
    }

    static void WriteEntryValues(RegistryKey entry, string installDir, string version)
    {
        entry.SetValue("DisplayName", "Espmon");
        entry.SetValue("DisplayVersion", version);
        entry.SetValue("Publisher", "honey the codewitch");
        entry.SetValue("DisplayIcon", Path.Combine(installDir, "Espmon.exe"));
        entry.SetValue("InstallLocation", installDir);
        entry.SetValue("UninstallString", "\"" + Path.Combine(installDir, "Uninstall.exe") + "\"");
        entry.SetValue("URLInfoAbout", "https://github.com/codewitch-honey-crisis/Espmon");
        entry.SetValue("NoModify", 1, RegistryValueKind.DWord);
        entry.SetValue("NoRepair", 1, RegistryValueKind.DWord);
        entry.SetValue("EstimatedSize", (int)Math.Min(int.MaxValue, FolderSizeKb(installDir)), RegistryValueKind.DWord);
    }

    static long FolderSizeKb(string dir)
    {
        try
        {
            long bytes = 0;
            foreach (var f in new DirectoryInfo(dir).EnumerateFiles("*", SearchOption.AllDirectories)) bytes += f.Length;
            return bytes / 1024;
        }
        catch { return 0; }
    }

    /// <summary>Gives <paramref name="hiveRoot"/>'s user their own Programs list entry, from the install record.</summary>
    public static void WriteUserEntry(RegistryKey hiveRoot)
    {
        using var template = Registry.LocalMachine.OpenSubKey(InstallKey + "\\" + TemplateSubkey);
        if (template == null) return;
        using var entry = hiveRoot.CreateSubKey(EntryKey);
        foreach (string name in template.GetValueNames())
        {
            object? value = template.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
            if (value != null) entry.SetValue(name, value, template.GetValueKind(name));
        }
    }

    public static void DeleteUserEntry(RegistryKey hiveRoot)
    {
        try { hiveRoot.DeleteSubKeyTree(EntryKey, throwOnMissingSubKey: false); } catch { }
    }

    /// <summary>Signed-in users' hives are under HKEY_USERS; everyone else's entry is fixed by their app.</summary>
    public static void DeleteUserEntriesInLoadedHives()
    {
        foreach (string sid in Registry.Users.GetSubKeyNames())
        {
            if (!IsPersonSid(sid)) continue;
            try
            {
                using var hive = Registry.Users.OpenSubKey(sid, writable: true);
                if (hive != null) DeleteUserEntry(hive);
            }
            catch { /* best effort */ }
        }
    }

    /// <summary>A person's account hive (not "_Classes", not a service account).</summary>
    public static bool IsPersonSid(string name)
        => (name.StartsWith("S-1-5-21-", StringComparison.Ordinal) || name.StartsWith("S-1-12-1-", StringComparison.Ordinal))
           && !name.EndsWith("_Classes", StringComparison.OrdinalIgnoreCase);

    public static void DeleteInstallRecord()
    {
        try { Registry.LocalMachine.DeleteSubKeyTree(InstallKey, throwOnMissingSubKey: false); } catch { }
        try { Registry.LocalMachine.DeleteSubKeyTree(EntryKey, throwOnMissingSubKey: false); } catch { }
    }

    // ---- elevation ----------------------------------------------------------------

    public static bool IsElevated()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
    }

    public static SecurityIdentifier CurrentUser()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return identity.User ?? throw new InvalidOperationException("Could not determine the current user.");
    }

    /// <summary>
    /// Runs this exe again as administrator (a UAC prompt) with <paramref name="arguments"/> and
    /// waits for it. Returns its exit code, or null if the user said no.
    /// </summary>
    public static int? RunElevatedAndWait(string arguments)
    {
        var psi = new System.Diagnostics.ProcessStartInfo(Environment.ProcessPath!)
        {
            UseShellExecute = true,
            Verb = "runas",
            Arguments = arguments,
            WorkingDirectory = AppContext.BaseDirectory,
        };
        try
        {
            using var p = System.Diagnostics.Process.Start(psi);
            if (p == null) return null;
            p.WaitForExit();
            return p.ExitCode;
        }
        catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223) // ERROR_CANCELLED
        {
            return null;
        }
    }

    /// <summary>Quotes one command-line argument the way CommandLineToArgvW reads it back.</summary>
    public static string Quote(string arg)
    {
        if (arg.Length > 0 && arg.IndexOfAny(new[] { ' ', '\t', '"' }) < 0) return arg;
        var sb = new System.Text.StringBuilder("\"");
        int backslashes = 0;
        foreach (char c in arg)
        {
            if (c == '\\') { backslashes++; continue; }
            if (c == '"') sb.Append('\\', backslashes * 2 + 1);
            else sb.Append('\\', backslashes);
            backslashes = 0;
            sb.Append(c);
        }
        sb.Append('\\', backslashes * 2);
        return sb.Append('"').ToString();
    }

    // ---- P/Invoke -------------------------------------------------------------------

    const uint ERROR_MORE_DATA = 234, ERROR_MEMBER_IN_ALIAS = 1378, ERROR_MEMBER_NOT_IN_ALIAS = 1377,
               ERROR_ALIAS_EXISTS = 1379, NERR_GroupExists = 2223;

    [StructLayout(LayoutKind.Sequential)]
    struct LOCALGROUP_INFO_1
    {
        public char* lgrpi1_name;
        public char* lgrpi1_comment;
    }

    [LibraryImport("netapi32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint NetLocalGroupAdd(string? serverName, uint level, LOCALGROUP_INFO_1* buffer, out uint parmErr);

    [LibraryImport("netapi32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint NetLocalGroupDel(string? serverName, string groupName);

    [LibraryImport("netapi32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint NetLocalGroupGetMembers(string? serverName, string localGroupName, uint level,
        out nint buffer, uint preferredMaxLength, out uint entriesRead, out uint totalEntries, ref nuint resumeHandle);

    [LibraryImport("netapi32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint NetLocalGroupAddMembers(string? serverName, string groupName, uint level, nint* buffer, uint totalEntries);

    [LibraryImport("netapi32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint NetLocalGroupDelMembers(string? serverName, string groupName, uint level, nint* buffer, uint totalEntries);

    [LibraryImport("netapi32.dll")]
    private static partial uint NetApiBufferFree(nint buffer);
}
