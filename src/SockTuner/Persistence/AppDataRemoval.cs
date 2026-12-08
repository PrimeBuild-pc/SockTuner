using System.Diagnostics;
using System.IO;
using System.Text;

namespace SockTuner.Persistence;

/// <summary>
/// Removes everything SockTuner created on this PC. The portable release has no uninstaller, so
/// Preferences offers this instead. Deletion runs in a hidden PowerShell after the app exits,
/// because the running executable and its open log cannot delete themselves.
/// </summary>
public static class AppDataRemoval
{
    /// <summary>Files the release archive ships next to SockTuner.exe; nothing else there is ours.</summary>
    internal static readonly string[] PackageFiles =
        ["SockTuner.exe", "RELEASE-NOTES.md", "CHANGELOG.md", "LICENSE", "UNSIGNED-BUILD.txt", @"UdpResponder\SockTuner.UdpResponder.exe", @"UdpResponder\README.md"];

    internal static string PublisherDirectory { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PrimeBuild");

    /// <summary>
    /// The script that waits for <paramref name="processId"/> to exit, then deletes the data folder,
    /// SockTuner's temporary files, the single-file extraction folders and, when given, the package files in <paramref name="programDirectory"/>.
    /// The shared PrimeBuild folder and the program folder are removed only if they end up empty.
    /// </summary>
    internal static string BuildScript(int processId, string publisherDirectory, string tempDirectory, string? programDirectory)
    {
        var data = Path.Combine(publisherDirectory, "SockTuner");
        var script = new StringBuilder()
            .AppendLine("$ErrorActionPreference = 'SilentlyContinue'")
            .AppendLine($"Wait-Process -Id {processId} -Timeout 60")
            .AppendLine($"Remove-Item -LiteralPath {Quote(data)} -Recurse -Force")
            .AppendLine($"Get-ChildItem -LiteralPath {Quote(tempDirectory)} -Filter 'socktuner-*' -Force | Remove-Item -Recurse -Force")
            .AppendLine(RemoveIfEmpty(publisherDirectory));
        // The single-file exes unpack their assemblies under %TEMP%\.net\<app name> on every start.
        var bundles = Path.Combine(tempDirectory, ".net");
        foreach (var app in new[] { "SockTuner", "SockTuner.UdpResponder" })
        {
            script.AppendLine($"Remove-Item -LiteralPath {Quote(Path.Combine(bundles, app))} -Recurse -Force");
        }

        script.AppendLine(RemoveIfEmpty(bundles));
        if (programDirectory is not null)
        {
            foreach (var file in PackageFiles)
            {
                script.AppendLine($"Remove-Item -LiteralPath {Quote(Path.Combine(programDirectory, file))} -Force");
            }

            script.AppendLine(RemoveIfEmpty(Path.Combine(programDirectory, "UdpResponder")))
                .AppendLine(RemoveIfEmpty(programDirectory));
        }

        return script.ToString();
    }

    /// <summary>Starts the removal and returns; the caller must shut the app down right after.</summary>
    public static void Start(bool includeProgramFiles)
    {
        // A dev run is hosted by dotnet.exe; only the published single-file exe is ours to delete.
        var executable = Environment.ProcessPath;
        var programDirectory = includeProgramFiles
            && executable is not null
            && string.Equals(Path.GetFileName(executable), "SockTuner.exe", StringComparison.OrdinalIgnoreCase)
                ? Path.GetDirectoryName(executable)
                : null;
        var script = BuildScript(Environment.ProcessId, PublisherDirectory, Path.GetTempPath(), programDirectory);
        var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
        Process.Start(new ProcessStartInfo("powershell.exe", $"-NoProfile -NonInteractive -WindowStyle Hidden -EncodedCommand {encoded}")
        {
            UseShellExecute = false,
            CreateNoWindow = true
        })?.Dispose();
    }

    private static string RemoveIfEmpty(string directory) =>
        $"if (-not (Get-ChildItem -LiteralPath {Quote(directory)} -Force)) {{ Remove-Item -LiteralPath {Quote(directory)} -Force }}";

    private static string Quote(string path) => $"'{path.Replace("'", "''", StringComparison.Ordinal)}'";
}
