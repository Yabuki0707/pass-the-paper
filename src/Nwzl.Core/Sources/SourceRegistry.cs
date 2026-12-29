using System.Text.RegularExpressions;
using Nwzl.Core.Config;
using Nwzl.Core.Pipeline;

namespace Nwzl.Core.Sources;

/// <summary>
/// Registry of <see cref="IDownloadSource"/> implementations with explicit lookup and auto-routing.
/// Auto-routing priority: longest matching <see cref="ExternalResolverSource"/> prefix,
/// then non-direct specialized sources (e.g. PikPak), then <see cref="DirectHttpDownloadSource"/>.
/// </summary>
public sealed class SourceRegistry
{
    private readonly List<IDownloadSource> _sources = new();

    public IReadOnlyList<IDownloadSource> Sources => _sources;

    public void Register(IDownloadSource source)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (string.IsNullOrWhiteSpace(source.Name))
            throw new ArgumentException("Source name must not be empty.", nameof(source));

        int existing = _sources.FindIndex(s => string.Equals(s.Name, source.Name, StringComparison.OrdinalIgnoreCase));
        if (existing >= 0)
            _sources[existing] = source;
        else
            _sources.Add(source);
    }

    public IDownloadSource? GetByName(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        string trimmed = name.Trim();
        return _sources.FirstOrDefault(s => string.Equals(s.Name, trimmed, StringComparison.OrdinalIgnoreCase));
    }

    public bool TryGetByName(string name, out IDownloadSource? source)
    {
        source = GetByName(name);
        return source is not null;
    }

    /// <summary>
    /// Selects a source for <paramref name="input"/>.
    /// When <paramref name="preferredSource"/> is set and not "auto", performs an exact name lookup without fallback.
    /// </summary>
    public IDownloadSource? Resolve(string input, string? preferredSource = null)
    {
        if (!string.IsNullOrWhiteSpace(preferredSource) &&
            !string.Equals(preferredSource.Trim(), "auto", StringComparison.OrdinalIgnoreCase))
        {
            return GetByName(preferredSource);
        }

        if (string.IsNullOrWhiteSpace(input)) return null;

        // 1. Longest-prefix match across enabled external resolvers.
        ExternalResolverSource? bestResolver = null;
        int bestPrefixLen = -1;
        foreach (var src in _sources)
        {
            if (src is not ExternalResolverSource ext) continue;
            int len = ext.GetMatchPrefixLength(input);
            if (len > bestPrefixLen)
            {
                bestPrefixLen = len;
                bestResolver = ext;
            }
        }
        if (bestResolver is not null) return bestResolver;

        // 2. Specialized non-direct sources (e.g. PikPak share links).
        foreach (var src in _sources)
        {
            if (src is ExternalResolverSource) continue;
            if (string.Equals(src.Kind, DirectHttpDownloadSource.SourceKind, StringComparison.OrdinalIgnoreCase)) continue;
            if (src.CanHandle(input)) return src;
        }

        // 3. Generic direct HTTP(S) fallback.
        foreach (var src in _sources)
        {
            if (string.Equals(src.Kind, DirectHttpDownloadSource.SourceKind, StringComparison.OrdinalIgnoreCase) &&
                src.CanHandle(input))
                return src;
        }

        return null;
    }

    /// <summary>
    /// Builds a default registry from <see cref="NwzlConfig"/>, registering PikPak (when a gateway is supplied),
    /// Direct HTTP, and all configured external resolvers.
    /// </summary>
    public static SourceRegistry CreateDefault(
        NwzlConfig config,
        IPikPakGateway? pikpakGateway = null,
        HttpClient? httpClient = null)
    {
        ArgumentNullException.ThrowIfNull(config);
        var registry = new SourceRegistry();

        if (pikpakGateway is not null)
            registry.Register(new PikPakDownloadSource(pikpakGateway, config.ShareId));

        registry.Register(new DirectHttpDownloadSource(httpClient));

        if (config.ExternalResolvers is not null)
        {
            foreach (var resolverCfg in config.ExternalResolvers)
            {
                if (resolverCfg is null || string.IsNullOrWhiteSpace(resolverCfg.Name)) continue;
                string name = resolverCfg.Name.Trim();
                if (string.Equals(name, PikPakDownloadSource.SourceName, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(name, DirectHttpDownloadSource.SourceName, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(name, "auto", StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidDataException($"External resolver name '{name}' conflicts with a reserved source name.");
                }
                registry.Register(new ExternalResolverSource(resolverCfg));
            }
        }

        return registry;
    }
}

/// <summary>Shared filename sanitization and secret-masking utilities for download sources.</summary>
internal static class SourceHelpers
{
    private static readonly Regex UrlUserInfoRegex = new(
        @"(https?://)[^/@\s]+@",
        RegexOptions.Compiled | RegexOptions.IgnoreCase,
        TimeSpan.FromMilliseconds(200));

    private static readonly Regex SensitiveQueryParamRegex = new(
        @"([?&](?:token|access_token|refresh_token|sig|signature|x-amz-signature|x-amz-security-token|x-amz-credential|auth|authorization|key|api_key|apikey|secret|password|pwd|sign|cookie|credential|ossaccesskeyid|policy|expires)=)[^&\s""']*",
        RegexOptions.Compiled | RegexOptions.IgnoreCase,
        TimeSpan.FromMilliseconds(200));

    private static readonly Regex BearerOrBasicRegex = new(
        @"\b(Bearer|Basic)\s+[A-Za-z0-9\-._~+/]+=*",
        RegexOptions.Compiled | RegexOptions.IgnoreCase,
        TimeSpan.FromMilliseconds(200));

    private static readonly Regex SensitiveHeaderRegex = new(
        @"\b(Authorization|Cookie|Set-Cookie)\s*:\s*[^\r\n]+",
        RegexOptions.Compiled | RegexOptions.IgnoreCase,
        TimeSpan.FromMilliseconds(200));

    private static readonly Regex SensitiveJsonFieldRegex = new(
        @"(""(?:token|access_token|refresh_token|secret|password|api_key|apikey|authorization|cookie)""\s*:\s*"")[^""]*("")",
        RegexOptions.Compiled | RegexOptions.IgnoreCase,
        TimeSpan.FromMilliseconds(200));

    public static string SanitizeFileName(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        string s = raw.Trim().Trim('"', '\'');
        int slash = Math.Max(s.LastIndexOf('/'), s.LastIndexOf('\\'));
        if (slash >= 0) s = s[(slash + 1)..];

        var invalid = Path.GetInvalidFileNameChars();
        var chars = s.Select(c => invalid.Contains(c) || c == '/' || c == '\\' || char.IsControl(c) ? '_' : c).ToArray();
        s = new string(chars).Trim().TrimEnd('.');
        if (s.Length == 0 || s == "." || s == "..") return "";
        return s;
    }

    public static string FileNameFromUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return "";
        try
        {
            string path = Uri.UnescapeDataString(uri.AbsolutePath);
            return SanitizeFileName(path);
        }
        catch (UriFormatException)
        {
            return "";
        }
    }

    public static string MaskUrl(string url, IEnumerable<string>? extraSecrets = null)
        => MaskSecrets(url, extraSecrets);

    public static string MaskSecrets(string? text, IEnumerable<string>? extraSecrets = null)
    {
        if (string.IsNullOrEmpty(text)) return "";
        string masked = text;

        if (extraSecrets is not null)
        {
            foreach (string secret in extraSecrets
                .Where(s => !string.IsNullOrEmpty(s) && s.Length >= 4)
                .OrderByDescending(s => s.Length))
            {
                masked = masked.Replace(secret, "***", StringComparison.Ordinal);
            }
        }

        try
        {
            masked = UrlUserInfoRegex.Replace(masked, "$1***@");
            masked = SensitiveQueryParamRegex.Replace(masked, "$1***");
            masked = SensitiveHeaderRegex.Replace(masked, "$1: ***");
            masked = BearerOrBasicRegex.Replace(masked, "$1 ***");
            masked = SensitiveJsonFieldRegex.Replace(masked, "$1***$2");
        }
        catch (RegexMatchTimeoutException)
        {
            // Fall back to returning the explicit-secret-masked string rather than crashing error reporting.
        }

        return masked;
    }
}
