using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;
using System.Text.Json;

namespace Espmon.Service;

/// <summary>
/// Decides who may edit. Editors are the members of one local Windows group (normally
/// "Espmon Users"), named by SID in the data folder's access.json, which the installer
/// writes and only administrators can change:
/// <code>{ "editorsGroupSid": "S-1-5-21-...-1001" }</code>
/// If the group holds Authenticated Users, every signed-in user edits. Everyone else may
/// only view (see <see cref="RequestHandler"/>).
///
/// This is the one place that grants editing, so it stays small and fails closed: if
/// access.json can't be read, the group is gone or Windows can't list its members, nobody
/// is an editor (SYSTEM and elevated administrators are handled by the connection).
/// The one exception is no access.json at all: a development build or a service the
/// installer hasn't set up yet, where everyone edits, as before access levels existed.
/// </summary>
[SupportedOSPlatform("windows")]
sealed partial class AccessPolicy
{
    public const string FileName = "access.json";

    readonly string _path;

    public AccessPolicy(string dataPath) => _path = Path.Combine(dataPath, FileName);

    /// <summary>Reads access.json and the group's members once. Not on the controller thread: it calls into Windows.</summary>
    public AccessSnapshot Snapshot()
    {
        try
        {
            if (!File.Exists(_path)) return AccessSnapshot.Unrestricted;
            var group = ReadGroupSid();
            var members = GetMembers(GroupName(group));
            return new AccessSnapshot(members.Contains(AuthenticatedUsers), members);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[Espmon.Service] could not read who may edit; nobody can until this is fixed: {ex.Message}");
            return AccessSnapshot.Failed;
        }
    }

    /// <summary>
    /// Takes <paramref name="user"/> out of the editors' group. The caller passes the account
    /// the connection was identified as, never one a client named. Returns true if nobody is
    /// left in the group. Throws <see cref="ServiceException"/> if there's nothing to remove from.
    /// </summary>
    public bool RemoveMember(SecurityIdentifier user)
    {
        if (!File.Exists(_path))
            throw new ServiceException(ServiceResult.ResultInvalid, "Everyone on this PC can edit; there is no list to leave.");
        var name = GroupName(ReadGroupSid());
        var members = GetMembers(name);
        if (members.Contains(AuthenticatedUsers))
            throw new ServiceException(ServiceResult.ResultInvalid, "Everyone on this PC can edit; there is no list to leave.");
        if (members.Contains(user))
        {
            var sid = new byte[user.BinaryLength];
            user.GetBinaryForm(sid, 0);
            uint result;
            unsafe
            {
                fixed (byte* p = sid)
                {
                    // An array of one LOCALGROUP_MEMBERS_INFO_0, which is just a PSID.
                    nint info = (nint)p;
                    result = NetLocalGroupDelMembers(null, name, 0, &info, 1);
                }
            }
            if (result != 0 && result != ErrorMemberNotInAlias)
                throw new ServiceException(ServiceResult.ResultError, $"Windows could not remove you from {name} (error {result}).");
            members.Remove(user);
        }
        return members.Count == 0;
    }

    SecurityIdentifier ReadGroupSid()
    {
        using var doc = JsonDocument.Parse(File.ReadAllBytes(_path));
        var value = doc.RootElement.GetProperty("editorsGroupSid").GetString();
        if (string.IsNullOrWhiteSpace(value)) throw new InvalidDataException($"{FileName} doesn't name a group.");
        return new SecurityIdentifier(value);
    }

    // The group is kept by SID so renaming it doesn't matter; the NetLocalGroup calls want its current name.
    static string GroupName(SecurityIdentifier group)
    {
        var account = ((NTAccount)group.Translate(typeof(NTAccount))).Value; // "PC\Espmon Users"
        var slash = account.IndexOf('\\');
        return slash < 0 ? account : account[(slash + 1)..];
    }

    static unsafe HashSet<SecurityIdentifier> GetMembers(string group)
    {
        nuint resume = 0;
        var members = new HashSet<SecurityIdentifier>();
        uint result;
        do
        {
            result = NetLocalGroupGetMembers(null, group, 0, out var buffer, MaxPreferredLength, out var read, out _, ref resume);
            if (result != 0 && result != ErrorMoreData)
                throw new InvalidOperationException($"Windows could not list the members of {group} (error {result}).");
            try
            {
                // An array of LOCALGROUP_MEMBERS_INFO_0: one PSID each.
                var entries = (nint*)buffer;
                for (var i = 0; i < read; i++) members.Add(new SecurityIdentifier(entries[i]));
            }
            finally
            {
                if (buffer != 0) NetApiBufferFree(buffer);
            }
        } while (result == ErrorMoreData);
        return members;
    }

    static readonly SecurityIdentifier AuthenticatedUsers = new(WellKnownSidType.AuthenticatedUserSid, null);

    const uint MaxPreferredLength = uint.MaxValue;
    const uint ErrorMoreData = 234;
    const uint ErrorMemberNotInAlias = 1377;

    [LibraryImport("netapi32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint NetLocalGroupGetMembers(string? serverName, string localGroupName, uint level,
        out nint buffer, uint preferredMaxLength, out uint entriesRead, out uint totalEntries, ref nuint resumeHandle);

    [LibraryImport("netapi32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static unsafe partial uint NetLocalGroupDelMembers(string? serverName, string groupName, uint level,
        nint* buffer, uint totalEntries);

    [LibraryImport("netapi32.dll")]
    private static partial uint NetApiBufferFree(nint buffer);
}

/// <summary>Who could edit when <see cref="AccessPolicy.Snapshot"/> looked.</summary>
[SupportedOSPlatform("windows")]
readonly struct AccessSnapshot
{
    readonly bool _unrestricted;
    readonly bool _everyone;
    readonly HashSet<SecurityIdentifier>? _members;

    public AccessSnapshot(bool everyone, HashSet<SecurityIdentifier> members)
    {
        _everyone = everyone;
        _members = members;
    }

    AccessSnapshot(bool unrestricted) => _unrestricted = unrestricted;

    /// <summary>No access.json: everyone edits.</summary>
    public static AccessSnapshot Unrestricted => new(unrestricted: true);

    /// <summary>Something went wrong: nobody edits.</summary>
    public static AccessSnapshot Failed => default;

    /// <summary>
    /// True if <paramref name="user"/> may edit: a direct member of the group, or anyone at
    /// all when the group holds Authenticated Users. Groups inside the group are not followed.
    /// </summary>
    public bool IsEditor(SecurityIdentifier? user)
    {
        if (_unrestricted) return true;
        if (user is null || _members is null) return false;
        return _everyone || _members.Contains(user);
    }
}
