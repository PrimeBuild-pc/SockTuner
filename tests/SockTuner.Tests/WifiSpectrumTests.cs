using SockTuner.Models;
using SockTuner.Views.Controls;

namespace SockTuner.Tests;

public class WifiSpectrumTests
{
    [Theory]
    [InlineData(WifiBand.TwoPointFourGhz)]
    [InlineData(WifiBand.FiveGhz)]
    [InlineData(WifiBand.SixGhz)]
    public void EveryAxisChannelFallsInsideTheDrawnRange(WifiBand band)
    {
        var (low, high) = WifiSpectrum.Range(band);
        foreach (var channel in WifiSpectrum.AxisChannels(band))
        {
            var frequency = WifiBssInfo.FrequencyFor(band, channel);
            Assert.InRange(frequency, low, high);
        }
    }

    [Fact]
    public void AWideChannelIsDrawnAcrossItsWholeSpan()
    {
        // Primary channel 36 with an 80 MHz block centred on channel 42: 5170-5250 MHz.
        var bss = WifiBssInfo.FromFrequency("aa:bb:cc:dd:ee:ff", "home", 5_180_000, 80, 42, -50);

        var left = WifiSpectrum.Share(bss.Band, bss.SpanLowMhz);
        var right = WifiSpectrum.Share(bss.Band, bss.SpanHighMhz);

        Assert.Equal((5170 - 5150) / 745d, left, 6);
        Assert.Equal((5250 - 5150) / 745d, right, 6);
    }

    [Theory]
    [InlineData(-120, 0)]
    [InlineData(WifiSpectrum.FloorDbm, 0)]
    [InlineData(WifiSpectrum.CeilingDbm, 1)]
    [InlineData(-10, 1)]
    public void SignalHeightIsClampedToThePlot(int rssi, double expected) =>
        Assert.Equal(expected, WifiSpectrum.SignalShare(rssi));
}
