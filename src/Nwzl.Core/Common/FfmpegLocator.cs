namespace Nwzl.Core.Common;

/// <summary>Cross-platform locator for ffmpeg / ffprobe (explicit dir -> env vars -> PATH -> common Windows installs).</summary>
public static class FfmpegLocator
{
    public static string? FindTool(string toolName, string? configuredDir = null)
    {
        string exeName = OperatingSystem.IsWindows() && !toolName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
            ? toolName + ".exe"
            : toolName;

        // 1. Explicit config directory
        if (!string.IsNullOrWhiteSpace(configuredDir))
        {
            string direct = Path.IsPathRooted(configuredDir) && File.Exists(configuredDir)
                ? configuredDir
                : Path.Combine(configuredDir, exeName);
            if (File.Exists(direct)) return Path.GetFullPath(direct);
        }

        // 2. Environment variables
        foreach (string envName in new[] { "NWZL_FFMPEG_DIR", "FFMPEG_DIR" })
        {
            string? envDir = Environment.GetEnvironmentVariable(envName);
            if (!string.IsNullOrWhiteSpace(envDir))
            {
                string candidate = Path.Combine(envDir, exeName);
                if (File.Exists(candidate)) return Path.GetFullPath(candidate);
            }
        }

        // 3. PATH
        string? pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrWhiteSpace(pathEnv))
        {
            foreach (string dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                try
                {
                    string candidate = Path.Combine(dir, exeName);
                    if (File.Exists(candidate)) return Path.GetFullPath(candidate);
                }
                catch
                {
                    // Ignore malformed PATH entries.
                }
            }
        }

        // 4. Common Windows package-manager locations
        if (OperatingSystem.IsWindows())
        {
            string localApp = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            string progFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            string progFiles86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);

            string[] candidates =
            {
                Path.Combine(localApp, "Microsoft", "WinGet", "Links", exeName),
                Path.Combine(progFiles, "ffmpeg", "bin", exeName),
                Path.Combine(progFiles86, "ffmpeg", "bin", exeName),
                Path.Combine(userProfile, "scoop", "shims", exeName),
                Path.Combine(@"C:\ProgramData\chocolatey\bin", exeName),
            };
            foreach (string c in candidates)
            {
                if (!string.IsNullOrWhiteSpace(c) && File.Exists(c))
                    return Path.GetFullPath(c);
            }
        }

        return null;
    }
}
