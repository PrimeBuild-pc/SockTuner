using System.IO;
using SockTuner.Models;
using SockTuner.Services;
using SockTuner.Services.Diagnosis;

namespace SockTuner.Tests;

public class FirewallRuleSpecificationTests
{
    private const string Game = @"C:\Games\cs2\game\bin\win64\cs2.exe";
    private static readonly FirewallRuleSpecification Specification = new();

    [Fact]
    public void ACanonicalRuleValidatesAndRoundTrips()
    {
        var value = FirewallRuleValue.Create(Game, "ANY", ["155.133.226.75", "103.10.124.0/255.255.255.0", "155.133.226.75"]);

        Specification.Validate(value.Canonical);
        Assert.Equal($"app={Game};protocol=ANY;remote=103.10.124.0/24,155.133.226.75", value.Canonical);
        Assert.Equal(value.Canonical, FirewallRuleValue.Parse(value.Canonical).Canonical);
    }

    [Theory]
    [InlineData("cs2.exe", "ANY", "1.2.3.4")] // not a full path
    [InlineData(@"C:\Games\cs2.exe", "ICMP", "1.2.3.4")]
    [InlineData(@"C:\Games\cs2.exe", "ANY", "1.2.0.0/16")] // wider than a /24
    [InlineData(@"C:\Games\cs2.exe", "ANY", "0.0.0.0/0")]
    [InlineData(@"C:\Games\cs2.exe", "ANY", "192.168.1.1")] // never the local network
    [InlineData(@"C:\Games\cs2.exe", "ANY", "not-an-ip")]
    public void RefusesARuleThatCouldBlockMoreThanGameServers(string application, string protocol, string address) =>
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            Specification.Validate(FirewallRuleValue.Create(application, protocol, [address]).Canonical));

    [Fact]
    public void RefusesAnEmptyOrNonCanonicalList()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => Specification.Validate($"app={Game};protocol=ANY;remote="));
        Assert.Throws<ArgumentOutOfRangeException>(() => Specification.Validate($"app={Game};protocol=ANY;remote=9.9.9.9,1.1.1.1"));
    }

    [Theory]
    [InlineData("SockTuner GeoFilter cs2")]
    [InlineData("SockTuner GeoFilter call-of-duty")]
    public void ManagesOnlyItsOwnRules(string name) =>
        Assert.Equal(name, Specification.ResolveAddress(name).TargetId);

    [Theory]
    [InlineData("Block everything")]
    [InlineData("SockTuner GeoFilter ..\\x")]
    [InlineData(null)]
    public void RefusesARuleItDidNotCreate(string? name) =>
        Assert.Throws<ArgumentException>(() => Specification.ResolveAddress(name));

    [Fact]
    public void TheEngineResolvesTheFirewallBackend() =>
        Assert.IsType<FirewallRuleSpecification>(SettingSpecifications.From([])(FirewallRuleSpecification.SettingId, "SockTuner GeoFilter cs2"));
}

public class FirewallAddressTests
{
    [Theory]
    [InlineData("1.2.3.4/255.255.255.255", "1.2.3.4")]
    [InlineData("1.2.3.9/255.255.255.0", "1.2.3.0/24")]
    [InlineData("1.2.3.4/32", "1.2.3.4")]
    [InlineData("2001:db8::1", "2001:db8::1")]
    [InlineData("2001:db8:1:2::5/48", "2001:db8:1::/48")]
    public void NormalisesWhatWindowsReportsBack(string reported, string canonical) =>
        Assert.Equal(canonical, FirewallAddress.Canonical(reported));

    [Theory]
    [InlineData("1.2.3.4/255.0.255.0")] // not a contiguous mask
    [InlineData("1.2.3.4/33")]
    [InlineData("1.2.3.4/5/6")]
    public void RejectsMalformedNetworks(string text) => Assert.False(FirewallAddress.TryParse(text, out _, out _));
}

