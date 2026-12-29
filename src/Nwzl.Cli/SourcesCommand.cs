using Nwzl.Core.Common;
using Nwzl.Core.Config;
using Nwzl.Core.Sources;

namespace Nwzl.Cli;

public static class SourcesCommand
{
    public static async Task<int> RunAsync(string cfgPath, CliArgs cli)
    {
        var cfg = NwzlConfig.Load(cfgPath);
        string sub = cli.GetSubcommand("list");

        using var http = new HttpClient();
        var registry = SourceRegistry.CreateDefault(cfg, pikpakGateway: null, httpClient: http);

        if (sub == "list")
        {
            var items = registry.Sources.Select(s =>
            {
                bool enabled = s is not ExternalResolverSource ext || ext.Enabled;
                string[] prefixes = s is ExternalResolverSource e ? e.UrlPrefixes.ToArray()
                    : s is PikPakDownloadSource ? new[] { "pikpak://", "https://mypikpak.com/" }
                    : new[] { "http://", "https://" };
                return new { name = s.Name, kind = s.Kind, enabled, urlPrefixes = prefixes };
            }).ToList();

            var data = new
            {
                defaultSource = cfg.DefaultSource,
                pikpakConfigured = !string.IsNullOrWhiteSpace(cfg.ShareId),
                sources = items,
            };

            if (cli.Json)
                Program.EmitJson(JsonEnvelope<object>.Success("sources list", data, $"{items.Count} source(s) registered (plus pikpak when running)"), cli.Compact);
            else
            {
                Console.WriteLine($"defaultSource: {cfg.DefaultSource}");
                Console.WriteLine("  - pikpak (kind=pikpak, built-in; active in `nwzl run`)");
                foreach (var it in items)
                    Console.WriteLine($"  - {it.name} (kind={it.kind}, enabled={it.enabled}) prefixes=[{string.Join(", ", it.urlPrefixes)}]");
            }
            return ExitCodes.Ok;
        }

        if (sub == "resolve")
        {
            string? url = cli.GetString("url");
            string? file = cli.GetString("file");
            string? preferred = cli.GetString("source") ?? cfg.DefaultSource;

            var urls = new List<string>();
            if (!string.IsNullOrWhiteSpace(url)) urls.Add(url.Trim());
            if (!string.IsNullOrWhiteSpace(file))
            {
                string full = Path.GetFullPath(file);
                if (!File.Exists(full))
                    throw new FileNotFoundException($"URL list file not found: {full}", full);
                foreach (var line in await File.ReadAllLinesAsync(full).ConfigureAwait(false))
                {
                    string t = line.Trim();
                    if (t.Length == 0 || t.StartsWith('#')) continue;
                    urls.Add(t);
                }
            }

            if (urls.Count == 0)
            {
                const string msg = "provide --url <uri> or --file <path>";
                if (cli.Json) Program.EmitJson(JsonEnvelope<object>.Failure("sources resolve", ExitCodes.ConfigError, msg, "missing_url"), cli.Compact);
                else Console.Error.WriteLine($"ERROR: {msg}");
                return ExitCodes.ConfigError;
            }

            var resolved = new List<object>();
            int failed = 0;
            foreach (var u in urls)
            {
                try
                {
                    var src = registry.Resolve(u, preferred);
                    if (src is null)
                        throw new InvalidDataException($"No source handler matched URL: {MaskUrlForOutput(u)}");
                    var item = SourceItem.FromUrl(u);
                    var r = await src.ResolveAsync(item).ConfigureAwait(false);
                    resolved.Add(new
                    {
                        ok = true,
                        source = src.Name,
                        kind = src.Kind,
                        input = MaskUrlForOutput(u),
                        fileName = r.FileName,
                        size = r.Size,
                        supportsRange = r.SupportsRange,
                        headerCount = r.Headers?.Count ?? 0,
                        expiresAt = r.ExpiresAt,
                    });
                }
                catch (Exception ex)
                {
                    failed++;
                    resolved.Add(new
                    {
                        ok = false,
                        input = MaskUrlForOutput(u),
                        error = ex.Message,
                    });
                }
            }

            int exitCode = failed == 0 ? ExitCodes.Ok
                : failed == urls.Count ? ExitCodes.NetworkError
                : ExitCodes.PartialFailure;
            var payload = new { total = urls.Count, failed, items = resolved };
            if (cli.Json)
            {
                var env = exitCode == ExitCodes.Ok
                    ? JsonEnvelope<object>.Success("sources resolve", payload, $"resolved {urls.Count}/{urls.Count}")
                    : JsonEnvelope<object>.Failure("sources resolve", exitCode, $"{failed}/{urls.Count} failed", "resolve_failed", payload);
                Program.EmitJson(env, cli.Compact);
            }
            else
            {
                Console.WriteLine($"resolved {urls.Count - failed}/{urls.Count}");
                foreach (var entry in resolved)
                    Console.WriteLine("  " + System.Text.Json.JsonSerializer.Serialize(entry));
            }
            return exitCode;
        }

        string errMsg = $"unknown sources subcommand: {sub}";
        if (cli.Json) Program.EmitJson(JsonEnvelope<object>.Failure("sources", ExitCodes.ConfigError, errMsg, "unknown_subcommand"), cli.Compact);
        else Console.Error.WriteLine($"ERROR: {errMsg}");
        return ExitCodes.ConfigError;
    }

    private static string MaskUrlForOutput(string raw)
    {
        if (!Uri.TryCreate(raw, UriKind.Absolute, out var uri)) return raw;
        return string.IsNullOrEmpty(uri.Query)
            ? uri.GetLeftPart(UriPartial.Path)
            : uri.GetLeftPart(UriPartial.Path) + "?***";
    }
}
