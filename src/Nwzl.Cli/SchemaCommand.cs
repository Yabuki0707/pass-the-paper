using Nwzl.Core.Common;

namespace Nwzl.Cli;

public static class SchemaCommand
{
    public static int Run(CliArgs cli)
    {
        string? filter = cli.GetString("command")?.Trim().ToLowerInvariant();
        var commands = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase)
        {
            ["init"] = new { flags = new[] { "--dir <path>", "--force", "--json" }, mutatesDisk = true },
            ["doctor"] = new { flags = new[] { "--config <path>", "--offline", "--json" }, mutatesDisk = false },
            ["run"] = new { flags = new[] { "--config <path>", "--dry-run", "--stop-on-quota", "--post-pipeline", "--json" }, mutatesDisk = true },
            ["stop"] = new { flags = new[] { "--config <path>", "--timeout <sec>", "--json" }, mutatesDisk = true },
            ["status"] = new { flags = new[] { "--config <path>", "--tail <n>", "--json" }, mutatesDisk = false },
            ["lanes"] = new { subcommands = new[] { "list", "probe", "restart" }, flags = new[] { "--config <path>", "--lane <name>", "--json" }, mutatesDisk = false },
            ["archive"] = new { subcommands = new[] { "build" }, flags = new[] { "--config <path>", "--json" }, mutatesDisk = true },
            ["title"] = new { subcommands = new[] { "run", "apply", "status" }, flags = new[] { "--config <path>", "--apply-only", "--dry-run", "--preview-llm", "--limit <n>", "--only <kw>", "--force", "--json" }, mutatesDisk = true },
            ["manifest"] = new { subcommands = new[] { "build" }, flags = new[] { "--config <path>", "--incremental", "--force", "--no-sprites", "--json" }, mutatesDisk = true },
            ["serve"] = new { flags = new[] { "--config <path>", "--host <h>", "--port <n>", "--allow-lan", "--https-pfx <path>", "--json" }, mutatesDisk = false },
            ["pipeline"] = new { flags = new[] { "--config <path>", "--dry-run", "--apply-only", "--no-sprites", "--json" }, mutatesDisk = true },
        };

        var exitCodes = new Dictionary<string, int>
        {
            ["ok"] = ExitCodes.Ok,
            ["genericError"] = ExitCodes.GenericError,
            ["locked"] = ExitCodes.Locked,
            ["authExpired"] = ExitCodes.AuthExpired,
            ["quotaExhausted"] = ExitCodes.QuotaExhausted,
            ["partialFailure"] = ExitCodes.PartialFailure,
            ["networkError"] = ExitCodes.NetworkError,
            ["configError"] = ExitCodes.ConfigError,
            ["dependencyMissing"] = ExitCodes.DependencyMissing,
            ["interrupted"] = ExitCodes.Interrupted,
        };

        var envVars = new[]
        {
            "NWZL_API_PROXY",
            "NWZL_LLM_API_KEY",
            "NWZL_LLM_BASE_URL",
            "NWZL_LLM_MODEL",
            "NWZL_SERVER_PFX_PASSWORD",
            "NWZL_FFMPEG_DIR",
        };

        object selected = !string.IsNullOrEmpty(filter) && commands.TryGetValue(filter, out var c)
            ? new { command = filter, spec = c, exitCodes, envVars }
            : new { version = Program.Version, schemaVersion = JsonEnvelope<object>.CurrentSchemaVersion, commands, exitCodes, envVars };

        Program.EmitJson(JsonEnvelope<object>.Success("schema", selected), cli.Compact);
        return ExitCodes.Ok;
    }
}
