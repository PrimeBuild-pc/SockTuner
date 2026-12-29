using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using SockTuner.Models;
using SockTuner.Services.Collection;

namespace SockTuner.Services;

/// <summary>
/// One bounded, elevated host action — a capture or a one-shot system change — none of which fit the
/// typed setting-change envelope <see cref="ElevatedWorkerClient"/> carries, because none of them
/// have a before/after value the transaction engine's snapshot-and-verify model can check.
/// </summary>
public enum HostActionKind
{
    Unknown,

    /// <summary>Capture DPC/ISR driver activity for <see cref="HostActionRequest.DurationSeconds"/> seconds.</summary>
    CaptureDpcIsr,

    /// <summary>
    /// Remove one driver-store package (<see cref="HostActionRequest.Target"/>, a published name
    /// like <c>oem19.inf</c>) via <c>pnputil /delete-driver</c>. Never passes <c>/uninstall</c> or <c>/force</c>;
    /// eligibility is re-read in this elevated worker and Windows also refuses in-use packages.
    /// </summary>
    DeleteDriverPackage,

    /// <summary>
    /// Disable one device (<see cref="HostActionRequest.Target"/>, a PnP instance ID) via
    /// <c>pnputil /disable-device</c>. Never passes <c>/force</c>, so pnputil itself refuses a device
    /// it considers critical to booting — the guard is Microsoft's own, not re-derived here.
    /// </summary>
    DisableDevice,

    /// <summary>
    /// List the UDP flows of one process (<see cref="HostActionRequest.Target"/>, a process id) for
    /// <see cref="HostActionRequest.DurationSeconds"/> seconds from the kernel network trace: headers
    /// only, to find a game's match server. Changes nothing.
    /// </summary>
    CaptureGameFlows,

    /// <summary>
    /// Delete every Windows Firewall rule in SockTuner's region filter group: the full removal's
    /// clean-up, run before the change audit is deleted. Touches no rule outside that group.
    /// </summary>
    RemoveRegionFilterRules,

    /// <summary>
    /// Total bytes each process sent and received for <see cref="HostActionRequest.DurationSeconds"/>
    /// seconds, from the kernel network trace: per-app bandwidth. Changes nothing.
    /// </summary>
    CaptureAppTraffic,

    /// <summary>
    /// The same totals, sent once a second for as long as the latency monitor runs (at most
    /// <see cref="HostActionRequest.DurationSeconds"/>), so one consent covers the whole run. The worker
    /// ends when the caller closes the pipe. Changes nothing.
    /// </summary>
    MonitorAppTraffic,

    /// <summary>
    /// <see cref="MonitorAppTraffic"/> for a match, plus the waits between the packets one server
    /// (<see cref="HostActionRequest.Target"/>, <c>processId|address|ports</c>) sends the game. Changes nothing.
    /// </summary>
    MonitorMatch
}

public sealed record HostActionRequest(Guid RequestId, HostActionKind Kind, int DurationSeconds = 0, string? Target = null);
public sealed record HostActionResponse(Guid RequestId, bool Success, string? Error,
    IReadOnlyList<DpcIsrDriverSample> Drivers, DpcIsrCaptureResult? Capture = null,
    IReadOnlyList<Diagnosis.UdpFlowSample>? Flows = null, IReadOnlyList<AppTrafficSample>? Apps = null,
    int LostEvents = 0, IReadOnlyList<Models.FlowGap>? Gaps = null, string? Server = null, int Packets = 0);

