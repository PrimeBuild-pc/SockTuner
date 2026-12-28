using System.IO;
using SockTuner.Models;
using SockTuner.Persistence;
using SockTuner.Services.Collection;
using SockTuner.Services.Diagnosis;

namespace SockTuner.Tests;

public class ActivityMatrixTests
{
    private static ProbeStatistics Probe(double p95, double jitter, double loss = 0) =>
        new("Latency", "192.0.2.10", 100, 100 - (int)loss, loss, p95 / 3, p95 / 2, p95 / 2, p95, p95, p95, jitter, [], null);

    private static LoadedLatencyResult Run(TransferDirection direction, ProbeStatistics idle, ProbeStatistics loaded, double mbps) =>
        new(direction, idle, loaded, new ThroughputResult("http://example.test", direction, 4, (long)(mbps * 1_000_000 / 8 * 10), TimeSpan.FromSeconds(10), true));

    private static ActivityRow Row(IReadOnlyList<ActivityRow> rows, string name) => rows.Single(row => row.Activity == name);

    [Fact]
    public void NothingMeasuredGivesNoRows() => Assert.Empty(ActivityMatrix.Assess(null, null));

    [Fact]
    public void BufferbloatBreaksCallsButNotBrowsing()
    {
        var rows = ActivityMatrix.Assess(Run(TransferDirection.Download, Probe(20, 2), Probe(250, 40), 100), null);

        Assert.Equal(ActivityFit.Yes, Row(rows, "Voice calls").Idle);
        Assert.Equal(ActivityFit.No, Row(rows, "Voice calls").Loaded);
        Assert.Equal(ActivityFit.Yes, Row(rows, "Browsing").Loaded);
        Assert.Equal(ActivityFit.Yes, Row(rows, "4K streaming").Loaded);
    }

    [Fact]
    public void SlowLineFailsStreamingEvenWhenQuiet()
    {
        var rows = ActivityMatrix.Assess(Run(TransferDirection.Download, Probe(20, 2), Probe(25, 2), 8), null);
        Assert.Equal(ActivityFit.No, Row(rows, "4K streaming").Idle);
        Assert.Equal(ActivityFit.Yes, Row(rows, "Voice calls").Idle);
    }

    [Fact]
    public void VideoCallsNeedBothDirectionsAndTheWorstLoadedPhaseDecides()
    {
        var rows = ActivityMatrix.Assess(
            Run(TransferDirection.Download, Probe(20, 2), Probe(30, 3), 100),
            Run(TransferDirection.Upload, Probe(20, 2), Probe(400, 3), 2));

        Assert.Equal(ActivityFit.No, Row(rows, "Video calls").Idle);   // 2 Mbps up is below 4 Mbps
        Assert.Equal(ActivityFit.No, Row(rows, "Browsing").Loaded);    // the upload phase reached 400 ms
    }

    [Fact]
    public void LossFailsCallsAndUnknownNeverPasses()
    {
        var rows = ActivityMatrix.Assess(Run(TransferDirection.Download, Probe(20, 2, loss: 3), Probe(20, 2), 0), null);
        Assert.Equal(ActivityFit.No, Row(rows, "Voice calls").Idle);
        Assert.Equal(ActivityFit.Unknown, Row(rows, "4K streaming").Loaded);
        Assert.Equal(ActivityFit.Unknown, ActivityMatrix.Worst(ActivityFit.Yes, ActivityFit.Unknown));
        Assert.Equal(ActivityFit.No, ActivityMatrix.Worst(ActivityFit.No, ActivityFit.Unknown));
    }
}

public class LocalNetworkTests
{
    private static readonly OuiDirectory Vendors = OuiDirectory.Read(new StringReader("F4F26D\tTP-LINK TECHNOLOGIES CO.,LTD.\n001A11\tGoogle, Inc.\nbad line\n"));

    [Theory]
    [InlineData("F4:F2:6D:01:02:03", "TP-LINK TECHNOLOGIES CO.,LTD.")]
    [InlineData("f4-f2-6d-01-02-03", "TP-LINK TECHNOLOGIES CO.,LTD.")]
    [InlineData("00:1A:11:00:00:01", "Google, Inc.")]
    [InlineData("00:00:00:00:00:01", null)]
    [InlineData("F6:F2:6D:01:02:03", null)] // locally administered: randomised, no maker
    [InlineData("", null)]
    public void VendorComesFromTheFirstThreeBytes(string mac, string? vendor) => Assert.Equal(vendor, Vendors.Vendor(mac));

