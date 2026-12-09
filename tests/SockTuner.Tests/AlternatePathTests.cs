using System.Net;
using SockTuner.Models;
using SockTuner.Services.Collection;

namespace SockTuner.Tests;

public class AlternatePathTests
{
    [Theory]
    [InlineData("CloudflareWARP", "Cloudflare WARP Interface Tunnel", PathKind.Warp)]
    [InlineData("Tailscale", "Tailscale Tunnel", PathKind.Tailscale)]
    [InlineData("ZeroTier One [abcd]", "ZeroTier Virtual Port", PathKind.ZeroTier)]
    [InlineData("wg0", "WireGuard Tunnel", PathKind.WireGuard)]
    [InlineData("Ethernet", "Intel(R) Ethernet Controller I225-V", null)]
    [InlineData("Wi-Fi", "Intel(R) Wi-Fi 6E AX211 160MHz", null)]
    public void TunnelsAreRecognisedByNameOrDriver(string name, string description, PathKind? kind) =>
        Assert.Equal(kind, AlternatePaths.Classify(name, description));

    private static PathMeasurement Measured(PathKind kind, double median, double p95, double loss = 0, bool answered = true) =>
        new(new NetworkPath(kind, AlternatePaths.Display(kind), kind.ToString(), IPAddress.Loopback),
            new ProbeStatistics(kind.ToString(), "192.0.2.1", 30, answered ? 30 : 0, answered ? loss : 100, answered ? median - 1 : null,
                answered ? median : null, answered ? median : null, answered ? p95 : null, answered ? p95 : null, answered ? p95 : null,
                answered ? 1 : null, [], null));

    [Fact]
    public void AFasterRouteWinsOnlyByAtLeastThreeMilliseconds()
    {
        var (winner, gain) = PathComparison.Best([Measured(PathKind.Direct, 40, 50), Measured(PathKind.Warp, 33, 45)]);
        Assert.Equal(PathKind.Warp, winner!.Path.Kind);
        Assert.Equal(7, gain);

        Assert.Null(PathComparison.Best([Measured(PathKind.Direct, 40, 50), Measured(PathKind.Warp, 38, 45)]).Winner);
    }

    [Fact]
    public void AFasterMedianDoesNotWinWithWorseSpikesOrLoss()
    {
        Assert.Null(PathComparison.Best([Measured(PathKind.Direct, 40, 50), Measured(PathKind.Warp, 30, 80)]).Winner);
        Assert.Null(PathComparison.Best([Measured(PathKind.Direct, 40, 50), Measured(PathKind.Tailscale, 30, 40, loss: 3)]).Winner);
    }

    [Fact]
    public void WhenDirectDoesNotAnswerTheFastestReachableRouteIsNamed()
    {
        var (winner, gain) = PathComparison.Best(
        [
            Measured(PathKind.Direct, 0, 0, answered: false),
            Measured(PathKind.WireGuard, 60, 70),
            Measured(PathKind.Warp, 50, 90)
        ]);
        Assert.Equal(PathKind.Warp, winner!.Path.Kind);
        Assert.Equal(0, gain);
    }

    [Fact]
    public void OnlyDirectMeansNoWinner() => Assert.Null(PathComparison.Best([Measured(PathKind.Direct, 40, 50)]).Winner);

    [Theory]
    [InlineData(System.Net.NetworkInformation.NetworkInterfaceType.Ethernet, "Intel(R) Ethernet Controller I225-V", "Ethernet")]
    [InlineData(System.Net.NetworkInformation.NetworkInterfaceType.Wireless80211, "Intel(R) Wi-Fi 6E AX211 160MHz", "Wi-Fi")]
    [InlineData(System.Net.NetworkInformation.NetworkInterfaceType.Ethernet, "Remote NDIS based Internet Sharing Device", "Phone or mobile data")]
    [InlineData(System.Net.NetworkInformation.NetworkInterfaceType.Ethernet, "Bluetooth Device (Personal Area Network)", "Phone or mobile data")]
    [InlineData(System.Net.NetworkInformation.NetworkInterfaceType.Wwanpp, "Generic Mobile Broadband Adapter", "Phone or mobile data")]
    public void SecondLinesAreNamedByWhatIsPluggedIn(System.Net.NetworkInformation.NetworkInterfaceType type, string description, string expected) =>
        Assert.Equal(expected, AlternatePaths.LineName(type, description));

    [Fact]
    public void AnotherLineCanWinLikeATunnel()
    {
        var (winner, gain) = PathComparison.Best([Measured(PathKind.Direct, 40, 60), Measured(PathKind.Line, 12, 20)]);
        Assert.Equal((PathKind.Line, 28.0), (winner!.Path.Kind, gain));
    }
}
