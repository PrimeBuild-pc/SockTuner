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

/// <summary>A flow's arrivals judged against the game's tick rate.</summary>
/// <param name="ExcessMs">How far the 99th percentile gap between updates exceeds the median gap.</param>
/// <param name="LatePercent">Updates that arrived more than one tick later than the median gap.</param>
public sealed record FlowGrade(PlayabilityGrade Grade, double ExcessMs, double LatePercent);

/// <summary>One row of the table of a game's UDP flows.</summary>
public sealed record GameFlowRow(
    string Endpoint, string Protocol, double PacketsPerSecond, int PacketsSent, int PacketsReceived,
    double Kilobytes, double? Regularity, bool IsGameServer);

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

    /// <summary>
    /// The longest wait between two packets in each second of the capture. A gap counts in every
    /// second it covers, so a hole of several seconds does not leave empty ones. Null under the same
    /// conditions as <see cref="Irregularity"/>.
    /// </summary>
    public static IReadOnlyList<double>? WorstGapPerSecond(IReadOnlyList<double> arrivalOffsetsMs, int lostEvents)
    {
        if (Irregularity(arrivalOffsetsMs, lostEvents) is null) return null;
        var ordered = arrivalOffsetsMs.Order().ToArray();
        var worst = new double[(int)((ordered[^1] - ordered[0]) / 1000) + 1];
        for (var index = 1; index < ordered.Length; index++)
        {
            var gap = ordered[index] - ordered[index - 1];
            var last = (int)((ordered[index] - ordered[0]) / 1000);
            for (var second = (int)((ordered[index - 1] - ordered[0]) / 1000); second <= last; second++)
                worst[second] = Math.Max(worst[second], gap);
        }

        return worst;
    }

    /// <summary>
    /// Null under the same conditions as <see cref="Irregularity"/>. Packets within a quarter tick of
    /// each other are one server update, so a server sending two packets a tick is not judged late.
    /// The median gap is the server's own cadence; only what exceeds it is compared with the limits.
    /// </summary>
    public static FlowGrade? Grade(IReadOnlyList<double> arrivalOffsetsMs, GameProfile profile, int lostEvents)
    {
        if (Irregularity(arrivalOffsetsMs, lostEvents) is null) return null;
        var updates = new List<double>();
        foreach (var at in arrivalOffsetsMs.Order())
            if (updates.Count == 0 || at - updates[^1] > profile.TickIntervalMs / 4) updates.Add(at);
        if (updates.Count <= MinimumGaps) return null;

        var gaps = updates.Zip(updates.Skip(1), (a, b) => b - a).Order().ToArray();
        var median = ProbeStatistics.Percentile(gaps, 0.5)!.Value;
        var excess = ProbeStatistics.Percentile(gaps, 0.99)!.Value - median;
        var grade = excess <= profile.GoodJitterMs ? PlayabilityGrade.Good
            : excess <= profile.PlayableJitterMs ? PlayabilityGrade.Playable
            : PlayabilityGrade.Poor;
        return new FlowGrade(grade, excess,
            100d * gaps.Count(gap => gap > median + profile.TickIntervalMs) / gaps.Length);
    }

    /// <summary>
    /// Every flow the game had, busiest first, including those <see cref="Rank"/> leaves out. A UDP
    /// port is all there is to go on: 443 is usually QUIC, but headers cannot prove it.
    /// </summary>
    public static IReadOnlyList<GameFlowRow> Rows(IEnumerable<UdpFlowSample> flows, GameFlowCandidate? server) =>
        [.. flows
            .OrderByDescending(flow => flow.Packets)
            .Select(flow => new GameFlowRow(
                IPAddress.TryParse(flow.RemoteAddress, out var address) ? new IPEndPoint(address, flow.RemotePort).ToString() : flow.RemoteAddress,
                flow.RemotePort == 443 ? Loc.T("UDP 443 (usually QUIC)") : "UDP",
                flow.DurationSeconds > 0 ? flow.Packets / flow.DurationSeconds : 0,
                flow.PacketsSent, flow.PacketsReceived, flow.BytesTotal / 1024d,
                Regularity(flow.ArrivalOffsetsMs),
                server is not null && ReferenceEquals(flow, server.Flow)))];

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