    [Fact]
    public void BundledOuiListLoads() => Assert.NotNull(OuiDirectory.Shared.Vendor("00:00:00:00:00:00"));

    [Fact]
    public void SubnetIsTheOwn24WithoutNetworkAndBroadcast()
    {
        var hosts = LocalNetworkScanner.Subnet(System.Net.IPAddress.Parse("192.168.1.42")).ToList();
        Assert.Equal(254, hosts.Count);
        Assert.Equal("192.168.1.1", hosts[0].ToString());
        Assert.Equal("192.168.1.254", hosts[^1].ToString());
    }

    [Fact]
    public void NetBiosQueryAsksForTheWildcardNodeStatus()
    {
        var query = LocalNetworkScanner.NetBiosQuery();
        Assert.Equal(50, query.Length);
        Assert.Equal(0x20, query[12]);
        Assert.Equal((byte)'C', query[13]); // '*' = 0x2A → 'A'+2, 'A'+10
        Assert.Equal((byte)'K', query[14]);
        Assert.Equal(0x21, query[47]);
    }

    [Fact]
    public void NetBiosReplyGivesTheFirstUniqueWorkstationName()
    {
        var reply = new byte[57 + 3 * 18];
        reply[56] = 3;
        void Name(int index, string name, byte suffix, byte flags)
        {
            var offset = 57 + index * 18;
            System.Text.Encoding.ASCII.GetBytes(name.PadRight(15)).CopyTo(reply, offset);
            reply[offset + 15] = suffix;
            reply[offset + 16] = flags;
        }
        Name(0, "WORKGROUP", 0x00, 0x80); // group name
        Name(1, "NAS", 0x20, 0x00);       // server service
        Name(2, "NAS", 0x00, 0x00);

        Assert.Equal("NAS", LocalNetworkScanner.ParseNetBiosName(reply));
        Assert.Null(LocalNetworkScanner.ParseNetBiosName(new byte[20]));
        Assert.Null(LocalNetworkScanner.ParseNetBiosName(reply[..60]));
    }

    [Fact]
    public void DeviceNamesAreSavedAndForgotten()
    {
        var path = Path.Combine(Path.GetTempPath(), $"socktuner-names-{Guid.NewGuid():N}.json");
        try
        {
            DeviceNameStore.Set("AA:BB:CC:00:00:01", "  Living room TV ", path);
            Assert.Equal("Living room TV", DeviceNameStore.Load(path)["aa:bb:cc:00:00:01"]);
            DeviceNameStore.Set("AA:BB:CC:00:00:01", "", path);
            Assert.Empty(DeviceNameStore.Load(path));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void AppTrafficAddsUpProcessesOfOneAppBusiestFirst()
    {
        var apps = AppTrafficSample.ByApp(
        [
            new(10, "chrome", 1_000, 2_000_000, 10),
            new(11, "chrome", 1_000, 3_000_000, 10),
            new(12, "svchost", 0, 22_500_000, 10),
            new(13, "idle", 0, 0, 10)
        ]);

        Assert.Equal(["svchost", "chrome"], apps.Select(app => app.Name));
        Assert.Equal(18, apps[0].DownloadMbps, 3);
        Assert.Equal(0, apps[1].ProcessId);
        Assert.Equal(5_000_000, apps[1].ReceivedBytes);
    }

    [Theory]
    [InlineData("127.0.0.1", "127.0.0.1", true)]
    [InlineData("::1", "::1", true)]
    [InlineData("192.168.1.5", "192.168.1.5", true)]
    [InlineData("192.168.1.5", "192.168.1.1", false)]
    public void TrafficThatStaysOnThePcIsNotNetworkUse(string source, string destination, bool local) =>
        Assert.Equal(local, EtwUdpFlowCapture.IsLocalTraffic(System.Net.IPAddress.Parse(source), System.Net.IPAddress.Parse(destination)));
}