/// <summary>
/// Launches the same signed executable to run one <see cref="HostActionKind"/> and exchanges a
/// single request/response pair over a private named pipe — the same transport shape as
/// <see cref="ElevatedWorkerClient"/>, kept separate because every action here is a bounded capture
/// or a one-shot pnputil call, not a typed setting change with a snapshot to roll back.
/// </summary>
public sealed class HostActionClient
{
    internal const string WorkerArgument = "--host-action";
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromMinutes(2);
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNameCaseInsensitive = false,
        Converters = { new JsonStringEnumConverter(allowIntegerValues: false) }
    };

    /// <summary>
    /// Runs a streaming action: <paramref name="onResponse"/> gets every line the worker sends, until the
    /// worker ends or <paramref name="cancellationToken"/> is cancelled. Closing the pipe stops the worker.
    /// </summary>
    public async Task StreamAsync(HostActionRequest request, Action<HostActionResponse> onResponse, CancellationToken cancellationToken)
    {
        var pipeName = $"SockTuner-{Guid.NewGuid():N}";
        using var pipe = new NamedPipeServerStream(
            pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        using var process = Launch(pipeName);
        await ConnectAsync(pipe, cancellationToken);

        var writer = new StreamWriter(pipe, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
        using var reader = new StreamReader(pipe, new UTF8Encoding(false), leaveOpen: true);
        await writer.WriteLineAsync(JsonSerializer.Serialize(request, Options).AsMemory(), cancellationToken);
        await ReadStreamAsync(reader, request.RequestId, onResponse, TimeSpan.FromSeconds(30), cancellationToken);
    }

    internal static async Task ReadStreamAsync(TextReader reader, Guid requestId,
        Action<HostActionResponse> onResponse, TimeSpan silence, CancellationToken cancellationToken)
    {
        while (true)
        {
            // The worker sends a line every second, even an empty one, so silence means it is stuck.
            using var quiet = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            quiet.CancelAfter(silence);
            string? payload;
            try
            {
                payload = await reader.ReadLineAsync(quiet.Token);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new TimeoutException("The network trace did not respond in time.");
            }

            if (payload is null) return;
            var response = JsonSerializer.Deserialize<HostActionResponse>(payload, Options)
                ?? throw new InvalidDataException("The elevated host-action process returned an unreadable response.");
            if (response.RequestId != requestId)
                throw new InvalidDataException("The host-action response does not match the request.");
            onResponse(response);
        }
    }

    private static async Task ConnectAsync(NamedPipeServerStream pipe, CancellationToken cancellationToken)
    {
        using var connectTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        connectTimeout.CancelAfter(ConnectTimeout);
        try
        {
            await pipe.WaitForConnectionAsync(connectTimeout.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("The elevated host-action process did not connect.");
        }
    }

    public async Task<HostActionResponse> ExecuteAsync(HostActionRequest request, CancellationToken cancellationToken)
    {
        var pipeName = $"SockTuner-{Guid.NewGuid():N}";
        using var pipe = new NamedPipeServerStream(
            pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);

        using var process = Launch(pipeName);
        await ConnectAsync(pipe, cancellationToken);

        // A capture runs for the requested duration on the worker side, plus headroom for process
        // start-up; a pnputil action is near-instant but gets the same generous ceiling.
        using var completionTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        completionTimeout.CancelAfter(TimeSpan.FromSeconds(request.DurationSeconds + 60));

        var writer = new StreamWriter(pipe, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
        var reader = new StreamReader(pipe, new UTF8Encoding(false), leaveOpen: true);
        await writer.WriteLineAsync(JsonSerializer.Serialize(request, Options).AsMemory(), completionTimeout.Token);

        var payload = await reader.ReadLineAsync(completionTimeout.Token)
            ?? throw new InvalidDataException("The elevated host-action process closed without responding.");

        // Deliberately not awaiting the worker process's own exit here: the response above is
        // already the authoritative result, and a capture the watchdog gave up on can leave that
        // process's thread blocked in a native call for a while after it has already answered —
        // waiting for it to fully exit would re-introduce the same hang this client is meant to avoid.

        var response = JsonSerializer.Deserialize<HostActionResponse>(payload, Options)
            ?? throw new InvalidDataException("The elevated host-action process returned an unreadable response.");
        if (response.RequestId != request.RequestId)
            throw new InvalidDataException("The host-action response does not match the request.");
        return response;
    }

    private static Process Launch(string pipeName)
    {
        var executable = Environment.ProcessPath
            ?? throw new InvalidOperationException("The SockTuner executable path is unavailable.");
        var startInfo = WindowsElevation.StartInfo(executable);
        startInfo.ArgumentList.Add(WorkerArgument);
        startInfo.ArgumentList.Add(pipeName);

        try
        {
            return Process.Start(startInfo)
                ?? throw new InvalidOperationException("The elevated host-action process could not be started.");
        }
        catch (Win32Exception exception) when (exception.NativeErrorCode == 1223)
        {
            // ERROR_CANCELLED: the user dismissed the UAC prompt.
            throw new ElevatedWorkerDeclinedException(exception);
        }
    }
}

/// <summary>Worker-side entry point: connects back, runs the one requested action, reports the result, exits.</summary>
internal static class HostActionHost
{
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(30);
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNameCaseInsensitive = false,
        Converters = { new JsonStringEnumConverter(allowIntegerValues: false) }
    };

    internal static async Task<int> RunAsync(string pipeName, CancellationToken cancellationToken)
    {
        // An unconditional backstop, independent of every try/catch path below: this process must
        // never run forever no matter which branch of the logic below did or did not run to
        // completion — observed necessary in practice when the pipe connect or a native call blocks
        // with no cooperative way to cancel it.
        using var backstop = new Timer(_ => Environment.Exit(4), null, TimeSpan.FromMinutes(3), Timeout.InfiniteTimeSpan);

        HostActionRequest? request = null;
        try
        {
            using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            await pipe.ConnectAsync((int)ConnectTimeout.TotalMilliseconds, cancellationToken);

            using var reader = new StreamReader(pipe, new UTF8Encoding(false), leaveOpen: true);
            var writer = new StreamWriter(pipe, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };

            var line = await reader.ReadLineAsync(cancellationToken)
                ?? throw new InvalidDataException("Host-action request is empty.");
            request = JsonSerializer.Deserialize<HostActionRequest>(line, Options)
                ?? throw new InvalidDataException("Host-action request is empty.");

            if (request.Kind == HostActionKind.MonitorAppTraffic)
            {
                if (request.DurationSeconds is <= 0 or > MaximumMonitorSeconds)
                    throw new InvalidDataException("A monitored capture lasts between 1 second and just over an hour.");
                // This one action outlives the three minutes: it lasts as long as the monitor does.
                var limit = TimeSpan.FromSeconds(request.DurationSeconds);
                backstop.Change(limit + TimeSpan.FromMinutes(1), Timeout.InfiniteTimeSpan);
                var requestId = request.RequestId;
                await StreamAsync(writer, requestId, limit,
                    (emit, token) => EtwUdpFlowCapture.StreamByProcess(emit, token), cancellationToken);
                Environment.Exit(0);
                return 0;
            }

            if (request.Kind == HostActionKind.MonitorMatch)
            {
                if (request.DurationSeconds is <= 0 or > MaximumMatchSeconds)
                    throw new InvalidDataException("A recorded match lasts between 1 second and just over four hours.");
                var watch = FlowGapWatch.Parse(request.Target);
                var limit = TimeSpan.FromSeconds(request.DurationSeconds);
                backstop.Change(limit + TimeSpan.FromMinutes(1), Timeout.InfiniteTimeSpan);
                await StreamAsync(writer, request.RequestId, limit,
                    (emit, token) => EtwUdpFlowCapture.StreamByProcess(emit, token, watch), cancellationToken, watch.Drain);
                Environment.Exit(0);
                return 0;
            }

            HostActionResponse response;
            if (request.Kind == HostActionKind.CaptureGameFlows)
            {
                response = await CaptureGameFlowsAsync(request, cancellationToken);
            }
            else if (request.Kind == HostActionKind.CaptureAppTraffic)
            {
                response = await CaptureAppTrafficAsync(request, cancellationToken);
            }
            else
            {
                var (success, error, capture) = await ExecuteAsync(request, cancellationToken);
                response = new HostActionResponse(request.RequestId, success, error, capture?.Drivers ?? [], capture);
            }

            await writer.WriteLineAsync(JsonSerializer.Serialize(response, Options));
            pipe.WaitForPipeDrain();

            // A capture the watchdog gave up on leaves its thread blocked inside a native call that
            // may never return. The response is already sent and flushed above, so there is nothing
            // left for this short-lived, single-purpose process to do — exit immediately rather than
            // leave that thread (and this whole process) stuck around indefinitely.
            Environment.Exit(response.Success ? 0 : 3);
            return response.Success ? 0 : 3;
        }
        catch (Exception exception) when (exception is IOException or TimeoutException
            or UnauthorizedAccessException or OperationCanceledException or JsonException or InvalidDataException)
        {
            // Same reasoning as the success path above: a watchdog-abandoned capture thread may
            // still be blocked even when the pipe itself failed (e.g. the caller's own completion
            // timeout gave up first), so this exits the same way rather than relying solely on the
            // three-minute backstop above.
            Environment.Exit(2);
            return 2;
        }
    }

    internal const int MaximumMonitorSeconds = 3660;
    internal const int MaximumMatchSeconds = 4 * 3600 + 60;

    /// <summary>
    /// Sends one line per interval the capture emits, and a last failed one if it could not run. Ends
    /// after <paramref name="limit"/> or at the first write the caller is no longer there to read.
    /// </summary>
    internal static async Task StreamAsync(TextWriter writer, Guid requestId, TimeSpan limit,
        Func<Action<IReadOnlyList<AppTrafficSample>, int>, CancellationToken, string?> capture, CancellationToken cancellationToken,
        Func<FlowWindow>? drain = null)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        stop.CancelAfter(limit);
        void Send(HostActionResponse response)
        {
            try
            {
                writer.WriteLine(JsonSerializer.Serialize(response, Options));
            }
            catch (Exception exception) when (exception is IOException or ObjectDisposedException)
            {
                stop.Cancel();
            }
        }

        var error = await Task.Run(() => capture((apps, lost) =>
        {
            var flow = drain?.Invoke();
            Send(new(requestId, true, null, [], null, null, apps, lost, flow?.Gaps, flow?.Server, flow?.Packets ?? 0));
        }, stop.Token), CancellationToken.None);
        if (error is not null && !stop.IsCancellationRequested) Send(new(requestId, false, error, []));
    }

    private static async Task<(bool Success, string? Error, DpcIsrCaptureResult? Capture)> ExecuteAsync(
        HostActionRequest request, CancellationToken cancellationToken)
    {
        switch (request.Kind)
        {
            case HostActionKind.CaptureDpcIsr:
                if (request.DurationSeconds is <= 0 or > 120)
                {
                    throw new InvalidDataException("DPC/ISR capture duration must be between 1 and 120 seconds.");
                }

                if (!System.Net.IPAddress.TryParse(request.Target, out _))
                    throw new InvalidDataException("A resolved IP address is required for the concurrent latency check.");
                return await CaptureWithWatchdogAsync(TimeSpan.FromSeconds(request.DurationSeconds), request.Target!, cancellationToken);

            case HostActionKind.DeleteDriverPackage:
                if (string.IsNullOrWhiteSpace(request.Target))
                {
                    throw new InvalidDataException("A driver package name is required.");
                }

                var inventory = WindowsDriverStoreInventory.Read();
                if (inventory.Error is not null || !DriverStoreDuplicateFinder.FindOutdatedDuplicates(
                        inventory.Packages, inventory.InUsePublishedNames).Any(duplicate =>
                        string.Equals(duplicate.Outdated.PublishedName, request.Target, StringComparison.OrdinalIgnoreCase)))
                    return (false, "Cleanup refused: the package is in use, no longer an older duplicate, or its bindings could not be verified.", null);

                var deleteExit = await RunPnputilAsync(["/delete-driver", request.Target], cancellationToken);
                return (deleteExit.ExitCode == 0, deleteExit.ExitCode == 0 ? null : deleteExit.Output, null);

            case HostActionKind.DisableDevice:
                if (string.IsNullOrWhiteSpace(request.Target))
                {
                    throw new InvalidDataException("A device instance ID is required.");
                }

                var device = InterruptAffinityInventory.Read(onlyInteresting: false).Devices.FirstOrDefault(item =>
                    string.Equals(item.InstanceId, request.Target, StringComparison.OrdinalIgnoreCase));
                if (!Remediation.DpcIsrGuidance.CanDisableDevice(device))
                    return (false, "Device disable refused: only verified ancillary device classes are allowed.", null);

                var disableExit = await RunPnputilAsync(["/disable-device", request.Target], cancellationToken);
                return (disableExit.ExitCode == 0, disableExit.ExitCode == 0 ? null : disableExit.Output, null);

            case HostActionKind.RemoveRegionFilterRules:
                FirewallRuleStore.RemoveAll();
                return FirewallRuleStore.ExistingRuleNames().Count == 0
                    ? (true, null, null)
                    : (false, "Some region filter rules are still present.", null);

            default:
                throw new InvalidDataException($"Unknown host action: {request.Kind}.");
        }
    }

    /// <summary>
    /// Starting a kernel ETW session can block inside the native call itself — observed hanging for
    /// minutes on a real machine, almost certainly because another tool already owns the NT Kernel
    /// Logger singleton — with no cooperative way to cancel it. Racing it against a hard deadline
    /// lets this worker process respond and exit even when the capture thread never returns; that
    /// thread is a background thread-pool thread, so it does not keep the process alive once this
    /// method moves on without it.
    /// </summary>
    private static async Task<(bool Success, string? Error, DpcIsrCaptureResult? Capture)> CaptureWithWatchdogAsync(
        TimeSpan duration, string target, CancellationToken cancellationToken)
    {
        var captureTask = Task.Run(() => EtwDpcIsrCapture.Capture(duration, target, cancellationToken), cancellationToken);
        var watchdog = duration + TimeSpan.FromSeconds(30);
        var winner = await Task.WhenAny(captureTask, Task.Delay(watchdog, cancellationToken));
        if (!ReferenceEquals(winner, captureTask))
        {
            return (false, "The ETW capture did not respond in time — another tool may already be using the "
                + "system's kernel trace session.", null);
        }

        var result = await captureTask;
        return (result.Error is null, result.Error, result);
    }

    /// <summary>Same watchdog reasoning as the DPC/ISR capture: the kernel session start can block.</summary>
    private static async Task<HostActionResponse> CaptureGameFlowsAsync(HostActionRequest request, CancellationToken cancellationToken)
    {
        if (request.DurationSeconds is <= 0 or > 60)
            throw new InvalidDataException("A UDP flow capture lasts between 1 and 60 seconds.");
        if (!int.TryParse(request.Target, out var processId) || processId <= 4)
            throw new InvalidDataException("A game process id is required.");

        var duration = TimeSpan.FromSeconds(request.DurationSeconds);
        var captureTask = Task.Run(() => EtwUdpFlowCapture.Capture(processId, duration, cancellationToken), cancellationToken);
        var winner = await Task.WhenAny(captureTask, Task.Delay(duration + TimeSpan.FromSeconds(30), cancellationToken));
        if (!ReferenceEquals(winner, captureTask))
            return new(request.RequestId, false, "The network trace did not respond in time.", []);

        var (flows, error, lost) = await captureTask;
        return new(request.RequestId, error is null, error, [], null, flows, LostEvents: lost);
    }

    private static async Task<HostActionResponse> CaptureAppTrafficAsync(HostActionRequest request, CancellationToken cancellationToken)
    {
        if (request.DurationSeconds is <= 0 or > 60)
            throw new InvalidDataException("A network use capture lasts between 1 and 60 seconds.");

        var duration = TimeSpan.FromSeconds(request.DurationSeconds);
        var captureTask = Task.Run(() => EtwUdpFlowCapture.CaptureByProcess(duration, cancellationToken), cancellationToken);
        var winner = await Task.WhenAny(captureTask, Task.Delay(duration + TimeSpan.FromSeconds(30), cancellationToken));
        if (!ReferenceEquals(winner, captureTask))
            return new(request.RequestId, false, "The network trace did not respond in time.", []);

        var (apps, error, lost) = await captureTask;
        return new(request.RequestId, error is null, error, [], null, null, apps, lost);
    }

    private static async Task<(int ExitCode, string Output)> RunPnputilAsync(string[] arguments, CancellationToken cancellationToken)
    {
        var startInfo = new ProcessStartInfo("pnputil.exe")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        using var process = Process.Start(startInfo) ?? throw new InvalidOperationException("pnputil could not be started.");
        var stdout = await process.StandardOutput.ReadToEndAsync(cancellationToken);
        var stderr = await process.StandardError.ReadToEndAsync(cancellationToken);
        await process.WaitForExitAsync(cancellationToken);
        return (process.ExitCode, string.IsNullOrWhiteSpace(stderr) ? stdout.Trim() : stderr.Trim());
    }
}
