// Copyright (C) Ivirius(TM) Community 2020 - 2026. All Rights Reserved.
// Licensed under the MIT License.

namespace Rebound.Core.Storage;

#pragma warning disable CA1711 // Identifiers should not have incorrect suffix
public static class FileEx
#pragma warning restore CA1711 // Identifiers should not have incorrect suffix
{
    /// <summary>
    /// Copies a file to a destination, creating the destination folder if it does not exist.
    /// </summary>
    /// <param name="source">Path to the original file</param>
    /// <param name="destination">Target path for the file to be copied to</param>
    public static void Copy(string source, string destination, bool overwrite = false)
    {
        var destinationFolderPath = Path.GetDirectoryName(destination);
        if (!string.IsNullOrEmpty(destinationFolderPath))
        {
            DirectoryEx.Create(destinationFolderPath);
        }
        File.Copy(source, destination, overwrite);
    }
}