using LanMirror.Core.Models;

namespace LanMirror.Core.Vfs;

/// <summary>An entry resolved from a virtual path.</summary>
public sealed class VfsItem
{
    public required string Name { get; init; }

    /// <summary>Normalized virtual path, always starts with "/" and has no trailing slash (except the root).</summary>
    public required string VirtualPath { get; init; }

    public required bool IsDirectory { get; init; }

    /// <summary>Real path on disk, or null for purely virtual folders.</summary>
    public string? PhysicalPath { get; init; }

    public long Length { get; init; }

    public DateTime LastWriteTimeUtc { get; init; }

    internal VfsNode? Node { get; init; }

    public bool IsRoot => VirtualPath == "/";

    public bool IsVirtual => PhysicalPath is null;
}

/// <summary>Immutable snapshot node of the published tree.</summary>
internal sealed class VfsNode
{
    public required string Name { get; init; }
    public required ShareNodeKind Kind { get; init; }
    public string? SourcePath { get; init; }
    public DateTime CreatedUtc { get; init; }
    public Dictionary<string, VfsNode> Children { get; } = new(StringComparer.OrdinalIgnoreCase);
}

/// <summary>
/// Thread-safe virtual file system that merges virtual folders, mapped files and real folders.
/// The tree is replaced atomically via <see cref="Update"/>; readers always see a consistent snapshot.
/// </summary>
public sealed class VirtualFileSystem
{
    private VfsNode _root = NewRoot();

    public bool ShowHidden { get; set; }

    private static VfsNode NewRoot() => new() { Name = "", Kind = ShareNodeKind.VirtualFolder, CreatedUtc = DateTime.UtcNow };

    public void Update(IEnumerable<ShareNode> rootNodes)
    {
        var root = NewRoot();
        AddChildren(root, rootNodes);
        Volatile.Write(ref _root, root);
    }

    private static void AddChildren(VfsNode parent, IEnumerable<ShareNode> nodes)
    {
        foreach (var n in nodes)
        {
            if (!n.Enabled || !NameRules.IsValid(n.Name)) continue;
            if (n.Kind != ShareNodeKind.VirtualFolder && string.IsNullOrWhiteSpace(n.SourcePath)) continue;
            if (parent.Children.ContainsKey(n.Name)) continue; // first one wins

            var node = new VfsNode
            {
                Name = n.Name,
                Kind = n.Kind,
                SourcePath = n.SourcePath,
                CreatedUtc = DateTime.UtcNow,
            };
            parent.Children[n.Name] = node;
            if (n.Kind != ShareNodeKind.File) AddChildren(node, n.Children);
        }
    }

    // ------------------------------------------------------------------------

    /// <summary>Splits and normalizes a virtual path. Returns null if the path is malformed.</summary>
    public static List<string>? SplitPath(string? path)
    {
        var result = new List<string>();
        if (string.IsNullOrEmpty(path)) return result;

        foreach (var raw in path.Replace('\\', '/').Split('/'))
        {
            if (raw.Length == 0 || raw == ".") continue;
            if (raw == "..")
            {
                if (result.Count > 0) result.RemoveAt(result.Count - 1);
                continue;
            }
            if (raw.IndexOf('\0') >= 0 || raw.IndexOf(':') >= 0) return null;
            result.Add(raw);
        }
        return result;
    }

    public static string JoinPath(IEnumerable<string> segments)
    {
        var s = string.Join('/', segments);
        return "/" + s;
    }

    public static string Combine(string dir, string name) => dir.EndsWith('/') ? dir + name : dir + "/" + name;

    public VfsItem Root => new() { Name = "", VirtualPath = "/", IsDirectory = true, Node = Volatile.Read(ref _root) };

    /// <summary>Resolves a virtual path (already URL-decoded). Returns null if it does not exist or is not allowed.</summary>
    public VfsItem? Resolve(string? path)
    {
        var segments = SplitPath(path);
        if (segments is null) return null;

        VfsNode? node = Volatile.Read(ref _root);
        string? physical = null;
        string name = "";

        foreach (var seg in segments)
        {
            name = seg;
            if (node is not null && node.Kind != ShareNodeKind.File && node.Children.TryGetValue(seg, out var child))
            {
                node = child;
                physical = child.Kind == ShareNodeKind.VirtualFolder ? null : child.SourcePath;
                continue;
            }

            // Not a virtual child: descend into the physical folder, if any.
            bool parentIsPhysicalDir = physical is not null && (node is null || node.Kind == ShareNodeKind.PhysicalFolder);
            if (!parentIsPhysicalDir) return null;

            if (!IsSafeSegment(seg)) return null;
            string candidate = Path.Combine(physical!, seg);
            if (!IsInside(physical!, candidate)) return null;
            if (!File.Exists(candidate) && !Directory.Exists(candidate)) return null;
            if (!ShowHidden && IsHidden(candidate)) return null;

            node = null;
            physical = candidate;
        }

        return BuildItem(name, JoinPath(segments), node, physical);
    }

