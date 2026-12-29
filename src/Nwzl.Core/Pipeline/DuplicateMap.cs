using System.Text.Json;

namespace Nwzl.Core.Pipeline;

/// <summary>
/// 分享内重复文件映射（duplicates.json）：同一内容在分享里有多个 fileId
/// （服务端 hash 相同、整文件 SHA-1 验证一致），只保留主 fileId；
/// 其余在「主文件已完成」时跳过，避免重复下载浪费时间和流量。
/// </summary>
public sealed class DuplicateMap
{
    private readonly Dictionary<string, string> _primaryByDup = new();

    public int Count => _primaryByDup.Count;

    /// <summary>该 fileId 是重复项时返回其主 fileId。</summary>
    public bool TryGetPrimary(string fileId, out string primary)
        => _primaryByDup.TryGetValue(fileId, out primary!);

    public static DuplicateMap Load(string path)
    {
        var map = new DuplicateMap();
        try
        {
            if (!File.Exists(path)) return map;
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            if (!doc.RootElement.TryGetProperty("groups", out var groups)) return map;
            foreach (var g in groups.EnumerateArray())
            {
                string? primary = g.TryGetProperty("primary", out var p) ? p.GetString() : null;
                if (string.IsNullOrEmpty(primary)) continue;
                if (!g.TryGetProperty("duplicates", out var dups)) continue;
                foreach (var d in dups.EnumerateArray())
                {
                    string? id = d.GetString();
                    if (!string.IsNullOrEmpty(id) && id != primary) map._primaryByDup[id] = primary;
                }
            }
        }
        catch { /* 损坏视为无映射 */ }
        return map;
    }
}
