using System.Text.Json.Serialization;

namespace LanMirror.Core.Models;

public enum ShareNodeKind
{
    /// <summary>A folder that exists only in the published tree.</summary>
    VirtualFolder,

    /// <summary>A real folder on disk, published with all of its contents.</summary>
    PhysicalFolder,

    /// <summary>A single real file on disk.</summary>
    File,
}

/// <summary>
/// One entry of the published tree. Virtual and physical folders can both have
/// <see cref="Children"/>: for a physical folder they are overlaid on top of its real contents.
/// </summary>
public sealed class ShareNode
{
    public Guid Id { get; set; } = Guid.NewGuid();

    /// <summary>Name under which the entry is published (may differ from the name on disk).</summary>
    public string Name { get; set; } = "";

    public ShareNodeKind Kind { get; set; }

    /// <summary>Path on disk (for <see cref="ShareNodeKind.PhysicalFolder"/> and <see cref="ShareNodeKind.File"/>).</summary>
    public string? SourcePath { get; set; }

    public bool Enabled { get; set; } = true;

    public List<ShareNode> Children { get; set; } = [];

    [JsonIgnore]
    public bool IsFolder => Kind != ShareNodeKind.File;

    public ShareNode DeepClone() => new()
    {
        Id = Id,
        Name = Name,
        Kind = Kind,
        SourcePath = SourcePath,
        Enabled = Enabled,
        Children = Children.Select(c => c.DeepClone()).ToList(),
    };

    public static ShareNode CreateVirtualFolder(string name) => new() { Name = name, Kind = ShareNodeKind.VirtualFolder };

    public static ShareNode FromPath(string path)
    {
        string full = Path.GetFullPath(path);
        bool isDir = Directory.Exists(full);
        string name = Path.GetFileName(full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        if (string.IsNullOrEmpty(name))
        {
            // A drive root such as "D:\" — publish it as "D".
            name = full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar, ':');
            if (string.IsNullOrEmpty(name)) name = "root";
        }

        return new ShareNode
        {
            Name = NameRules.Sanitize(name),
            Kind = isDir ? ShareNodeKind.PhysicalFolder : ShareNodeKind.File,
            SourcePath = full,
        };
    }
}

public static class NameRules
{
    private static readonly char[] Invalid = ['/', '\\', ':', '*', '?', '"', '<', '>', '|', '\0'];

    public static bool IsValid(string? name) =>
        !string.IsNullOrWhiteSpace(name)
        && name.IndexOfAny(Invalid) < 0
        && name is not "." and not ".."
        && !name.Any(char.IsControl)
        && name == name.Trim();

    public static string Sanitize(string name)
    {
        var chars = name.Select(c => Array.IndexOf(Invalid, c) >= 0 || char.IsControl(c) ? '_' : c).ToArray();
        string result = new string(chars).Trim();
        return result is "" or "." or ".." ? "_" : result;
    }

    /// <summary>Returns <paramref name="name"/> or "name (2).ext", "name (3).ext"… so that it does not collide.</summary>
    public static string MakeUnique(string name, IEnumerable<string> existing)
    {
        var set = new HashSet<string>(existing, StringComparer.OrdinalIgnoreCase);
        if (!set.Contains(name)) return name;

        string ext = Path.GetExtension(name);
        string stem = ext.Length > 0 && ext.Length < name.Length ? name[..^ext.Length] : name;
        if (ext.Length == name.Length) ext = "";

        for (int i = 2; ; i++)
        {
            string candidate = $"{stem} ({i}){ext}";
            if (!set.Contains(candidate)) return candidate;
        }
    }
}
