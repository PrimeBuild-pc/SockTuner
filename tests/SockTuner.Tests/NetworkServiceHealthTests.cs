using System.IO;
using System.Security;
using System.Security.AccessControl;
using System.Text.Json;
using SockTuner.Models;
using SockTuner.Persistence;
using SockTuner.Services;
using SockTuner.Services.Diagnosis;
using SockTuner.Services.Remediation;

namespace SockTuner.Tests;

public sealed class NetworkServiceHealthTests
{
    private const int Build = 26200;
    private const string DefaultAcl = "O:SYG:SYD:AI(A;CIID;KR;;;BU)(A;CIID;KA;;;BA)(A;CIID;KA;;;SY)";
    private static readonly NetworkDevice Ethernet = new("Contoso 2.5GbE", @"PCI\VEN_1234\1", 0, false);
    private static readonly NetworkDevice Wifi = new("Contoso Wi-Fi", @"PCI\VEN_1234\2", 0, true);

    [Fact]
    public void AHealthyMachineProducesNoFindingsAndNoGuidance()
    {
        var health = Read();

        Assert.Equal(16, health.Services.Count);
        Assert.Empty(Analyze(health));
        Assert.Null(NetworkServiceGuidance.Build(health, Build));
    }

    [Fact]
    public void ADisabledEssentialServiceIsWorthFixingAndNamesItsDefault()
    {
        var finding = Assert.Single(Analyze(Read(start: new() { ["Dhcp"] = 4 })));

        Assert.Equal(ChangeRisk.High, finding.Severity);
        Assert.Contains("Dhcp (Automatic)", finding.Evidence, StringComparison.Ordinal);
        Assert.Equal("Host diagnostics", finding.Section);
    }

    [Theory]
    [InlineData("Wcmsvc", ChangeRisk.Medium)]
    [InlineData("lltdio", ChangeRisk.Low)]
    [InlineData("Ndu", ChangeRisk.Low)]
    public void LessCriticalServicesAreGradedLower(string service, ChangeRisk expected) =>
        Assert.Equal(expected, Assert.Single(Analyze(Read(start: new() { [service] = 4 }))).Severity);

    [Fact]
    public void AStartTypeThatIsOnlyDifferentFromTheDefaultIsNotAFault() =>
        Assert.Empty(Analyze(Read(start: new() { ["NlaSvc"] = 2, ["lltdio"] = 3 })));

    [Fact]
    public void WifiServiceOffIsNotReportedWithoutWifiHardware() =>
        Assert.Empty(Analyze(Read(start: new() { ["WlanSvc"] = 4 }, devices: [Ethernet])));

    [Fact]
    public void WifiServiceOffIsReportedWhenThereIsWifiHardware() =>
        Assert.Equal(ChangeRisk.Medium,
            Assert.Single(Analyze(Read(start: new() { ["WlanSvc"] = 4 }, devices: [Ethernet, Wifi]))).Severity);

