using System.Security.AccessControl;
using System.Security.Principal;
using Shouldly;
using Twig.Server;

namespace Twig.Cli.Tests.Commands;

public sealed class PrivateCommandDirectoryTests
{
    [Xunit.Fact]
    public void OpenedFileAclCannotBeSubstitutedByTheAclAtItsOldPath()
    {
        if (!OperatingSystem.IsWindows()) return;
        var root = Directory.CreateTempSubdirectory("twig-opened-acl-");
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            var user = identity.User.ShouldNotBeNull();
            var path = Path.Combine(root.FullName, "issuer.cer");
            File.WriteAllText(path, "old");
            var privateAcl = new FileSecurity();
            privateAcl.SetOwner(user);
            privateAcl.SetAccessRuleProtection(true, false);
            privateAcl.AddAccessRule(new(user, FileSystemRights.FullControl, AccessControlType.Allow));
            var sharedAcl = new FileSecurity();
            sharedAcl.SetSecurityDescriptorBinaryForm(privateAcl.GetSecurityDescriptorBinaryForm(),
                AccessControlSections.Owner | AccessControlSections.Access);
            sharedAcl.AddAccessRule(new(new SecurityIdentifier(WellKnownSidType.WorldSid, null),
                FileSystemRights.Read, AccessControlType.Allow));
            new FileInfo(path).SetAccessControl(sharedAcl);
            using var opened = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            File.Move(path, path + ".displaced");
            File.WriteAllText(path, "replacement");
            new FileInfo(path).SetAccessControl(privateAcl);
            PrivateCommandDirectory.RequireWindowsPrivateFile(path);

            Should.Throw<InvalidDataException>(() =>
            {
                if (OperatingSystem.IsWindows()) PrivateCommandDirectory.RequireWindowsPrivateFile(opened);
            });
        }
        finally { root.Delete(true); }
    }
}
