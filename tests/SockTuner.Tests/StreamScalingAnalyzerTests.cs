using SockTuner.Models;
using SockTuner.Services.Diagnosis;
using SockTuner.Views;

namespace SockTuner.Tests;

public class StreamScalingAnalyzerTests
{
    // Bytes over ten seconds at the given rate.
    private static ThroughputResult Run(int streams, double megabits, bool completed = true, string? error = null) =>
        new("https://example.test/file", TransferDirection.Download, streams,
            (long)(megabits * 1_000_000 / 8 * 10), TimeSpan.FromSeconds(10), completed, error);

    [Fact]
    public void SimilarRatesMeanOneConnectionFillsTheLine()
    {
        var scaling = StreamScalingAnalyzer.Analyze(Run(1, 90), Run(8, 100), 20);

        Assert.Equal(StreamScalingVerdict.OneConnectionFillsTheLine, scaling.Verdict);
    }

    [Fact]
    public void AnUnscaledWindowPerRoundTripIsWindowLimited()
    {
        // 65535 bytes every 50 ms is about 10.5 Mbit/s.
        var scaling = StreamScalingAnalyzer.Analyze(Run(1, 10.5), Run(8, 80), 50);

        Assert.Equal(StreamScalingVerdict.WindowLimited, scaling.Verdict);
        Assert.InRange(scaling.InFlightBytes!.Value, 60_000, 70_000);
    }

    [Fact]
    public void AFasterMultiStreamRunWithAWideWindowIsAPerConnectionLimit()
    {
        var scaling = StreamScalingAnalyzer.Analyze(Run(1, 40), Run(8, 200), 20);

        Assert.Equal(StreamScalingVerdict.PerConnectionLimit, scaling.Verdict);
        Assert.Equal(5, scaling.Ratio, 3);
    }

    [Fact]
    public void WithoutARoundTripTheCapIsNotBlamedOnTheWindow() =>
        Assert.Equal(StreamScalingVerdict.PerConnectionLimit, StreamScalingAnalyzer.Analyze(Run(1, 10.5), Run(8, 80), null).Verdict);

    [Theory]
    [InlineData(false, null)]
    [InlineData(true, "refused")]
    public void AStoppedOrFailedRunIsNotCompared(bool completed, string? error) =>
        Assert.Equal(StreamScalingVerdict.NotComparable,
            StreamScalingAnalyzer.Analyze(Run(1, 10, completed, error), Run(8, 80), 20).Verdict);

    [Fact]
    public void TheVerdictTextNamesBothRates()
    {
        var single = Run(1, 40);
        var several = Run(8, 200);

        var text = ThroughputView.DescribeScaling(StreamScalingAnalyzer.Analyze(single, several, 20), single, several);

        Assert.Contains("40.0 Mbit/s", text);
        Assert.Contains("200.0 Mbit/s", text);
        Assert.Contains("5.0×", text);
    }
}
