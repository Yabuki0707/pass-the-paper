using System.Text.Json;

namespace Nwzl.Core.Pipeline;

/// <summary>Share links file model: {"shareId":"...","files":[{id,name,size,ancestors}]}.</summary>
public sealed class ShareLinks
{
    public string ShareId { get; set; } = "";
    public string ShareName { get; set; } = "";
    public List<ShareFile> Files { get; set; } = new();

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNameCaseInsensitive = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static ShareLinks Load(string path)
    {
        var j = JsonSerializer.Deserialize<ShareLinks>(File.ReadAllText(path), JsonOpts)
                ?? throw new InvalidDataException("bad links file: " + path);
        j.Files = j.Files.Where(f => !string.IsNullOrEmpty(f.Id) && !string.IsNullOrEmpty(f.Name) && f.Size > 0).ToList();
        return j;
    }
}
