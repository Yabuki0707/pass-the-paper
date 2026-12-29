using System.Text;
using System.Text.Json;
using Nwzl.Core.Monitor;

namespace Nwzl.Core.Pipeline;

/// <summary>Tolerant read-only reader for atomic status.json snapshots and structured events.jsonl logs.</summary>
public sealed class StatusFile
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    public static MonitorSnapshot? ReadSnapshot(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            using var sr = new StreamReader(fs, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            string text = sr.ReadToEnd();
            if (string.IsNullOrWhiteSpace(text)) return null;
            return JsonSerializer.Deserialize<MonitorSnapshot>(text, JsonOpts);
        }
        catch
        {
            return null;
        }
    }

    public static MonitorEvent[] ReadEvents(string path, int tail = 30)
    {
        if (tail <= 0 || !File.Exists(path)) return Array.Empty<MonitorEvent>();
        var list = new List<MonitorEvent>();
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            using var sr = new StreamReader(fs, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            var ring = new Queue<string>(tail);
            string? line;
            while ((line = sr.ReadLine()) is not null)
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                if (ring.Count == tail) ring.Dequeue();
                ring.Enqueue(line);
            }

            foreach (var l in ring)
            {
                try
                {
                    var e = JsonSerializer.Deserialize<MonitorEvent>(l, JsonOpts);
                    if (e is not null) list.Add(e);
                }
                catch
                {
                    // Ignore partial or malformed trailing lines.
                }
            }
        }
        catch
        {
            return Array.Empty<MonitorEvent>();
        }
        return list.ToArray();
    }
}
