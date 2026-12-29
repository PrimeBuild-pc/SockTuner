using System.Diagnostics;
using System.Net;
using Microsoft.Diagnostics.Tracing.Parsers;
using Microsoft.Diagnostics.Tracing.Session;
using SockTuner.Services.Diagnosis;

namespace SockTuner.Services.Collection;

/// <summary>
/// Bounded, elevated capture of one process's UDP flows from the kernel network trace: remote
/// address, port, packet counts and arrival times. Headers only, never payloads, and nothing is
/// written to disk (real-time session).
/// </summary>
internal static class EtwUdpFlowCapture
{
    // The longest capture (60 s) at over 300 packets a second, so the measured window is not cut short.
    private const int MaximumArrivalsPerFlow = 20_000;

    private sealed class Flow
    {
        public int Sent;
        public int Received;
        public long Bytes;
        public double First = double.NaN;
        public double Last;
        public readonly List<double> Arrivals = [];
    }

    /// <summary>
    /// Bytes each process sent and received over TCP and UDP during <paramref name="duration"/>:
    /// "who is using the network right now". Totals only, never addresses or payloads.
    /// </summary>
    internal static (IReadOnlyList<AppTrafficSample> Apps, string? Error, int LostEvents) CaptureByProcess(TimeSpan duration, CancellationToken cancellationToken)
    {
        if (!OperatingSystem.IsWindows() || TraceEventSession.IsElevated() != true)
            return ([], "Administrator rights are required to see each app's network use.", 0);

        var totals = new ProcessTotals();
        var lost = 0;
        try
        {
            using var session = OpenSession("SockTuner-AppTraffic");
            totals.Listen(session);

            using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            stop.CancelAfter(duration);
            using var registration = stop.Token.Register(() =>
            {
                lost = session.EventsLost; // only readable while the session is still running
                session.Stop();
            });
            session.Source.Process();
            cancellationToken.ThrowIfCancellationRequested();
        }
        catch (Exception exception) when (IsTraceFailure(exception))
        {
            return ([], $"Could not read the network trace: {exception.Message}", 0);
        }

        return (totals.Drain(duration.TotalSeconds), null, lost);
    }

    /// <summary>
    /// The same totals as <see cref="CaptureByProcess"/>, handed to <paramref name="emit"/> once a second
    /// until cancelled, with the trace events dropped since the previous call: the monitor's record of
    /// who was using the network.
    /// </summary>
    /// <returns>Why the capture could not run, or null when it was cancelled.</returns>
    internal static string? StreamByProcess(Action<IReadOnlyList<AppTrafficSample>, int> emit, CancellationToken cancellationToken,
        FlowGapWatch? watch = null)
    {
        if (!OperatingSystem.IsWindows() || TraceEventSession.IsElevated() != true)
            return "Administrator rights are required to see each app's network use.";

        var totals = new ProcessTotals();
        try
        {
            using var session = OpenSession(watch is null ? "SockTuner-Monitor" : "SockTuner-Match");
            totals.Listen(session);
            if (watch is not null)
            {
                // The packet's own trace time: real-time ETW delivers in batches.
                var kernel = session.Source.Kernel;
                kernel.UdpIpRecv += data => watch.Received(data.ProcessID, data.saddr, data.sport, data.TimeStamp);
                kernel.UdpIpRecvIPV6 += data => watch.Received(data.ProcessID, data.saddr, data.sport, data.TimeStamp);
            }

            var clock = Stopwatch.StartNew();
            var reported = 0;
            using var timer = new Timer(_ =>
            {
                // One emit at a time; the trace thread is never held up by a slow reader.
                lock (clock)
                {
                    if (cancellationToken.IsCancellationRequested) return;
                    var seconds = clock.Elapsed.TotalSeconds;
                    clock.Restart();
                    var lost = session.EventsLost;
                    // A dropped packet would read as a wait the game never had.
                    if (lost > reported) watch?.Discard();
                    emit(totals.Drain(seconds), Math.Max(0, lost - reported));
                    reported = lost;
                }
            }, null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));
            using var registration = cancellationToken.Register(() => session.Stop());
            if (!cancellationToken.IsCancellationRequested) session.Source.Process();
        }
        catch (Exception exception) when (IsTraceFailure(exception))
        {
            return $"Could not read the network trace: {exception.Message}";
        }

