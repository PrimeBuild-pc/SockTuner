using SockTuner.Models;

namespace SockTuner.Services.Diagnosis;

public enum ActivityFit { Yes, Borderline, No, Unknown }

/// <summary>One everyday activity, judged on a quiet line and while the line is saturated.</summary>
public sealed record ActivityRow(string Activity, ActivityFit Idle, ActivityFit Loaded)
{
    public static string Glyph(ActivityFit fit) => fit switch
    {
        ActivityFit.Yes => "✓",
        ActivityFit.Borderline => "~",
        ActivityFit.No => "✗",
        _ => "—"
    };

    public string IdleGlyph => Glyph(Idle);
    public string LoadedGlyph => Glyph(Loaded);
}

/// <summary>
/// What the bufferbloat test means for everyday use. Each activity is held to published limits,
/// applied to the measured 95th-percentile round trip (the slow moments a call or match actually
/// feels, not the average), jitter and loss, idle and under load:
/// <list type="bullet">
/// <item>Browsing: p95 ≤ 300 ms, loss ≤ 2 %. A page load is dozens of round trips; past this it visibly stalls.</item>
/// <item>Voice calls: p95 ≤ 150 ms, jitter ≤ 30 ms, loss ≤ 1 %. ITU-T G.114 puts 150 ms one-way as the limit for
/// natural conversation; using the round trip is the stricter reading.</item>
/// <item>Video calls: the voice limits plus ≥ 4 Mbps measured each way (Zoom asks 3.8 Mbps for 1080p group calls).</item>
/// <item>4K streaming: buffered, so latency does not matter; loss ≤ 2 % and ≥ 15 Mbps measured download (Netflix's 4K figure).</item>
/// <item>Gaming: the playability verdict for a 64 Hz shooter (<see cref="PlayabilityAnalyzer"/>), derived from its tick rate.</item>
/// </list>
/// </summary>
public static class ActivityMatrix
{
    public static IReadOnlyList<ActivityRow> Assess(LoadedLatencyResult? download, LoadedLatencyResult? upload)
    {
        var results = new[] { download, upload }.OfType<LoadedLatencyResult>().ToArray();
        if (results.Length == 0) return [];

        var idle = results[0].Idle;
        var loaded = results.Select(result => result.Loaded).ToArray();
        double? downloadMbps = download is null ? null : download.Load.BitsPerSecond / 1_000_000;
        double? uploadMbps = upload is null ? null : upload.Load.BitsPerSecond / 1_000_000;
        double? callMbps = downloadMbps is { } down && uploadMbps is { } up ? Math.Min(down, up) : downloadMbps ?? uploadMbps;

        ActivityRow Row(string name, Func<ProbeStatistics, ActivityFit> judge) =>
            new(name, judge(idle), loaded.Select(judge).Aggregate(ActivityFit.Yes, Worst));

        return
        [
            Row("Browsing", stats => Limits(stats, 300, null, 2)),
            Row("Voice calls", stats => Limits(stats, 150, 30, 1)),
            Row("Video calls", stats => Worst(Limits(stats, 150, 30, 1), Capacity(callMbps, 4))),
            Row("4K streaming", stats => Worst(Limits(stats, null, null, 2), Capacity(downloadMbps, 15))),
            Row("Gaming", Gaming)
        ];
    }

    private static ActivityFit Limits(ProbeStatistics stats, double? p95Ms, double? jitterMs, double lossPercent)
    {
        if (stats.Received == 0) return ActivityFit.Unknown;
        if (stats.LossPercent > lossPercent) return ActivityFit.No;
        if (p95Ms is { } limit)
        {
            if (stats.P95Ms is not { } p95) return ActivityFit.Unknown;
            if (p95 > limit) return ActivityFit.No;
        }
        if (jitterMs is { } jitterLimit && stats.JitterMs is { } jitter && jitter > jitterLimit) return ActivityFit.No;
        return ActivityFit.Yes;
    }

    private static ActivityFit Capacity(double? mbps, double needed) =>
        mbps is not { } value || value <= 0 ? ActivityFit.Unknown : value >= needed ? ActivityFit.Yes : ActivityFit.No;

    private static ActivityFit Gaming(ProbeStatistics stats) =>
        PlayabilityAnalyzer.Judge(stats, GameProfiles.Get("standard-shooter")).Grade switch
        {
            PlayabilityGrade.Good => ActivityFit.Yes,
            PlayabilityGrade.Playable => ActivityFit.Borderline,
            PlayabilityGrade.Poor => ActivityFit.No,
            _ => ActivityFit.Unknown
        };

    /// <summary>No beats Unknown beats Borderline beats Yes: an unmeasured part never reads as a pass.</summary>
    public static ActivityFit Worst(ActivityFit first, ActivityFit second) =>
        Rank(first) >= Rank(second) ? first : second;

    private static int Rank(ActivityFit fit) => fit switch
    {
        ActivityFit.Yes => 0,
        ActivityFit.Borderline => 1,
        ActivityFit.Unknown => 2,
        _ => 3
    };
}
