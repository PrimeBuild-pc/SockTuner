using System.Runtime.InteropServices;

namespace SockTuner.Services;

/// <summary>
/// One SockTuner window per Windows session. The first copy holds a named object; a later one asks
/// it to show itself and exits.
/// </summary>
internal sealed class SingleInstance : IDisposable
{
    public const string AppName = @"Local\PrimeBuild.SockTuner";

    private readonly Mutex _mutex;
    private readonly EventWaitHandle _show;
    private RegisteredWaitHandle? _wait;

    private SingleInstance(Mutex mutex, EventWaitHandle show)
    {
        _mutex = mutex;
        _show = show;
    }

    /// <summary>
    /// Null when another copy already runs, after asking it to show its window unless
    /// <paramref name="showRunning"/> is false.
    /// </summary>
    public static SingleInstance? Claim(string name, bool showRunning)
    {
        // Existence is the claim, never ownership: a crashed copy leaves nothing behind.
        var mutex = new Mutex(false, name, out var first);
        var show = new EventWaitHandle(false, EventResetMode.AutoReset, name + ".show");
        if (first) return new SingleInstance(mutex, show);

        if (showRunning)
        {
            // This process was just started by the user, so it may take the foreground; pass that on.
            AllowSetForegroundWindow(-1);
            show.Set();
        }

        show.Dispose();
        mutex.Dispose();
        return null;
    }

    /// <summary>Calls <paramref name="show"/> on a pool thread each time a later copy asks.</summary>
    public void OnShowRequested(Action show) => _wait =
        ThreadPool.RegisterWaitForSingleObject(_show, (_, _) => show(), null, Timeout.Infinite, executeOnlyOnce: false);

    public void Dispose()
    {
        _wait?.Unregister(null);
        _show.Dispose();
        _mutex.Dispose();
    }

    [DllImport("user32.dll")]
    private static extern bool AllowSetForegroundWindow(int processId);
}
