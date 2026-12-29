namespace Nwzl.Cli;

/// <summary>Minimal, predictable CLI argument parser supporting flags, values, and positional subcommands.</summary>
public sealed class CliArgs
{
    public string Command { get; }
    public IReadOnlyList<string> Positionals { get; }
    private readonly Dictionary<string, string?> _flags;

    private CliArgs(string command, List<string> positionals, Dictionary<string, string?> flags)
    {
        Command = command;
        Positionals = positionals;
        _flags = flags;
    }

    public static CliArgs Parse(string[] args)
    {
        if (args.Length == 0)
            return new CliArgs("help", new List<string>(), new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase));

        string command = args[0].Trim().ToLowerInvariant();
        var positionals = new List<string>();
        var flags = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);

        for (int i = 1; i < args.Length; i++)
        {
            string token = args[i];
            if (token.StartsWith("--", StringComparison.Ordinal))
            {
                string raw = token[2..];
                int eq = raw.IndexOf('=');
                if (eq >= 0)
                {
                    flags[raw[..eq]] = raw[(eq + 1)..];
                }
                else if (IsValueFlag(raw) && i + 1 < args.Length)
                {
                    flags[raw] = args[++i];
                }
                else
                {
                    flags[raw] = null;
                }
            }
            else if (token.StartsWith('-') && token.Length == 2)
            {
                string shortKey = token[1] switch
                {
                    'c' => "config",
                    'h' => "help",
                    'p' => "port",
                    _ => token[1..],
                };
                if (IsValueFlag(shortKey) && i + 1 < args.Length)
                    flags[shortKey] = args[++i];
                else
                    flags[shortKey] = null;
            }
            else
            {
                positionals.Add(token);
            }
        }

        return new CliArgs(command, positionals, flags);
    }

    private static bool IsValueFlag(string name) => name.ToLowerInvariant() switch
    {
        "config" or "dir" or "limit" or "only" or "tail" or "timeout"
            or "lane" or "host" or "port" or "https-pfx" or "command"
            or "url" or "file" or "source" or "from-file"
            or "pin" or "pwa-disguise" or "pwa-name"
            or "out" or "crf" or "max-height" or "audio-bitrate" or "concurrency" or "report"
            or "trash-dir" or "log" => true,
        _ => false,
    };

    public bool HasFlag(string name) => _flags.ContainsKey(name);
    public string? GetString(string name) => _flags.TryGetValue(name, out var val) ? val : null;

    public int? GetInt(string name)
    {
        string? raw = GetString(name);
        return int.TryParse(raw, out int v) ? v : null;
    }

    public string GetSubcommand(string defaultSub)
        => Positionals.Count > 0 ? Positionals[0].Trim().ToLowerInvariant() : defaultSub;

    public string ResolveConfigPath()
    {
        string? explicitPath = GetString("config");
        if (!string.IsNullOrWhiteSpace(explicitPath))
            return Path.GetFullPath(explicitPath);

        string cwd = Directory.GetCurrentDirectory();
        string nwzl = Path.Combine(cwd, "nwzl.json");
        if (File.Exists(nwzl)) return nwzl;

        string legacy = Path.Combine(cwd, "pkdl.json");
        if (File.Exists(legacy)) return legacy;

        return nwzl;
    }

    public bool Json => HasFlag("json");
    public bool Compact => HasFlag("compact");
}
