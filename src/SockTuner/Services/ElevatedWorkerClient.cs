using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using SockTuner.Persistence;

namespace SockTuner.Services;

public sealed class ElevatedWorkerDeclinedException : Exception
{
    public ElevatedWorkerDeclinedException(Exception inner)
        : base("The elevation prompt was dismissed, so nothing was changed.", inner) { }
}

/// <summary>
/// Launches the same signed executable in elevated worker mode and exchanges one typed request
/// over a private named pipe.
/// </summary>
/// <remarks>
/// A pipe is used rather than standard input/output because elevation requires
/// <c>UseShellExecute = true</c> while stream redirection requires it to be false — the two
/// cannot be combined. The pipe carries the identical JSON envelope, so the worker's protocol
/// and validation are unchanged by the transport.
/// </remarks>
public sealed class ElevatedWorkerClient
{
    internal const string WorkerArgument = "--elevated-worker";
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan CompletionTimeout = TimeSpan.FromMinutes(5);
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNameCaseInsensitive = false,
        Converters = { new JsonStringEnumConverter(allowIntegerValues: false) }
    };

    public async Task<ElevatedWorkerResponse> ExecuteAsync(
        ElevatedWorkerRequest request,
        CancellationToken cancellationToken)
    {
        await using var session = new ElevatedWorkerSession();
        return await session.ExecuteAsync(request, cancellationToken);
    }

    /// <summary>
    /// One elevation prompt for several requests: the worker starts with the first request and
    /// serves each one, validated and audited on its own, until the session is disposed.
    /// </summary>
    public sealed class ElevatedWorkerSession : IAsyncDisposable
    {
        private NamedPipeServerStream? _pipe;
        private Process? _process;
        private StreamReader? _reader;
        private StreamWriter? _writer;

        public async Task<ElevatedWorkerResponse> ExecuteAsync(
            ElevatedWorkerRequest request,
            CancellationToken cancellationToken)
        {
            if (_pipe is null) await StartAsync(cancellationToken);

            using var completionTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            completionTimeout.CancelAfter(CompletionTimeout);

            await _writer!.WriteLineAsync(JsonSerializer.Serialize(request, Options).AsMemory(), completionTimeout.Token);
            var payload = await _reader!.ReadLineAsync(completionTimeout.Token)
                ?? throw new InvalidDataException("The elevated worker closed without responding.");

            return JsonSerializer.Deserialize<ElevatedWorkerResponse>(payload, Options)
                ?? throw new InvalidDataException("The elevated worker returned an unreadable response.");
        }

        private async Task StartAsync(CancellationToken cancellationToken)
        {
            var pipeName = $"SockTuner-{Guid.NewGuid():N}";

            // The default pipe ACL grants the creating user and administrators access, which is
            // exactly the trust boundary needed: the worker runs as the same user, elevated, and
            // anyone already holding administrator rights does not need this pipe to change settings.
            var pipe = new NamedPipeServerStream(
                pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
            try
            {
                _process = Launch(pipeName);
                using var connectTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                connectTimeout.CancelAfter(ConnectTimeout);
                try
                {
                    await pipe.WaitForConnectionAsync(connectTimeout.Token);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    throw new TimeoutException("The elevated worker did not connect.");
                }
            }
            catch
            {
                pipe.Dispose();
                throw;
            }

            _pipe = pipe;
            _writer = new StreamWriter(pipe, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
            _reader = new StreamReader(pipe, new UTF8Encoding(false), leaveOpen: true);
        }

        public async ValueTask DisposeAsync()
        {
            // Closing the pipe is what tells the worker to exit.
            _pipe?.Dispose();
            _pipe = null;
            if (_process is { } process)
            {
                using var exitTimeout = new CancellationTokenSource(ConnectTimeout);
                try { await process.WaitForExitAsync(exitTimeout.Token); }
                catch (OperationCanceledException) { }
                process.Dispose();
                _process = null;
            }
        }
    }

    private static Process Launch(string pipeName)
    {
        var executable = Environment.ProcessPath
            ?? throw new InvalidOperationException("The SockTuner executable path is unavailable.");
        var startInfo = WindowsElevation.StartInfo(executable);
        startInfo.ArgumentList.Add(WorkerArgument);
        startInfo.ArgumentList.Add(pipeName);
        // This user's audit folder, which an elevation as another administrator would not find.
        startInfo.ArgumentList.Add(TransactionAuditStore.DefaultDirectory);

        try
        {
            return Process.Start(startInfo)
                ?? throw new InvalidOperationException("The elevated worker could not be started.");
        }
        catch (Win32Exception exception) when (exception.NativeErrorCode == 1223)
        {
            // ERROR_CANCELLED: the user dismissed the UAC prompt.
            throw new ElevatedWorkerDeclinedException(exception);
        }
    }
}

/// <summary>Worker-side entry point: connects back to the launching process and serves it until the pipe closes.</summary>
internal static class ElevatedWorkerHost
{
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(30);

    internal static async Task<int> RunAsync(string pipeName, string auditDirectory, CancellationToken cancellationToken)
    {
        try
        {
            using var pipe = new NamedPipeClientStream(
                ".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            await pipe.ConnectAsync((int)ConnectTimeout.TotalMilliseconds, cancellationToken);

            using var reader = new StreamReader(pipe, new UTF8Encoding(false), leaveOpen: true);
            var writer = new StreamWriter(pipe, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
            return await ElevatedWorker.ServeAsync(reader, writer, cancellationToken, auditDirectory: auditDirectory);
        }
        catch (Exception exception) when (exception is IOException or TimeoutException
                                          or UnauthorizedAccessException or OperationCanceledException)
        {
            return 2;
        }
    }
}
