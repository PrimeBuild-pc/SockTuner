using System.IO;
using SockTuner.Models;
using SockTuner.Persistence;
using SockTuner.Services;

namespace SockTuner.Tests;

public sealed class WelcomeTourTests
{
    [Fact]
    public void FourStepsCoverTheCheckAndTheThreeBasicSections()
    {
        Assert.Equal(4, WelcomeTour.Steps.Count);
        Assert.Null(WelcomeTour.Steps[0].Section); // the first step runs the check itself
        Assert.Equal([Sections.Games, Sections.Optimize, Sections.HomeNetwork], WelcomeTour.Steps.Skip(1).Select(step => step.Section));
        Assert.All(WelcomeTour.Steps, step => Assert.True(step.Text.Length <= 90, step.Text));
    }

    [Theory]
    [MemberData(nameof(LocalizationTests.TranslatedLanguages), MemberType = typeof(LocalizationTests))]
    public void EveryStepIsTranslated(string language)
    {
        var strings = Loc.Load(language);
        Assert.All(WelcomeTour.Steps.SelectMany(step => new[] { step.Title, step.Text, step.Action }).Concat(["Step {0} of {1}", "Next", "Finish"]),
            text => Assert.True(strings.ContainsKey(text), text));
    }

    [Fact]
    public void TheTourIsShownUntilItIsClosedOnce()
    {
        var path = Path.Combine(Path.GetTempPath(), $"socktuner-tour-{Guid.NewGuid():N}.json");
        try
        {
            Assert.False(AppPreferences.Load(path).WelcomeTourSeen); // a new install shows it
            AppPreferences.Update(path, preferences => preferences with { WelcomeTourSeen = true });
            Assert.True(AppPreferences.Load(path).WelcomeTourSeen);
        }
        finally
        {
            File.Delete(path);
        }
    }
}
