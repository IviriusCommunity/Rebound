// Copyright (C) Ivirius(TM) Community 2020 - 2026. All Rights Reserved.
// Licensed under the MIT License.

using System.Security.AccessControl;
using System.Security.Principal;

namespace Rebound.Core.Storage;

#pragma warning disable CA1711 // Identifiers should not have incorrect suffix
public static class DirectoryEx
#pragma warning restore CA1711 // Identifiers should not have incorrect suffix
{
    private static readonly char[] separator = ['\\', '/'];

    /// <summary>
    /// Copies all files and subdirectories from the specified source directory to the specified destination directory.
    /// Existing files in the destination are overwritten.
    /// </summary>
    /// <remarks>All files and subdirectories within the source directory are recursively copied to the
    /// destination directory. File attributes and timestamps are not preserved. If a file with the same name exists in
    /// the destination, it will be overwritten.</remarks>
    /// <param name="sourceDir">The path of the directory to copy from. Must refer to an existing directory.</param>
    /// <param name="destDir">The path of the directory to copy to. If the directory does not exist, it will be created.</param>
    /// <exception cref="ArgumentNullException">Thrown if <paramref name="sourceDir"/> or <paramref name="destDir"/> is null, empty, or consists only of
    /// white-space characters.</exception>
    /// <exception cref="DirectoryNotFoundException">Thrown if <paramref name="sourceDir"/> does not refer to an existing directory.</exception>
    public static void Copy(string sourceDir, string destDir)
    {
        if (string.IsNullOrWhiteSpace(sourceDir))
            throw new ArgumentNullException(nameof(sourceDir));

        if (string.IsNullOrWhiteSpace(destDir))
            throw new ArgumentNullException(nameof(destDir));

        if (!Directory.Exists(sourceDir))
            throw new DirectoryNotFoundException($"Source directory not found: {sourceDir}");

        // Ensure root destination exists
        Create(destDir);

        // Copy all files in current directory
        foreach (var file in Directory.GetFiles(sourceDir))
        {
            var fileName = Path.GetFileName(file);
            var destPath = Path.Combine(destDir, fileName);
            FileEx.Copy(file, destPath);
        }

        // Recurse into subdirectories
        foreach (var subdir in Directory.GetDirectories(sourceDir))
        {
            var subdirName = Path.GetFileName(subdir);
            var destSubdir = Path.Combine(destDir, subdirName);
            Copy(subdir, destSubdir);
        }
    }

    /// <summary>
    /// Creates all directories and subdirectories in the specified path if they do not already exist.
    /// </summary>
    /// <param name="path">The path of the directory to be created</param>
    public static void Create(string path)
    {
        var parts = path?.Split(separator, StringSplitOptions.RemoveEmptyEntries).ToList()!;

        for (int i = 0; i < parts.Count; i++)
        {
            string currentPath = Path.Combine([.. parts.Take(i + 1)]);
            if (!Directory.Exists(currentPath))
            {
                Directory.CreateDirectory(currentPath);
                File.SetAttributes(currentPath, FileAttributes.Directory);
            }
        }
    }

    /// <summary>
    /// Creates a directory at the specified path and sets access permissions to allow only the local Administrators
    /// group and the Local System account full control.
    /// </summary>
    /// <remarks>Existing permissions are replaced and inheritance is disabled.</remarks>
    /// <param name="path">The path of the directory to create and protect.</param>
    public static void EnsureProtectedDirectory(string path)
    {
        Directory.CreateDirectory(path);

        SecurityIdentifier users = new(
            WellKnownSidType.AuthenticatedUserSid, null);

        SecurityIdentifier administrators = new(
            WellKnownSidType.BuiltinAdministratorsSid, null);

        SecurityIdentifier system = new(
            WellKnownSidType.LocalSystemSid, null);

        const InheritanceFlags inheritance =
            InheritanceFlags.ContainerInherit |
            InheritanceFlags.ObjectInherit;

        var security = new DirectorySecurity();

        security.SetAccessRuleProtection(
            isProtected: true,
            preserveInheritance: false);

        security.SetOwner(administrators);

        security.AddAccessRule(new FileSystemAccessRule(
            users,
            FileSystemRights.ReadAndExecute,
            inheritance,
            PropagationFlags.None,
            AccessControlType.Allow));

        security.AddAccessRule(new FileSystemAccessRule(
            administrators,
            FileSystemRights.FullControl,
            inheritance,
            PropagationFlags.None,
            AccessControlType.Allow));

        security.AddAccessRule(new FileSystemAccessRule(
            system,
            FileSystemRights.FullControl,
            inheritance,
            PropagationFlags.None,
            AccessControlType.Allow));

        new DirectoryInfo(path).SetAccessControl(security);
    }
}