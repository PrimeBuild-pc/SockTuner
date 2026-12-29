using SockTuner.Persistence;
using SockTuner.Services;

namespace SockTuner.Tests;

public sealed class BackgroundPresenceTests
{
    private const string Executable = @"C:\Tools & games\SockTuner.exe";

    [Fact]
    public void StartupTaskRunsTheAppElevatedAndMinimisedAtThatUsersLogon()
    {
        var xml = StartupTask.BuildXml(Executable, "S-1-5-21-1-2-3-1001");

        Assert.Contains("<RunLevel>HighestAvailable</RunLevel>", xml);
        Assert.Contains("<UserId>S-1-5-21-1-2-3-1001</UserId>", xml);
        Assert.Contains("<Arguments>--minimized</Arguments>", xml);
        Assert.Contains("<ExecutionTimeLimit>PT0S</ExecutionTimeLimit>", xml);
        Assert.Contains("<DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>", xml);
        Assert.True(StartupTask.Starts(xml, Executable.ToUpperInvariant()));
        Assert.False(StartupTask.Starts(xml, @"D:\Moved\SockTuner.exe"));
        Assert.False(StartupTask.Starts(xml.Replace("<Priority>", "<Enabled>false</Enabled><Priority>"), Executable));
    }

    [Fact]
    public void WindowsAcceptsTheStartupTaskDefinition()
    {
        // NewTask is an in-memory definition: setting its XML validates it without registering anything.
        using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
        var definition = StartupTask.Connect().NewTask(0);
        definition.XmlText = StartupTask.BuildXml(Executable, identity.User!.Value);

        Assert.Equal(Executable, (string)definition.Actions.Item(1).Path);
    }

    [Fact]
    public async Task ASecondCopyAsksTheRunningOneToShowItself()
    {
        var name = $@"Local\SockTuner.Tests.{Guid.NewGuid():N}";
        var asked = new TaskCompletionSource();
        using (var first = SingleInstance.Claim(name, showRunning: true))
        {
            Assert.NotNull(first);
            first.OnShowRequested(() => asked.TrySetResult());

            Assert.Null(SingleInstance.Claim(name, showRunning: true));
            await asked.Task.WaitAsync(TimeSpan.FromSeconds(10));
        }

        using var next = SingleInstance.Claim(name, showRunning: true);
        Assert.NotNull(next);
    }

    [Fact]
    public void KeepInTrayIsOffUntilChosenAndSurvivesSaving()
    {
        var path = Path.Combine(Path.GetTempPath(), $"tray-{Guid.NewGuid():N}.json");
        try
        {
            Assert.False(AppPreferences.Load(path).KeepInTray);
            AppPreferences.Update(path, preferences => preferences with { KeepInTray = true });
            Assert.True(AppPreferences.Load(path).KeepInTray);
        }
        finally
        {
            File.Delete(path);
        }
    }
}
