namespace LanMirror.Core.Vfs;

/// <summary>Changes to the shared folders on disk, used by the servers that can write (HTTP upload, WebDAV, SFTP).</summary>
internal static class DiskOps
{
    public static bool Exists(string path) => File.Exists(path) || Directory.Exists(path);

    /// <summary>The temporary file of an upload is hidden on Windows; the finished one must not be.</summary>
    public static void Unhide(string path)
    {
        if (!OperatingSystem.IsWindows()) return;
        try { File.SetAttributes(path, File.GetAttributes(path) & ~FileAttributes.Hidden); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    public static long? FreeSpace(string folder)
    {
        try { return new DriveInfo(folder).AvailableFreeSpace; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { return null; }
    }

    public static bool IsDiskFull(string folder, IOException ex)
    {
        const int ErrorHandleDiskFull = unchecked((int)0x80070027), ErrorDiskFull = unchecked((int)0x80070070);
        const int ENOSPC = 28;
        return ex.HResult is ErrorHandleDiskFull or ErrorDiskFull or ENOSPC || FreeSpace(folder) < 1024 * 1024;
    }

    public static void Delete(string path, bool isDirectory)
    {
        if (!isDirectory)
        {
            File.Delete(path);
            return;
        }
        // A symbolic link or junction is removed itself; what it points to is left alone.
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) Directory.Delete(path, recursive: false);
        else Directory.Delete(path, recursive: true);
    }

    public static void Move(string source, string target, bool isDirectory)
    {
        if (!isDirectory)
        {
            File.Move(source, target, overwrite: false); // copies when the target is on another disk
            return;
        }
        try
        {
            Directory.Move(source, target);
        }
        catch (IOException) when (!Exists(target) && Exists(source))
        {
            // Another disk: copy, then remove the original.
            CopyDirectory(source, target, 64);
            Directory.Delete(source, recursive: true);
        }
    }

    public static void CopyDirectory(string source, string target, int depth)
    {
        Directory.CreateDirectory(target);
        if (depth <= 0) return;
        foreach (var entry in new DirectoryInfo(source).EnumerateFileSystemInfos())
        {
            string to = Path.Combine(target, entry.Name);
            if ((entry.Attributes & FileAttributes.Directory) == 0)
            {
                File.Copy(entry.FullName, to, overwrite: false);
            }
            else if ((entry.Attributes & FileAttributes.ReparsePoint) == 0)
            {
                // Links to folders are not followed: they could lead out of the share or into a loop.
                CopyDirectory(entry.FullName, to, depth - 1);
            }
        }
    }

    /// <summary>True when both paths name the same entry (on Windows and macOS letter case does not matter).</summary>
    public static bool SamePath(string a, string b)
    {
        var cmp = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return string.Equals(Path.GetFullPath(a).TrimEnd(Path.DirectorySeparatorChar), Path.GetFullPath(b).TrimEnd(Path.DirectorySeparatorChar), cmp);
    }
}