        return cancellationToken.IsCancellationRequested ? null : "The network trace stopped unexpectedly.";
    }

    private static bool IsTraceFailure(Exception exception) => exception is UnauthorizedAccessException
        or InvalidOperationException or System.Runtime.InteropServices.COMException or System.ComponentModel.Win32Exception;

    private sealed class ProcessTotals
    {
        private readonly Dictionary<int, (long Sent, long Received)> _totals = [];
        // Named from the trace's own process events: a short-lived process (a download tool, an
        // updater) is often gone before its buffered network events are even read.
        private readonly Dictionary<int, string> _names = [];

        public void Listen(TraceEventSession session)
        {
            session.EnableKernelProvider(KernelTraceEventParser.Keywords.NetworkTCPIP | KernelTraceEventParser.Keywords.Process);
            var kernel = session.Source.Kernel;
            void Name(Microsoft.Diagnostics.Tracing.Parsers.Kernel.ProcessTraceData data)
            {
                lock (this) _names[data.ProcessID] = System.IO.Path.GetFileNameWithoutExtension(data.ImageFileName);
            }
            kernel.ProcessStart += Name;
            kernel.ProcessDCStart += Name;
            kernel.TcpIpSend += data => Count(data.ProcessID, data.saddr, data.daddr, data.size, false);
            kernel.TcpIpRecv += data => Count(data.ProcessID, data.saddr, data.daddr, data.size, true);
            kernel.TcpIpSendIPV6 += data => Count(data.ProcessID, data.saddr, data.daddr, data.size, false);
            kernel.TcpIpRecvIPV6 += data => Count(data.ProcessID, data.saddr, data.daddr, data.size, true);
            kernel.UdpIpSend += data => Count(data.ProcessID, data.saddr, data.daddr, data.size, false);
            kernel.UdpIpRecv += data => Count(data.ProcessID, data.saddr, data.daddr, data.size, true);
            kernel.UdpIpSendIPV6 += data => Count(data.ProcessID, data.saddr, data.daddr, data.size, false);
            kernel.UdpIpRecvIPV6 += data => Count(data.ProcessID, data.saddr, data.daddr, data.size, true);
        }

        private void Count(int processId, IPAddress source, IPAddress destination, int size, bool received)
        {
            if (IsLocalTraffic(source, destination)) return;
            lock (this)
            {
                if (!_names.ContainsKey(processId)) _names[processId] = ProcessName(processId);
                var total = _totals.GetValueOrDefault(processId);
                _totals[processId] = received ? (total.Sent, total.Received + size) : (total.Sent + size, total.Received);
            }
        }

        /// <summary>The totals since the last call, over an interval of <paramref name="seconds"/>.</summary>
        public IReadOnlyList<AppTrafficSample> Drain(double seconds)
        {
            lock (this)
            {
                AppTrafficSample[] samples = [.. _totals.Select(pair =>
                    new AppTrafficSample(pair.Key, _names[pair.Key], pair.Value.Sent, pair.Value.Received, seconds))];
                _totals.Clear();
                return samples;
            }
        }
    }

    /// <summary>
    /// A private system-logger session under SockTuner's own name. The shared "NT Kernel Logger" is a
    /// single slot, and TraceEvent stops whoever holds it: another tracing tool, or our DPC/ISR capture.
    /// Reusing a name only replaces a session SockTuner itself left behind.
    /// </summary>
    private static TraceEventSession OpenSession(string name) => new(name) { StopOnDispose = true };

    /// <summary>Loopback, or a PC talking to its own address: it never crosses an adapter and would count twice.</summary>
    internal static bool IsLocalTraffic(IPAddress source, IPAddress destination) =>
        IPAddress.IsLoopback(destination) || IPAddress.IsLoopback(source) || source.Equals(destination);

    private static string ProcessName(int processId)
    {
        if (processId == 4) return "System";
        try { using var process = Process.GetProcessById(processId); return process.ProcessName; }
        catch (ArgumentException) { return $"PID {processId}"; }
        catch (InvalidOperationException) { return $"PID {processId}"; }
    }

    internal static (IReadOnlyList<UdpFlowSample> Flows, string? Error, int LostEvents) Capture(int processId, TimeSpan duration, CancellationToken cancellationToken)
    {
        if (!OperatingSystem.IsWindows() || TraceEventSession.IsElevated() != true)
            return ([], "Administrator rights are required to see a game's UDP traffic.", 0);

        var flows = new Dictionary<(string Address, int Port), Flow>();
        // "now" is the event's own trace time: real-time ETW delivers in batches, so the time of
        // processing would bunch packets together and hide the real gaps.
        void Record(double now, IPAddress address, int port, int size, bool received)
        {
            var key = (address.ToString(), port);
            if (!flows.TryGetValue(key, out var flow)) flows[key] = flow = new Flow();
            if (double.IsNaN(flow.First)) flow.First = now;
            flow.Last = now;
            flow.Bytes += size;
            if (!received) { flow.Sent++; return; }
            flow.Received++;
            if (flow.Arrivals.Count < MaximumArrivalsPerFlow) flow.Arrivals.Add(now - flow.First);
        }

        var lost = 0;
        try
        {
            using var session = OpenSession("SockTuner-GameFlows");
            session.EnableKernelProvider(KernelTraceEventParser.Keywords.NetworkTCPIP);
            var kernel = session.Source.Kernel;
            kernel.UdpIpSend += data => { if (data.ProcessID == processId) Record(data.TimeStampRelativeMSec, data.daddr, data.dport, data.size, false); };
            kernel.UdpIpRecv += data => { if (data.ProcessID == processId) Record(data.TimeStampRelativeMSec, data.saddr, data.sport, data.size, true); };
            kernel.UdpIpSendIPV6 += data => { if (data.ProcessID == processId) Record(data.TimeStampRelativeMSec, data.daddr, data.dport, data.size, false); };
            kernel.UdpIpRecvIPV6 += data => { if (data.ProcessID == processId) Record(data.TimeStampRelativeMSec, data.saddr, data.sport, data.size, true); };

            using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            stop.CancelAfter(duration);
            using var registration = stop.Token.Register(() =>
            {
                lost = session.EventsLost; // only readable while the session is still running
                session.Stop();
            });
            session.Source.Process();
            cancellationToken.ThrowIfCancellationRequested();
        }
        catch (Exception exception) when (exception is UnauthorizedAccessException or InvalidOperationException
            or System.Runtime.InteropServices.COMException or System.ComponentModel.Win32Exception)
        {
            return ([], $"Could not read the game's UDP traffic: {exception.Message}", 0);
        }

        return ([.. flows.Select(pair => new UdpFlowSample(pair.Key.Address, pair.Key.Port, pair.Value.Sent, pair.Value.Received,
            pair.Value.Bytes, (pair.Value.Last - pair.Value.First) / 1000, pair.Value.Arrivals))], null, lost);
    }
}

/// <summary>One process's network use over a capture: bytes each way and the capture length.</summary>
public sealed record AppTrafficSample(int ProcessId, string Name, long SentBytes, long ReceivedBytes, double Seconds)
{
    public double DownloadMbps => Seconds <= 0 ? 0 : ReceivedBytes * 8 / Seconds / 1_000_000;
    public double UploadMbps => Seconds <= 0 ? 0 : SentBytes * 8 / Seconds / 1_000_000;

    /// <summary>Several processes of one app (browsers, Windows Update's svchost) add up under one name, busiest first.</summary>
    public static IReadOnlyList<AppTrafficSample> ByApp(IEnumerable<AppTrafficSample> samples) =>
        [.. samples.GroupBy(sample => sample.Name, StringComparer.OrdinalIgnoreCase)
            .Select(group => new AppTrafficSample(group.Count() == 1 ? group.First().ProcessId : 0, group.Key,
                group.Sum(item => item.SentBytes), group.Sum(item => item.ReceivedBytes), group.First().Seconds))
            .Where(sample => sample.SentBytes + sample.ReceivedBytes > 0)
            .OrderByDescending(sample => sample.SentBytes + sample.ReceivedBytes)];
}
