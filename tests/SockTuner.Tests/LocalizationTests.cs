using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using SockTuner.Models;
using SockTuner.Services;
using SockTuner.Services.Diagnosis;
using SockTuner.Services.Remediation;

namespace SockTuner.Tests;

/// <summary>
/// The translation table is keyed by the English source text, so it rots silently: a reworded
/// button keeps working and quietly stops being translated. These read the XAML the app actually
/// ships and fail when a string in it has no entry.
/// </summary>
[Collection(nameof(LanguageSwitchCollection))]
public class LocalizationTests
{
    private static readonly string[] Languages =
        Loc.Languages.Select(language => language.Tag).Where(tag => tag != "en").ToArray();

    public static TheoryData<string> TranslatedLanguages() => new(Languages);

    /// <summary>Acronyms, product names and units that read the same in every language.</summary>
    private static readonly HashSet<string> Untranslated =
    [
        "DSCP", "ECN", "Export  ▾", "IPv4", "IPv6", "MSI", "MTU", "NDIS", "PID",
        "COMMUNITY ALPHA 0.9", "RTT ms", "SockTuner", "game.exe", "ms"
    ];

    private static readonly Regex XamlText = new(
        @"\b(?:Text|Content|Header|ToolTip|Tag|Title|AutomationProperties\.Name)=""([^""{][^""]*)""",
        RegexOptions.Compiled);

