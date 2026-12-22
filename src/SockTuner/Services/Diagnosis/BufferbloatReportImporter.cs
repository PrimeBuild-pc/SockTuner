using System.Globalization;
using System.IO;
using System.Text.Json;
using SockTuner.Models;

namespace SockTuner.Services.Diagnosis;

/// <summary>Which online test produced the file.</summary>
public enum BufferbloatReportSource
{
    /// <summary>waveform.com/tools/bufferbloat, "Download raw data" — a sectioned CSV.</summary>
    Waveform,

    /// <summary>test.libreqos.com, "JSON report" — recognised by its schema version, client and phases.</summary>
    LibreQoS,

    /// <summary>Any other bufferbloat test report with per-sample latency and phase names, as JSON.</summary>
    SampledJson
}

/// <summary>
/// One slice of the test, placed by the elapsed time the file recorded. A null value is a slice the
/// file says nothing about; <paramref name="Lost"/> counts probes the file flags as lost.
/// </summary>
public sealed record BufferbloatTimelinePoint(
    TimeSpan Elapsed,
    string? Phase,
    double? RoundTripMs,
    int Lost,
    double? DownloadMbps,
    double? UploadMbps);

/// <summary>
/// An external bufferbloat run, restated in this app's own terms.
/// </summary>
/// <remarks>
/// <para>
/// The statistics here are recomputed from the raw per-sample latencies in the file rather than
/// copied from the tool's summary. Two reasons: the app grades on the median increase and the
/// summaries report a mean, so copying them would put a number on this app's scale that was never
/// measured on it; and recomputing means an imported run and a native run are graded by one piece
/// of code. The tool's own letter is kept in <see cref="ReportedGrade"/> so the two can be shown
/// side by side, and a disagreement is worth seeing rather than hiding.
/// </para>
/// <para>
/// Everything in the file is untrusted input: every field is optional, sizes are capped, and a
/// malformed report produces an error rather than a half-populated result.
/// </para>
/// </remarks>
public sealed record ImportedBufferbloatReport(
    BufferbloatReportSource Source,
    string TestId,
    DateTimeOffset CapturedAt,
    string? ReportedGrade,
    string? Provider,
    LoadedLatencyResult? Download,
    LoadedLatencyResult? Upload)
{
    /// <summary>The rates the file states, kept apart so a direction without latency still shows its speed.</summary>
    public double? DownloadMbps { get; init; }
    public double? UploadMbps { get; init; }

    /// <summary>The site's own letter per direction, when it publishes one.</summary>
    public string? ReportedDownloadGrade { get; init; }
    public string? ReportedUploadGrade { get; init; }

    /// <summary>Median while both directions were loaded. Shown, not graded: the scale is per direction.</summary>
    public double? BidirectionalMedianMs { get; init; }

    /// <summary>Samples with neither a usable round trip nor a loss flag. They are not counted as loss.</summary>
    public int InvalidSamples { get; init; }

    /// <summary>Whether the format records lost probes at all; without that, no loss is not zero loss.</summary>
    public bool RecordsLoss { get; init; }

    /// <summary>Null when the file has no timestamps to align by.</summary>
    public IReadOnlyList<BufferbloatTimelinePoint>? Timeline { get; init; }

    /// <summary>
    /// The two runs in the order they were captured, or null when a before/after reading would be
    /// misleading: the same run twice, two different sites, or two different providers.
    /// </summary>
    public static (ImportedBufferbloatReport Before, ImportedBufferbloatReport After)? Pair(
        ImportedBufferbloatReport first, ImportedBufferbloatReport second)
    {
        if (first.Source != second.Source
            || (first.TestId == second.TestId && first.CapturedAt == second.CapturedAt)
            || (first.Provider is { } one && second.Provider is { } other
                && !string.Equals(one, other, StringComparison.OrdinalIgnoreCase)))
        {
            return null;
        }

        return first.CapturedAt <= second.CapturedAt ? (first, second) : (second, first);
    }

    /// <summary>The grade this app derives from the file's own samples, worst of the directions.</summary>
    public BufferbloatGrade? DerivedGrade
    {
        get
        {
            var grades = new[] { Download, Upload }
                .Where(result => result?.LatencyIncreaseMs is not null)
                .Select(result => LoadedLatencyAnalyzer.Grade(result!.LatencyIncreaseMs!.Value))
                .ToArray();
            return grades.Length == 0 ? null : grades.Max();
        }
    }

    public string SourceDisplay => Source switch
    {
        BufferbloatReportSource.Waveform => "Waveform bufferbloat test",
        BufferbloatReportSource.LibreQoS => "LibreQoS speed test",
        _ => "Bufferbloat test report (JSON)"
    };
}

