using SockTuner.Models;
using SockTuner.Services.Remediation;

namespace SockTuner.Services.Diagnosis;

public enum StreamScalingVerdict
{
    /// <summary>One connection already carries what several do: nothing limits a single download.</summary>
    OneConnectionFillsTheLine,
    /// <summary>One connection stalls at about one unscaled TCP window per round trip: the receive window is the cap.</summary>
    WindowLimited,
    /// <summary>Several connections go clearly faster for another reason: the server or the provider caps each one.</summary>
    PerConnectionLimit,
    /// <summary>A run failed or stopped early, so the two cannot be compared.</summary>
    NotComparable
}

public sealed record StreamScaling(StreamScalingVerdict Verdict, double Ratio, double? InFlightBytes);

/// <summary>
/// Compares one connection with several to the same endpoint. Multi-connection downloaders exist
/// because many servers and providers cap each connection; this says whether that is the case on
/// this line and, when it is not the server, whether the PC's own receive window is the cap.
/// </summary>
public static class StreamScalingAnalyzer
{
    /// <summary>Below this ratio the difference is within what two back-to-back runs vary by.</summary>
    public const double MeaningfulRatio = 1.3;

    public static StreamScaling Analyze(ThroughputResult single, ThroughputResult several, double? roundTripMs)
    {
        if (!Usable(single) || !Usable(several)) return new(StreamScalingVerdict.NotComparable, 0, null);

        var ratio = several.BitsPerSecond / single.BitsPerSecond;
        double? inFlight = roundTripMs is > 0 ? TcpTuningAdvisor.BandwidthDelayProductBytes(single.BitsPerSecond, roundTripMs.Value) : null;
        if (ratio < MeaningfulRatio) return new(StreamScalingVerdict.OneConnectionFillsTheLine, ratio, inFlight);

        // A connection that never has more than one unscaled window in flight is held by its own
        // receive window, whatever the line could do.
        var windowLimited = inFlight is { } bytes
            && bytes >= TcpTuningAdvisor.UnscaledWindowBytes * 0.75
            && bytes <= TcpTuningAdvisor.UnscaledWindowBytes * 1.15;
        return new(windowLimited ? StreamScalingVerdict.WindowLimited : StreamScalingVerdict.PerConnectionLimit, ratio, inFlight);
    }

    private static bool Usable(ThroughputResult result) => result.Error is null && result.Completed && result.Bytes > 0;
}
