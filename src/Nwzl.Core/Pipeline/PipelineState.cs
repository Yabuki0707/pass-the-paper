using System.Text.Encodings.Web;
using System.Text.Json;
using Nwzl.Core.Common;

namespace Nwzl.Core.Pipeline;

/// <summary>A single file entry from links.json.</summary>
public sealed record ShareFile(string Id, string Name, long Size, string[] Ancestors);

/// <summary>单个文件在 pipeline 状态中的记录。</summary>
public sealed class FileRecord
{
    public string Name { get; set; } = "";
    public long Size { get; set; }
    public string? OwnId { get; set; }
    public string? Status { get; set; }

    public FileRecord() { }
    public FileRecord(string name, long size, string? ownId, string? status)
        { Name = name; Size = size; OwnId = ownId; Status = status; }
}

public enum FileOutcome
{
    Done,
    Skipped,
    Failed,
    QuotaExhausted,
    AuthExpired,
}

public sealed record FileResult(ShareFile File, FileOutcome Outcome, string? Error = null, int? ErrorCode = null);

/// <summary>
/// Pipeline state file (compatible with legacy format: {"files": { fileId: {name,size,ownId,status} }}).
/// Saved atomically so restarts resume cleanly.
/// </summary>
public sealed class PipelineState
{
    private readonly object _lock = new();
    public string StatePath { get; }
    public Dictionary<string, FileRecord> Files { get; private set; } = new();

    public PipelineState(string dir, string stateFileName = "nwzl_state.json")
    {
        StatePath = Path.Combine(dir, stateFileName);
        Load();
    }

    private void Load()
    {
        try
        {
            if (!File.Exists(StatePath)) return;
            var j = JsonDocument.Parse(File.ReadAllText(StatePath)).RootElement;
            if (!j.TryGetProperty("files", out var fs)) return;
            foreach (var p in fs.EnumerateObject())
            {
                var v = p.Value;
                // 字段名大小写都认：legacy 写小写，旧版 pkdl 写 PascalCase
                Files[p.Name] = new FileRecord
                {
                    Name = GetStr(v, "name") ?? "",
                    Size = GetLong(v, "size"),
                    OwnId = GetStr(v, "ownId"),
                    Status = GetStr(v, "status"),
                };
            }
        }
        catch { /* 损坏则从头 */ }
    }

    private static string? GetStr(JsonElement v, string name)
    {
        foreach (var p in v.EnumerateObject())
            if (string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase) &&
                p.Value.ValueKind == JsonValueKind.String)
                return p.Value.GetString();
        return null;
    }

    private static long GetLong(JsonElement v, string name)
    {
        foreach (var p in v.EnumerateObject())
            if (string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                if (p.Value.ValueKind == JsonValueKind.Number && p.Value.TryGetInt64(out var n)) return n;
                if (p.Value.ValueKind == JsonValueKind.String && long.TryParse(p.Value.GetString(), out var s)) return s;
            }
        return 0;
    }

    public void Save()
    {
        lock (_lock)
        {
            var payload = new { files = Files };
            AtomicFile.WriteJson(StatePath, payload, new JsonSerializerOptions
            {
                WriteIndented = true,
                PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
                Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            });
        }
    }

    public FileRecord GetOrAdd(string fileId, string name, long size)
    {
        lock (_lock)
        {
            if (!Files.TryGetValue(fileId, out var r))
                Files[fileId] = r = new FileRecord(name, size, null, null);
            else if (string.IsNullOrEmpty(r.Name))
            {
                // 旧版 pkdl 写 PascalCase 期间留下的空名记录：回填，不把空名继续带下去
                r.Name = name;
                if (r.Size == 0) r.Size = size;
            }
            return r;
        }
    }
}
