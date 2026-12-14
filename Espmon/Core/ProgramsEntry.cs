using Microsoft.Win32;

using System;
using System.Runtime.Versioning;

namespace Espmon;

/// <summary>
/// Keeps this Windows account's own Espmon entry in Settings > Apps (Programs and Features)
/// in step with whether it can edit.
/// <para>
/// When Espmon is installed for everyone, the installer writes one entry for the whole PC
/// (HKLM) and per-user entries aren't used. When it's installed per user, each person who
/// can edit gets an entry of their own (HKCU) that offers to remove their access. The
/// installer can only write the entries of people who are signed in, so the application
/// fixes up its own user's entry whenever it connects or its access changes: after an
/// upgrade, a switch between the two modes, or someone being added or removed by hand.
/// </para>
/// <para>
/// The installer records the mode and the entry's values under HKLM\SOFTWARE\Espmon
/// (AccessMode = "PerUser" or "Everyone", and the UninstallEntry subkey); this copies them.
/// Nothing happens without that key (a development build, or an older installer).
/// </para>
/// </summary>
[SupportedOSPlatform("windows")]
static class ProgramsEntry
{
    const string InstallKey = @"SOFTWARE\Espmon";
    const string TemplateSubkey = "UninstallEntry";
    const string UserEntryKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\Espmon";

    /// <summary>Creates, updates or removes this user's entry. Never throws.</summary>
    public static void Sync(bool isEditor)
    {
        try
        {
            using var install = Registry.LocalMachine.OpenSubKey(InstallKey);
            if (install == null) return;
            var perUser = string.Equals(install.GetValue("AccessMode") as string, "PerUser", StringComparison.OrdinalIgnoreCase);
            using var template = install.OpenSubKey(TemplateSubkey);
            if (perUser && isEditor && template != null)
            {
                using var entry = Registry.CurrentUser.CreateSubKey(UserEntryKey);
                foreach (var name in template.GetValueNames())
                {
                    var value = template.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
                    if (value != null) entry.SetValue(name, value, template.GetValueKind(name));
                }
            }
            else
            {
                Registry.CurrentUser.DeleteSubKeyTree(UserEntryKey, throwOnMissingSubKey: false);
            }
        }
        catch (Exception)
        {
            // Cosmetic: the Apps list is a convenience, Uninstall.exe in the install folder always works.
        }
    }
}
