using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Nwzl.Core.Common;
using Nwzl.Core.Config;

namespace Nwzl.Core.Sources;

/// <summary>
/// Download source backed by a user-configured external resolver executable.
/// Invokes the process strictly via <see cref="ProcessStartInfo.ArgumentList"/> (never shell interpolation),
/// enforces timeout, parses the JSON output contract, and masks secrets in all error messages.
/// </summary>
public sealed class ExternalResolverSource : IDownloadSource
{
    public const string SourceKind = "external";

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNameCaseInsensitive = true,
        NumberHandling = JsonNumberHandling.AllowReadingFromString,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    private sealed class ResolverPayload
    {
        public string? Url { get; set; }
        public string? FileName { get; set; }
        public long Size { get; set; }
        public Dictionary<string, string?>? Headers { get; set; }
        public bool? SupportsRange { get; set; }
    }

    private readonly ExternalResolverConfig _config;
    private readonly Func<ProcessStartInfo, TimeSpan, CancellationToken, Task<ProcessResult>> _runner;
    private readonly string[] _prefixes;
    private readonly string[] _secretValues;

    public string Name { get; }
    public string Kind => SourceKind;
    public bool Enabled => _config.Enabled;
    public IReadOnlyList<string> UrlPrefixes => _prefixes;

    public ExternalResolverSource(
        ExternalResolverConfig config,
        Func<ProcessStartInfo, TimeSpan, CancellationToken, Task<ProcessResult>>? runner = null)
    {
        _config = config ?? throw new ArgumentNullException(nameof(config));
        if (string.IsNullOrWhiteSpace(config.Name))
            throw new ArgumentException("External resolver name is required.", nameof(config));

        Name = config.Name.Trim();
        _runner = runner ?? RunProcessAsync;
        _prefixes = (config.UrlPrefixes ?? new List<string>())
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Select(p => p.Trim())
            .ToArray();
        _secretValues = (config.Env?.Values ?? Enumerable.Empty<string>())
            .Where(v => !string.IsNullOrEmpty(v) && v.Length >= 4)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
    }

    public bool CanHandle(string input) => GetMatchPrefixLength(input) >= 0;

    /// <summary>Returns the length of the longest matching URL prefix, or -1 if this resolver does not match.</summary>
    public int GetMatchPrefixLength(string input)
    {
        if (!_config.Enabled || string.IsNullOrWhiteSpace(input) || _prefixes.Length == 0)
            return -1;

        string trimmed = input.Trim();
        int best = -1;
        foreach (string prefix in _prefixes)
        {
            if (trimmed.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && prefix.Length > best)
                best = prefix.Length;
        }
        return best;
    }

    public async Task<ResolvedDownload> ResolveAsync(SourceItem item, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (!_config.Enabled)
            throw new InvalidOperationException($"External resolver '{Name}' is disabled.");
        if (string.IsNullOrWhiteSpace(_config.Executable))
            throw new InvalidOperationException($"External resolver '{Name}' has no executable configured.");

        string input = !string.IsNullOrWhiteSpace(item.RawInput) ? item.RawInput.Trim() : item.Id.Trim();
        if (input.Length == 0)
            throw new ArgumentException("SourceItem must supply RawInput or Id.", nameof(item));
        if (input.Contains('\0'))
            throw new ArgumentException("Resolver input must not contain null characters.", nameof(item));

        var psi = BuildStartInfo(input);
        int timeoutSeconds = _config.TimeoutSeconds > 0 ? _config.TimeoutSeconds : 30;
        var timeout = TimeSpan.FromSeconds(timeoutSeconds);

        ProcessResult result;
        try
        {
            result = await _runner(psi, timeout, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (TimeoutException)
        {
            throw;
        }
        catch (Exception ex)
        {
            string maskedErr = SourceHelpers.MaskSecrets(ex.Message, _secretValues);
            throw new InvalidOperationException($"Failed to execute external resolver '{Name}': {maskedErr}");
        }

        if (result.TimedOut)
        {
            string maskedInput = SourceHelpers.MaskUrl(input, _secretValues);
            throw new TimeoutException($"External resolver '{Name}' timed out after {timeoutSeconds}s for {maskedInput}");
        }

        if (result.ExitCode != 0)
        {
            string errDetail = string.IsNullOrWhiteSpace(result.StdErr) ? "no stderr output" : result.StdErr.Trim();
            if (errDetail.Length > 500) errDetail = errDetail[..500];
            string maskedErr = SourceHelpers.MaskSecrets(errDetail, _secretValues);
            throw new InvalidOperationException($"External resolver '{Name}' exited with code {result.ExitCode}: {maskedErr}");
        }

        if (string.IsNullOrWhiteSpace(result.StdOut))
        {
            string maskedInput = SourceHelpers.MaskUrl(input, _secretValues);
            throw new InvalidDataException($"External resolver '{Name}' returned empty output for {maskedInput}");
        }

        ResolverPayload? payload;
        try
        {
            payload = JsonSerializer.Deserialize<ResolverPayload>(result.StdOut, JsonOpts);
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException(
                $"External resolver '{Name}' returned invalid JSON (line {ex.LineNumber}, pos {ex.BytePositionInLine}).");
        }

        if (payload is null || string.IsNullOrWhiteSpace(payload.Url))
            throw new InvalidDataException($"External resolver '{Name}' JSON response is missing 'url'.");

        string resolvedUrl = payload.Url.Trim();
        if (!Uri.TryCreate(resolvedUrl, UriKind.Absolute, out var uri) ||
            (!uri.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) &&
             !uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)))
        {
            throw new InvalidDataException($"External resolver '{Name}' returned a non-HTTP(S) URL.");
        }

        string fileName = SourceHelpers.SanitizeFileName(payload.FileName);
        if (fileName.Length == 0) fileName = SourceHelpers.SanitizeFileName(item.Name);
        if (fileName.Length == 0) fileName = SourceHelpers.FileNameFromUrl(uri.ToString());
        if (fileName.Length == 0) fileName = "download";

        long size = payload.Size > 0 ? payload.Size : (item.Size > 0 ? item.Size : 0);
        IReadOnlyDictionary<string, string>? headers = SanitizeHeaders(payload.Headers);
        bool supportsRange = payload.SupportsRange ?? true;

        return new ResolvedDownload(
            Url: resolvedUrl,
            FileName: fileName,
            Size: size,
            Headers: headers,
            SupportsRange: supportsRange);
    }

