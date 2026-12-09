using System.IO;
using System.Text.RegularExpressions;
using SockTuner.Models;
using SockTuner.Services.Diagnosis;
using SockTuner.Views.Controls;

namespace SockTuner.Tests;

public class SectionsTests
{
    private static string MainWindowXaml()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "SockTuner.sln")))
            directory = directory.Parent;
        return File.ReadAllText(Path.Combine(directory!.FullName, "src", "SockTuner", "MainWindow.xaml"));
    }

    private static string[] TabIds() =>
        [.. Regex.Matches(MainWindowXaml(), @"<TabItem [^>]*AutomationProperties\.AutomationId=""([^""]+)""")
            .Select(match => match.Groups[1].Value)];

    /// <summary>Routing, saved preferences and the UIA smoke all find sections by these ids.</summary>
    [Fact]
    public void EveryTabCarriesExactlyOneKnownId()
    {
        var ids = TabIds();

        Assert.Equal(ids.Length, ids.Distinct().Count());
        Assert.Equal(Sections.All.Order(), ids.Order());
    }

    [Theory]
    // The English names the analyzers and the capture importer put in a finding's Section.
    [InlineData("NDIS & drivers", "NdisDrivers")]
    [InlineData("Adapters", "Adapters")]
    [InlineData("Tuning plan", "TuningPlan")]
    [InlineData("DNS resolvers", "DnsResolvers")]
    [InlineData("Routes & DNS", "RoutesDns")]
    [InlineData("Network bindings", "NetworkBindings")]
    [InlineData("Offloads", "Offloads")]
    [InlineData("Gaming diagnostics", "GamesDiagnosis")]
    [InlineData("Throughput & bufferbloat", "Throughput")]
    [InlineData("Dashboard", "Home")]
    // Ids pass through, in any case.
    [InlineData("HomeNetwork", "HomeNetwork")]
    [InlineData("tuningplan", "TuningPlan")]
    public void LegacyNamesAndIdsResolve(string name, string id) => Assert.Equal(id, Sections.Resolve(name));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("No such page")]
    public void UnknownNamesResolveToNothing(string? name) => Assert.Null(Sections.Resolve(name));

    [Theory]
    [InlineData(PlayabilityGrade.Good, VerdictLevel.Good)]
    [InlineData(PlayabilityGrade.Playable, VerdictLevel.Borderline)]
    [InlineData(PlayabilityGrade.Poor, VerdictLevel.Unplayable)]
    [InlineData(PlayabilityGrade.Unmeasured, VerdictLevel.Unknown)]
    public void TheRingNeverClaimsMoreThanTheGrade(PlayabilityGrade grade, VerdictLevel expected) =>
        Assert.Equal(expected, VerdictRing.From(grade));
}