    private VfsItem? BuildItem(string name, string virtualPath, VfsNode? node, string? physical)
    {
        if (node is not null && node.Kind == ShareNodeKind.VirtualFolder)
        {
            return new VfsItem
            {
                Name = name,
                VirtualPath = virtualPath,
                IsDirectory = true,
                Node = node,
                LastWriteTimeUtc = node.CreatedUtc,
            };
        }

        if (physical is null) return null;

        try
        {
            if (Directory.Exists(physical))
            {
                if (node is { Kind: ShareNodeKind.File }) return null;
                var di = new DirectoryInfo(physical);
                return new VfsItem
                {
                    Name = name,
                    VirtualPath = virtualPath,
                    IsDirectory = true,
                    PhysicalPath = physical,
                    Node = node,
                    LastWriteTimeUtc = di.LastWriteTimeUtc,
                };
            }

            if (File.Exists(physical))
            {
                if (node is { Kind: ShareNodeKind.PhysicalFolder }) return null;
                var fi = new FileInfo(physical);
                return new VfsItem
                {
                    Name = name,
                    VirtualPath = virtualPath,
                    IsDirectory = false,
                    PhysicalPath = physical,
                    Node = node,
                    Length = fi.Length,
                    LastWriteTimeUtc = fi.LastWriteTimeUtc,
                };
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }

        return null;
    }

    /// <summary>Lists a directory: virtual children first, then the real contents (virtual entries win on name clash).</summary>
    public List<VfsItem> List(VfsItem dir)
    {
        var result = new List<VfsItem>();
        if (!dir.IsDirectory) return result;

        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (dir.Node is not null)
        {
            foreach (var child in dir.Node.Children.Values)
            {
                var item = BuildItem(child.Name, Combine(dir.VirtualPath, child.Name), child,
                    child.Kind == ShareNodeKind.VirtualFolder ? null : child.SourcePath);
                if (item is null) continue;
                result.Add(item);
                names.Add(child.Name);
            }
        }

        if (dir.PhysicalPath is not null)
        {
            IEnumerable<FileSystemInfo> entries;
            try
            {
                entries = new DirectoryInfo(dir.PhysicalPath).EnumerateFileSystemInfos("*", new EnumerationOptions
                {
                    IgnoreInaccessible = true,
                    AttributesToSkip = ShowHidden ? 0 : FileAttributes.Hidden | FileAttributes.System,
                    RecurseSubdirectories = false,
                    ReturnSpecialDirectories = false,
                });
                foreach (var e in entries)
                {
                    if (names.Contains(e.Name)) continue;
                    try
                    {
                        bool isDir = (e.Attributes & FileAttributes.Directory) != 0;
                        result.Add(new VfsItem
                        {
                            Name = e.Name,
                            VirtualPath = Combine(dir.VirtualPath, e.Name),
                            IsDirectory = isDir,
                            PhysicalPath = e.FullName,
                            Length = isDir ? 0 : ((FileInfo)e).Length,
                            LastWriteTimeUtc = e.LastWriteTimeUtc,
                        });
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        // Broken link, file removed while listing, etc.
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }

        return result;
    }

    /// <summary>Recursively walks a directory, yielding (relative path, item). Used for ZIP downloads.</summary>
    public IEnumerable<(string RelativePath, VfsItem Item)> Walk(VfsItem dir, int maxDepth = 64)
    {
        var stack = new Stack<(string Prefix, VfsItem Dir, int Depth)>();
        stack.Push(("", dir, 0));

        // maxDepth protects against junction/symlink loops.
        while (stack.Count > 0)
        {
            var (prefix, current, depth) = stack.Pop();
            foreach (var child in List(current).OrderBy(c => c.Name, StringComparer.OrdinalIgnoreCase))
            {
                string rel = prefix.Length == 0 ? child.Name : prefix + "/" + child.Name;
                yield return (rel, child);
                if (child.IsDirectory && depth < maxDepth) stack.Push((rel, child, depth + 1));
            }
        }
    }

    public int CountTopLevel() => Volatile.Read(ref _root).Children.Count;

    // ------------------------------------------------------------------------

    private static bool IsSafeSegment(string seg)
    {
        if (seg.Length == 0 || seg == "." || seg == "..") return false;
        foreach (char c in seg)
        {
            if (c is '/' or '\\' or ':' or '\0' or '*' or '?' or '"' or '<' or '>' or '|' || char.IsControl(c)) return false;
        }
        // Windows silently strips trailing dots/spaces ("secret.txt." == "secret.txt"); refuse such names.
        if (OperatingSystem.IsWindows() && (seg.EndsWith('.') || seg.EndsWith(' '))) return false;
        return true;
    }

    private static bool IsInside(string parent, string candidate)
    {
        try
        {
            string p = Path.GetFullPath(parent);
            string c = Path.GetFullPath(candidate);
            if (!p.EndsWith(Path.DirectorySeparatorChar)) p += Path.DirectorySeparatorChar;
            var cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            return c.StartsWith(p, cmp);
        }
        catch
        {
            return false;
        }
    }

    private static bool IsHidden(string path)
    {
        try
        {
            var attr = File.GetAttributes(path);
            return (attr & (FileAttributes.Hidden | FileAttributes.System)) != 0;
        }
        catch
        {
            return true;
        }
    }
}
