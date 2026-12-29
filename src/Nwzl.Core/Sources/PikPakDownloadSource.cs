using Nwzl.Core.PikPak;
using Nwzl.Core.Pipeline;

namespace Nwzl.Core.Sources;

/// <summary>
/// Download source wrapping <see cref="IPikPakGateway"/> to preserve full PikPak share restore,
/// cached ownId reuse, link refresh, error-5 re-restore, and temporary copy cleanup behavior.
/// </summary>
public sealed class PikPakDownloadSource : IDownloadSource
{
    public const string SourceName = "pikpak";
    public const string SourceKind = "pikpak";

    private readonly IPikPakGateway _gateway;
    private readonly string _defaultShareId;

    public string Name => SourceName;
    public string Kind => SourceKind;

    public PikPakDownloadSource(IPikPakGateway gateway, string defaultShareId = "")
    {
        _gateway = gateway ?? throw new ArgumentNullException(nameof(gateway));
        _defaultShareId = defaultShareId ?? "";
    }

    public PikPakDownloadSource(PikPakClient client, string defaultShareId = "")
        : this(new PikPakGateway(client ?? throw new ArgumentNullException(nameof(client))), defaultShareId)
    {
    }

    public bool CanHandle(string input)
    {
        if (string.IsNullOrWhiteSpace(input)) return false;
        string trimmed = input.Trim();
        if (trimmed.StartsWith("pikpak://", StringComparison.OrdinalIgnoreCase))
            return true;
        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) &&
            (uri.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) ||
             uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)))
        {
            string host = uri.Host;
            return host.Equals("mypikpak.com", StringComparison.OrdinalIgnoreCase)
                   || host.EndsWith(".mypikpak.com", StringComparison.OrdinalIgnoreCase);
        }
        return false;
    }

    public async Task<ResolvedDownload> ResolveAsync(SourceItem item, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(item);
        string shareId = ResolveShareId(item);
        string[] ancestors = item.Ancestors ?? Array.Empty<string>();
        string ownId = GetMetadataValue(item, "ownId") ?? "";
        string? url = null;
        bool clearedStaleOwnId = false;

        if (ownId.Length > 0)
        {
            try
            {
                url = await _gateway.GetUrlAsync(ownId, item.Size, ct).ConfigureAwait(false);
            }
            catch (PikPakApiException ex) when (ex.IsFileNotFound)
            {
                ownId = "";
                clearedStaleOwnId = true;
                url = null;
            }
        }

        if (url is null)
        {
            if (ownId.Length > 0 && !clearedStaleOwnId)
                await TryDeleteOwnAsync(ownId, ct).ConfigureAwait(false);

            ownId = await _gateway.RestoreAsync(shareId, item.Id, ancestors, ct).ConfigureAwait(false);
            url = await _gateway.GetUrlAsync(ownId, item.Size, ct).ConfigureAwait(false);
            if (url is null)
                throw new InvalidOperationException("no web_content_link after restore");
        }

        return new ResolvedDownload(
            Url: url,
            FileName: string.IsNullOrWhiteSpace(item.Name) ? item.Id : item.Name,
            Size: item.Size,
            Headers: null,
            SupportsRange: true,
            Handle: ownId);
    }

    public async Task<ResolvedDownload?> RefreshAsync(
        SourceItem item, ResolvedDownload previous, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(item);
        ArgumentNullException.ThrowIfNull(previous);

        string shareId = ResolveShareId(item);
        string[] ancestors = item.Ancestors ?? Array.Empty<string>();
        string ownId = previous.Handle ?? GetMetadataValue(item, "ownId") ?? "";
        string? fresh = null;

        if (ownId.Length > 0)
        {
            try
            {
                fresh = await _gateway.GetUrlAsync(ownId, item.Size, ct).ConfigureAwait(false);
            }
            catch (PikPakApiException ex) when (ex.IsFileNotFound)
            {
                ownId = await _gateway.RestoreAsync(shareId, item.Id, ancestors, ct).ConfigureAwait(false);
                fresh = await _gateway.GetUrlAsync(ownId, item.Size, ct).ConfigureAwait(false);
            }
        }
        else
        {
            ownId = await _gateway.RestoreAsync(shareId, item.Id, ancestors, ct).ConfigureAwait(false);
            fresh = await _gateway.GetUrlAsync(ownId, item.Size, ct).ConfigureAwait(false);
        }

        if (fresh is null) return null;
        return previous with { Url = fresh, Handle = ownId };
    }

    public async Task ReleaseAsync(SourceItem item, ResolvedDownload resolved, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(resolved.Handle)) return;
        await TryDeleteOwnAsync(resolved.Handle, ct).ConfigureAwait(false);
    }

    private string ResolveShareId(SourceItem item)
        => !string.IsNullOrWhiteSpace(item.ShareId) ? item.ShareId : _defaultShareId;

    private static string? GetMetadataValue(SourceItem item, string key)
    {
        if (item.Metadata is null) return null;
        if (item.Metadata.TryGetValue(key, out var val) && !string.IsNullOrWhiteSpace(val))
            return val;
        foreach (var kv in item.Metadata)
        {
            if (string.Equals(kv.Key, key, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(kv.Value))
                return kv.Value;
        }
        return null;
    }

    private async Task TryDeleteOwnAsync(string ownId, CancellationToken ct)
    {
        try { await _gateway.DeleteOwnAsync(ownId, ct).ConfigureAwait(false); }
        catch { }
    }
}
