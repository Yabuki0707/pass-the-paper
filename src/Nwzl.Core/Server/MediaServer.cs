using System.Net;
using System.Text.Json;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Nwzl.Core.Config;

namespace Nwzl.Core.Server;

public sealed class MediaServerOptions
{
    public string LibraryRoot { get; set; } = "";
    public string DataDir { get; set; } = "";
    public string WebRoot { get; set; } = "";
    public string Host { get; set; } = "127.0.0.1";
    public int Port { get; set; } = 8080;
    public string? HttpsPfxPath { get; set; }
    /// <summary>Prefer NWZL_SERVER_PFX_PASSWORD env var; never read password files beside the PFX.</summary>
    public string? PfxPassword { get; set; }
    public int MaxConcurrentRequests { get; set; } = 64;
    public bool AllowLan { get; set; } = false;
    public List<string> AllowedExtensions { get; set; } = new()
    {
        ".mp4", ".m4v", ".webm", ".mkv", ".mov", ".avi", ".flv", ".ts", ".wmv", ".mpg", ".mpeg", ".3gp",
    };
    public List<string> SkipDirs { get; set; } = new() { "assets", "data", "tools", "state", "web" };

    public static MediaServerOptions FromConfig(NwzlConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        string? pfxPwd = !string.IsNullOrEmpty(config.Server.PfxPassword)
            ? config.Server.PfxPassword
            : Environment.GetEnvironmentVariable("NWZL_SERVER_PFX_PASSWORD");

        return new MediaServerOptions
        {
            LibraryRoot = config.ResolveLibraryRoot(),
            DataDir = config.Resolve(config.Manifest.DataDir),
            WebRoot = config.Resolve(config.Server.WebRoot),
            Host = config.Server.Host,
            Port = config.Server.Port,
            HttpsPfxPath = string.IsNullOrWhiteSpace(config.Server.HttpsPfxPath)
                ? null
                : config.Resolve(config.Server.HttpsPfxPath),
            PfxPassword = pfxPwd,
            MaxConcurrentRequests = config.Server.MaxConcurrentRequests,
            AllowLan = config.Server.AllowLan,
            AllowedExtensions = config.Server.AllowedExtensions.ToList(),
            SkipDirs = config.Manifest.SkipDirs.ToList(),
        };
    }
}

/// <summary>
/// Kestrel-backed local media server with strict allowlist routing, Range/206 streaming,
/// optional HTTPS, concurrency limiting, security headers, and loopback-by-default binding.
/// </summary>
public sealed class MediaServer : IAsyncDisposable
{
    private const string ServiceVersion = "1.0.0";
    private const string CspHeaderValue =
        "default-src 'self'; script-src 'self'; style-src 'self' 'unsafe-inline'; " +
        "img-src 'self' data:; media-src 'self'; connect-src 'self'; font-src 'self'; " +
        "object-src 'none'; base-uri 'self'; frame-ancestors 'none'";

    private static readonly byte[] HealthPayload = JsonSerializer.SerializeToUtf8Bytes(new
    {
        ok = true,
        service = "nwzl",
        version = ServiceVersion,
    });

    private static readonly byte[] BusyPayload = JsonSerializer.SerializeToUtf8Bytes(new
    {
        ok = false,
        error = "server busy",
    });

