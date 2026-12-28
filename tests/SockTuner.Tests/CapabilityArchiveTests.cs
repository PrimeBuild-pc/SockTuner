using System.Text.Json;
using System.Text.Json.Serialization;
using SockTuner.Models;
using SockTuner.Services;

namespace SockTuner.Tests;

public sealed class CapabilityArchiveTests
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() }
    };

    [Fact]
    public void GeneratedEntriesKeepDriverConstraintsUsableAndUnique()
    {
        foreach (var path in Directory.GetFiles(ArchivePath(), "*.json"))
        {
            using var document = JsonDocument.Parse(File.ReadAllText(path));
            var root = document.RootElement;
            Assert.Equal(Path.GetFileNameWithoutExtension(path), root.GetProperty("archiveKey").GetString());
            var isVirtual = root.GetProperty("isVirtual").GetBoolean();
            var ndisProperties = root.GetProperty("ndisProperties");
            AssertUniqueKeywords(ndisProperties);
            if (!isVirtual)
                Assert.All(ndisProperties.EnumerateArray(), item =>
                    Assert.True(NicKeywordCatalog.IsCharacterised(item.GetProperty("keyword").GetString()!)));

            var capabilities = root.GetProperty("capabilities")
                .Deserialize<AdapterSettingCapability[]>(JsonOptions) ?? [];
            Assert.Equal(capabilities.Length, capabilities.Select(item => item.Keyword).Distinct(StringComparer.OrdinalIgnoreCase).Count());

            var adapterId = NormalizeId(root.GetProperty("adapter").GetProperty("id").GetString());
            Assert.All(capabilities, capability => Assert.Equal(adapterId, NormalizeId(capability.AdapterId.ToString())));
            foreach (var capability in capabilities)
            {
                if (!isVirtual)
                    Assert.True(NicKeywordCatalog.IsCharacterised(capability.Keyword), $"Uncharacterised physical-adapter keyword: {capability.Keyword}");
                var profile = NicKeywordCatalog.For(capability.Keyword);
                Assert.Equal(profile.Areas, capability.Areas);
                Assert.Equal(profile.Risk, capability.Risk);
                Assert.Equal(profile.TradeOff, capability.TradeOff);
                Assert.Equal(profile.Rejected, capability.Rejected);

                if (capability.Rejected)
                {
                    Assert.Throws<InvalidOperationException>(() => capability.Validate(capability.CurrentValue));
                    continue;
                }

                if (!string.Equals(capability.CurrentValue, "[redacted]", StringComparison.Ordinal))
                    capability.Validate(capability.CurrentValue);
                if (!string.IsNullOrEmpty(capability.DefaultValue)) capability.Validate(capability.DefaultValue);
            }
        }
    }

    [Fact]
    public void Rtl8168CollectorBufferLimitsAllowOnlyTheReportedRange()
    {
        using var document = JsonDocument.Parse(File.ReadAllText(
            Path.Combine(ArchivePath(), "Realtek-GbE-1168.31.50.603.json")));
        var driver = document.RootElement.GetProperty("driver").Deserialize<DriverInfo>(JsonOptions)!;
        var capabilities = document.RootElement.GetProperty("capabilities")
            .Deserialize<AdapterSettingCapability[]>(JsonOptions)!;
        var receiveBuffers = Assert.Single(capabilities, item => item.Keyword == "*ReceiveBuffers");

        Assert.Null(NicHardwareCompatibility.Restriction(receiveBuffers, driver));
        receiveBuffers.Validate("512");
        Assert.Throws<ArgumentOutOfRangeException>(() => receiveBuffers.Validate("513"));
        Assert.NotNull(NicHardwareCompatibility.Restriction(receiveBuffers, driver with { Version = "1168.31.50.604" }));
    }

    /// <summary>
    /// Compatibility reports drop SUBSYS for privacy, but Windows reports it on most live adapters. The archived
    /// identity must still match, without accepting another device, another revision or a different subsystem than
    /// the one an older report did record.
    /// </summary>
    [Fact]
    public void ArchivedIdentityWithoutSubsystemMatchesTheLiveIdButNothingElse()
    {
        var (driver, capability) = Load("Realtek-GbE-1168.31.50.603.json", "*ReceiveBuffers");
        Assert.DoesNotContain("SUBSYS", driver.ComponentId);
        string? Restriction(string componentId) =>
            NicHardwareCompatibility.Restriction(capability, driver with { ComponentId = componentId });
        var live = driver.ComponentId.Replace("&REV_", "&SUBSYS_86771043&REV_", StringComparison.Ordinal);

        Assert.Null(Restriction(live));
        Assert.Null(Restriction(live.ToLowerInvariant()));
        Assert.NotNull(Restriction(live.Replace("DEV_8168", "DEV_8125", StringComparison.Ordinal)));
        Assert.NotNull(Restriction(live[..^2] + "FF"));
        Assert.NotNull(Restriction(live[..live.IndexOf("&REV_", StringComparison.Ordinal)]));
        Assert.NotNull(Restriction("ROOT\\NET"));

        var (recordedDriver, recordedCapability) = Load("Realtek-8922AE-WiFi-7-6102.24.146.0.json", "*WakeOnMagicPacket");
        Assert.Contains("SUBSYS_60111A3B", recordedDriver.ComponentId);
        Assert.Null(NicHardwareCompatibility.Restriction(recordedCapability, recordedDriver));
        Assert.NotNull(NicHardwareCompatibility.Restriction(recordedCapability, recordedDriver with
        {
            ComponentId = recordedDriver.ComponentId.Replace("60111A3B", "00000000", StringComparison.Ordinal)
        }));

        static (DriverInfo, AdapterSettingCapability) Load(string file, string keyword)
        {
            using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(ArchivePath(), file)));
            return (document.RootElement.GetProperty("driver").Deserialize<DriverInfo>(JsonOptions)!,
                document.RootElement.GetProperty("capabilities").Deserialize<AdapterSettingCapability[]>(JsonOptions)!
                    .Single(item => item.Keyword == keyword));
        }
    }

    [Fact]
    public void RawReportsAreProbeSnapshotsWithPersonalNetworkFieldsRedacted()
    {
        foreach (var path in Directory.GetFiles(Path.Combine(ArchivePath(), "reports"), "socktuner-probe-*.json"))
        {
            using var document = JsonDocument.Parse(File.ReadAllText(path));
            var root = document.RootElement;
            Assert.True(root.GetProperty("schemaVersion").GetInt32() >= 11);
            Assert.True(root.GetProperty("probe").GetBoolean());
            Assert.True(root.GetProperty("redacted").GetBoolean());

            var snapshot = root.GetProperty("snapshot");
            Assert.Equal("[redacted]", snapshot.GetProperty("system").GetProperty("machineName").GetString());
            foreach (var adapter in snapshot.GetProperty("adapters").EnumerateArray())
            {
                var mac = adapter.GetProperty("macAddress").GetString();
                Assert.True(mac == "[redacted]" || mac?.EndsWith("-00-00-00", StringComparison.Ordinal) == true);
                AssertRedactedAddresses(adapter.GetProperty("addresses"));
                AssertRedactedAddresses(adapter.GetProperty("gateways"));
                AssertRedactedAddresses(adapter.GetProperty("dnsServers"));
                Assert.All(
                    adapter.GetProperty("ndisProperties").EnumerateArray().Where(item =>
                        item.GetProperty("keyword").GetString()?.Equals("NetworkAddress", StringComparison.OrdinalIgnoreCase) == true),
                    item => Assert.Equal("[redacted]", item.GetProperty("currentValue").GetString()));
            }

            foreach (var route in snapshot.GetProperty("routes").EnumerateArray())
            {
                Assert.EndsWith(" destination redacted]", route.GetProperty("destination").GetString(), StringComparison.Ordinal);
                Assert.EndsWith(" next hop redacted]", route.GetProperty("nextHop").GetString(), StringComparison.Ordinal);
            }
        }
    }

    private static void AssertUniqueKeywords(JsonElement items)
    {
        var keywords = items.EnumerateArray().Select(item => item.GetProperty("keyword").GetString()).ToArray();
        Assert.Equal(keywords.Length, keywords.Distinct(StringComparer.OrdinalIgnoreCase).Count());
    }

    private static void AssertRedactedAddresses(JsonElement addresses) => Assert.All(
        addresses.EnumerateArray(),
        address => Assert.EndsWith(" address redacted]", address.GetString(), StringComparison.Ordinal));

    private static string NormalizeId(string? value) => value?.Trim('{', '}').ToUpperInvariant() ?? string.Empty;

    /// <summary>
    /// A profile drives a vendor keyword only on the driver's own wording for the target value. Every driver the
    /// community has reported must agree with the curated list, so a disagreement is caught here rather than on
    /// someone's adapter.
    /// </summary>
    [Fact]
    public void CuratedVendorTargetsAgreeWithEveryArchivedDriver()
    {
        var targets = SockTuner.Services.Remediation.UseCaseProfiles.All.SelectMany(profile => profile.Nic)
            .Where(target => target.DisplayMustMatch is not null).DistinctBy(target => target.Keyword).ToArray();
        var checkedPairs = 0;
        foreach (var path in Directory.GetFiles(ArchivePath(), "*.json"))
        {
            using var document = JsonDocument.Parse(File.ReadAllText(path));
            var root = document.RootElement;
            if (root.GetProperty("isVirtual").GetBoolean()) continue;
            foreach (var target in targets)
            {
                var labels = root.GetProperty("capabilities").EnumerateArray()
                    .Where(item => string.Equals(item.GetProperty("keyword").GetString(), target.Keyword, StringComparison.OrdinalIgnoreCase))
                    .SelectMany(item => item.GetProperty("choices").EnumerateArray())
                    .Where(choice => choice.GetProperty("registryValue").GetString() == target.Value)
                    .Select(choice => choice.GetProperty("displayValue").GetString() ?? string.Empty)
                    .ToArray();
                foreach (var label in labels)
                {
                    checkedPairs++;
                    Assert.True(System.Text.RegularExpressions.Regex.IsMatch(label.Trim(), target.DisplayMustMatch!,
                        System.Text.RegularExpressions.RegexOptions.IgnoreCase),
                        $"{Path.GetFileName(path)}: {target.Keyword}={target.Value} is labelled \"{label}\"");
                }
            }
        }

        Assert.True(checkedPairs > 10, "The archive should exercise the curated list.");
    }

    private static string ArchivePath() => Path.Combine(RepositoryRoot(), "alpha-tester-output");

    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "SockTuner.sln")))
            directory = directory.Parent;
        return directory?.FullName ?? throw new DirectoryNotFoundException("SockTuner.sln not found above the test output.");
    }
}
