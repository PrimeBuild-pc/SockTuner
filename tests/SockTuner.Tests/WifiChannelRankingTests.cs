using SockTuner.Models;
using SockTuner.Services.Collection;
using SockTuner.Services.Diagnosis;
using SockTuner.Views;

namespace SockTuner.Tests;

public class WifiChannelRankingTests
{
    private static WifiBssInfo Bss(string bssid, int primary, int width, int? centre, int rssi, DateTimeOffset? seen = null) =>
        WifiBssInfo.FromFrequency(bssid, "net-" + bssid, WifiBssInfo.FrequencyFor(WifiBand.FiveGhz, primary) * 1000,
            width, centre, rssi, lastSeen: seen);

    private static WifiRadioInfo Radio(params WifiBssInfo[] scan) => new(
        "guid", "Wi-Fi", scan[0].Ssid, scan[0].Bssid, 80, 400_000, 400_000, scan[0], scan);

    [Fact]
    public void ABusyBlockPointsToTheClearestNonDfsBlock()
    {
        var radio = Radio(Bss("own", 36, 80, 42, -50), Bss("loud", 44, 80, 42, -55), Bss("far", 149, 80, 155, -88));

        var ranking = WifiRadioAnalyzer.RankFiveGhzBlocks(radio);

        // 52-64 and 100-144 are equally clear but DFS; 149-161 only hears a neighbour below -85 dBm.
        Assert.Equal((149, 161, false, false), (ranking[0].FirstChannel, ranking[0].LastChannel, ranking[0].Dfs, ranking[0].Current));
        Assert.Equal(80, ranking[0].WidthMhz);
        Assert.True(ranking.Single(block => block.FirstChannel == 36).Current);
        Assert.Equal(6, ranking.Count);
    }

    [Fact]
    public void AClearCurrentBlockStaysFirst()
    {
        var radio = Radio(Bss("own", 100, 80, 106, -50), Bss("other", 36, 80, 42, -60));

        Assert.True(WifiRadioAnalyzer.RankFiveGhzBlocks(radio)[0].Current);
    }

    [Fact]
    public void TwentyMegahertzRankingIncludesChannel165()
    {
        var ranking = WifiRadioAnalyzer.RankFiveGhzBlocks(Radio(Bss("own", 36, 20, null, -50)));

        Assert.Equal(25, ranking.Count);
        Assert.Contains(ranking, block => block.FirstChannel == 165 && block.LastChannel == 165);
        Assert.True(ranking[0].Current);
    }

    [Fact]
    public void ACongestedFiveGhzLinkNamesTheBlockToMoveTo()
    {
        var radio = Radio(Bss("own", 36, 80, 42, -50), Bss("a", 36, 80, 42, -55), Bss("b", 40, 80, 42, -60),
            Bss("c", 44, 80, 42, -62), Bss("d", 48, 80, 42, -64));

        var finding = Assert.Single(WifiRadioAnalyzer.Analyze(radio), item => item.Title.Contains("share this channel"));

        Assert.Contains("channels 149–161", finding.Action);
    }

    [Fact]
    public void NoRankingOffFiveGhz()
    {
        var own = WifiBssInfo.FromFrequency("own", "home", 2_437_000, 20, null, -50);

        Assert.Empty(WifiRadioAnalyzer.RankFiveGhzBlocks(Radio(own)));
    }

    [Fact]
    public void HostTimestampsBecomeTimesOrNothing()
    {
        var seen = new DateTimeOffset(2026, 12, 9, 10, 0, 0, TimeSpan.Zero);

        Assert.Equal(seen, WindowsWifiInventory.HostTime((ulong)seen.ToFileTime()));
        Assert.Null(WindowsWifiInventory.HostTime(0));
        Assert.Null(WindowsWifiInventory.HostTime(ulong.MaxValue));
        Assert.Null(WindowsWifiInventory.HostTime((ulong)DateTimeOffset.Now.AddDays(1).ToFileTime()));
    }

    [Fact]
    public void BeaconAgeIsReportedOnlyWhenStamped()
    {
        var now = new DateTimeOffset(2026, 12, 9, 10, 0, 0, TimeSpan.Zero);

        Assert.Null(WifiDiagnosticsView.BeaconAge([Bss("a", 36, 20, null, -60)], now));
        Assert.Equal("Cached beacons are 5–40 s old.", WifiDiagnosticsView.BeaconAge(
            [Bss("a", 36, 20, null, -60, now.AddSeconds(-5)), Bss("b", 40, 20, null, -60, now.AddSeconds(-40))], now));
        Assert.Equal("Cached beacons are up to 10 min old: the map may miss recent changes.", WifiDiagnosticsView.BeaconAge(
            [Bss("a", 36, 20, null, -60, now.AddMinutes(-10))], now));
    }
}
