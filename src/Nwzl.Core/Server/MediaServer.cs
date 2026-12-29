using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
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
    /// <summary>Optional access PIN (prefer NWZL_SERVER_PIN env var). Empty disables PIN gate.</summary>
    public string? Pin { get; set; }
    /// <summary>PWA disguise preset: none | calculator | notes | reader.</summary>
    public string PwaDisguise { get; set; } = "none";
    /// <summary>Optional custom PWA display name overriding the disguise preset label.</summary>
    public string? PwaName { get; set; }
    /// <summary>Allow serving sibling .vtt/.srt subtitle files (converting .srt to WebVTT on the fly).</summary>
    public bool EnableSubtitles { get; set; } = true;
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
        string? pin = !string.IsNullOrEmpty(config.Server.Pin)
            ? config.Server.Pin
            : Environment.GetEnvironmentVariable("NWZL_SERVER_PIN");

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
            Pin = string.IsNullOrWhiteSpace(pin) ? null : pin.Trim(),
            PwaDisguise = string.IsNullOrWhiteSpace(config.Server.PwaDisguise) ? "none" : config.Server.PwaDisguise.Trim(),
            PwaName = string.IsNullOrWhiteSpace(config.Server.PwaName) ? null : config.Server.PwaName.Trim(),
            EnableSubtitles = config.Server.EnableSubtitles,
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
    private const string ServiceVersion = "1.1.5";
    private const string SessionCookieName = "nwzl_session";
    private const string SessionVersionPrefix = "v1";
    private const int SessionLifetimeDays = 30;
    private const int MaxPinFailuresPerWindow = 8;
    private const int PinWindowSeconds = 60;
    private const int MaxPinBodyBytes = 4096;
    private const long MaxSubtitleBytes = 16L * 1024 * 1024;
    private const string CspHeaderValue =
        "default-src 'self'; script-src 'self'; style-src 'self' 'unsafe-inline'; " +
        "img-src 'self' data:; media-src 'self'; connect-src 'self'; font-src 'self'; " +
        "object-src 'none'; base-uri 'self'; frame-ancestors 'none'";

    private static readonly JsonSerializerOptions ManifestJsonOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static readonly Regex SrtCueLineRegex = new(
        @"^[ \t]*(?:(\d{1,2}):)?(\d{2}):(\d{2})[,.](\d{3})[ \t]*-->[ \t]*(?:(\d{1,2}):)?(\d{2}):(\d{2})[,.](\d{3})(.*)$",
        RegexOptions.Multiline | RegexOptions.CultureInvariant,
        TimeSpan.FromSeconds(2));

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

    private static readonly byte[] UnauthorizedPayload = JsonSerializer.SerializeToUtf8Bytes(new
    {
        ok = false,
        error = "pin required",
    });

    private static readonly byte[] InvalidPinPayload = JsonSerializer.SerializeToUtf8Bytes(new
    {
        ok = false,
        error = "invalid pin",
    });

    private static readonly byte[] TooManyAttemptsPayload = JsonSerializer.SerializeToUtf8Bytes(new
    {
        ok = false,
        error = "too many attempts",
    });

    private static readonly byte[] SubtitleTooLargePayload = JsonSerializer.SerializeToUtf8Bytes(new
    {
        ok = false,
        error = "subtitle file too large",
    });

    private sealed record PwaPreset(
        string Key,
        string Name,
        string ShortName,
        string Description,
        string ThemeColor,
        string BackgroundColor,
        string IconSvg,
        string PinTitle,
        string PinPrompt);

    private static readonly Dictionary<string, PwaPreset> PwaPresets = new(StringComparer.OrdinalIgnoreCase)
    {
        ["none"] = new PwaPreset(
            "none",
            "拿我纸来",
            "NWZL",
            "本地视频库",
            "#060607",
            "#060607",
            "<svg xmlns='http://www.w3.org/2000/svg' viewBox='0 0 64 64'>" +
            "<defs><radialGradient id='g' cx='.3' cy='.2' r='1.2'>" +
            "<stop offset='0' stop-color='#ffd9a8'/><stop offset='.45' stop-color='#ffa64a'/>" +
            "<stop offset='1' stop-color='#ee6d0c'/></radialGradient></defs>" +
            "<rect width='64' height='64' rx='18' fill='url(#g)'/>" +
            "<path d='M25.2 18.6v26.8a1.6 1.6 0 0 0 2.44 1.36l20.8-13.4a1.6 1.6 0 0 0 0-2.72L27.64 17.24a1.6 1.6 0 0 0-2.44 1.36Z' fill='#1c0e02'/>" +
            "</svg>",
            "访问验证",
            "请输入访问口令以继续"),
        ["calculator"] = new PwaPreset(
            "calculator",
            "计算器",
            "计算器",
            "科学计算器",
            "#111318",
            "#111318",
            "<svg xmlns='http://www.w3.org/2000/svg' viewBox='0 0 64 64'>" +
            "<rect width='64' height='64' rx='16' fill='#181b22'/>" +
            "<rect x='12' y='10' width='40' height='44' rx='8' fill='#262b36' stroke='#3d4454' stroke-width='2'/>" +
            "<rect x='17' y='15' width='30' height='10' rx='3' fill='#0f1218'/>" +
            "<circle cx='21' cy='33' r='3' fill='#9aa4b8'/><circle cx='32' cy='33' r='3' fill='#9aa4b8'/><circle cx='43' cy='33' r='3' fill='#f59e0b'/>" +
            "<circle cx='21' cy='42' r='3' fill='#9aa4b8'/><circle cx='32' cy='42' r='3' fill='#9aa4b8'/><rect x='40' y='39' width='6' height='12' rx='3' fill='#f59e0b'/>" +
            "<circle cx='21' cy='49' r='3' fill='#9aa4b8'/><circle cx='32' cy='49' r='3' fill='#9aa4b8'/>" +
            "</svg>",
            "计算器",
            "请输入密码解锁"),
        ["notes"] = new PwaPreset(
            "notes",
            "备忘录",
            "备忘录",
            "随手记录",
            "#16140f",
            "#16140f",
            "<svg xmlns='http://www.w3.org/2000/svg' viewBox='0 0 64 64'>" +
            "<rect width='64' height='64' rx='16' fill='#1c1914'/>" +
            "<rect x='13' y='10' width='38' height='44' rx='7' fill='#f5f0e1'/>" +
            "<path d='M13 17a7 7 0 0 1 7-7h24a7 7 0 0 1 7 7v5H13v-5Z' fill='#f2b84b'/>" +
            "<rect x='20' y='29' width='24' height='3' rx='1.5' fill='#8c8270'/>" +
            "<rect x='20' y='37' width='20' height='3' rx='1.5' fill='#a69b86'/>" +
            "<rect x='20' y='45' width='15' height='3' rx='1.5' fill='#a69b86'/>" +
            "</svg>",
            "备忘录",
            "请输入密码查看内容"),
        ["reader"] = new PwaPreset(
            "reader",
            "阅读",
            "阅读",
            "文档与书籍",
            "#0e1520",
            "#0e1520",
            "<svg xmlns='http://www.w3.org/2000/svg' viewBox='0 0 64 64'>" +
            "<rect width='64' height='64' rx='16' fill='#0e1520'/>" +
            "<path d='M12 18c0-3 2.5-5 6-5h11c2.5 0 3 1.5 3 3v33c0-1.5-1.5-3-4-3H18c-3.5 0-6-1.5-6-4V18Z' fill='#60a5fa'/>" +
            "<path d='M52 18c0-3-2.5-5-6-5H35c-2.5 0-3 1.5-3 3v33c0-1.5 1.5-3 4-3h10c3.5 0 6-1.5 6-4V18Z' fill='#93c5fd'/>" +
            "<path d='M42 13v16l-3-2.5L36 29V13h6Z' fill='#1e3a8a'/>" +
            "</svg>",
            "阅读",
            "请输入密码继续阅读"),
    };

    private static readonly byte[] ServiceWorkerScript = Encoding.UTF8.GetBytes("""
        'use strict';
        const CACHE_NAME = 'nwzl-shell-v1.1.5';
        const SHELL_PATHS = new Set([
          '/',
          '/index.html',
          '/assets/css/tokens.css',
          '/assets/css/base.css',
          '/assets/css/components.css',
          '/assets/css/home.css',
          '/assets/css/player.css',
          '/assets/js/icons.js',
          '/assets/js/store.js',
          '/assets/js/ui.js',
          '/assets/js/data.js',
          '/assets/js/home.js',
          '/assets/js/player.js',
          '/assets/js/main.js'
        ]);

        self.addEventListener('install', (event) => {
          self.skipWaiting();
        });

        self.addEventListener('activate', (event) => {
          event.waitUntil(
            caches.keys().then((keys) =>
              Promise.all(keys.filter((k) => k.startsWith('nwzl-shell-') && k !== CACHE_NAME).map((k) => caches.delete(k)))
            ).then(() => self.clients.claim())
          );
        });

        self.addEventListener('message', (event) => {
          if (event.data && event.data.type === 'NWZL_CLEAR_CACHE') {
            event.waitUntil(
              caches.keys().then((keys) =>
                Promise.all(keys.filter((k) => k.startsWith('nwzl-shell-')).map((k) => caches.delete(k)))
              ).then(() => {
                if (event.ports && event.ports[0]) event.ports[0].postMessage({ cleared: true });
              })
            );
          }
        });

        self.addEventListener('fetch', (event) => {
          const req = event.request;
          if (req.method !== 'GET' || req.headers.has('range')) return;
          const url = new URL(req.url);
          if (url.origin !== self.location.origin) return;
          if (!SHELL_PATHS.has(url.pathname)) return;

          event.respondWith(
            fetch(req).then((resp) => {
              if (resp.status === 401 || resp.redirected || url.pathname === '/pin') {
                caches.delete(CACHE_NAME).catch(() => {});
                return resp;
              }
              if (resp.ok && resp.type === 'basic') {
                const clone = resp.clone();
                caches.open(CACHE_NAME).then((cache) => cache.put(req, clone)).catch(() => {});
              }
              return resp;
            }).catch(() => caches.match(req))
          );
        });
        """);

    private static readonly HashSet<string> SubtitleExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".vtt", ".srt",
    };

    private static readonly HashSet<string> PublicUnauthAssets = new(StringComparer.OrdinalIgnoreCase)
    {
        "/assets/css/tokens.css",
        "/assets/css/base.css",
        "/assets/js/pin.js",
    };

    private sealed class PinRateBucket
    {
        public readonly object Gate = new();
        public readonly Queue<long> Failures = new();
    }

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
    private readonly string[] _dataRelSegments;
    private readonly string _webRoot;
    private readonly string _normalizedHost;
    private readonly HashSet<string> _allowedMediaExts;
    private readonly HashSet<string> _configuredSkipDirs;
    private readonly HashSet<string> _skipDirs;
    private readonly byte[]? _pinHash;
    private readonly byte[] _sessionKey;
    private readonly PwaPreset _pwaPreset;
    private readonly string? _pwaName;
    private readonly bool _enableSubtitles;
    private readonly ConcurrentDictionary<string, PinRateBucket> _pinFailures = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, long> _revokedNonces = new(StringComparer.Ordinal);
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
        _dataRelSegments = ComputeNestedDataSegments(_libraryRoot, _dataDir);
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

        _configuredSkipDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        _skipDirs = new HashSet<string>(ReservedTopSegments, StringComparer.OrdinalIgnoreCase);
        foreach (string raw in options.SkipDirs ?? Enumerable.Empty<string>())
        {
            if (!string.IsNullOrWhiteSpace(raw))
            {
                string cleaned = raw.Trim().Trim('/', '\\');
                _configuredSkipDirs.Add(cleaned);
                _skipDirs.Add(cleaned);
            }
        }

        _pinHash = !string.IsNullOrWhiteSpace(options.Pin)
            ? SHA256.HashData(Encoding.UTF8.GetBytes(options.Pin.Trim()))
            : null;
        _sessionKey = RandomNumberGenerator.GetBytes(32);
        _pwaPreset = ResolvePreset(options.PwaDisguise, out _);
        _pwaName = string.IsNullOrWhiteSpace(options.PwaName) ? null : options.PwaName.Trim();
        _enableSubtitles = options.EnableSubtitles;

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
    public bool PinEnabled => _pinHash is not null;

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
            string rawPath = ExtractRawPath(context);
            if (!TryParseSafeSegments(rawPath, out string[] segments, out int errorStatus))
            {
                context.Response.StatusCode = errorStatus;
                Log($"status={errorStatus} reason=path_rejected");
                return;
            }

            // Auth endpoints accept POST only.
            if (IsAuthPinRoute(segments))
            {
                if (!HttpMethods.IsPost(context.Request.Method))
                {
                    context.Response.Headers.Allow = "POST";
                    context.Response.StatusCode = StatusCodes.Status405MethodNotAllowed;
                    return;
                }
                await HandlePinLoginAsync(context).ConfigureAwait(false);
                return;
            }

            if (IsAuthLogoutRoute(segments))
            {
                if (!HttpMethods.IsPost(context.Request.Method))
                {
                    context.Response.Headers.Allow = "POST";
                    context.Response.StatusCode = StatusCodes.Status405MethodNotAllowed;
                    return;
                }
                await HandleLogoutAsync(context).ConfigureAwait(false);
                return;
            }

            if (!HttpMethods.IsGet(context.Request.Method) && !HttpMethods.IsHead(context.Request.Method))
            {
                context.Response.Headers.Allow = "GET, HEAD";
                context.Response.StatusCode = StatusCodes.Status405MethodNotAllowed;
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
        bool isRootHtml = segments.Length == 0
            || (segments.Length == 1 && segments[0].Equals("index.html", StringComparison.OrdinalIgnoreCase));
        string first = segments.Length > 0 ? segments[0] : "";

        // /api/health (always unauthenticated)
        if (segments.Length == 2
            && first.Equals("api", StringComparison.OrdinalIgnoreCase)
            && segments[1].Equals("health", StringComparison.OrdinalIgnoreCase))
        {
            await WriteBytesAsync(context, StatusCodes.Status200OK, "application/json; charset=utf-8", "no-store", HealthPayload).ConfigureAwait(false);
            return;
        }

        // /pin (standalone dark-mode PIN gate page)
        if (segments.Length == 1 && first.Equals("pin", StringComparison.OrdinalIgnoreCase))
        {
            if (!PinEnabled || IsAuthenticated(context))
            {
                context.Response.Headers.CacheControl = "no-store";
                context.Response.Redirect("/", permanent: false);
                return;
            }
            byte[] html = BuildPinPageHtml();
            await WriteBytesAsync(context, StatusCodes.Status200OK, "text/html; charset=utf-8", "no-store", html).ConfigureAwait(false);
            return;
        }

        // Enforce optional PIN gate on all non-public routes (allow only minimal PIN screen assets).
        if (PinEnabled && !IsPublicAssetForPinScreen(segments) && !IsAuthenticated(context))
        {
            context.Response.Headers.CacheControl = "no-store";
            if (isRootHtml)
            {
                context.Response.Redirect("/pin", permanent: false);
                return;
            }
            await WriteBytesAsync(context, StatusCodes.Status401Unauthorized, "application/json; charset=utf-8", "no-store", UnauthorizedPayload).ConfigureAwait(false);
            return;
        }

        // / and /index.html
        if (isRootHtml)
        {
            await ServeFixedFileAsync(context, _webRoot, new[] { "index.html" }, "text/html; charset=utf-8", "no-cache").ConfigureAwait(false);
            return;
        }

        // /manifest.webmanifest
        if (segments.Length == 1 && first.Equals("manifest.webmanifest", StringComparison.OrdinalIgnoreCase))
        {
            byte[] manifestBytes = BuildWebManifest(context.Request.Query["preset"].ToString());
            await WriteBytesAsync(context, StatusCodes.Status200OK, "application/manifest+json; charset=utf-8", "no-store", manifestBytes).ConfigureAwait(false);
            return;
        }

        // /icon.svg
        if (segments.Length == 1 && first.Equals("icon.svg", StringComparison.OrdinalIgnoreCase))
        {
            var preset = SelectEffectivePreset(context.Request.Query["preset"].ToString(), out _);
            byte[] svgBytes = Encoding.UTF8.GetBytes(preset.IconSvg);
            await WriteBytesAsync(context, StatusCodes.Status200OK, "image/svg+xml; charset=utf-8", "no-cache", svgBytes).ConfigureAwait(false);
            return;
        }

        // /sw.js
        if (segments.Length == 1 && first.Equals("sw.js", StringComparison.OrdinalIgnoreCase))
        {
            await WriteBytesAsync(context, StatusCodes.Status200OK, "application/javascript; charset=utf-8", "no-store", ServiceWorkerScript).ConfigureAwait(false);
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

        // /data/manifest.json, /data/thumbs/*, /data/sprites/* (plus nested <dataPrefix>/... when DataDir lives inside LibraryRoot, e.g. nwzl/data/*)
        if (TryMatchDataRoute(segments, out string[] dataSubSegments))
        {
            if (dataSubSegments.Length == 1 && dataSubSegments[0].Equals("manifest.json", StringComparison.OrdinalIgnoreCase))
            {
                await ServeFixedFileAsync(context, _dataDir, new[] { "manifest.json" }, "application/json; charset=utf-8", "no-store").ConfigureAwait(false);
                return;
            }

            if (dataSubSegments.Length >= 2
                && (dataSubSegments[0].Equals("thumbs", StringComparison.OrdinalIgnoreCase)
                    || dataSubSegments[0].Equals("sprites", StringComparison.OrdinalIgnoreCase)))
            {
                string ext = Path.GetExtension(dataSubSegments[^1]);
                if (!DataImageMimeTypes.TryGetValue(ext, out string? mime))
                {
                    context.Response.StatusCode = StatusCodes.Status404NotFound;
                    return;
                }
                await ServeFixedFileAsync(context, _dataDir, dataSubSegments, mime, "private, max-age=86400").ConfigureAwait(false);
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
        // Only skip configured non-media directories (e.g. assets/data/tools/state/web),
        // allowing a user's library folder literally named "media/" under /media/media/...
        if (relativeSegments.Length == 0 || _configuredSkipDirs.Contains(relativeSegments[0]))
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
        if (string.IsNullOrEmpty(ext) || DeniedMediaExtensions.Contains(ext))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }

        bool isSubtitle = SubtitleExtensions.Contains(ext);
        if (isSubtitle)
        {
            if (!_enableSubtitles)
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }
        }
        else if (!_allowedMediaExts.Contains(ext))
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
        if (string.IsNullOrEmpty(effectiveExt) || DeniedMediaExtensions.Contains(effectiveExt))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }

        bool effectiveIsSubtitle = SubtitleExtensions.Contains(effectiveExt);
        if (effectiveIsSubtitle)
        {
            if (!_enableSubtitles)
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }
        }
        else if (!_allowedMediaExts.Contains(effectiveExt))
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

        if (effectiveIsSubtitle)
        {
            await ServeSubtitleAsync(context, effectivePath, effectiveExt, info.LastWriteTimeUtc).ConfigureAwait(false);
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

    private async Task ServeSubtitleAsync(HttpContext context, string effectivePath, string effectiveExt, DateTimeOffset lastModified)
    {
        if (effectiveExt.Equals(".vtt", StringComparison.OrdinalIgnoreCase))
        {
            context.Response.Headers.CacheControl = "private, max-age=3600";
            await Results.File(
                path: effectivePath,
                contentType: "text/vtt; charset=utf-8",
                lastModified: lastModified,
                enableRangeProcessing: true).ExecuteAsync(context).ConfigureAwait(false);
            return;
        }

        // On-the-fly .srt -> WebVTT conversion (strict size cap).
        var subInfo = new FileInfo(effectivePath);
        if (subInfo.Length > MaxSubtitleBytes)
        {
            await WriteBytesAsync(
                context,
                StatusCodes.Status413PayloadTooLarge,
                "application/json; charset=utf-8",
                "no-store",
                SubtitleTooLargePayload).ConfigureAwait(false);
            return;
        }

        string srtText;
        using (var fs = new FileStream(effectivePath, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, useAsync: true))
        using (var reader = new StreamReader(fs, Encoding.UTF8, detectEncodingFromByteOrderMarks: true))
        {
            srtText = await reader.ReadToEndAsync(context.RequestAborted).ConfigureAwait(false);
        }

        byte[] vttBytes = Encoding.UTF8.GetBytes(ConvertSrtToWebVtt(srtText));
        await WriteBytesAsync(context, StatusCodes.Status200OK, "text/vtt; charset=utf-8", "private, max-age=3600", vttBytes).ConfigureAwait(false);
    }

    public static string ConvertSrtToWebVtt(string srtContent)
    {
        if (string.IsNullOrEmpty(srtContent))
            return "WEBVTT\n\n";

        string text = srtContent.TrimStart('\uFEFF')
            .Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n');

        string converted = SrtCueLineRegex.Replace(text, m =>
        {
            string h1 = m.Groups[1].Success ? m.Groups[1].Value.PadLeft(2, '0') : "00";
            string m1 = m.Groups[2].Value;
            string s1 = m.Groups[3].Value;
            string ms1 = m.Groups[4].Value;
            string h2 = m.Groups[5].Success ? m.Groups[5].Value.PadLeft(2, '0') : "00";
            string m2 = m.Groups[6].Value;
            string s2 = m.Groups[7].Value;
            string ms2 = m.Groups[8].Value;
            string tail = m.Groups[9].Value;
            return $"{h1}:{m1}:{s1}.{ms1} --> {h2}:{m2}:{s2}.{ms2}{tail}";
        });

        return "WEBVTT\n\n" + converted.TrimStart('\n');
    }

    private async Task HandlePinLoginAsync(HttpContext context)
    {
        if (!PinEnabled)
        {
            byte[] disabledPayload = JsonSerializer.SerializeToUtf8Bytes(new { ok = true, pinRequired = false });
            await WriteBytesAsync(context, StatusCodes.Status200OK, "application/json; charset=utf-8", "no-store", disabledPayload).ConfigureAwait(false);
            return;
        }

        string clientIp = context.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        long nowSec = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (IsRateLimited(clientIp, nowSec, out int retryAfterSec))
        {
            context.Response.Headers.RetryAfter = retryAfterSec.ToString();
            await WriteBytesAsync(context, StatusCodes.Status429TooManyRequests, "application/json; charset=utf-8", "no-store", TooManyAttemptsPayload).ConfigureAwait(false);
            Log("status=429 reason=pin_rate_limited");
            return;
        }

        string? submittedPin = await ReadPinFromBodyAsync(context).ConfigureAwait(false);
        if (submittedPin is null)
        {
            RecordPinFailure(clientIp, nowSec);
            await WriteBytesAsync(context, StatusCodes.Status401Unauthorized, "application/json; charset=utf-8", "no-store", InvalidPinPayload).ConfigureAwait(false);
            return;
        }

        byte[] candidateHash = SHA256.HashData(Encoding.UTF8.GetBytes(submittedPin.Trim()));
        if (!CryptographicOperations.FixedTimeEquals(candidateHash, _pinHash!))
        {
            RecordPinFailure(clientIp, nowSec);
            await WriteBytesAsync(context, StatusCodes.Status401Unauthorized, "application/json; charset=utf-8", "no-store", InvalidPinPayload).ConfigureAwait(false);
            Log("status=401 reason=pin_invalid");
            return;
        }

        _pinFailures.TryRemove(clientIp, out _);
        string token = IssueSessionToken(nowSec);
        context.Response.Cookies.Append(SessionCookieName, token, new CookieOptions
        {
            HttpOnly = true,
            SameSite = SameSiteMode.Lax,
            Secure = context.Request.IsHttps,
            Path = "/",
            MaxAge = TimeSpan.FromDays(SessionLifetimeDays),
            IsEssential = true,
        });

        byte[] okPayload = JsonSerializer.SerializeToUtf8Bytes(new { ok = true });
        await WriteBytesAsync(context, StatusCodes.Status200OK, "application/json; charset=utf-8", "no-store", okPayload).ConfigureAwait(false);
        Log("status=200 reason=pin_ok");
    }

    private async Task HandleLogoutAsync(HttpContext context)
    {
        if (TryValidateSessionCookie(context, out string nonce, out long expUnix))
        {
            long nowUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            _revokedNonces[nonce] = expUnix;
            if (_revokedNonces.Count > 256)
            {
                foreach (var kv in _revokedNonces)
                {
                    if (kv.Value <= nowUnix)
                        _revokedNonces.TryRemove(kv.Key, out _);
                }
            }
        }

        context.Response.Cookies.Append(SessionCookieName, "", new CookieOptions
        {
            HttpOnly = true,
            SameSite = SameSiteMode.Lax,
            Secure = context.Request.IsHttps,
            Path = "/",
            MaxAge = TimeSpan.Zero,
            Expires = DateTimeOffset.UnixEpoch,
            IsEssential = true,
        });
        byte[] payload = JsonSerializer.SerializeToUtf8Bytes(new { ok = true, pinEnabled = PinEnabled });
        await WriteBytesAsync(context, StatusCodes.Status200OK, "application/json; charset=utf-8", "no-store", payload).ConfigureAwait(false);
    }

    private async Task<string?> ReadPinFromBodyAsync(HttpContext context)
    {
        if (context.Request.ContentLength is > MaxPinBodyBytes)
            return null;

        using var ms = new MemoryStream();
        byte[] buffer = new byte[1024];
        int total = 0;
        while (true)
        {
            int read = await context.Request.Body.ReadAsync(buffer, context.RequestAborted).ConfigureAwait(false);
            if (read == 0) break;
            total += read;
            if (total > MaxPinBodyBytes) return null;
            ms.Write(buffer, 0, read);
        }

        string body = Encoding.UTF8.GetString(ms.ToArray()).Trim();
        if (body.Length == 0) return null;

        string contentType = context.Request.ContentType ?? "";
        if (contentType.Contains("application/json", StringComparison.OrdinalIgnoreCase) || body.StartsWith('{'))
        {
            try
            {
                using var doc = JsonDocument.Parse(body);
                if (doc.RootElement.ValueKind == JsonValueKind.Object
                    && doc.RootElement.TryGetProperty("pin", out var pinProp)
                    && pinProp.ValueKind == JsonValueKind.String)
                {
                    return pinProp.GetString();
                }
            }
            catch (JsonException)
            {
                return null;
            }
            return null;
        }

        if (contentType.Contains("application/x-www-form-urlencoded", StringComparison.OrdinalIgnoreCase)
            || body.Contains('='))
        {
            foreach (string pair in body.Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                int eq = pair.IndexOf('=');
                if (eq <= 0) continue;
                try
                {
                    string key = Uri.UnescapeDataString(pair[..eq].Replace('+', ' '));
                    if (key.Equals("pin", StringComparison.OrdinalIgnoreCase))
                        return Uri.UnescapeDataString(pair[(eq + 1)..].Replace('+', ' '));
                }
                catch (UriFormatException)
                {
                    return null;
                }
            }
        }

        return null;
    }

    private bool IsAuthenticated(HttpContext context)
    {
        if (!PinEnabled) return true;
        if (!TryValidateSessionCookie(context, out string nonce, out _))
            return false;
        return !_revokedNonces.ContainsKey(nonce);
    }

    private bool TryValidateSessionCookie(HttpContext context, out string nonce, out long expUnix)
    {
        nonce = "";
        expUnix = 0;
        if (!context.Request.Cookies.TryGetValue(SessionCookieName, out string? cookie) || string.IsNullOrEmpty(cookie))
            return false;

        string[] parts = cookie.Split('.');
        if (parts.Length != 4 || parts[0] != SessionVersionPrefix)
            return false;

        if (!long.TryParse(parts[1], out expUnix))
            return false;
        long nowUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (expUnix <= nowUnix)
            return false;

        if (string.IsNullOrEmpty(parts[2]) || parts[2].Length > 64)
            return false;

        byte[] suppliedSig;
        try
        {
            suppliedSig = Base64UrlDecode(parts[3]);
        }
        catch (FormatException)
        {
            return false;
        }

        string signingInput = $"{parts[0]}.{parts[1]}.{parts[2]}";
        byte[] expectedSig = HMACSHA256.HashData(_sessionKey, Encoding.UTF8.GetBytes(signingInput));
        if (!CryptographicOperations.FixedTimeEquals(suppliedSig, expectedSig))
            return false;

        nonce = parts[2];
        return true;
    }

    private string IssueSessionToken(long nowUnix)
    {
        long expUnix = nowUnix + (SessionLifetimeDays * 86400L);
        string nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
        string signingInput = $"{SessionVersionPrefix}.{expUnix}.{nonce}";
        byte[] sig = HMACSHA256.HashData(_sessionKey, Encoding.UTF8.GetBytes(signingInput));
        return $"{signingInput}.{Base64UrlEncode(sig)}";
    }

    private bool IsRateLimited(string ip, long nowSec, out int retryAfterSec)
    {
        retryAfterSec = PinWindowSeconds;
        if (!_pinFailures.TryGetValue(ip, out var bucket))
            return false;

        long cutoff = nowSec - PinWindowSeconds;
        lock (bucket.Gate)
        {
            while (bucket.Failures.Count > 0 && bucket.Failures.Peek() <= cutoff)
                bucket.Failures.Dequeue();
            if (bucket.Failures.Count < MaxPinFailuresPerWindow)
                return false;
            retryAfterSec = Math.Max(1, (int)(bucket.Failures.Peek() + PinWindowSeconds - nowSec));
            return true;
        }
    }

    private void RecordPinFailure(string ip, long nowSec)
    {
        if (_pinFailures.Count > 1024)
        {
            long pruneCutoff = nowSec - PinWindowSeconds;
            foreach (var kv in _pinFailures)
            {
                bool empty;
                lock (kv.Value.Gate)
                {
                    while (kv.Value.Failures.Count > 0 && kv.Value.Failures.Peek() <= pruneCutoff)
                        kv.Value.Failures.Dequeue();
                    empty = kv.Value.Failures.Count == 0;
                }
                if (empty) _pinFailures.TryRemove(kv.Key, out _);
            }
        }

        var bucket = _pinFailures.GetOrAdd(ip, _ => new PinRateBucket());
        long cutoff = nowSec - PinWindowSeconds;
        lock (bucket.Gate)
        {
            while (bucket.Failures.Count > 0 && bucket.Failures.Peek() <= cutoff)
                bucket.Failures.Dequeue();
            bucket.Failures.Enqueue(nowSec);
        }
    }

    private static bool IsAuthPinRoute(string[] segments)
        => segments.Length == 3
           && segments[0].Equals("api", StringComparison.OrdinalIgnoreCase)
           && segments[1].Equals("auth", StringComparison.OrdinalIgnoreCase)
           && segments[2].Equals("pin", StringComparison.OrdinalIgnoreCase);

    private static bool IsAuthLogoutRoute(string[] segments)
        => segments.Length == 3
           && segments[0].Equals("api", StringComparison.OrdinalIgnoreCase)
           && segments[1].Equals("auth", StringComparison.OrdinalIgnoreCase)
           && segments[2].Equals("logout", StringComparison.OrdinalIgnoreCase);

    private static bool IsPublicAssetForPinScreen(string[] segments)
    {
        if (segments.Length < 2) return false;
        string joined = "/" + string.Join('/', segments);
        return PublicUnauthAssets.Contains(joined);
    }

    private static PwaPreset ResolvePreset(string? raw, out bool matched)
    {
        if (!string.IsNullOrWhiteSpace(raw) && PwaPresets.TryGetValue(raw.Trim(), out var preset))
        {
            matched = true;
            return preset;
        }
        matched = false;
        return PwaPresets["none"];
    }

    private PwaPreset SelectEffectivePreset(string? queryPreset, out bool isExplicitOverride)
    {
        if (!string.IsNullOrWhiteSpace(queryPreset) && PwaPresets.TryGetValue(queryPreset.Trim(), out var overridePreset))
        {
            isExplicitOverride = !overridePreset.Key.Equals(_pwaPreset.Key, StringComparison.OrdinalIgnoreCase);
            return overridePreset;
        }
        isExplicitOverride = false;
        return _pwaPreset;
    }

    private byte[] BuildWebManifest(string? queryPreset)
    {
        var preset = SelectEffectivePreset(queryPreset, out bool isExplicitOverride);
        string name = (!isExplicitOverride && _pwaName is not null) ? _pwaName : preset.Name;
        string shortName = (!isExplicitOverride && _pwaName is not null) ? _pwaName : preset.ShortName;
        string iconSrc = isExplicitOverride ? $"/icon.svg?preset={preset.Key}" : "/icon.svg";

        var manifest = new
        {
            name,
            short_name = shortName,
            description = preset.Description,
            start_url = "/",
            scope = "/",
            display = "standalone",
            background_color = preset.BackgroundColor,
            theme_color = preset.ThemeColor,
            icons = new[]
            {
                new { src = iconSrc, sizes = "any", type = "image/svg+xml", purpose = "any maskable" },
            },
        };

        return JsonSerializer.SerializeToUtf8Bytes(manifest, ManifestJsonOptions);
    }

    private byte[] BuildPinPageHtml()
    {
        string title = HtmlEncode(_pwaName ?? _pwaPreset.PinTitle);
        string prompt = HtmlEncode(_pwaPreset.PinPrompt);
        string themeColor = _pwaPreset.ThemeColor;
        string svgDataUri = "data:image/svg+xml," + Uri.EscapeDataString(_pwaPreset.IconSvg);

        string html = $$"""
            <!doctype html>
            <html lang="zh-CN">
            <head>
              <meta charset="utf-8">
              <meta name="viewport" content="width=device-width, initial-scale=1, viewport-fit=cover">
              <meta name="color-scheme" content="dark">
              <meta name="theme-color" content="{{themeColor}}">
              <meta name="referrer" content="no-referrer">
              <title>{{title}}</title>
              <link rel="icon" href="{{svgDataUri}}">
              <link rel="stylesheet" href="/assets/css/tokens.css">
              <link rel="stylesheet" href="/assets/css/base.css">
              <style>
                body { display: grid; place-items: center; min-height: 100vh; padding: 24px; }
                .pin-card {
                  position: relative; z-index: 1;
                  width: min(380px, 100%);
                  padding: 32px 28px 28px;
                  border-radius: var(--r-xl);
                  text-align: center;
                }
                .pin-mark {
                  width: 52px; height: 52px;
                  margin: 0 auto 18px;
                  border-radius: 15px;
                  box-shadow: 0 10px 28px -10px rgba(0,0,0,.7);
                }
                .pin-title { font: 650 var(--fs-xl)/1.3 var(--font-display); color: var(--text-1); }
                .pin-sub { margin-top: 8px; font-size: var(--fs-sm); color: var(--text-3); }
                .pin-form { display: flex; flex-direction: column; gap: 12px; margin-top: 24px; }
                .pin-input {
                  width: 100%; height: 46px; padding: 0 16px;
                  border: 0; border-radius: var(--r-pill);
                  background: rgba(255,255,255,.07);
                  color: var(--text-1);
                  font: 600 var(--fs-md)/1 var(--font-num);
                  letter-spacing: .16em;
                  text-align: center;
                  box-shadow: inset 0 0 0 1px var(--line-2);
                  transition: box-shadow var(--dur-2), background var(--dur-2);
                }
                .pin-input::placeholder { letter-spacing: normal; font-family: var(--font-sans); font-weight: 500; color: var(--text-4); }
                .pin-input:focus {
                  background: rgba(255,255,255,.10);
                  box-shadow: inset 0 0 0 1px rgba(255,138,31,.6), 0 0 0 4px rgba(255,138,31,.14);
                }
                .pin-btn {
                  height: 44px; border: 0; border-radius: var(--r-pill);
                  font: 600 var(--fs-sm)/1 var(--font-sans);
                  color: #1c0d02;
                  background: linear-gradient(180deg, #ffb866 0%, var(--brand-500) 52%, var(--brand-600) 100%);
                  box-shadow: inset 0 1px 0 rgba(255,255,255,.55), 0 12px 26px -10px var(--brand-glow);
                  transition: transform var(--dur-1), opacity var(--dur-2);
                }
                .pin-btn:active { transform: scale(.97); }
                .pin-btn:disabled { opacity: .55; cursor: default; }
                .pin-msg { min-height: 20px; margin-top: 2px; font-size: var(--fs-xs); color: var(--danger); }
                .pin-card.is-shake { animation: pin-shake .34s var(--ease-out); }
                @keyframes pin-shake {
                  0%, 100% { transform: translateX(0); }
                  20% { transform: translateX(-8px); }
                  45% { transform: translateX(7px); }
                  70% { transform: translateX(-4px); }
                }
              </style>
            </head>
            <body>
              <div class="bg" aria-hidden="true">
                <div class="bg__light bg__light--a"></div>
                <div class="bg__light bg__light--b"></div>
                <div class="bg__light bg__light--c"></div>
                <div class="bg__grain"></div>
                <div class="bg__vignette"></div>
              </div>
              <main class="pin-card glass glass--thick" id="pin-card">
                <img class="pin-mark" src="{{svgDataUri}}" alt="">
                <h1 class="pin-title">{{title}}</h1>
                <p class="pin-sub">{{prompt}}</p>
                <form class="pin-form" id="pin-form" autocomplete="off">
                  <input class="pin-input" id="pin-input" name="pin" type="password" inputmode="numeric" autocomplete="current-password" placeholder="输入访问口令" aria-label="访问口令" required>
                  <button class="pin-btn" id="pin-submit" type="submit">解锁</button>
                  <p class="pin-msg" id="pin-msg" role="alert" aria-live="polite"></p>
                </form>
              </main>
              <script src="/assets/js/pin.js"></script>
            </body>
            </html>
            """;

        return Encoding.UTF8.GetBytes(html);
    }

    private static async Task WriteBytesAsync(
        HttpContext context,
        int statusCode,
        string contentType,
        string cacheControl,
        byte[] payload)
    {
        context.Response.StatusCode = statusCode;
        context.Response.ContentType = contentType;
        context.Response.Headers.CacheControl = cacheControl;
        context.Response.ContentLength = payload.Length;
        if (!HttpMethods.IsHead(context.Request.Method))
            await context.Response.Body.WriteAsync(payload, context.RequestAborted).ConfigureAwait(false);
    }

    private static string Base64UrlEncode(byte[] bytes)
        => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static byte[] Base64UrlDecode(string raw)
    {
        string s = raw.Replace('-', '+').Replace('_', '/');
        switch (s.Length % 4)
        {
            case 2: s += "=="; break;
            case 3: s += "="; break;
            case 1: throw new FormatException("Invalid base64url length.");
        }
        return Convert.FromBase64String(s);
    }

    private static string HtmlEncode(string s)
        => s.Replace("&", "&amp;")
            .Replace("<", "&lt;")
            .Replace(">", "&gt;")
            .Replace("\"", "&quot;")
            .Replace("'", "&#39;");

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

    private bool TryMatchDataRoute(string[] segments, out string[] subSegments)
    {
        if (segments.Length >= 1 && segments[0].Equals("data", StringComparison.OrdinalIgnoreCase))
        {
            subSegments = segments[1..];
            return true;
        }

        if (_dataRelSegments.Length > 0 && segments.Length > _dataRelSegments.Length)
        {
            bool match = true;
            for (int i = 0; i < _dataRelSegments.Length; i++)
            {
                if (!segments[i].Equals(_dataRelSegments[i], PathCmp))
                {
                    match = false;
                    break;
                }
            }
            if (match)
            {
                subSegments = segments[_dataRelSegments.Length..];
                return true;
            }
        }

        subSegments = Array.Empty<string>();
        return false;
    }

    private static string[] ComputeNestedDataSegments(string libraryRootWithSep, string dataDirWithSep)
    {
        if (!dataDirWithSep.StartsWith(libraryRootWithSep, PathCmp)
            || dataDirWithSep.Length <= libraryRootWithSep.Length)
            return Array.Empty<string>();

        string rel = dataDirWithSep[libraryRootWithSep.Length..]
            .Trim(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (rel.Length == 0) return Array.Empty<string>();

        string[] parts = rel.Split(new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar }, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 1 && parts[0].Equals("data", StringComparison.OrdinalIgnoreCase))
            return Array.Empty<string>();
        return parts;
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
