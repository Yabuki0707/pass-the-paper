using Nwzl.Core.Common;
using Nwzl.Core.Config;
using Nwzl.Core.Lanes;

namespace Nwzl.Cli;

public static class InitCommand
{
    public static int Run(CliArgs cli)
    {
        string targetDir = Path.GetFullPath(cli.GetString("dir") ?? Directory.GetCurrentDirectory());
        bool force = cli.HasFlag("force");
        Directory.CreateDirectory(targetDir);

        string cfgPath = Path.Combine(targetDir, "nwzl.json");
        string linksPath = Path.Combine(targetDir, "links.json");
        string dupsPath = Path.Combine(targetDir, "duplicates.json");
        string promptPath = Path.Combine(targetDir, "prompt.md");

        var created = new List<string>();
        var skipped = new List<string>();

        if (!File.Exists(cfgPath) || force)
        {
            var cfg = new NwzlConfig
            {
                ShareId = "YOUR_SHARE_ID",
                OutDir = "downloads/CategoryA",
                LibraryRoot = "downloads",
                LinksFile = "links.json",
                StateFile = "nwzl_state.json",
                EventsFile = "nwzl_events.jsonl",
                StatusFile = "status.json",
                DuplicatesFile = "duplicates.json",
                ArchiveFile = "download_archive.json",
                ArchiveCsvFile = "download_archive.csv",
                ShareTimesFile = "share_times.json",
                ApiProxy = "",
                Lanes = new List<LaneConfig>
                {
                    new("direct", "direct", "", null, 4, Enabled: true),
                },
                TitlePipeline = new TitlePipelineConfig
                {
                    BaseUrl = "https://api.example.com/v1",
                    Model = "gpt-4o-mini",
                    PromptFile = "prompt.md",
                },
                Server = new ServerConfig
                {
                    Host = "127.0.0.1",
                    Port = 8080,
                    WebRoot = "web",
                    AllowLan = false,
                },
            };
            AtomicFile.WriteJson(cfgPath, cfg);
            created.Add(cfgPath);
        }
        else skipped.Add(cfgPath);

        if (!File.Exists(linksPath) || force)
        {
            AtomicFile.WriteAllText(linksPath, """
            {
              "shareId": "YOUR_SHARE_ID",
              "shareName": "Sample Archive",
              "files": []
            }
            """);
            created.Add(linksPath);
        }
        else skipped.Add(linksPath);

        if (!File.Exists(dupsPath) || force)
        {
            AtomicFile.WriteAllText(dupsPath, """
            {
              "shareId": "YOUR_SHARE_ID",
              "groups": []
            }
            """);
            created.Add(dupsPath);
        }
        else skipped.Add(dupsPath);

        if (!File.Exists(promptPath) || force)
        {
            AtomicFile.WriteAllText(promptPath, """
            # Custom Title Curation Prompt

            Provide concise, factual Chinese or English titles and short summaries based strictly on the sampled video frames.
            Return JSON with keys: `title`, `summary`, `evidence`.
            """);
            created.Add(promptPath);
        }
        else skipped.Add(promptPath);

        var data = new { directory = targetDir, created, skipped };
        if (cli.Json)
            Program.EmitJson(JsonEnvelope<object>.Success("init", data, $"initialized {created.Count} file(s)"), cli.Compact);
        else
        {
            foreach (var f in created) Console.WriteLine($"created  {f}");
            foreach (var f in skipped) Console.WriteLine($"exists   {f}");
        }
        return ExitCodes.Ok;
    }
}
