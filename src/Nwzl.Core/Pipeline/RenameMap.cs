using System.Text.Json;

namespace Nwzl.Core.Pipeline;

/// <summary>
/// Title-pipeline rename log (state/rename-log.json):
/// old/new entries are relative paths "folder/filename" (or root "filename") under library root.
/// Follows multi-step rename chains (A -> B -> C) with cycle protection so re-running `nwzl run`
/// recognizes already-downloaded files even after multiple renames.
/// </summary>
public sealed class RenameMap
{
    private static readonly StringComparer PathCmp =
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private sealed class PairComparer : IEqualityComparer<(string Folder, string Name)>
    {
        public bool Equals((string Folder, string Name) x, (string Folder, string Name) y)
            => PathCmp.Equals(x.Folder, y.Folder) && PathCmp.Equals(x.Name, y.Name);

        public int GetHashCode((string Folder, string Name) obj)
            => HashCode.Combine(PathCmp.GetHashCode(obj.Folder), PathCmp.GetHashCode(obj.Name));
    }

    private readonly Dictionary<(string Folder, string OldName), (string Folder, string NewName)> _map = new(new PairComparer());

    public int Count => _map.Count;

    public string? Resolve(string folder, string fileName)
    {
        var current = (Folder: NormalizeFolder(folder), Name: fileName);
        if (!_map.TryGetValue(current, out var next))
            return null;

        var visited = new HashSet<(string Folder, string Name)>(new PairComparer()) { current };
        var latest = next;
        while (visited.Add(latest) && _map.TryGetValue(latest, out var hop))
            latest = hop;

        return latest.NewName;
    }

    public static RenameMap Load(string path)
    {
        var map = new RenameMap();
        try
        {
            if (!File.Exists(path)) return map;
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            if (!doc.RootElement.TryGetProperty("entries", out var entries)) return map;
            foreach (var e in entries.EnumerateArray())
            {
                if (e.TryGetProperty("revertedAt", out var rev)
                    && rev.ValueKind == JsonValueKind.String
                    && !string.IsNullOrWhiteSpace(rev.GetString()))
                    continue;
                string? oldRel = e.TryGetProperty("old", out var o) ? o.GetString() : null;
                string? newRel = e.TryGetProperty("new", out var n) ? n.GetString() : null;
                if (string.IsNullOrEmpty(oldRel) || string.IsNullOrEmpty(newRel)) continue;
                var (of, on) = Split(oldRel);
                var (nf, nn) = Split(newRel);
                if (of != null && on != null && nf != null && nn != null)
                    map._map[(of, on)] = (nf, nn);
            }
        }
        catch { /* Treat corrupt rename-log as empty mapping */ }
        return map;
    }

    private static string NormalizeFolder(string folder)
        => folder.Replace('\\', '/').Trim('/');

    private static (string? Folder, string? Name) Split(string rel)
    {
        rel = rel.Replace('\\', '/').Trim('/');
        if (rel.Length == 0) return (null, null);
        int i = rel.LastIndexOf('/');
        if (i < 0) return ("", rel);
        if (i >= rel.Length - 1) return (null, null);
        return (rel[..i], rel[(i + 1)..]);
    }
}