    [Fact]
    public void ADenyEntryForEveryoneIsReportedWithTheKeyAndTheAccount()
    {
        var health = Read(acl: new() { ["NetSetupSvc"] = "O:SYG:SYD:(D;;KA;;;WD)(A;;KA;;;SY)" });

        var finding = Assert.Single(Analyze(health));

        Assert.Equal(ChangeRisk.High, finding.Severity);
        Assert.Contains("NetSetupSvc: Everyone", finding.Evidence, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("(D;;KA;;;SY)", true)]
    [InlineData("(D;;KA;;;BA)", true)]
    [InlineData("(D;;GA;;;WD)", true)]
    [InlineData("(D;CIID;KW;;;AU)", true)]
    [InlineData("(D;CIIO;KA;;;WD)", false)] // Inherit-only: applies to child keys, not to this one.
    [InlineData("(D;;KA;;;BG)", false)]     // Guests: Windows itself is not in that group.
    [InlineData("(D;;SD;;;WD)", false)]     // Forbids deleting the key, which does not stop reconfiguring it.
    public void OnlyDenyEntriesThatStopWindowsAreCounted(string ace, bool counted) =>
        Assert.Equal(counted, Read(acl: new() { ["lltdio"] = $"D:{ace}(A;;KA;;;SY)" })
            .Services.Single(item => item.Name == "lltdio").IsLocked);

    [Fact]
    public void AccessDeniedIsReportedAsUnknownInsteadOfHealthyOrDisabled()
    {
        var health = WindowsNetworkServiceInventory.Read(
            name => name == "BFE" ? throw new SecurityException("denied") : DefaultStart(name),
            name => name == "BFE" ? throw new UnauthorizedAccessException("denied") : new RawSecurityDescriptor(DefaultAcl),
            () => [Ethernet]);

        var state = health.Services.Single(item => item.Name == "BFE");
        Assert.Equal(ServiceKeyRead.AccessDenied, state.Configuration);
        Assert.Equal(ServiceKeyRead.AccessDenied, state.Permissions);
        var finding = Assert.Single(Analyze(health));
        Assert.Contains("could not be read", finding.Title, StringComparison.Ordinal);
        Assert.Equal(ChangeRisk.Medium, finding.Severity);
        Assert.Equal(DiagnosticConfidence.Low, finding.Confidence);
    }

    [Fact]
    public void AReadableStartTypeSurvivesAnUnreadableAccessList()
    {
        var health = WindowsNetworkServiceInventory.Read(
            name => name == "Dhcp" ? 4 : DefaultStart(name),
            name => name == "Dhcp" ? throw new SecurityException("denied") : new RawSecurityDescriptor(DefaultAcl),
            () => [Ethernet]);

        Assert.Equal([ChangeRisk.High, ChangeRisk.Medium], Analyze(health).Select(item => item.Severity));
    }

    [Fact]
    public void AMissingEssentialServiceIsReportedButAMissingOptionalOneIsNot()
    {
        Assert.Equal(ChangeRisk.High, Assert.Single(Analyze(Read(start: new() { ["nsi"] = null }))).Severity);
        Assert.Empty(Analyze(Read(start: new() { ["Ndu"] = null, ["WlanSvc"] = null })));
    }

    [Fact]
    public void Code56OnItsOwnSuggestsARestartBeforeANetworkReset()
    {
        var finding = Assert.Single(Analyze(Read(devices: [Ethernet with { ProblemCode = 56 }])));

        Assert.Equal(ChangeRisk.High, finding.Severity);
        Assert.Contains("code 56", finding.Title, StringComparison.Ordinal);
        Assert.StartsWith("This can be temporary: restart first.", finding.Action, StringComparison.Ordinal);
    }

    [Fact]
    public void Code56WithALockedServiceSendsTheUserToTheServiceFirst()
    {
        var findings = Analyze(Read(
            acl: new() { ["NdisCap"] = "D:(D;;KA;;;WD)" }, devices: [Ethernet with { ProblemCode = 56 }]));

        Assert.Contains(findings, item => item.Title.Contains("code 56", StringComparison.Ordinal)
            && item.Action.StartsWith("Fix the locked or disabled network services first", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(@"PCI\VEN_1234\1", 10, ChangeRisk.High)]
    [InlineData(@"ROOT\NET\0000", 10, ChangeRisk.Medium)]
    [InlineData(@"PCI\VEN_1234\1", 22, ChangeRisk.Low)]
    public void OtherProblemCodesAreGradedByDeviceAndCode(string instance, int code, ChangeRisk expected) =>
        Assert.Equal(expected, Assert.Single(Analyze(Read(devices: [new("Adapter", instance, code, false)]))).Severity);

    [Theory]
    [InlineData(@"ROOT\KDNIC\0000", 22)] // Windows ships the kernel debug adapter disabled.
    [InlineData(@"ROOT\NET\0000", 22)]   // A VPN client parks its virtual adapter while disconnected.
    public void DisabledVirtualAdaptersAreNormal(string instance, int code) =>
        Assert.Empty(Analyze(Read(devices: [new("Adapter", instance, code, false)])));

    [Fact]
    public void AFailedDeviceQueryKeepsTheServiceResultsAndDoesNotGuessAboutWifi()
    {
        var health = WindowsNetworkServiceInventory.Read(
            name => name is "WlanSvc" or "Dhcp" ? 4 : DefaultStart(name), _ => new RawSecurityDescriptor(DefaultAcl),
            () => throw new UnauthorizedAccessException("no WMI"));

        Assert.Equal("no WMI", health.DeviceError);
        Assert.Contains("Dhcp", Assert.Single(Analyze(health)).Evidence, StringComparison.Ordinal);
    }

    [Fact]
    public void GuidanceTouchesOnlyWhatIsWrongAndStatesTheDefault()
    {
        var health = Read(
            start: new() { ["NetSetupSvc"] = 4, ["lltdio"] = 4, ["Ndu"] = 4 },
            acl: new() { ["NetSetupSvc"] = "D:(D;;KA;;;WD)", ["lltdio"] = "D:(D;CIID;KA;;;SY)" });

        var guidance = NetworkServiceGuidance.Build(health, Build)!;
        var text = string.Join("\n", guidance.Instructions.Select(item => item.Summary));

        Assert.Equal(RemediationOwner.ManualOnly, guidance.Owner);
        Assert.Contains(@"HKLM\SYSTEM\CurrentControlSet\Services\NetSetupSvc: set Start to 3 (Manual)", text, StringComparison.Ordinal);
        Assert.Contains(@"Services\lltdio: remove only the Deny entries for SYSTEM", text, StringComparison.Ordinal);
        Assert.Contains("inherited", text, StringComparison.Ordinal);
        // Turning an optional driver off can be deliberate, so guidance does not turn it back on.
        Assert.DoesNotContain("Ndu", text, StringComparison.Ordinal);
        Assert.DoesNotContain(@"lltdio: set Start", text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(19045, 2)]
    [InlineData(26100, 3)]
    public void NetworkLocationAwarenessHasADifferentDefaultOnNewerBuilds(int build, int expected) =>
        Assert.Equal(expected, NetworkServiceCatalog.All.Single(item => item.Name == "NlaSvc").DefaultStart(build));

    [Fact]
    public void FindingsReachTheHealthCheckAndTheSnapshotExportWithoutDeviceIdentity()
    {
        var snapshot = new NetworkSnapshot(
            new SystemOverview("Windows 11", "10.0.26200.0", "PC", 16, false, DateTimeOffset.Now), [], [], null)
        {
            ServiceHealth = Read(devices: [new("Adapter", @"PCI\VEN_1234\SERIAL", 56, false)])
        };

        Assert.Contains(NetworkHealthAnalyzer.Analyze(snapshot, DateTimeOffset.Now),
            item => item.Title.Contains("code 56", StringComparison.Ordinal));
        var redacted = SnapshotExporter.Serialize(snapshot, redact: true);
        Assert.DoesNotContain("SERIAL", redacted, StringComparison.Ordinal);
        using var document = JsonDocument.Parse(redacted);
        Assert.Equal(16, document.RootElement.GetProperty("snapshot").GetProperty("serviceHealth")
            .GetProperty("services").GetArrayLength());
    }

    [LiveWindowsFact]
    public void Read_ReportsEveryCataloguedServiceOnThisMachine()
    {
        var health = WindowsNetworkServiceInventory.Read();

        Assert.Null(health.DeviceError);
        Assert.NotEmpty(health.Devices);
        Assert.All(health.Services, item => Assert.NotEqual(ServiceKeyRead.AccessDenied, item.Configuration));
        Assert.All(health.Services.Where(item => item.Configuration == ServiceKeyRead.Read), item => Assert.InRange(item.StartType!.Value, 0, 4));
    }

    private static IReadOnlyList<HealthFinding> Analyze(NetworkServiceHealth health) =>
        NetworkServiceHealthAnalyzer.Analyze(health, Build);

    private static int? DefaultStart(string name) =>
        NetworkServiceCatalog.All.Single(item => item.Name == name).DefaultStart(Build);

    private static NetworkServiceHealth Read(
        Dictionary<string, int?>? start = null, Dictionary<string, string>? acl = null, NetworkDevice[]? devices = null) =>
        WindowsNetworkServiceInventory.Read(
            name => start is not null && start.TryGetValue(name, out var value) ? value : DefaultStart(name),
            name => new RawSecurityDescriptor(acl?.GetValueOrDefault(name) ?? DefaultAcl),
            () => devices ?? [Ethernet]);
}
