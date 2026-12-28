using System.Net;
using SockTuner.Models;

namespace SockTuner.Services.Diagnosis;

/// <summary>
/// One remote UDP endpoint a process exchanged packets with during a capture. Arrival offsets are
/// milliseconds from the first packet of the flow, capped by the capture, and feed the regularity test.
/// </summary>
public sealed record UdpFlowSample(
    string RemoteAddress,
    int RemotePort,
    int PacketsSent,
    int PacketsReceived,
    long BytesTotal,
    double DurationSeconds,
    IReadOnlyList<double> ArrivalOffsetsMs)
{
    public int Packets => PacketsSent + PacketsReceived;
}

/// <param name="Regularity">Coefficient of variation of the gaps between received packets; lower is steadier.</param>
public sealed record GameFlowCandidate(UdpFlowSample Flow, double PacketsPerSecond, double? Regularity, bool KnownPort, double Score)
{
    public string Endpoint => $"{Flow.RemoteAddress}:{Flow.RemotePort}";
}

/// <summary>
/// How unevenly a flow's received packets arrived. The server's own send rate is part of it, so this
/// is not pure network jitter.
/// </summary>
/// <param name="Stalls">Gaps over three times the median and over 50 ms.</param>
/// <param name="WindowSeconds">From the first to the last arrival measured.</param>
public sealed record ArrivalIrregularity(double MedianMs, double P99Ms, double LongestMs, int Stalls, double WindowSeconds);

/// <summary>
/// Picks the game server out of a game process's UDP flows. A match server talks both ways, many
/// times a second and at a steady cadence for the whole match; voice chat is bursty, telemetry and
/// matchmaking are sparse. The publisher's documented ports only add weight, never decide alone.
/// </summary>
public static class GameFlowClassifier
{
    public const int MinimumPackets = 20;
    public const double MinimumSeconds = 3;
    private const double SteadyRegularity = 1.0;
    /// <summary>Below this a 99th percentile is just the longest gap.</summary>
    public const int MinimumGaps = 100;

    public static IReadOnlyList<GameFlowCandidate> Rank(IEnumerable<UdpFlowSample> flows, GameTitle? game)
    {
        return [.. flows
            .Where(flow => IPAddress.TryParse(flow.RemoteAddress, out var address) && !GeoIpDatabase.IsPrivate(address))
            .Where(flow => flow.PacketsSent > 0 && flow.PacketsReceived > 0)
            .Select(flow =>
            {
                var rate = flow.DurationSeconds > 0 ? flow.Packets / flow.DurationSeconds : 0;
                var regularity = Regularity(flow.ArrivalOffsetsMs);
                var knownPort = game?.IsServerPort(flow.RemotePort) == true;
                var eligible = flow.Packets >= MinimumPackets && flow.DurationSeconds >= MinimumSeconds;
                var score = !eligible ? 0
                    : rate * (regularity is < SteadyRegularity ? 2 : 1) * (knownPort ? 1.5 : 1);
                return new GameFlowCandidate(flow, rate, regularity, knownPort, score);
            })
            .OrderByDescending(candidate => candidate.Score)
            .ThenByDescending(candidate => candidate.Flow.Packets)];
    }

    /// <summary>The best candidate, or null when nothing looked like a live match.</summary>
    public static GameFlowCandidate? Best(IEnumerable<UdpFlowSample> flows, GameTitle? game) =>
        Rank(flows, game).FirstOrDefault(candidate => candidate.Score > 0);

    /// <summary>
    /// Null when the figures would mislead: the trace dropped events (a lost event looks like a gap),
    /// or there are too few arrivals.
    /// </summary>
    public static ArrivalIrregularity? Irregularity(IReadOnlyList<double> arrivalOffsetsMs, int lostEvents)
    {
        if (lostEvents > 0 || arrivalOffsetsMs.Count <= MinimumGaps) return null;
        var ordered = arrivalOffsetsMs.Order().ToArray();
        var window = (ordered[^1] - ordered[0]) / 1000;
        if (window < MinimumSeconds) return null;
        var gaps = ordered.Zip(ordered.Skip(1), (a, b) => b - a).Order().ToArray();
        var median = ProbeStatistics.Percentile(gaps, 0.5)!.Value;
        return new ArrivalIrregularity(median, ProbeStatistics.Percentile(gaps, 0.99)!.Value, gaps[^1],
            gaps.Count(gap => gap > 3 * median && gap > 50), window);
    }

    /// <summary>Coefficient of variation of the inter-arrival gaps; null with fewer than three arrivals.</summary>
    public static double? Regularity(IReadOnlyList<double> arrivalOffsetsMs)
    {
        if (arrivalOffsetsMs.Count < 3) return null;
        var ordered = arrivalOffsetsMs.Order().ToArray();
        var gaps = ordered.Zip(ordered.Skip(1), (a, b) => b - a).ToArray();
        var mean = gaps.Average();
        if (mean <= 0) return null;
        var deviation = Math.Sqrt(gaps.Sum(gap => (gap - mean) * (gap - mean)) / gaps.Length);
        return deviation / mean;
    }
}