public class GeoFilterPlannerTests
{
    // Milan, with Frankfurt (~515 km), Stockholm (~1650 km) and an address with no place.
    private static readonly (double, double) Milan = (45.46, 9.19);
    private static readonly GeoServer Frankfurt = new("155.133.226.75", "Frankfurt", 50.11, 8.68, false, 18);
    private static readonly GeoServer Stockholm = new("162.254.197.36", "Stockholm", 59.33, 18.06, false, 40);
    private static readonly GeoServer Nowhere = new("8.8.4.4", "8.8.4.4", null, null, true);

    [Fact]
    public void BlocksServersBeyondTheRadiusOnly()
    {
        var rows = GeoFilterPlanner.Decide([Frankfurt, Stockholm, Nowhere], new GeoFilterSettings("cs2", RadiusKm: 1000), Milan);

        Assert.Equal(["162.254.197.36"], GeoFilterPlanner.BlockedAddresses(rows));
        Assert.Equal(GeoServerDecision.Unknown, rows.Single(row => row.Server == Nowhere).Decision);
    }

    [Fact]
    public void PingLimitBlocksANearButSlowServer()
    {
        var rows = GeoFilterPlanner.Decide([Frankfurt with { PingMs = 90 }, Stockholm], new GeoFilterSettings("cs2", MaxPingMs: 60), Milan);

        Assert.Equal(GeoServerDecision.BlockedByPing, rows.Single(row => row.Server.Address == Frankfurt.Address).Decision);
        Assert.Equal(GeoServerDecision.Allowed, rows.Single(row => row.Server.Address == Stockholm.Address).Decision);
    }

    [Fact]
    public void YourChoicesWinOverTheLimits()
    {
        var settings = new GeoFilterSettings("cs2", RadiusKm: 1000, Allowed: [Stockholm.Address], Denied: [Frankfurt.Address]);

        var rows = GeoFilterPlanner.Decide([Frankfurt, Stockholm], settings, Milan);

        Assert.Equal([Frankfurt.Address], GeoFilterPlanner.BlockedAddresses(rows));
        Assert.Equal(GeoServerDecision.AllowedByYou, rows.Single(row => row.Server == Stockholm).Decision);
    }

    [Fact]
    public void NoLocationForYouMeansNoDistanceBlock()
    {
        var rows = GeoFilterPlanner.Decide([Stockholm], new GeoFilterSettings("cs2", RadiusKm: 100), me: null);
        Assert.Empty(GeoFilterPlanner.BlockedAddresses(rows));
    }

    [Fact]
    public void NeverListsALocalAddress() =>
        Assert.Empty(GeoFilterPlanner.Decide([new GeoServer("192.168.1.1", "router", 45, 9, true, 1)], new GeoFilterSettings("cs2", Denied: ["192.168.1.1"]), Milan));

    [Fact]
    public void StoreKeepsSettingsAndNewestSightingsPerGame()
    {
        var folder = Path.Combine(Path.GetTempPath(), $"socktuner-test-{Guid.NewGuid():N}");
        try
        {
            GeoFilterStore.Save(new GeoFilterSettings("cs2", RadiusKm: 1500, Denied: ["1.2.3.4"]), folder);
            GeoFilterStore.AddSighting("cs2", Frankfurt, folder);
            GeoFilterStore.AddSighting("cs2", Stockholm, folder);
            GeoFilterStore.AddSighting("cs2", Frankfurt with { PingMs = 20 }, folder);

            Assert.Equal(1500, GeoFilterStore.Load("cs2", folder).RadiusKm);
            Assert.Equal(["1.2.3.4"], GeoFilterStore.Load("cs2", folder).DeniedAddresses);
            Assert.Equal([Frankfurt.Address, Stockholm.Address], GeoFilterStore.Sightings("cs2", folder).Select(server => server.Address));
            Assert.Equal(20, GeoFilterStore.Sightings("cs2", folder)[0].PingMs);
            Assert.Equal(0, GeoFilterStore.Load("valorant", folder).RadiusKm);
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    [Fact]
    public void OnlyTitlesWhereMatchmakingCanBeSteeredAreMarkedUseful() =>
        Assert.Equal(["cs2", "call-of-duty"], GameCatalog.All.Where(game => game.RegionFilter).Select(game => game.Id));
}