    private static string ProjectRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "SockTuner.sln")))
            directory = directory.Parent;
        return directory?.FullName ?? throw new DirectoryNotFoundException("SockTuner.sln not found above the test output.");
    }

    private static Dictionary<string, Dictionary<string, string>> Table()
    {
        var path = Path.Combine(ProjectRoot(), "src", "SockTuner", "Assets", "i18n", "translations.json");
        return JsonSerializer.Deserialize<Dictionary<string, Dictionary<string, string>>>(File.ReadAllText(path))!;
    }

    public static TheoryData<string> XamlFiles() =>
        ["MainWindow.xaml", Path.Combine("Views", "TuningPlanView.xaml"),
         Path.Combine("Views", "CompatibilityReportPreviewWindow.xaml"),
         Path.Combine("Views", "WifiDiagnosticsView.xaml"),
         Path.Combine("Views", "HostDiagnosticsView.xaml"),
         Path.Combine("Views", "DnsResolversView.xaml"),
         Path.Combine("Views", "NatDiagnosticsView.xaml"),
         Path.Combine("Views", "InterruptAffinityView.xaml"),
         Path.Combine("Views", "UpdatesCard.xaml"),
         Path.Combine("Views", "WriteConsentWindow.xaml"),
         Path.Combine("Views", "ReportSavedWindow.xaml"),
         Path.Combine("Views", "ThroughputView.xaml"),
         Path.Combine("Views", "UdpQualityView.xaml"),
         Path.Combine("Views", "InterfacesView.xaml"),
         Path.Combine("Views", "HistoryView.xaml"),
         Path.Combine("Views", "RecommendationsView.xaml"),
         Path.Combine("Views", "PreferencesView.xaml"),
         Path.Combine("Views", "DevicesView.xaml"),
         Path.Combine("Views", "PathsView.xaml")];

    [Theory]
    [MemberData(nameof(XamlFiles))]
    public void EveryXamlStringHasATranslation(string file)
    {
        var table = Table();
        var xaml = File.ReadAllText(Path.Combine(ProjectRoot(), "src", "SockTuner", file));

        var missing = XamlText.Matches(xaml)
            .Select(match => System.Net.WebUtility.HtmlDecode(match.Groups[1].Value))
            .Where(text => Regex.IsMatch(text, "[A-Za-z]{2}"))
            .Where(text => !Untranslated.Contains(text) && !table.ContainsKey(text))
            .Distinct()
            .ToArray();

        Assert.Empty(missing);
    }

    [Fact]
    public void NatGuidanceAndPresetScopeHaveTranslations()
    {
        var table = Table();
        var strings = SockTuner.Models.GamePortPresets.All.Select(preset => preset.Scope)
            .Concat(SockTuner.Models.NatSafetyGuidance.All.SelectMany(row => new[] { row.Action, row.When, row.Risk }));
        Assert.All(strings, text => Assert.True(table.ContainsKey(text), text));
    }

    [Fact]
    public void ContinuousMonitorTextIsTranslated()
    {
        var start = DateTimeOffset.Now;
        var samples = Enumerable.Range(0, 4)
            .Select(index => new MonitorSample(start.AddSeconds(index), "Game endpoint", "198.51.100.10", null, MonitorSampleKind.NoReply, "TimedOut"))
            .ToArray();
        var report = new MonitorReport(start, TimeSpan.FromMinutes(1), samples, samples.Length);
        Loc.Use("it");
        try
        {
            var stability = StabilityAnalyzer.Analyze(report);
            var alert = new WatchdogAlert(WatchdogAlertKind.Loss, "Game endpoint", "198.51.100.10", start, null, 100, 5);

            Assert.StartsWith("Server di gioco: 100% di sonde senza risposta", alert.Summary);
            Assert.Contains("senza risposta", Assert.Single(report.Summaries).Summary);
            Assert.Contains("raffica", stability.Verdict);
            Assert.Contains("Disponibilità", PlayabilityAnalyzer.Availability(stability));
            Assert.Contains("Server di gioco", Assert.Single(stability.Episodes).Summary);
        }
        finally
        {
            Loc.Use("en");
        }
    }

    [Theory]
    [MemberData(nameof(TranslatedLanguages))]
    public void UseCaseProfilesTranslateThePreviewWithoutChangingThePlan(string language)
    {
        Loc.Use(language);
        try
        {
            foreach (var preset in UseCaseProfiles.All)
            {
                Assert.NotEqual(preset.DisplayName, preset.LocalizedDisplayName);
                Assert.NotEqual(preset.Weights, Loc.T(preset.Weights));
                Assert.All(preset.Nic.Select(target => target.Reason)
                    .Concat(preset.GlobalTargets.Select(target => target.Reason)),
                    reason => Assert.NotEqual(reason, Loc.T(reason)));
            }

            var profile = UseCaseProfiles.Get("gaming-balanced");
            var adapter = Guid.NewGuid();
            AdapterSettingCapability capability = new(
                adapter, "Ethernet", "Test adapter", "*EEE", "Energy-Efficient Ethernet", "1", "1",
                [new("0", "Disabled"), new("1", "Enabled")], null, null, null,
                AdapterSettingCapability.RegistrySz, false, TuningArea.Power, default, "");
            var english = UseCaseProfiles.PlanFor(profile, adapter, [capability]);
            var localized = UseCaseProfiles.PlanFor(profile, adapter, [capability], localizeText: true);

            Assert.Single(localized.Changes);
            Assert.Equal(english.Changes.ToArray(), localized.Changes.ToArray());
            Assert.Equal(string.Format(Loc.T("Apply the {0} profile"), profile.LocalizedDisplayName), localized.Title);
            Assert.Contains(Loc.T(profile.Nic.Single(target => target.Keyword == "*EEE").Reason), localized.ExpectedEffect);
            Assert.Contains(string.Format(Loc.T("{0}: not advertised by this driver"), "*SelectiveSuspend"), localized.TradeOff);
        }
        finally
        {
            Loc.Use("en");
        }
    }

    /// <summary>These strings live in code rather than XAML, so only running every branch finds a missing one.</summary>
    [Fact]
    public void NetworkServiceFindingsAndStepsAreTranslated()
    {
        const int build = 26200;
        NetworkServiceState State(string name, int? start = 4, ServiceKeyRead read = ServiceKeyRead.Read, params ServiceKeyDeny[] denied) =>
            new(name, read, start, ServiceKeyRead.Read, denied);
        NetworkDevice Device(int code) => new("Adapter", @"PCI\1", code, true);
        NetworkServiceHealth locked = new(
            [State("Dhcp"), State("nsi", null, ServiceKeyRead.Missing), State("Netman"), State("NdisCap"),
             State("BFE", null, ServiceKeyRead.AccessDenied), State("Wcmsvc", 2, ServiceKeyRead.Read, new ServiceKeyDeny("SYSTEM", true)),
             State("Dnscache", 2), State("mpssvc", 9), State("lltdio", 2, ServiceKeyRead.Read, new ServiceKeyDeny("SYSTEM", false))],
            [Device(56), Device(22), Device(10)], null);
        NetworkServiceHealth deviceOnly = new([], [Device(56)], null);

        string[] Texts(bool localize) =>
        [
            .. new[] { locked, deviceOnly }.SelectMany(health => NetworkServiceHealthAnalyzer.Analyze(health, build, localize))
                .SelectMany(item => new[] { item.Title, item.Action }),
            .. NetworkServiceGuidance.Build(locked, build, localize) is { } guidance
                ? guidance.Instructions.SelectMany(step => new[] { step.Action, step.Reason })
                    .Append(guidance.Title).Append(guidance.Verification)
                : Array.Empty<string>()
        ];

        var english = Texts(localize: false);
        var englishRows = NetworkServiceHealthAnalyzer.Rows(locked, build);
        Loc.Use("it");
        try
        {
            Assert.All(english.Zip(Texts(localize: true)), pair => Assert.NotEqual(pair.First, pair.Second));
            Assert.Equal(english, Texts(localize: false));
            Assert.All(englishRows.Zip(NetworkServiceHealthAnalyzer.Rows(locked, build)), pair =>
            {
                Assert.NotEqual(pair.First.DefaultStart, pair.Second.DefaultStart);
                if (pair.First.State != "OK") Assert.NotEqual(pair.First.State, pair.Second.State);
                if (pair.First.StartType != "—") Assert.NotEqual(pair.First.StartType, pair.Second.StartType);
            });
        }
        finally
        {
            Loc.Use("en");
        }
    }

    [Fact]
    public void EveryEntryCoversEveryLanguage()
    {
        var gaps = Table()
            .Where(entry => Languages.Any(language =>
                !entry.Value.TryGetValue(language, out var text) || text.Length == 0))
            .Select(entry => entry.Key)
            .ToArray();

        Assert.Empty(gaps);
    }

    [Fact]
    public void NoEntryCarriesAnUnknownLanguage() =>
        Assert.Empty(Table().SelectMany(entry => entry.Value.Keys).Distinct().Except(Languages));

    /// <summary>
    /// A translation that loses a {0} would throw where the English did not, so the handler falls
    /// back to English — silently. This is where it stops being silent.
    /// </summary>
    [Fact]
    public void PlaceholdersSurviveTranslation()
    {
        static string[] Holes(string text) =>
            Regex.Matches(text, @"\{\d+[^}]*\}").Select(match => match.Value).Order().ToArray();

        var drifted = Table()
            .SelectMany(entry => entry.Value.Select(translation => (entry.Key, translation)))
            .Where(pair => !Holes(pair.Key).SequenceEqual(Holes(pair.translation.Value)))
            .Select(pair => $"{pair.translation.Key}: {pair.Key}")
            .ToArray();

        Assert.Empty(drifted);
    }

    [Theory]
    [InlineData("it-IT", "it")]
    [InlineData("ru", "ru")]
    [InlineData("ru-RU", "ru")]
    [InlineData("zh-CN", "zh-Hans")]
    [InlineData("zh-Hans-CN", "zh-Hans")]
    [InlineData("zh-SG", "zh-Hans")]
    [InlineData("zh-TW", "zh-Hant")]
    [InlineData("zh-HK", "zh-Hant")]
    [InlineData("zh-Hant", "zh-Hant")]
    [InlineData("de-DE", "de")]
    [InlineData("pt-PT", "pt-BR")]
    [InlineData("pt-BR", "pt-BR")]
    [InlineData("iw-IL", "he")]
    [InlineData("in-ID", "id")]
    [InlineData("uk-UA", "uk")]
    [InlineData(null, null)]
    public void WindowsCultureMapsToAShippedLanguage(string? culture, string? expected)
    {
        Loc.Use(culture);
        // A null tag means "follow Windows", which is whatever this machine happens to be.
        if (expected is not null) Assert.Equal(expected, Loc.CurrentTag);
        Assert.Contains(Loc.CurrentTag, Loc.Languages.Select(language => language.Tag));
    }

    [Fact]
    public void TranslationsLoadAndFallBackToEnglish()
    {
        var strings = Loc.Load("es");

        Assert.Equal("Actualizar", strings["Refresh"]);
        Assert.False(strings.ContainsKey("IPv4"));

        Loc.Use("es");
        try
        {
            Assert.Equal("Actualizar", Loc.T("Refresh"));
            Assert.Equal("IPv4", Loc.T("IPv4"));
            Assert.Equal("El inventario falló: disco lleno", Loc.F($"Inventory failed: {"disco lleno"}"));
        }
        finally
        {
            Loc.Use("en");
        }
    }
}

/// <summary>Loc is process-wide, so a test that switches language must not run beside tests that read English.</summary>
[CollectionDefinition(nameof(LanguageSwitchCollection), DisableParallelization = true)]
public class LanguageSwitchCollection;
