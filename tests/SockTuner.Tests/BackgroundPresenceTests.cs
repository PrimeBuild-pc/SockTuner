using SockTuner.Persistence;
using SockTuner.Services;

namespace SockTuner.Tests;

public sealed class BackgroundPresenceTests
{
    [Fact]
    public async Task ASecondCopyAsksTheRunningOneToShowItself()
    {
        var name = $@"Local\SockTuner.Tests.{Guid.NewGuid():N}";
        var asked = new TaskCompletionSource();
        using (var first = SingleInstance.Claim(name))
        {
            Assert.NotNull(first);
            first.OnShowRequested(() => asked.TrySetResult());

            Assert.Null(SingleInstance.Claim(name));
            await asked.Task.WaitAsync(TimeSpan.FromSeconds(10));
        }

        using var next = SingleInstance.Claim(name);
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