/// <summary>
/// The measurement recommendations are built from. An import replaces everything, and a native run
/// drops what an import brought, so a direction one of them lacks is never borrowed from the other.
/// </summary>
public sealed record BufferbloatMeasurement(
    LoadedLatencyResult? Download = null,
    LoadedLatencyResult? Upload = null,
    ImportedBufferbloatReport? Imported = null)
{
    public static BufferbloatMeasurement From(ImportedBufferbloatReport report) =>
        new(report.Download, report.Upload, report);

    public BufferbloatMeasurement With(LoadedLatencyResult native)
    {
        var own = Imported is null ? this : new BufferbloatMeasurement();
        return native.Direction == TransferDirection.Download ? own with { Download = native } : own with { Upload = native };
    }
}

/// <summary>
/// Reads a bufferbloat result produced by an online test and turns it into the same
/// <see cref="LoadedLatencyResult"/> a native run produces, so every downstream analyzer — the
/// grade, the router shaping advice, the receive-window advice — works on it unchanged.
/// </summary>
public static class BufferbloatReportImporter
{
    /// <summary>Reports larger than this are refused rather than read into memory.</summary>
    public const long MaximumBytes = 32 * 1024 * 1024;

    private static readonly TimeSpan TimelineSlice = TimeSpan.FromMilliseconds(500);

    /// <summary>Later timestamps are treated as absent: no test runs this long, and each slice costs memory.</summary>
    private const double MaximumElapsedMs = 600_000;

    private const string WaveformMarker = "WAVEFORM.COM BUFFERBLOAT TEST RESULTS";

    public static ImportedBufferbloatReport Parse(string content)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(content);
        var trimmed = content.TrimStart('﻿', ' ', '\r', '\n', '\t');

        if (trimmed.StartsWith('{'))
        {
            return ParseJson(trimmed);
        }

        if (content.Contains(WaveformMarker, StringComparison.OrdinalIgnoreCase))
        {
            return ParseWaveform(content);
        }

