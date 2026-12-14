using System.IO;
using System.Security.AccessControl;
using System.Security.Principal;

namespace Talvora.Installer;

internal static partial class InstallerEngine
{
    internal static DirectorySecurity BuildProtectedRootAcl()
    {
        var sec = new DirectorySecurity();
        sec.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        var inherit = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
        sec.AddAccessRule(new FileSystemAccessRule(
            new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            FileSystemRights.FullControl, inherit, PropagationFlags.None,
            AccessControlType.Allow));
        sec.AddAccessRule(new FileSystemAccessRule(
            new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
            FileSystemRights.FullControl, inherit, PropagationFlags.None,
            AccessControlType.Allow));
        return sec;
    }

    internal static void ApplyProtectedProgramDataAcl(string root)
    {
        Directory.CreateDirectory(root);
        new DirectoryInfo(root).SetAccessControl(BuildProtectedRootAcl());
    }
}