    private static readonly Dictionary<string, string> StaticMimeTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        [".css"] = "text/css; charset=utf-8",
        [".js"] = "application/javascript; charset=utf-8",
        [".svg"] = "image/svg+xml",
        [".png"] = "image/png",
        [".jpg"] = "image/jpeg",
        [".jpeg"] = "image/jpeg",
        [".webp"] = "image/webp",
        [".woff2"] = "font/woff2",
        [".ico"] = "image/x-icon",
    };

    private static readonly Dictionary<string, string> DataImageMimeTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        [".jpg"] = "image/jpeg",
        [".jpeg"] = "image/jpeg",
        [".png"] = "image/png",
        [".webp"] = "image/webp",
    };

    private static readonly Dictionary<string, string> MediaMimeTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        [".mp4"] = "video/mp4",
        [".m4v"] = "video/mp4",
        [".webm"] = "video/webm",
        [".mkv"] = "video/x-matroska",
        [".mov"] = "video/quicktime",
        [".avi"] = "video/x-msvideo",
        [".flv"] = "video/x-flv",
        [".ts"] = "video/mp2t",
        [".wmv"] = "video/x-ms-wmv",
        [".mpg"] = "video/mpeg",
        [".mpeg"] = "video/mpeg",
        [".3gp"] = "video/3gpp",
    };

    private static readonly HashSet<string> DeniedMediaExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".json", ".log", ".env", ".pfx", ".pem", ".key",
        ".py", ".ps1", ".cs", ".exe", ".bat", ".sh",
        ".lock", ".tmp", ".dlstate",
    };

    private static readonly HashSet<string> ReservedTopSegments = new(StringComparer.OrdinalIgnoreCase)
    {
        "api", "assets", "data", "media", "web", "tools", "state",
    };

    private static readonly StringComparison PathCmp =
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private readonly MediaServerOptions _options;
    private readonly Action<string>? _onEvent;
    private readonly string _libraryRoot;
    private readonly string _dataDir;
    private readonly string _webRoot;
    private readonly string _normalizedHost;
    private readonly HashSet<string> _allowedMediaExts;
    private readonly HashSet<string> _skipDirs;
    private readonly ConcurrencyLimiter _limiter;
    private readonly SemaphoreSlim _lifecycleLock = new(1, 1);

    private WebApplication? _app;
    private IReadOnlyList<string> _boundUrls = Array.Empty<string>();
    private bool _disposed;

    public MediaServer(MediaServerOptions options, Action<string>? onEvent = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (options.Port is < 0 or > 65535)
            throw new ArgumentOutOfRangeException(nameof(options), "Port must be between 0 and 65535.");
        if (string.IsNullOrWhiteSpace(options.LibraryRoot))
            throw new ArgumentException("LibraryRoot is required.", nameof(options));
        if (string.IsNullOrWhiteSpace(options.DataDir))
            throw new ArgumentException("DataDir is required.", nameof(options));
        if (string.IsNullOrWhiteSpace(options.WebRoot))
            throw new ArgumentException("WebRoot is required.", nameof(options));

        _normalizedHost = ValidateAndNormalizeHost(options.Host, options.AllowLan);
        _options = options;
        _onEvent = onEvent;

        _libraryRoot = NormalizeRootDir(options.LibraryRoot);
        _dataDir = NormalizeRootDir(options.DataDir);
        _webRoot = NormalizeRootDir(options.WebRoot);

        _allowedMediaExts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string raw in options.AllowedExtensions ?? Enumerable.Empty<string>())
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            string ext = raw.Trim();
            if (!ext.StartsWith('.')) ext = "." + ext;
            if (!DeniedMediaExtensions.Contains(ext))
                _allowedMediaExts.Add(ext);
        }

        _skipDirs = new HashSet<string>(ReservedTopSegments, StringComparer.OrdinalIgnoreCase);
        foreach (string raw in options.SkipDirs ?? Enumerable.Empty<string>())
        {
            if (!string.IsNullOrWhiteSpace(raw))
                _skipDirs.Add(raw.Trim().Trim('/', '\\'));
        }

        int maxConcurrent = Math.Max(1, options.MaxConcurrentRequests);
        _limiter = new ConcurrencyLimiter(new ConcurrencyLimiterOptions
        {
            PermitLimit = maxConcurrent,
            QueueLimit = 0,
            QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
        });
    }

    public IReadOnlyList<string> BoundUrls => _boundUrls;
    public bool IsRunning => _app is not null;

    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        await _lifecycleLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_app is not null)
                throw new InvalidOperationException("MediaServer is already running.");

            string? pfxPath = null;
            string? pfxPassword = null;
            if (!string.IsNullOrWhiteSpace(_options.HttpsPfxPath))
            {
                pfxPath = Path.GetFullPath(_options.HttpsPfxPath);
                if (!File.Exists(pfxPath))
                    throw new FileNotFoundException("HTTPS PFX certificate file not found.", pfxPath);

                // Never read password files beside the PFX; rely on explicit option or env var only.
                pfxPassword = !string.IsNullOrEmpty(_options.PfxPassword)
                    ? _options.PfxPassword
                    : Environment.GetEnvironmentVariable("NWZL_SERVER_PFX_PASSWORD");
                if (string.IsNullOrEmpty(pfxPassword))
                    pfxPassword = null;
            }

            string contentRoot = Directory.Exists(_webRoot) ? _webRoot : AppContext.BaseDirectory;
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions
            {
                Args = Array.Empty<string>(),
                ContentRootPath = contentRoot,
                EnvironmentName = "Production",
            });

            builder.Logging.ClearProviders();
            builder.WebHost.UseKestrel(kestrel =>
            {
                kestrel.AddServerHeader = false;
                ConfigureEndpoint(kestrel, _normalizedHost, _options.Port, pfxPath, pfxPassword);
            });

            var app = builder.Build();
            app.Run(ProcessRequestAsync);

            await app.StartAsync(cancellationToken).ConfigureAwait(false);

            var addresses = app.Services
                .GetRequiredService<IServer>()
                .Features
                .Get<IServerAddressesFeature>()?
                .Addresses;

            _boundUrls = addresses is { Count: > 0 }
                ? addresses.ToArray()
                : app.Urls.ToArray();
            _app = app;

            string proto = pfxPath is null ? "http" : "https";
            Log($"started protocol={proto} urls={string.Join(",", _boundUrls)} maxConcurrent={Math.Max(1, _options.MaxConcurrentRequests)} allowLan={_options.AllowLan}");
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        WebApplication? app;
        await _lifecycleLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            app = _app;
            _app = null;
            _boundUrls = Array.Empty<string>();
        }
        finally
        {
            _lifecycleLock.Release();
        }

        if (app is not null)
        {
            await app.StopAsync(cancellationToken).ConfigureAwait(false);
            await app.DisposeAsync().ConfigureAwait(false);
            Log("stopped");
        }
    }

    public Task WaitForShutdownAsync(CancellationToken cancellationToken = default)
    {
        var app = _app ?? throw new InvalidOperationException("MediaServer is not running.");
        return Microsoft.Extensions.Hosting.HostingAbstractionsHostExtensions.WaitForShutdownAsync(app, cancellationToken);
    }

    public async ValueTask DisposeAsync()
    {
        WebApplication? app;
        await _lifecycleLock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed) return;
            _disposed = true;
            app = _app;
            _app = null;
            _boundUrls = Array.Empty<string>();
        }
        finally
        {
            _lifecycleLock.Release();
        }

        if (app is not null)
        {
            try { await app.StopAsync().ConfigureAwait(false); } catch { /* ignore shutdown errors on dispose */ }
            await app.DisposeAsync().ConfigureAwait(false);
            Log("stopped");
        }

        _limiter.Dispose();
        _lifecycleLock.Dispose();
    }

    private async Task ProcessRequestAsync(HttpContext context)
    {
        ApplySecurityHeaders(context.Response.Headers);

        using var lease = _limiter.AttemptAcquire(1);
        if (!lease.IsAcquired)
        {
            context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            context.Response.ContentType = "application/json; charset=utf-8";
            context.Response.Headers.RetryAfter = "1";
            if (!HttpMethods.IsHead(context.Request.Method))
                await context.Response.Body.WriteAsync(BusyPayload, context.RequestAborted).ConfigureAwait(false);
            Log("status=503 reason=saturated");
            return;
        }

        try
        {
            if (!HttpMethods.IsGet(context.Request.Method) && !HttpMethods.IsHead(context.Request.Method))
            {
                context.Response.Headers.Allow = "GET, HEAD";
                context.Response.StatusCode = StatusCodes.Status405MethodNotAllowed;
                return;
            }

            string rawPath = ExtractRawPath(context);
            if (!TryParseSafeSegments(rawPath, out string[] segments, out int errorStatus))
            {
                context.Response.StatusCode = errorStatus;
                Log($"status={errorStatus} reason=path_rejected");
                return;
            }

            await RouteAsync(context, segments).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            // Client disconnected while streaming.
        }
        catch (Exception ex)
        {
            Log($"status=500 error={ex.GetType().Name}");
            if (!context.Response.HasStarted)
                context.Response.StatusCode = StatusCodes.Status500InternalServerError;
        }
    }

    private async Task RouteAsync(HttpContext context, string[] segments)
    {
        // / and /index.html
        if (segments.Length == 0 || (segments.Length == 1 && segments[0].Equals("index.html", StringComparison.OrdinalIgnoreCase)))
        {
            await ServeFixedFileAsync(context, _webRoot, new[] { "index.html" }, "text/html; charset=utf-8", "no-cache").ConfigureAwait(false);
            return;
        }

        string first = segments[0];

        // /api/health
        if (segments.Length == 2
            && first.Equals("api", StringComparison.OrdinalIgnoreCase)
            && segments[1].Equals("health", StringComparison.OrdinalIgnoreCase))
        {
            context.Response.StatusCode = StatusCodes.Status200OK;
            context.Response.ContentType = "application/json; charset=utf-8";
            context.Response.Headers.CacheControl = "no-store";
            context.Response.ContentLength = HealthPayload.Length;
            if (!HttpMethods.IsHead(context.Request.Method))
                await context.Response.Body.WriteAsync(HealthPayload, context.RequestAborted).ConfigureAwait(false);
            return;
        }

        // /assets/*
        if (first.Equals("assets", StringComparison.OrdinalIgnoreCase))
        {
            if (segments.Length < 2)
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }
            string ext = Path.GetExtension(segments[^1]);
            if (!StaticMimeTypes.TryGetValue(ext, out string? mime))
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }
            await ServeFixedFileAsync(context, _webRoot, segments, mime, "public, max-age=3600").ConfigureAwait(false);
            return;
        }

        // /data/manifest.json, /data/thumbs/*, /data/sprites/*
        if (first.Equals("data", StringComparison.OrdinalIgnoreCase))
        {
            if (segments.Length == 2 && segments[1].Equals("manifest.json", StringComparison.OrdinalIgnoreCase))
            {
                await ServeFixedFileAsync(context, _dataDir, new[] { "manifest.json" }, "application/json; charset=utf-8", "no-store").ConfigureAwait(false);
                return;
            }

            if (segments.Length >= 3
                && (segments[1].Equals("thumbs", StringComparison.OrdinalIgnoreCase)
                    || segments[1].Equals("sprites", StringComparison.OrdinalIgnoreCase)))
            {
                string ext = Path.GetExtension(segments[^1]);
                if (!DataImageMimeTypes.TryGetValue(ext, out string? mime))
                {
                    context.Response.StatusCode = StatusCodes.Status404NotFound;
                    return;
                }
                await ServeFixedFileAsync(context, _dataDir, segments[1..], mime, "private, max-age=86400").ConfigureAwait(false);
                return;
            }

            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        // /media/<rel>
        if (first.Equals("media", StringComparison.OrdinalIgnoreCase))
        {
            if (segments.Length < 2)
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }
            await ServeMediaAsync(context, segments[1..]).ConfigureAwait(false);
            return;
        }

        // Compatibility route: /<sourceFolder>/<rel> for existing manifest relative paths
        if (segments.Length >= 2 && !_skipDirs.Contains(first))
        {
            await ServeMediaAsync(context, segments).ConfigureAwait(false);
            return;
        }

        context.Response.StatusCode = StatusCodes.Status404NotFound;
    }

    private async Task ServeFixedFileAsync(
        HttpContext context,
        string rootWithSep,
        string[] relativeSegments,
        string contentType,
        string cacheControl)
    {
        if (!TryResolveInside(rootWithSep, relativeSegments, out string fullPath))
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        var info = new FileInfo(fullPath);
        if (!info.Exists)
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        if (!IsLinkTargetSafe(info, rootWithSep, out _))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }

        context.Response.Headers.CacheControl = cacheControl;
        await Results.File(
            path: fullPath,
            contentType: contentType,
            lastModified: info.LastWriteTimeUtc,
            enableRangeProcessing: false).ExecuteAsync(context).ConfigureAwait(false);
    }

    private async Task ServeMediaAsync(HttpContext context, string[] relativeSegments)
    {
        if (relativeSegments.Length == 0 || _skipDirs.Contains(relativeSegments[0]))
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        string fileName = relativeSegments[^1];
        if (fileName.EndsWith(".dlstate.json", StringComparison.OrdinalIgnoreCase))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }

        string ext = Path.GetExtension(fileName);
        if (string.IsNullOrEmpty(ext) || DeniedMediaExtensions.Contains(ext) || !_allowedMediaExts.Contains(ext))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }

        if (!TryResolveInside(_libraryRoot, relativeSegments, out string fullPath))
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        var info = new FileInfo(fullPath);
        if (!info.Exists)
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        if (!IsLinkTargetSafe(info, _libraryRoot, out string effectivePath))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }

        // Re-check extension on symlink target if redirected inside LibraryRoot.
        string effectiveExt = Path.GetExtension(effectivePath);
        if (string.IsNullOrEmpty(effectiveExt)
            || DeniedMediaExtensions.Contains(effectiveExt)
            || !_allowedMediaExts.Contains(effectiveExt))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }

        // Skip incomplete downloads that still have an active sibling .dlstate.json file.
        if (File.Exists(fullPath + ".dlstate.json") || File.Exists(effectivePath + ".dlstate.json"))
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        string contentType = MediaMimeTypes.TryGetValue(effectiveExt, out string? mime)
            ? mime
            : "application/octet-stream";

        context.Response.Headers.CacheControl = "private, max-age=3600";
        await Results.File(
            path: effectivePath,
            contentType: contentType,
            lastModified: info.LastWriteTimeUtc,
            enableRangeProcessing: true).ExecuteAsync(context).ConfigureAwait(false);
    }

    private static string ExtractRawPath(HttpContext context)
    {
        string raw = context.Features.Get<IHttpRequestFeature>()?.RawTarget ?? "";
        if (string.IsNullOrEmpty(raw))
            raw = context.Request.Path.Value ?? "/";

        // Handle absolute-form HTTP/1.1 request targets without misinterpreting POSIX paths as file:// URIs.
        if (!raw.StartsWith('/')
            && Uri.TryCreate(raw, UriKind.Absolute, out var absUri)
            && (absUri.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase)
                || absUri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase)))
        {
            raw = absUri.PathAndQuery;
        }

        int qIdx = raw.IndexOf('?');
        if (qIdx >= 0) raw = raw[..qIdx];
        int hIdx = raw.IndexOf('#');
        if (hIdx >= 0) raw = raw[..hIdx];
        return raw;
    }

    private static bool TryParseSafeSegments(string rawPath, out string[] segments, out int errorStatus)
    {
        segments = Array.Empty<string>();
        errorStatus = StatusCodes.Status400BadRequest;

        if (string.IsNullOrEmpty(rawPath) || rawPath[0] != '/')
            return false;

        // Block raw null bytes, backslashes, encoded slashes, and Windows ADS/drive colons.
        if (rawPath.IndexOfAny(new[] { '\0', '\\', ':' }) >= 0
            || rawPath.Contains("%00", StringComparison.OrdinalIgnoreCase)
            || rawPath.Contains("%5c", StringComparison.OrdinalIgnoreCase)
            || rawPath.Contains("%2f", StringComparison.OrdinalIgnoreCase)
            || rawPath.Contains("%3a", StringComparison.OrdinalIgnoreCase))
        {
            errorStatus = StatusCodes.Status400BadRequest;
            return false;
        }

        string trimmed = rawPath.TrimStart('/');
        if (trimmed.Length == 0)
            return true;

        string[] rawParts = trimmed.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var decoded = new string[rawParts.Length];
        for (int i = 0; i < rawParts.Length; i++)
        {
            string part;
            try
            {
                part = Uri.UnescapeDataString(rawParts[i]);
            }
            catch (UriFormatException)
            {
                errorStatus = StatusCodes.Status400BadRequest;
                return false;
            }

            if (string.IsNullOrEmpty(part)
                || part.IndexOfAny(new[] { '\0', '\\', '/', ':' }) >= 0
                || part is "." or "..")
            {
                errorStatus = StatusCodes.Status400BadRequest;
                return false;
            }

            // Windows strips trailing dots/spaces when opening files, which could bypass extension checks.
            if (OperatingSystem.IsWindows() && (part.EndsWith('.') || part.EndsWith(' ')))
            {
                errorStatus = StatusCodes.Status400BadRequest;
                return false;
            }

            if (part[0] == '.')
            {
                errorStatus = StatusCodes.Status403Forbidden;
                return false;
            }

            decoded[i] = part;
        }

        segments = decoded;
        return true;
    }

    private static bool TryResolveInside(string rootWithSep, string[] segments, out string fullPath)
    {
        fullPath = "";
        string combined = rootWithSep;
        foreach (string seg in segments)
            combined = Path.Combine(combined, seg);

        string candidate;
        try
        {
            candidate = Path.GetFullPath(combined);
        }
        catch (Exception)
        {
            return false;
        }

        if (!candidate.StartsWith(rootWithSep, PathCmp))
            return false;

        fullPath = candidate;
        return true;
    }

    private static bool IsLinkTargetSafe(FileInfo info, string rootWithSep, out string effectivePath)
    {
        effectivePath = info.FullName;
        if (info.LinkTarget is null) return true;

        try
        {
            var target = info.ResolveLinkTarget(returnFinalTarget: true);
            if (target is null) return false;
            string targetFull = Path.GetFullPath(target.FullName);
            if (!targetFull.StartsWith(rootWithSep, PathCmp)) return false;

            string rel = Path.GetRelativePath(rootWithSep, targetFull);
            foreach (string seg in rel.Split(new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar }, StringSplitOptions.RemoveEmptyEntries))
            {
                if (seg.StartsWith('.') || seg is "." or "..") return false;
            }

            effectivePath = targetFull;
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static void ApplySecurityHeaders(IHeaderDictionary headers)
    {
        headers["X-Content-Type-Options"] = "nosniff";
        headers["X-Frame-Options"] = "DENY";
        headers["Referrer-Policy"] = "no-referrer";
        headers["Cross-Origin-Resource-Policy"] = "same-origin";
        headers["Content-Security-Policy"] = CspHeaderValue;
    }

    private static void ConfigureEndpoint(
        KestrelServerOptions kestrel,
        string host,
        int port,
        string? pfxPath,
        string? pfxPassword)
    {
        void ConfigureListen(ListenOptions listen)
        {
            if (pfxPath is not null)
            {
                listen.Protocols = HttpProtocols.Http1AndHttp2;
                listen.UseHttps(pfxPath, pfxPassword);
            }
            else
            {
                listen.Protocols = HttpProtocols.Http1;
            }
        }

        if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase))
        {
            kestrel.ListenLocalhost(port, ConfigureListen);
        }
        else if (host is "*" or "+" or "0.0.0.0")
        {
            kestrel.ListenAnyIP(port, ConfigureListen);
        }
        else if (host == "::")
        {
            kestrel.Listen(IPAddress.IPv6Any, port, ConfigureListen);
        }
        else if (IPAddress.TryParse(host, out var ip))
        {
            kestrel.Listen(ip, port, ConfigureListen);
        }
        else
        {
            throw new InvalidOperationException($"Invalid server host '{host}'.");
        }
    }

    private static string ValidateAndNormalizeHost(string? host, bool allowLan)
    {
        string raw = (host ?? "").Trim();
        if (raw.Length == 0)
            throw new InvalidOperationException("Server host must not be empty.");

        if (raw.StartsWith('[') && raw.EndsWith(']'))
            raw = raw[1..^1];

        bool isWildcard = raw is "*" or "+" or "0.0.0.0" or "::";
        bool isLocalhost = raw.Equals("localhost", StringComparison.OrdinalIgnoreCase);
        bool isIp = IPAddress.TryParse(raw, out var ip);
        bool isLoopback = isLocalhost || (isIp && IPAddress.IsLoopback(ip!));

        if (!allowLan && (isWildcard || !isLoopback))
        {
            throw new InvalidOperationException(
                $"Refusing to bind non-loopback host '{host}' when AllowLan is false. " +
                "Bind to 127.0.0.1/localhost or explicitly set AllowLan=true.");
        }

        if (!isWildcard && !isLocalhost && !isIp)
            throw new InvalidOperationException($"Invalid server host '{host}'.");

        return raw;
    }

    private static string NormalizeRootDir(string path)
    {
        string full = Path.GetFullPath(path)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return full + Path.DirectorySeparatorChar;
    }

    private void Log(string message)
    {
        try { _onEvent?.Invoke(message); } catch { /* never let logging break request handling */ }
    }
}