    public async Task<ResolvedDownload?> RefreshAsync(
        SourceItem item, ResolvedDownload previous, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(item.RawInput))
            return null;
        return await ResolveAsync(item, ct).ConfigureAwait(false);
    }

    internal ProcessStartInfo BuildStartInfo(string input)
    {
        var psi = new ProcessStartInfo
        {
            FileName = _config.Executable,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };

        bool replacedPlaceholder = false;
        if (_config.Args is not null)
        {
            foreach (string arg in _config.Args)
            {
                if (arg.Contains("{url}", StringComparison.Ordinal))
                {
                    replacedPlaceholder = true;
                    psi.ArgumentList.Add(arg.Replace("{url}", input, StringComparison.Ordinal));
                }
                else
                {
                    psi.ArgumentList.Add(arg);
                }
            }
        }
        if (!replacedPlaceholder)
            psi.ArgumentList.Add(input);

        if (_config.Env is not null)
        {
            foreach (var kv in _config.Env)
            {
                if (!string.IsNullOrEmpty(kv.Key))
                    psi.Environment[kv.Key] = kv.Value ?? "";
            }
        }

        return psi;
    }

    private static IReadOnlyDictionary<string, string>? SanitizeHeaders(Dictionary<string, string?>? raw)
    {
        if (raw is null || raw.Count == 0) return null;
        var clean = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var kv in raw)
        {
            if (string.IsNullOrWhiteSpace(kv.Key) || kv.Value is null) continue;
            string key = kv.Key.Trim();
            if (key.Contains('\r') || key.Contains('\n') || key.Contains(':')) continue;
            string value = kv.Value.Replace("\r", "", StringComparison.Ordinal).Replace("\n", "", StringComparison.Ordinal);
            clean[key] = value;
        }
        return clean.Count == 0 ? null : clean;
    }

    private static async Task<ProcessResult> RunProcessAsync(
        ProcessStartInfo psi, TimeSpan timeout, CancellationToken ct)
    {
        using var proc = new Process { StartInfo = psi };
        proc.Start();

        Task<string> stdoutTask = proc.StandardOutput.ReadToEndAsync(CancellationToken.None);
        Task<string> stderrTask = proc.StandardError.ReadToEndAsync(CancellationToken.None);

        using var timeoutCts = new CancellationTokenSource(timeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token);

        bool timedOut = false;
        try
        {
            await proc.WaitForExitAsync(linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            timedOut = true;
            TryKillTree(proc);
        }
        catch (OperationCanceledException)
        {
            TryKillTree(proc);
            throw;
        }

        string stdout = await SafeAwaitAsync(stdoutTask).ConfigureAwait(false);
        string stderr = await SafeAwaitAsync(stderrTask).ConfigureAwait(false);
        int exitCode = timedOut ? -1 : proc.ExitCode;
        return new ProcessResult(exitCode, stdout, stderr, timedOut);
    }

    private static void TryKillTree(Process proc)
    {
        try
        {
            if (!proc.HasExited)
                proc.Kill(entireProcessTree: true);
        }
        catch
        {
            // Ignore race on exit.
        }
    }

    private static async Task<string> SafeAwaitAsync(Task<string> task)
    {
        try { return await task.ConfigureAwait(false); }
        catch { return ""; }
    }
}
