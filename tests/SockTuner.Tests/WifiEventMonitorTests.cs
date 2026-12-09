using System.Net;
using SockTuner.Models;
using SockTuner.Persistence;
using SockTuner.Services.Collection;

namespace SockTuner.Tests;

public class WifiEventMonitorTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 9, 20, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(0x08u, 21u, WifiLinkEventKind.Disconnected)]
    [InlineData(0x08u, 10u, WifiLinkEventKind.Reconnected)]
    [InlineData(0x10u, 6u, WifiLinkEventKind.Roamed)]
    public void KnownNotificationsAreClassified(uint source, uint code, WifiLinkEventKind expected) =>
        Assert.Equal(expected, WifiEventMonitor.Classify(source, code));

    [Theory]
    [InlineData(0x08u, 7u)]   // scan complete: Windows' own scan, not a link change
    [InlineData(0x10u, 8u)]   // signal quality change
    [InlineData(0x10u, 10u)]  // MSM disconnected: counted once, from ACM
    public void OtherNotificationsAreIgnored(uint source, uint code) =>
        Assert.Null(WifiEventMonitor.Classify(source, code));

    [Fact]
    public void ImpactCountsEventsAndTheWorstPingAroundThem()
    {
        WifiLinkEvent[] events =
        [
            new(Start.AddMinutes(1), WifiLinkEventKind.Roamed),
            new(Start.AddMinutes(1).AddSeconds(3), WifiLinkEventKind.Reconnected),
            new(Start.AddMinutes(5), WifiLinkEventKind.Disconnected)
        ];
        ProbeSample[] samples =
        [
            new(Start.AddSeconds(30), 400), // far from any event: not counted
            new(Start.AddMinutes(1).AddSeconds(1), 180),
            new(Start.AddMinutes(1).AddSeconds(4), null),
            new(Start.AddMinutes(5).AddSeconds(10), 95),
            new(Start.AddMinutes(5).AddSeconds(20), 300) // after the window
        ];

        var impact = WifiSessionImpact.From(events, samples);

        Assert.Equal(new WifiSessionImpact(1, 1, 180, 1), impact);
    }

    [Fact]
    public void QuietWifiHasNoWorstPing() =>
        Assert.Equal(new WifiSessionImpact(0, 0, null, 0), WifiSessionImpact.From([], [new(Start, 20)]));

    [Fact]
    public void StartingAndStoppingTheMonitorIsSafeWithOrWithoutWlan()
    {
        // Without the WLAN service (CI runners) TryStart returns null; with it, nothing queues until a link changes.
        using var monitor = WifiEventMonitor.TryStart();
        Assert.All(monitor?.Drain() ?? [], item => Assert.NotEqual(default, item.At));
        monitor?.Dispose();
    }

    [Fact]
    public void LoopbackIsNotWifi() => Assert.False(WifiEventMonitor.RoutesOverWifi(IPAddress.Loopback));

    [Fact]
    public void OlderSessionFilesLoadWithoutWifiCounts()
    {
        var path = Path.Combine(Path.GetTempPath(), $"socktuner-test-{Guid.NewGuid():N}.json");
        try
        {
            File.WriteAllText(path, """[{"GameId":"cs2","GameName":"CS2","Started":"2026-12-01T20:00:00+00:00","Ended":"2026-12-01T21:00:00+00:00","Server":"1.2.3.4","Region":null,"Sent":10,"Received":10,"MinimumMs":10,"AverageMs":12,"JitterMs":1,"LossPercent":0}]""");

            var session = Assert.Single(GameSessionStore.Load(path));

            Assert.Null(session.WifiDisconnects);
            Assert.Null(session.WifiRoams);
        }
        finally
        {
            File.Delete(path);
        }
    }
}
