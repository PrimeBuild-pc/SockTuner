using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using SockTuner.Models;

namespace SockTuner.Services.Collection;

/// <summary>One probe's answer. <paramref name="Expired"/> means a hop on the way answered, not the address.</summary>
public sealed record MatchPing(bool Answered, string? Address = null, double? RoundTripTimeMs = null, bool Expired = false);

/// <summary>One second of the elevated trace.</summary>
/// <param name="Server">Where the game's packets come from now.</param>
/// <param name="Packets">How many of them arrived in this second.</param>
public sealed record MatchTrace(IReadOnlyList<AppTrafficSample> Apps, IReadOnlyList<FlowGap> Gaps, int LostEvents = 0,
    string? Server = null, int Packets = 0);

/// <summary>Where a recording gets its signals. A null source is a signal that is not watched.</summary>
public sealed record MatchSources
{
    public Func<string, int, CancellationToken, Task<MatchPing>> Ping { get; init; } = MatchRecorder.PingAsync;

    /// <summary>Runs until cancelled, handing over what it saw. <see cref="MatchRecorder.ElevatedTrace"/> asks for consent.</summary>
    public Func<Action<MatchTrace>, CancellationToken, Task>? Trace { get; init; }

    public Func<IWifiEventSource?> Wifi { get; init; } = WifiEventMonitor.TryStart;

    /// <summary>The Wi-Fi signal in dBm right now.</summary>
    public Func<int?>? Signal { get; init; }

    /// <summary>A bounded DPC/ISR capture taken during the match.</summary>
    public Func<CancellationToken, Task<IReadOnlyList<DpcIsrWindow>>>? Drivers { get; init; }

    public Func<DateTimeOffset> Now { get; init; } = () => DateTimeOffset.Now;

    public Func<TimeSpan, CancellationToken, Task> Wait { get; init; } = Task.Delay;
}

/// <summary>
/// Records one match: once a second it probes the router, the first answering hop beyond it and the
/// game server together, beside whatever the other sources see. Memory and probe rate are bounded,
/// and cancelling is how a match ends, so it returns the evidence instead of throwing.
/// </summary>
public sealed class MatchRecorder(MatchSources sources)
{
    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(1);

    /// <summary>A longer recording keeps only its latest four hours.</summary>
    public const int MaximumTicks = 4 * 3600;

    private const int MaximumGaps = 20_000, DirectTtl = 128, FirstHopTtl = 2, LastHopTtl = 6, SignalEveryTicks = 5;

    // Below this a program cannot be what is filling the line; dropping it keeps hours of traffic small.
    private const double KeptMbps = 0.5;

    public async Task<MatchEvidence> RecordAsync(MatchTarget target, CancellationToken matchEnded,
        IProgress<MatchTick>? progress = null)
    {
        ArgumentNullException.ThrowIfNull(target);
        if (!IPAddress.TryParse(target.Server, out _))
            throw new ArgumentException("A resolved server address is required.", nameof(target));

        var started = sources.Now();
        var ticks = new Queue<MatchTick>();
        var gaps = new Queue<FlowGap>();
        var traffic = new Queue<TrafficSecond>();
        var wifiEvents = new List<WifiLinkEvent>();
        var gate = new Lock();
        var traced = false;
        var server = target.Server;
        var packets = 0;
        string? traceError = null;
        MatchHop? hop = null;

        using var wifi = target.OverWifi ? sources.Wifi() : null;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(matchEnded);

        void Receive(MatchTrace trace)
        {
            var at = sources.Now();
            AppTrafficSample[] apps = [.. AppTrafficSample.ByApp(trace.Apps)
                .Where(app => app.DownloadMbps + app.UploadMbps >= KeptMbps)];
            lock (gate)
            {
                traced = true;
                packets += trace.Packets;
                // A TCP game is pinged where its connection goes, not where its busiest UDP flow comes from.
                if (trace.Server is not null && target.Game.Protocol == "UDP") server = trace.Server;
                if (apps.Length > 0) Keep(traffic, new(at, apps), MaximumTicks);
                foreach (var gap in trace.Gaps) Keep(gaps, gap, MaximumGaps);
            }
        }

        async Task TraceAsync()
        {
            if (sources.Trace is null) return;
            try
            {
                // Off this thread: starting the elevated process waits on the consent prompt.
                await Task.Run(() => sources.Trace(Receive, stop.Token), CancellationToken.None);
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                // A declined consent or a failed trace costs those signals, not the match.
                traceError = exception.Message;
            }
        }

        async Task<IReadOnlyList<DpcIsrWindow>?> DriversAsync()
        {
            if (sources.Drivers is null) return null;
            try
            {
                return await sources.Drivers(stop.Token);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                return null;
            }
        }

        var tracing = TraceAsync();
        var drivers = DriversAsync();
        try
        {
            var probed = target.Server;
            hop = await FindHopAsync(target, stop.Token);
            var count = 0;
            int? signal = null;
            while (!stop.IsCancellationRequested)
            {
                string current;
                lock (gate) current = server;
                if (current != probed)
                {
                    // A new match: the pings follow the game to its new server.
                    probed = current;
                    hop = await FindHopAsync(target with { Server = current }, stop.Token) ?? hop;
                }

                var at = sources.Now();
                var watch = Stopwatch.StartNew();
                var gateway = ProbeAsync(target.Gateway, DirectTtl, expiredCounts: false, stop.Token);
                var beyond = ProbeAsync(hop is null ? null : probed, hop?.TimeToLive ?? DirectTtl, expiredCounts: true, stop.Token);
                var reply = ProbeAsync(probed, DirectTtl, expiredCounts: false, stop.Token);
                await Task.WhenAll(gateway, beyond, reply);

                if (count++ % SignalEveryTicks == 0 && target.OverWifi) signal = sources.Signal?.Invoke();
                int? arrived;
                lock (gate) (arrived, packets) = (traced ? packets : null, 0);
                var tick = new MatchTick(at, gateway.Result, beyond.Result, reply.Result, signal, arrived);
                Keep(ticks, tick, MaximumTicks);
                if (wifi is not null) wifiEvents.AddRange(wifi.Drain().Take(MaximumGaps - wifiEvents.Count));
                progress?.Report(tick);

                var rest = Interval - watch.Elapsed;
                await sources.Wait(rest > TimeSpan.Zero ? rest : TimeSpan.Zero, stop.Token);
            }
        }
        catch (OperationCanceledException) when (matchEnded.IsCancellationRequested) { }
        finally
        {
            await stop.CancelAsync();
        }

        var ended = sources.Now();
        await tracing;
        var windows = await drivers;
        lock (gate)
        {
            // Once the oldest seconds have been dropped, the match starts at what is still there.
            if (ticks.Count == MaximumTicks) started = ticks.Peek().At;
            return new(target, started, ended, hop, [.. ticks],
                // No gaps reads as a clean line, which takes the game's packets in at least half the traced seconds.
                gaps.Count > 0 || ticks.Any(tick => tick.Packets > 0)
                    && ticks.Count(tick => tick.Packets > 0) * 2 >= ticks.Count(tick => tick.Packets is not null) ? [.. gaps] : null,
                traced ? [.. traffic] : null,
                wifi is null ? null : [.. wifiEvents],
                windows,
                traceError);
        }
    }

