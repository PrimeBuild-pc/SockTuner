using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using SockTuner.Services;

namespace SockTuner.Persistence;

/// <summary>
/// Removes everything SockTuner created on this PC. The portable release has no uninstaller, so
/// Preferences offers this instead. Deletion runs in a hidden PowerShell after the app exits,
/// because the running executable and its open log cannot delete themselves.
/// </summary>
public static class AppDataRemoval
{
    internal const string PackageManifest = "SockTuner-package.sha256";

    internal static string PublisherDirectory { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PrimeBuild");

    /// <summary>
    /// The script that waits for <paramref name="processId"/> to exit, then deletes the data folder,
    /// SockTuner's temporary files, the single-file extraction folders and, when given, the start-with-Windows task and the package files in <paramref name="programDirectory"/>.
    /// The shared roots and the directory chosen for extraction are left in place.
    /// </summary>
    internal static string BuildScript(int processId, string publisherDirectory, string tempDirectory,
        string? programDirectory, string? executableHash = null, bool showFailure = false, string? startupTaskName = null)
    {
        var data = Path.Combine(publisherDirectory, "SockTuner");
        var script = new StringBuilder()
            .AppendLine("$ErrorActionPreference = 'Stop'")
            .AppendLine("$problems = [Collections.Generic.List[string]]::new()")
            .AppendLine("$preserved = [Collections.Generic.List[string]]::new()")
            .AppendLine($$"""
                function Invoke-Cleanup([scriptblock] $action) {
                    try { & $action } catch { $problems.Add($_.Exception.Message) }
                }
                function Assert-PlainPath([string] $path) {
                    for ($current = $path; $current; $current = [IO.Path]::GetDirectoryName($current)) {
                        if (-not (Test-Path -LiteralPath $current)) { continue }
                        if ((Get-Item -LiteralPath $current -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) {
                            throw "Linked path was preserved: $current"
                        }
                    }
                }
                function Remove-OwnedTree([string] $path) {
                    Assert-PlainPath $path
                    if (-not (Test-Path -LiteralPath $path -PathType Container)) { return }
                    foreach ($item in Get-ChildItem -LiteralPath $path -Force) {
                        Assert-PlainPath $item.FullName
                        if ($item.PSIsContainer) { Remove-OwnedTree $item.FullName }
                        else { Remove-Item -LiteralPath $item.FullName -Force }
                    }
                    Remove-Item -LiteralPath $path -Force
                }
                function Remove-EmptyDirectory([string] $path) {
                    Assert-PlainPath $path
                    if ((Test-Path -LiteralPath $path -PathType Container) -and
                        -not (Get-ChildItem -LiteralPath $path -Force | Select-Object -First 1)) {
                        Remove-Item -LiteralPath $path -Force
                    }
                }
                Invoke-Cleanup {
                    $app = Get-Process -Id {{processId}} -ErrorAction SilentlyContinue
                    if ($app) { Wait-Process -InputObject $app -Timeout 60 }
                    if (Get-Process -Name 'SockTuner','SockTuner.UdpResponder' -ErrorAction SilentlyContinue) {
                        throw 'Close all SockTuner and UDP responder windows and retry the removal.'
                    }
                }
                if ($problems.Count -eq 0) {
                Invoke-Cleanup {
                    Assert-PlainPath {{Quote(tempDirectory)}}
                    Get-ChildItem -LiteralPath {{Quote(tempDirectory)}} -Filter 'socktuner-dpcisr-*.etl' -Force -File |
                        Where-Object Name -Match '^socktuner-dpcisr-[0-9a-f]{32}\.etl$' | ForEach-Object {
                            Assert-PlainPath $_.FullName
                            Remove-Item -LiteralPath $_.FullName -Force
                        }
                }
                """);
        if (startupTaskName is not null)
        {
            script.AppendLine($$"""
                Invoke-Cleanup {
                    Get-ScheduledTask -TaskPath '\' | Where-Object TaskName -eq {{Quote(startupTaskName)}} |
                        ForEach-Object { Unregister-ScheduledTask -InputObject $_ -Confirm:$false }
                }
                """);
        }
        var bundles = Path.Combine(tempDirectory, ".net");
        foreach (var app in new[] { "SockTuner", "SockTuner.UdpResponder" })
        {
            script.AppendLine($"Invoke-Cleanup {{ Remove-OwnedTree {Quote(Path.Combine(bundles, app))} }}");
        }

        script.AppendLine($"Invoke-Cleanup {{ Remove-OwnedTree {Quote(data)} }}");
        if (programDirectory is not null)
        {
            script.AppendLine($$"""
                if ($problems.Count -eq 0) {
                Invoke-Cleanup {
                    function Read-FileHash([string] $path) {
                        $sha = [Security.Cryptography.SHA256]::Create()
                        try {
                            $stream = [IO.File]::OpenRead($path)
                            try { [BitConverter]::ToString($sha.ComputeHash($stream)).Replace('-', '') }
                            finally { $stream.Dispose() }
                        } finally { $sha.Dispose() }
                    }
                    $program = {{Quote(programDirectory)}}
                    $manifest = Join-Path $program '{{PackageManifest}}'
                    Assert-PlainPath $manifest
                    $hashes = @{}
                    $hasManifest = Test-Path -LiteralPath $manifest -PathType Leaf
                    if ($hasManifest) {
                        $lines = @(Get-Content -LiteralPath $manifest)
                        if ($lines[0] -ne 'SockTuner portable package 1') {
                            throw "Unrecognized SockTuner package manifest: $manifest"
                        }
                        foreach ($line in $lines | Select-Object -Skip 1) {
                            if ($line -match '^([0-9a-f]{64})  (.+)$') { $hashes[$Matches[2]] = $Matches[1] }
                        }
                    }
                    foreach ($name in @('RELEASE-NOTES.md','CHANGELOG.md','LICENSE','UNSIGNED-BUILD.txt',
                            'UdpResponder\SockTuner.UdpResponder.exe','UdpResponder\README.md')) {
                        $file = Join-Path $program $name
                        if (-not (Test-Path -LiteralPath $file -PathType Leaf)) { continue }
                        Invoke-Cleanup {
                            Assert-PlainPath $file
                            if ($hashes.ContainsKey($name) -and (Read-FileHash $file) -eq $hashes[$name]) {
                                Remove-Item -LiteralPath $file -Force
                            } else { $preserved.Add($file) }
                        }
                    }
                    if ($problems.Count -eq 0) {
                        $exe = Join-Path $program 'SockTuner.exe'
                        Assert-PlainPath $exe
                        if ((Test-Path -LiteralPath $exe -PathType Leaf) -and
                            (Read-FileHash $exe) -eq {{Quote(executableHash ?? string.Empty)}}) {
                            Remove-Item -LiteralPath $exe -Force
                        } else { $preserved.Add($exe) }
                        if ($hasManifest) {
                            Remove-EmptyDirectory (Join-Path $program 'UdpResponder')
                            Remove-Item -LiteralPath $manifest -Force
                        }
                    }
                }
                }
                """);
        }

        return script.AppendLine("}")
            .AppendLine("if ($preserved.Count) { $problems.Add(\"Files kept because they could not be verified as part of this package:`n\" + ($preserved -join [Environment]::NewLine)) }")
            .AppendLine("if ($problems.Count) {")
            .AppendLine("$message = $problems -join ([Environment]::NewLine + [Environment]::NewLine)")
            .AppendLine(showFailure
                ? "Add-Type -AssemblyName PresentationFramework; [void][System.Windows.MessageBox]::Show($message, 'SockTuner removal', 'OK', 'Warning')"
                : "[Console]::Error.WriteLine($message)")
            .AppendLine("exit 1")
            .AppendLine("}")
            .ToString();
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
        string? executableHash = null;
        if (programDirectory is not null)
        {
            using var runningExecutable = File.OpenRead(executable!);
            executableHash = Convert.ToHexString(SHA256.HashData(runningExecutable));
        }
        var script = BuildScript(Environment.ProcessId, PublisherDirectory, Path.GetTempPath(), programDirectory,
            executableHash, showFailure: true, startupTaskName: StartupTask.Name);
        var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
        var powerShell = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System),
            "WindowsPowerShell", "v1.0", "powershell.exe");
        using var cleanup = Process.Start(new ProcessStartInfo(powerShell,
            $"-NoProfile -NonInteractive -Sta -WindowStyle Hidden -EncodedCommand {encoded}")
        {
            UseShellExecute = false,
            CreateNoWindow = true
        }) ?? throw new InvalidOperationException("The removal process could not be started.");
    }

    private static string Quote(string path) => $"'{path.Replace("'", "''", StringComparison.Ordinal)}'";
}
