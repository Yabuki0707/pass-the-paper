using System.Text.Json;

namespace Nwzl.Core.Pipeline;

/// <summary>
/// Title-pipeline rename log (state/rename-log.json):
/// old/new entries are relative paths "folder/filename" under library root.
/// Used by the downloader to recognize already-downloaded files after renaming.
/// </summary>
public sealed class RenameMap
{
    private readonly Dictionary<(string Folder, string OldName), string> _map = new();

    public int Count => _map.Count;

    public string? Resolve(string folder, string fileName)
        => _map.TryGetValue((folder, fileName), out var v) ? v : null;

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
                string? oldRel = e.TryGetProperty("old", out var o) ? o.GetString() : null;
                string? newRel = e.TryGetProperty("new", out var n) ? n.GetString() : null;
                if (string.IsNullOrEmpty(oldRel) || string.IsNullOrEmpty(newRel)) continue;
                var (of, on) = Split(oldRel);
                var (_, nn) = Split(newRel);
                if (of != null && on != null && nn != null)
                    map._map[(of, on)] = nn;
            }
        }
        catch { /* 损坏视为无映射 */ }
        return map;
    }

    private static (string? Folder, string? Name) Split(string rel)
    {
        rel = rel.Replace('\\', '/');
        int i = rel.LastIndexOf('/');
        if (i <= 0 || i >= rel.Length - 1) return (null, null);
        return (rel[..i], rel[(i + 1)..]);
    }
}
