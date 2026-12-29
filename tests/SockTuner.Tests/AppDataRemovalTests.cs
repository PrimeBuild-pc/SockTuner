using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using SockTuner.Persistence;

namespace SockTuner.Tests;

[CollectionDefinition(nameof(SockTunerProcessCollection))]
public sealed class SockTunerProcessCollection;

[Collection(nameof(SockTunerProcessCollection))]
public sealed class AppDataRemovalTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"removal-test-{Guid.NewGuid():N}");

    [Fact]
    public void ScriptRemovesOnlyWhatSockTunerCreated()
    {
        var publisher = Directory.CreateDirectory(Path.Combine(_root, "Local", "PrimeBuild")).FullName;
        var sharedPublisher = Directory.CreateDirectory(Path.Combine(_root, "Shared", "PrimeBuild")).FullName;
        var temp = Directory.CreateDirectory(Path.Combine(_root, "Temp")).FullName;
        var program = Directory.CreateDirectory(Path.Combine(_root, "Program's folder")).FullName;
        var sharedProgram = Directory.CreateDirectory(Path.Combine(_root, "Downloads")).FullName;

        Write(publisher, @"SockTuner\Logs\SockTuner.jsonl");
        Write(publisher, @"SockTuner\TransactionAudit\a.json");
        Write(sharedPublisher, @"SockTuner\Settings\preferences.json");
        Write(sharedPublisher, @"ThreadPilot\settings.json");
        Write(temp, $"socktuner-dpcisr-{Guid.NewGuid():N}.etl");
        Write(temp, "socktuner-my-report.json");
        Write(temp, "other-app.tmp");
        Write(temp, Path.Combine(".net", "SockTuner", "abc", "SockTuner.dll"));
        Write(temp, Path.Combine(".net", "SockTuner.UdpResponder", "def", "native.dll"));
        var files = new[] { "SockTuner.exe", "LICENSE", "CHANGELOG.md", @"UdpResponder\README.md" };
        foreach (var file in files)
        {
            Write(program, file);
            Write(sharedProgram, file);
        }
        WriteManifest(program, files);
        WriteManifest(sharedProgram, files);

        Write(sharedProgram, "my-report.json");
        File.WriteAllText(Path.Combine(sharedProgram, "LICENSE"), "License for an unrelated project");

        var dedicated = Run(AppDataRemoval.BuildScript(int.MaxValue, publisher, temp, program,
            Hash(program, "SockTuner.exe")));
        Assert.True(dedicated.ExitCode == 0, dedicated.Error);
        var shared = Run(AppDataRemoval.BuildScript(int.MaxValue, sharedPublisher, temp, sharedProgram,
            Hash(sharedProgram, "SockTuner.exe")));
        Assert.Equal(1, shared.ExitCode);
        Assert.Contains("LICENSE", shared.Error);

        Assert.Empty(Directory.GetFileSystemEntries(publisher));
        Assert.False(Directory.Exists(Path.Combine(sharedPublisher, "SockTuner")));
        Assert.True(File.Exists(Path.Combine(sharedPublisher, @"ThreadPilot\settings.json")));
        Assert.Empty(Directory.GetFileSystemEntries(Path.Combine(temp, ".net")));
        Assert.Equal([".net", "other-app.tmp", "socktuner-my-report.json"], Directory.GetFileSystemEntries(temp)
            .Select(Path.GetFileName).Order(StringComparer.Ordinal));
        Assert.Empty(Directory.GetFileSystemEntries(program));
        Assert.Equal(["LICENSE", "my-report.json"], Directory.GetFileSystemEntries(sharedProgram)
            .Select(Path.GetFileName).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void ScriptKeepsUnverifiedOrLockedFilesAndReportsThem()
    {
        var temp = Directory.CreateDirectory(Path.Combine(_root, "Temp")).FullName;
        var publisher = Path.Combine(_root, "Local", "PrimeBuild");
        var program = Path.Combine(_root, "Downloads");
        Write(program, "SockTuner.exe");
        Write(program, "CHANGELOG.md");
        var script = AppDataRemoval.BuildScript(int.MaxValue, publisher, temp, program, Hash(program, "SockTuner.exe"));

        var changelog = Path.Combine(program, "CHANGELOG.md");
        WriteManifest(program, ["CHANGELOG.md"]);
        using (File.Open(changelog, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var result = Run(script);
            Assert.Equal(1, result.ExitCode);
            Assert.Contains("CHANGELOG.md", result.Error);
            Assert.True(File.Exists(Path.Combine(program, "SockTuner.exe")));
        }

        File.Delete(Path.Combine(program, AppDataRemoval.PackageManifest));
        var legacy = Run(script);
        Assert.Equal(1, legacy.ExitCode);
        Assert.Contains("could not be verified", legacy.Error);
        Assert.True(File.Exists(changelog));
        Assert.False(File.Exists(Path.Combine(program, "SockTuner.exe")));
    }

    [Fact]
    public void ScriptKeepsProgramFilesWhenNotAsked()
    {
        var script = AppDataRemoval.BuildScript(1, @"C:\Users\a\AppData\Local\PrimeBuild", @"C:\Temp", null);

        Assert.DoesNotContain("SockTuner.exe", script);
        Assert.Contains(@"'C:\Users\a\AppData\Local\PrimeBuild\SockTuner'", script);
    }

    [Fact]
    public void ScriptRemovesOnlyTheStartupTaskItNames()
    {
        var temp = Directory.CreateDirectory(Path.Combine(_root, "Temp")).FullName;
        var publisher = Path.Combine(_root, "Local", "PrimeBuild");
        var removed = Path.Combine(_root, "removed.txt");
        // Functions take precedence over cmdlets, so this never reaches the real Task Scheduler.
        var stubs = $$"""
            function Get-ScheduledTask { [pscustomobject]@{ TaskName = 'SockTuner startup S-1' }; [pscustomobject]@{ TaskName = 'Other' } }
            function Unregister-ScheduledTask { param($InputObject, [switch] $Confirm) Add-Content -LiteralPath '{{removed}}' -Value $InputObject.TaskName }

            """;

        var result = Run(stubs + AppDataRemoval.BuildScript(int.MaxValue, publisher, temp, null,
            startupTaskName: "SockTuner startup S-1"));

        Assert.True(result.ExitCode == 0, result.Error);
        Assert.Equal(["SockTuner startup S-1"], File.ReadAllLines(removed));
        Assert.DoesNotContain("ScheduledTask", AppDataRemoval.BuildScript(1, publisher, temp, null));
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    private static void Write(string directory, string relative)
    {
        var path = Path.Combine(directory, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "x");
    }

    private static void WriteManifest(string directory, string[] files) => File.WriteAllLines(
        Path.Combine(directory, AppDataRemoval.PackageManifest),
        ["SockTuner portable package 1", .. files.Select(file => $"{Hash(directory, file)}  {file}")]);

    private static string Hash(string directory, string file) =>
        Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(Path.Combine(directory, file))));

    private static (int ExitCode, string Error) Run(string script)
    {
        var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
        using var process = Process.Start(new ProcessStartInfo("powershell.exe", $"-NoProfile -NonInteractive -EncodedCommand {encoded}")
        {
            UseShellExecute = false,
            RedirectStandardError = true,
            CreateNoWindow = true
        })!;
        Assert.True(process.WaitForExit(60_000));
        return (process.ExitCode, process.StandardError.ReadToEnd());
    }
}