    private static void Keep<T>(Queue<T> queue, T item, int capacity)
    {
        if (queue.Count == capacity) queue.Dequeue();
        queue.Enqueue(item);
    }

    private async Task<double?> ProbeAsync(string? address, int ttl, bool expiredCounts, CancellationToken cancellationToken)
    {
        if (address is null) return null;
        var reply = await sources.Ping(address, ttl, cancellationToken);
        return reply.Answered && (expiredCounts || !reply.Expired) ? reply.RoundTripTimeMs : null;
    }

    private async Task<MatchHop?> FindHopAsync(MatchTarget target, CancellationToken cancellationToken)
    {
        for (var ttl = FirstHopTtl; ttl <= LastHopTtl; ttl++)
        {
            for (var attempt = 0; attempt < 2; attempt++)
            {
                var reply = await sources.Ping(target.Server, ttl, cancellationToken);
                if (!reply.Answered) continue;
                if (!reply.Expired) return null; // the server itself: nothing lies in between
                if (reply.Address is { } address && address != target.Gateway) return new(address, ttl);
                break;
            }
        }

        return null;
    }

    internal static async Task<MatchPing> PingAsync(string address, int ttl, CancellationToken cancellationToken)
    {
        var watch = Stopwatch.StartNew();
        try
        {
            var reply = await PathDiagnosticService.PingForRouteQualityAsync(
                address, 32, false, ttl, TimeSpan.FromMilliseconds(900), cancellationToken);
            return reply.Status switch
            {
                IPStatus.Success => new(true, reply.Address, reply.RoundTripTimeMs),
                // Windows reports no round trip for an expired packet, so it is timed here.
                IPStatus.TtlExpired => new(true, reply.Address, watch.Elapsed.TotalMilliseconds, true),
                _ => new(false)
            };
        }
        catch (PingException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return new(false);
        }
    }

    /// <summary>
    /// The elevated trace of other programs' traffic and of the gaps in the game's own packets. One
    /// consent covers the whole match.
    /// </summary>
    public static Func<Action<MatchTrace>, CancellationToken, Task> ElevatedTrace(MatchTarget target) =>
        (receive, cancellationToken) => new HostActionClient().StreamAsync(
            new(Guid.NewGuid(), HostActionKind.MonitorMatch, HostActionHost.MaximumMatchSeconds, $"{target.ProcessId}|{target.Server}|{string.Join(',', target.Game.Ports.Select(range => $"{range.From}-{range.To}"))}"),
            response =>
            {
                if (!response.Success) throw new InvalidOperationException(response.Error);
                receive(new(response.Apps ?? [], response.Gaps ?? [], response.LostEvents, response.Server, response.Packets));
            },
            cancellationToken);
}
