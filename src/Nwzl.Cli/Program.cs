using System.Text;
using Nwzl.Core.Common;

namespace Nwzl.Cli;

public static class Program
{
    public const string Version = "1.1.5";

    public static async Task<int> Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;
        var cli = CliArgs.Parse(args);
        string cfgPath = cli.ResolveConfigPath();

        try
        {
            if (cli.Command is "help" or "-h" or "--help")
            {
                PrintHelp();
                return args.Length == 0 ? ExitCodes.ConfigError : ExitCodes.Ok;
            }

            if (cli.Command is "version" or "-v" or "--version")
            {
                if (cli.Json)
                    EmitJson(JsonEnvelope<object>.Success("version", new { version = Version, runtime = Environment.Version.ToString() }), cli.Compact);
                else
                    Console.WriteLine($"nwzl {Version}");
                return ExitCodes.Ok;
            }

            return cli.Command switch
            {
                "init" => InitCommand.Run(cli),
                "doctor" => await Doctor.RunAsync(cfgPath, cli).ConfigureAwait(false),
                "lanes" => await LanesCommand.RunAsync(cfgPath, cli).ConfigureAwait(false),
                "status" => StatusCommand.Run(cfgPath, cli),
                "run" => await RunCommand.RunAsync(cfgPath, cli).ConfigureAwait(false),
                "stop" => await StopCommand.RunAsync(cfgPath, cli).ConfigureAwait(false),
                "archive" => await MediaCommands.RunArchiveAsync(cfgPath, cli).ConfigureAwait(false),
                "title" => await MediaCommands.RunTitleAsync(cfgPath, cli).ConfigureAwait(false),
                "manifest" => await MediaCommands.RunManifestAsync(cfgPath, cli).ConfigureAwait(false),
                "transcode" => await MediaCommands.RunTranscodeAsync(cfgPath, cli).ConfigureAwait(false),
                "dedupe" => await MediaCommands.RunDedupeAsync(cfgPath, cli).ConfigureAwait(false),
                "sources" => await SourcesCommand.RunAsync(cfgPath, cli).ConfigureAwait(false),
                "serve" => await MediaCommands.RunServeAsync(cfgPath, cli).ConfigureAwait(false),
                "pipeline" => await MediaCommands.RunPipelineAsync(cfgPath, cli).ConfigureAwait(false),
                "schema" => SchemaCommand.Run(cli),
                _ => UnknownCommand(cli),
            };
        }
        catch (InvalidDataException ex)
        {
            EmitError(cli, cli.Command, ExitCodes.ConfigError, "config_error", ex.Message);
            return ExitCodes.ConfigError;
        }
        catch (FileNotFoundException ex)
        {
            EmitError(cli, cli.Command, ExitCodes.ConfigError, "file_not_found", ex.Message);
            return ExitCodes.ConfigError;
        }
        catch (OperationCanceledException)
        {
            EmitError(cli, cli.Command, ExitCodes.Interrupted, "interrupted", "operation canceled");
            return ExitCodes.Interrupted;
        }
        catch (Exception ex)
        {
            EmitError(cli, cli.Command, ExitCodes.GenericError, "unexpected_error", ex.Message);
            return ExitCodes.GenericError;
        }
    }

    public static void EmitJson<T>(JsonEnvelope<T> envelope, bool compact = false)
        => Console.WriteLine(envelope.ToJson(indented: !compact));

    private static void EmitError(CliArgs cli, string command, int exitCode, string errorCode, string message)
    {
        if (cli.Json)
            EmitJson(JsonEnvelope<object>.Failure(command, exitCode, message, errorCode), cli.Compact);
        else
            Console.Error.WriteLine($"ERROR [{errorCode}]: {message}");
    }

    private static int UnknownCommand(CliArgs cli)
    {
        EmitError(cli, cli.Command, ExitCodes.ConfigError, "unknown_command", $"unknown command: {cli.Command}");
        if (!cli.Json) PrintHelp();
        return ExitCodes.ConfigError;
    }

    private static void PrintHelp()
    {
        Console.WriteLine($"""
        nwzl {Version} — 拿我纸来 (pass-the-paper)
        Agent-first multi-lane downloader, AI curation pipeline, manifest builder & local HTTPS media server.

        USAGE:
          nwzl <command> [subcommand] [--config nwzl.json] [--json]

        COMMANDS:
          init [--dir <path>] [--force]                  Scaffold clean config & template files
          doctor [--config <path>]                       Check config, proxy, lanes, accounts, ffmpeg, disk
          run [--dry-run] [--stop-on-quota] [--post-pipeline] [--from-file <path>] [--source <name>]
                                                         Run multi-lane download supervisor or URL list download
          stop [--timeout <sec>]                         Graceful stop via stop.flag (safe PID check)
          status [--tail <n>]                            Read atomic status.json and recent JSONL events
          lanes list|probe|restart [--lane <name>]       Inspect, probe, or restart usque lanes
          sources list|resolve [--url <u>|--file <f>] [--source <name>]
                                                         Inspect or resolve pikpak/direct/external sources
          archive build                                  Build download_archive.json & .csv
          title run|apply|status|undo [--apply-only] [--dry-run] [--limit <n>] [--only <kw>] [--force] [--preview-llm] [--batch <id>] [--last <n>] [--all] [--apply]
                                                         AI vision title, optional tags, safe rename & undo pipeline
          manifest build [--incremental] [--force] [--no-sprites]
                                                         Build manifest.json, subtitles, thumbs & sprites
          transcode [--apply] [--dry-run] [--replace] [--all] [--crf <n>] [--max-height <n>] [--hwaccel <mode>] [--vaapi-device <dev>] [--out <dir>]
                                                         Repair HEVC/incompatible videos to H.264 (optional nvenc/qsv/vaapi/auto)
          dedupe [restore] [--dry-run] [--move-to-trash] [--trash-dir <dir>] [--log <path>] [--batch <id>] [--all] [--apply] [--probe-dimensions] [--fast]
                                                         Find exact duplicates, safely move to trash, or restore from log
          serve [--host <h>] [--port <n>] [--allow-lan] [--https-pfx <path>] [--pin <p>] [--pwa-disguise <mode>] [--no-qr]
                                                         Serve local media library via hardened Kestrel + PWA + QR
          pipeline [--dry-run] [--apply-only] [--no-sprites]
                                                         End-to-end run -> archive -> title -> manifest
          schema [--command <name>]                      Emit machine-readable CLI JSON contract

        COMMON FLAGS:
          --config, -c <path>   Path to nwzl.json (defaults to ./nwzl.json, fallback ./pkdl.json)
          --json                Emit uniform schemaVersion 1.0 JSON envelope
          --compact             Emit single-line JSON (use with --json)
          --help, -h            Show this help

        EXIT CODES:
          0 ok | 1 generic | 2 locked | 3 auth_expired | 4 quota_exhausted | 5 partial_failure
          6 network_error | 10 config_error | 11 dependency_missing | 130 interrupted
        """);
    }
}
