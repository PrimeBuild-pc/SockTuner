using System.Diagnostics;
using System.Text;
using SockTuner.Persistence;

namespace SockTuner.Tests;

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
        Write(temp, "socktuner-dpcisr-1.etl");
        Write(temp, @"socktuner-dir\x.tmp");
        Write(temp, "other-app.tmp");
        Write(temp, Path.Combine(".net", "SockTuner", "abc", "SockTuner.dll"));
        Write(temp, Path.Combine(".net", "SockTuner.UdpResponder", "def", "native.dll"));
        foreach (var file in AppDataRemoval.PackageFiles)
        {
            Write(program, file);
            Write(sharedProgram, file);
        }

        Write(sharedProgram, "my-report.json");

        Run(AppDataRemoval.BuildScript(int.MaxValue, publisher, temp, program));
        Run(AppDataRemoval.BuildScript(int.MaxValue, sharedPublisher, temp, sharedProgram));

        Assert.False(Directory.Exists(publisher));
        Assert.False(Directory.Exists(Path.Combine(sharedPublisher, "SockTuner")));
        Assert.True(File.Exists(Path.Combine(sharedPublisher, @"ThreadPilot\settings.json")));
        Assert.Equal(["other-app.tmp"], Directory.GetFileSystemEntries(temp).Select(Path.GetFileName));
        Assert.False(Directory.Exists(program));
        Assert.Equal(["my-report.json"], Directory.GetFileSystemEntries(sharedProgram).Select(Path.GetFileName));
    }

    [Fact]
    public void ScriptKeepsProgramFilesWhenNotAsked()
    {
        var script = AppDataRemoval.BuildScript(1, @"C:\Users\a\AppData\Local\PrimeBuild", @"C:\Temp", null);

        Assert.DoesNotContain("SockTuner.exe", script);
        Assert.Contains(@"'C:\Users\a\AppData\Local\PrimeBuild\SockTuner'", script);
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

    private static void Run(string script)
    {
        var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
        using var process = Process.Start(new ProcessStartInfo("powershell.exe", $"-NoProfile -NonInteractive -EncodedCommand {encoded}")
        {
            UseShellExecute = false,
            CreateNoWindow = true
        })!;
        Assert.True(process.WaitForExit(60_000));
    }
}