        throw new InvalidDataException(
            "This file type is not supported. Import the Waveform CSV export or a LibreQoS JSON report.");
    }

    // ---- Waveform CSV ----------------------------------------------------------------------

    /// <summary>
    /// The export is a sequence of <c>====== SECTION ======</c> headers. Key/value sections hold
    /// <c>Name,Value</c> lines; the measurement sections hold one latency per line. Section names
    /// repeat in the file, so the parser keys on the first occurrence and ignores duplicates.
    /// </summary>
    private static ImportedBufferbloatReport ParseWaveform(string content)
    {
        var sections = SplitWaveformSections(content);
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (_, lines) in sections)
        {
            foreach (var line in lines)
            {
                var separator = line.IndexOf(',');
                if (separator <= 0) continue;
                var key = line[..separator].Trim();
                if (key.Length > 0 && !values.ContainsKey(key))
                {
                    values[key] = line[(separator + 1)..].Trim();
                }
            }
        }

        var invalid = 0;
        var idle = Latencies(sections, "UNLOADED LATENCY MEASUREMENTS", ref invalid);
        var download = Latencies(sections, "DOWNLOAD STAGE LATENCY MEASUREMENTS", ref invalid);
        var upload = Latencies(sections, "UPLOAD STAGE LATENCY MEASUREMENTS", ref invalid);
        if (idle.Count == 0)
        {
            throw new InvalidDataException(
                "The Waveform export has no unloaded latency measurements, so there is no idle baseline to compare against.");
        }

        var captured = values.TryGetValue("Unix Time", out var unix)
            && long.TryParse(unix, NumberStyles.None, CultureInfo.InvariantCulture, out var milliseconds)
            ? DateTimeOffset.FromUnixTimeMilliseconds(milliseconds)
            : DateTimeOffset.Now;

        var downloadMbps = Mbps(values, "Download speed (Mbps)");
        var uploadMbps = Mbps(values, "Upload speed (Mbps)");
        var idleStats = Statistics("Idle", "waveform.com", idle);
        return new ImportedBufferbloatReport(
            BufferbloatReportSource.Waveform,
            values.GetValueOrDefault("Test ID", "unknown"),
            captured,
            values.GetValueOrDefault("Bufferbloat Grade"),
            Provider: null,
            Direction(TransferDirection.Download, idleStats, download, downloadMbps),
            Direction(TransferDirection.Upload, idleStats, upload, uploadMbps))
        {
            DownloadMbps = downloadMbps,
            UploadMbps = uploadMbps,
            InvalidSamples = invalid
        };
    }

    private static List<(string Name, List<string> Lines)> SplitWaveformSections(string content)
    {
        var sections = new List<(string, List<string>)>();
        var current = new List<string>();
        var name = "preamble";
        foreach (var raw in content.Split('\n'))
        {
            var line = raw.Trim();
            if (line.StartsWith("=====", StringComparison.Ordinal))
            {
                sections.Add((name, current));
                name = line.Trim('=', ' ', '\t');
                current = [];
                continue;
            }

            if (line.Length > 0) current.Add(line);
        }

        sections.Add((name, current));
        return sections;
    }

    private static List<ProbeSample> Latencies(List<(string Name, List<string> Lines)> sections, string prefix, ref int invalid)
    {
        var values = new List<ProbeSample>();
        foreach (var (name, lines) in sections)
        {
            if (!name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
            foreach (var line in lines)
            {
                if (double.TryParse(line, NumberStyles.Float, CultureInfo.InvariantCulture, out var value)
                    && value is > 0 and < 60_000)
                {
                    values.Add(new ProbeSample(DateTimeOffset.UnixEpoch.AddMilliseconds(values.Count), value));
                }
                else if (!string.IsNullOrWhiteSpace(line))
                {
                    invalid++;
                }
            }
        }

        return values;
    }

    private static double? Mbps(IReadOnlyDictionary<string, string> values, string key) =>
        values.TryGetValue(key, out var raw)
        && double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var mbps)
        && mbps > 0
            ? mbps
            : null;

    // ---- Sampled JSON ----------------------------------------------------------------------

    /// <summary>
    /// A report carrying every latency sample with the phase it was taken in. The phase names are
    /// what makes it usable: <c>baseline</c> is the idle reference and <c>download</c>/<c>upload</c>
    /// are the saturated ones. Warm-up and recovery phases are deliberately ignored — the queue is
    /// still filling during a warm-up, so including it would flatter the result.
    /// </summary>
    private static ImportedBufferbloatReport ParseJson(string content)
    {
        JsonDocument parsed;
        try
        {
            parsed = JsonDocument.Parse(content);
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException(
                "This JSON file is damaged or incomplete. Download the report again.", exception);
        }

        using var document = parsed;
        var root = document.RootElement;
        if (!root.TryGetProperty("latencySamples", out var samples) || samples.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidDataException(
                "This JSON has no latency samples, so there are no measurements to grade.");
        }

        var byPhase = new Dictionary<string, List<ProbeSample>>(StringComparer.OrdinalIgnoreCase);
        var timed = new List<(double Elapsed, string Phase, ProbeSample Sample)>();
        var invalid = 0;
        var recordsLoss = false;
        foreach (var sample in samples.EnumerateArray())
        {
            if (sample.ValueKind != JsonValueKind.Object || ReadString(sample, "phase") is not { } phase)
            {
                invalid++;
                continue;
            }

            var hasLoss = sample.TryGetProperty("loss", out var loss)
                && loss.ValueKind is JsonValueKind.True or JsonValueKind.False;
            recordsLoss |= hasLoss;
            var lost = hasLoss && loss.ValueKind == JsonValueKind.True;
            var rtt = ReadDouble(sample, "rttMs") is { } value and > 0 and < 60_000 ? value : (double?)null;
            if (!lost && rtt is null)
            {
                invalid++;
                continue;
            }

            var elapsed = ReadElapsed(sample);
            var probe = new ProbeSample(
                DateTimeOffset.UnixEpoch.AddMilliseconds(elapsed ?? timed.Count),
                lost ? null : rtt,
                lost ? "Flagged as lost in the report" : null,
                lost ? DiagnosticFailureKind.TimeoutOrNoReply : null);
            if (elapsed is { } at) timed.Add((at, phase, probe));

            // The site leaves "counted: false" samples out of its own figures: they are warm-up
            // probes and copies of the last probe of the previous phase.
            var excluded = !lost && sample.TryGetProperty("counted", out var counted) && counted.ValueKind == JsonValueKind.False;
            if (excluded) continue;
            if (!byPhase.TryGetValue(phase, out var list)) byPhase[phase] = list = [];
            list.Add(probe);
        }

        if (!byPhase.TryGetValue("baseline", out var baseline) || baseline.All(sample => sample.RoundTripTimeMs is null))
        {
            throw new InvalidDataException(
                "The report has no idle latency, so there is nothing to compare the loaded phases against.");
        }

        var summary = root.TryGetProperty("summary", out var element) && element.ValueKind == JsonValueKind.Object
            ? element
            : default;

        var idleStats = Statistics("Idle", "imported report", baseline);
        var downloadMbps = ReadRate(summary, "downloadThroughputMbps");
        var uploadMbps = ReadRate(summary, "uploadThroughputMbps");
        return new ImportedBufferbloatReport(
            IsLibreQoS(root) ? BufferbloatReportSource.LibreQoS : BufferbloatReportSource.SampledJson,
            ReadString(root, "sessionId") ?? "unknown",
            ReadTimestamp(root),
            ReadString(summary, "totalGrade"),
            ReadProvider(root),
            Direction(TransferDirection.Download, idleStats, byPhase.GetValueOrDefault("download") ?? [], downloadMbps),
            Direction(TransferDirection.Upload, idleStats, byPhase.GetValueOrDefault("upload") ?? [], uploadMbps))
        {
            DownloadMbps = downloadMbps,
            UploadMbps = uploadMbps,
            ReportedDownloadGrade = ReadString(summary, "downloadGrade"),
            ReportedUploadGrade = ReadString(summary, "uploadGrade"),
            BidirectionalMedianMs = byPhase.TryGetValue("bidirectional", out var both)
                ? Statistics("Bidirectional", "imported report", both).MedianMs
                : null,
            InvalidSamples = invalid,
            RecordsLoss = recordsLoss,
            Timeline = Timeline(root, timed)
        };
    }

    /// <summary>The site writes no name into its file, so it is recognised by the shape it exports.</summary>
    private static bool IsLibreQoS(JsonElement root)
    {
        if (ReadDouble(root, "schemaVersion") is not 1
            || !root.TryGetProperty("client", out var client) || ReadString(client, "appVersion") is null
            || !root.TryGetProperty("phases", out var phases) || phases.ValueKind != JsonValueKind.Array)
        {
            return false;
        }

        var names = phases.EnumerateArray().Select(phase => ReadString(phase, "name")).ToHashSet();
        return names.IsSupersetOf(["baseline", "downloadWarmup", "download", "uploadWarmup", "upload"]);
    }

    /// <summary>
    /// Latency and throughput were sampled at different instants, so both are placed into the same
    /// fixed slices of elapsed time. Empty slices stay empty instead of being interpolated.
    /// </summary>
    private static IReadOnlyList<BufferbloatTimelinePoint>? Timeline(
        JsonElement root, List<(double Elapsed, string Phase, ProbeSample Sample)> latencies)
    {
        if (latencies.Count == 0) return null;

        var rates = new List<(double Elapsed, string? Phase, bool Download, double Mbps)>();
        if (root.TryGetProperty("throughputSamples", out var samples) && samples.ValueKind == JsonValueKind.Array)
        {
            foreach (var sample in samples.EnumerateArray())
            {
                if (ReadElapsed(sample) is { } elapsed && ReadDouble(sample, "mbps") is { } mbps and >= 0
                    && ReadString(sample, "direction") is { } direction && direction is "download" or "upload")
                {
                    rates.Add((elapsed, ReadString(sample, "phase"), direction == "download", mbps));
                }
            }
        }

        static int Slice(double elapsed) => (int)(elapsed / TimelineSlice.TotalMilliseconds);
        static double? Average(IEnumerable<double> values) => values.Select(value => (double?)value).Average();

        // The first probe of a phase repeats the last one of the phase before it, at the same instant.
        var latencyBySlice = latencies.DistinctBy(item => item.Elapsed).ToLookup(item => Slice(item.Elapsed));
        var rateBySlice = rates.ToLookup(item => Slice(item.Elapsed));
        var slices = latencies.Select(item => Slice(item.Elapsed)).Concat(rates.Select(item => Slice(item.Elapsed))).ToArray();
        var points = new List<BufferbloatTimelinePoint>();
        for (var slice = slices.Min(); slice <= slices.Max(); slice++)
        {
            var phase = latencyBySlice[slice].Select(item => item.Phase)
                .Concat(rateBySlice[slice].Select(item => item.Phase).OfType<string>())
                .GroupBy(name => name).MaxBy(group => group.Count())?.Key;
            points.Add(new BufferbloatTimelinePoint(
                slice * TimelineSlice,
                phase ?? points.LastOrDefault()?.Phase,
                Statistics("Slice", "imported report", latencyBySlice[slice].Select(item => item.Sample).ToArray()).MedianMs,
                latencyBySlice[slice].Count(item => item.Sample.RoundTripTimeMs is null),
                Average(rateBySlice[slice].Where(item => item.Download).Select(item => item.Mbps)),
                Average(rateBySlice[slice].Where(item => !item.Download).Select(item => item.Mbps))));
        }

        return points;
    }

    private static double? ReadElapsed(JsonElement sample) =>
        ReadDouble(sample, "elapsedMs") is { } elapsed and >= 0 and < MaximumElapsedMs ? elapsed : null;

    private static double? ReadRate(JsonElement summary, string name) =>
        ReadDouble(summary, name) is { } rate and > 0 ? rate : null;

    private static string? ReadProvider(JsonElement root) =>
        root.TryGetProperty("metadata", out var metadata) && metadata.ValueKind == JsonValueKind.Object
        && metadata.TryGetProperty("sessionMeta", out var session) && session.ValueKind == JsonValueKind.Object
            ? ReadString(session, "asOrganization")
            : null;

    private static DateTimeOffset ReadTimestamp(JsonElement root)
    {
        if (root.TryGetProperty("metadata", out var metadata)
            && metadata.ValueKind == JsonValueKind.Object
            && ReadString(metadata, "generatedAt") is { } generated
            && DateTimeOffset.TryParse(generated, CultureInfo.InvariantCulture,
                DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var parsed))
        {
            return parsed;
        }

        return ReadDouble(root, "startedAt") is { } started and > 0
            ? DateTimeOffset.FromUnixTimeMilliseconds((long)started)
            : DateTimeOffset.Now;
    }

    private static string? ReadString(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object
        && element.TryGetProperty(name, out var value)
        && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static double? ReadDouble(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object
        && element.TryGetProperty(name, out var value)
        && value.ValueKind == JsonValueKind.Number
        && value.TryGetDouble(out var number)
            ? number
            : null;

    // ---- shared -----------------------------------------------------------------------------

    /// <summary>
    /// One direction, or nothing when the file did not measure it. A direction with latency but no
    /// throughput still grades — the queue growth is the measurement — and the missing rate only
    /// costs the shaping advice, which says so rather than inventing a number.
    /// </summary>
    private static LoadedLatencyResult? Direction(
        TransferDirection direction,
        ProbeStatistics idle,
        IReadOnlyList<ProbeSample> loaded,
        double? mbps) =>
        loaded.Count == 0
            ? null
            : new LoadedLatencyResult(
                direction, idle, Statistics($"Loaded {direction}", idle.Target, loaded), Throughput(direction, mbps));

    /// <summary>
    /// A throughput record standing in for the transfer the online test ran. The byte count is
    /// derived from the reported rate over an assumed one-second window purely so that
    /// <see cref="ThroughputResult.BitsPerSecond"/> reports the rate the file stated; nothing reads
    /// the byte count itself, and zero streams marks the rest as unknown.
    /// </summary>
    private static ThroughputResult Throughput(TransferDirection direction, double? mbps)
    {
        var bytes = mbps is { } rate ? (long)(rate * 1_000_000d / 8d) : 0L;
        return new ThroughputResult(
            "imported report", direction, Streams: 0, bytes, TimeSpan.FromSeconds(1), Completed: true,
            Error: mbps is null ? $"No {direction.ToString().ToLowerInvariant()} rate in the report" : null);
    }

    private static ProbeStatistics Statistics(string label, string target, IReadOnlyList<ProbeSample> samples) =>
        ProbeStatistics.Calculate(label, target, samples, "Imported from an external bufferbloat report.");

    public static ImportedBufferbloatReport Load(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var info = new FileInfo(path);
        if (info.Length > MaximumBytes)
        {
            throw new InvalidDataException(
                $"The report is {info.Length / (1024 * 1024)} MB; the limit is {MaximumBytes / (1024 * 1024)} MB.");
        }

        return Parse(File.ReadAllText(path));
    }
}
