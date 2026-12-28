using System.Text.Json;
using SockTuner.Models;
using SockTuner.Persistence;
using SockTuner.Services.Diagnosis;

namespace SockTuner.Tests;

public sealed class DiagnosticReportExporterTests
{
    [Fact]
    public void SerializeJson_WritesVersionedEnvelopeWithRawSamples()
    {
        using var document = JsonDocument.Parse(DiagnosticReportExporter.SerializeJson(Report()));

        Assert.Equal(5, document.RootElement.GetProperty("schemaVersion").GetInt32());
        Assert.False(document.RootElement.GetProperty("redacted").GetBoolean());
        Assert.Equal(10, document.RootElement.GetProperty("report").GetProperty("gameTarget").GetProperty("samples")[0].GetProperty("roundTripTimeMs").GetDouble());
    }

    [Fact]
    public void SerializeHtml_IsSelfContainedAndEscapesContent()
    {
        var html = DiagnosticReportExporter.SerializeHtml(Report());

        Assert.StartsWith("<!doctype html>", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<script>", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(" src=", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(" href=", html, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("&lt;script&gt;", html, StringComparison.Ordinal);
    }

    [Fact]
    public void RedactedExports_RemoveTargetsAddressesAndAdapterIdentity()
    {
        var json = DiagnosticReportExporter.SerializeJson(Report(), redact: true);
        var html = DiagnosticReportExporter.SerializeHtml(Report(), redact: true);

        foreach (var secret in new[] { "secret.example", "203.0.113.8", "SECRET-ADAPTER", "PRIVATE-ERROR", "SECRET-SSID", "aa:bb:cc:dd:ee:ff" })
        {
            Assert.DoesNotContain(secret, json, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(secret, html, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void SupportReportIncludesMeasurementsAndKnownEventCountsWithoutFreeText()
    {
        var snapshot = new NetworkSnapshot(new("Windows", "10.0.26100.1", "PRIVATE-MACHINE", 8, false, DateTimeOffset.UtcNow),
            [], [], "PRIVATE-ROUTE");
        var report = Report() with
        {
            RequestedTarget = "https://user:pass@secret.example/PRIVATE-PATH?token=TOKEN",
            ProcessConnections = [new(42, "PRIVATE-PROCESS", 2, 1)]
        };
        var json = SupportReportExporter.Serialize(snapshot, report,
        [
            """{"eventName":"diagnostic.completed","message":"https://user:pass@secret.example/PRIVATE-PATH?token=TOKEN"}""",
            """{"eventName":"diagnostic.completed","message":"C:\\Users\\PRIVATE-MACHINE"}""",
            """{"eventName":"PRIVATE-UNKNOWN","message":"do not copy"}""",
            """{"eventName":123}""",
            """["PRIVATE-MALFORMED"]""",
            "{partial"
        ]);
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        var events = root.GetProperty("recentLogEvents");
        Assert.Single(events.EnumerateObject());
        Assert.Equal(2, events.GetProperty("diagnostic.completed").GetInt32());
        Assert.Equal("10.0.26100.1", root.GetProperty("osVersion").GetString());
        Assert.Equal(10, root.GetProperty("diagnostic").GetProperty("endpoint").GetProperty("medianMs").GetDouble());
        foreach (var secret in new[] { "https://", "user:pass", "secret.example", "PRIVATE-", "TOKEN", "203.0.113.8", "SECRET-SSID", "aa:bb:cc:dd:ee:ff", "message", "timestamp" })
            Assert.DoesNotContain(secret, json, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void TheExportCarriesTheTickRateItWasJudgedAgainstAndTheThresholdsThatFollowFromIt()
    {
        // A report sent to a provider has to say what "playable" meant, or the grade is just the
        // app's opinion with no arithmetic behind it.
        var html = DiagnosticReportExporter.SerializeHtml(Report() with { Game = GameProfiles.Get("valorant") });

        Assert.Contains("Playability — Valorant", html, StringComparison.Ordinal);
        Assert.Contains("128 Hz", html, StringComparison.Ordinal);
        Assert.Contains("half a tick and one", html, StringComparison.Ordinal);
    }

    [Fact]
    public void ARunWithNoTickRateExportsNoVerdictRatherThanADefaultOne()
    {
        Assert.DoesNotContain("Playability", DiagnosticReportExporter.SerializeHtml(Report()), StringComparison.Ordinal);
    }

    [Fact]
    public void ARedactedExportStillSaysTheMtuWasLimitedByTheAdapter()
    {
        var report = Report() with { PathMtu = new PathMtuResult(PathMtuState.Discovered, 1400, "PRIVATE-ERROR mtu", 1400) };

        var json = DiagnosticReportExporter.SerializeJson(report, redact: true);

        Assert.Contains("\"limitedByInterfaceMtu\": true", json, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("the path may carry more", DiagnosticReportExporter.SerializeHtml(report, redact: true), StringComparison.Ordinal);
        Assert.DoesNotContain("PRIVATE-ERROR", json, StringComparison.Ordinal);
    }

    private static GamingDiagnosticReport Report()
    {
        var sample = new ProbeSample(DateTimeOffset.UnixEpoch, 10);
        var probe = ProbeStatistics.Calculate("Game", "secret.example", [sample]);
        var bss = WifiBssInfo.FromFrequency("aa:bb:cc:dd:ee:ff", "SECRET-SSID", 5180000, 80, 42, -50);
        var radio = new WifiRadioInfo(
            "SECRET-ADAPTER", "SECRET-ADAPTER", bss.Ssid, bss.Bssid, 80, 500_000, 500_000, bss, [bss]);
        var wifi = GamingWifiDiagnosticEngine.Analyze(new(radio, CapturedAt: DateTimeOffset.UnixEpoch));
        return new GamingDiagnosticReport(
            "secret.example", DateTimeOffset.UnixEpoch, TimeSpan.FromSeconds(1),
            new DiagnosticProfile("quick", "Quick", 12, TimeSpan.FromMilliseconds(100), TimeSpan.FromSeconds(1)),
            DiagnosticLoadCondition.Idle,
            probe with { Label = "Gateway" }, probe with { Label = "Reference" }, probe,
            new DnsMeasurement("secret.example", TimeSpan.FromMilliseconds(2), ["203.0.113.8"], null),
            new ConnectionMeasurement("secret.example", 443, TimeSpan.FromMilliseconds(3), null),
            [new DiagnosticFinding(DiagnosticScope.General, DiagnosticConfidence.Low, "<script>", "PRIVATE-ERROR evidence", "Action")],
            [new RouteSample(DateTimeOffset.UnixEpoch, [new RouteHop(1, "203.0.113.8", 1, "TtlExpired")], null)],
            "203.0.113.8", new PathMtuResult(PathMtuState.Discovered, 1500, "PRIVATE-ERROR mtu"),
            [new AdapterCounterDelta("SECRET-ADAPTER", "SECRET-ADAPTER", 1, 1, 0, 0, 0, 0)],
            Wifi: wifi);
    }
}
