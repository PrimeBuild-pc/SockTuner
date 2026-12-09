using SockTuner.Models;
using SockTuner.Services.Collection;

namespace SockTuner.Tests;

public class WifiSpotReadingTests
{
    private static WifiObservationSample Sample(int? rssi, uint rate = 400_000) =>
        new(DateTimeOffset.UnixEpoch, "guid", "aa:bb:cc:dd:ee:ff", rssi, rate, rate);

    [Fact]
    public void APlaceIsJudgedOnItsWeakestSecond()
    {
        var reading = WifiSpotReading.From("desk", [Sample(-52), Sample(-55), Sample(-66)]);

        Assert.Equal((-58, -66, 400_000u), (reading.AverageRssiDbm, reading.LowestRssiDbm, reading.ReceiveRateKbps));
        Assert.Equal("Usable, may spike", reading.Verdict);
    }

    [Theory]
    [InlineData(-60, "Good for gaming")]
    [InlineData(-70, "Usable, may spike")]
    [InlineData(-71, "Too weak for gaming")]
    public void VerdictsFollowTheRadioThresholds(int rssi, string expected) =>
        Assert.Equal(expected, WifiSpotReading.From("x", [Sample(rssi)]).Verdict);

    [Fact]
    public void ADriverWithoutSignalGivesNoVerdict()
    {
        var reading = WifiSpotReading.From("x", [Sample(null, 0)]);

        Assert.Null(reading.AverageRssiDbm);
        Assert.Equal(0u, reading.ReceiveRateKbps);
        Assert.Equal("Not reported", reading.Verdict);
    }

    [Fact]
    public void ExtremesNeedTwoMeasuredPlaces()
    {
        var desk = WifiSpotReading.From("desk", [Sample(-50)]);
        var sofa = WifiSpotReading.From("sofa", [Sample(-75)]);
        var blind = WifiSpotReading.From("garage", [Sample(null)]);

        Assert.Null(WifiSpotReading.Extremes([desk, blind]));
        Assert.Equal((desk, sofa), WifiSpotReading.Extremes([sofa, blind, desk]));
    }

    [Theory]
    [InlineData(-45, -45)]
    [InlineData(0, null)]
    [InlineData(-200, null)]
    [InlineData(80, null)]
    public void OnlyPlausibleDriverSignalsAreKept(int raw, int? expected) =>
        Assert.Equal(expected, WindowsWifiInventory.PlausibleRssi(raw));
}
