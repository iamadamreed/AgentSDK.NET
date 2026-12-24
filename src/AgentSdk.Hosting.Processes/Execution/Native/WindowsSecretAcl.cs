using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;

namespace AgentSdk.Hosting.Processes.Execution.Native;

/// <summary>
/// Cross-platform reparse-point guard and Windows owner-only NTFS ACL helpers for secret storage.
/// </summary>
internal static class WindowsSecretAcl
{
    /// <summary>
    /// Refuses symlink or NTFS reparse-point paths across all platforms.
    /// </summary>
    internal static void EnsureNotReparsePoint(string path)
    {
        try
        {
            FileAttributes attributes = File.GetAttributes(path);
            if ((attributes & FileAttributes.ReparsePoint) != FileAttributes.None)
            {
                throw new UnauthorizedAccessException($"Refusing to use symlink or reparse point '{path}' for secret storage.");
            }
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            // Path does not exist yet.
        }
    }

    /// <summary>
    /// Applies a protected owner-only DACL granting <see cref="FileSystemRights.FullControl"/> with inheritance to a directory.
    /// </summary>
    [SupportedOSPlatform("windows")]
    internal static void ApplyDirectoryAcl(string directoryPath)
    {
        using WindowsIdentity identity = WindowsIdentity.GetCurrent();
        SecurityIdentifier ownerSid = identity.User
            ?? throw new UnauthorizedAccessException("Unable to determine the current Windows user SID for secret directory ACL.");

        DirectorySecurity security = new();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.SetOwner(ownerSid);
        security.AddAccessRule(new FileSystemAccessRule(
            ownerSid,
            FileSystemRights.FullControl,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
            PropagationFlags.None,
            AccessControlType.Allow));

        new DirectoryInfo(directoryPath).SetAccessControl(security);
    }

    /// <summary>
    /// Applies a protected owner-only DACL granting read, write, and delete rights to a secret file.
    /// </summary>
    [SupportedOSPlatform("windows")]
    internal static void ApplyFileAcl(string filePath)
    {
        using WindowsIdentity identity = WindowsIdentity.GetCurrent();
        SecurityIdentifier ownerSid = identity.User
            ?? throw new UnauthorizedAccessException("Unable to determine the current Windows user SID for secret file ACL.");

        FileSecurity security = new();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.SetOwner(ownerSid);
        security.AddAccessRule(new FileSystemAccessRule(
            ownerSid,
            FileSystemRights.Read | FileSystemRights.Write | FileSystemRights.Delete,
            AccessControlType.Allow));

        new FileInfo(filePath).SetAccessControl(security);
    }
}
