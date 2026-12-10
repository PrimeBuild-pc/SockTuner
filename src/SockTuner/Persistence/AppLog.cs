using System.IO;
using System.Text;
using System.Text.Json;

namespace SockTuner.Persistence;

public static class AppLog
{
    private const int MaximumMessageCharacters = 32 * 1024;
    private static readonly object Sync = new();
    private static long _maximumBytes = 2 * 1024 * 1024;
    private static readonly string LogDirectory = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "PrimeBuild",
        "SockTuner",
        "Logs");

    public static string CurrentPath => Path.Combine(LogDirectory, "SockTuner.jsonl");

    public static string? ConfigureRetention(int megabytes)
    {
        try
        {
            lock (Sync)
            {
                _maximumBytes = Math.Clamp(megabytes, 1, 64) * 1024L * 1024L;
                TrimToMaximum(CurrentPath, _maximumBytes);
                TrimToMaximum(PreviousPath, _maximumBytes);
            }

            return null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return exception.Message;
        }
    }
    private static string PreviousPath => Path.Combine(LogDirectory, "SockTuner.previous.jsonl");

    public static string? Write(string eventName, string message)
    {
        try
        {
            var boundedMessage = message.Length <= MaximumMessageCharacters
                ? message
                : message[..MaximumMessageCharacters] + "…[truncated]";
            var line = JsonSerializer.Serialize(new
            {
                timestamp = DateTimeOffset.Now,
                eventName,
                message = boundedMessage
            }) + Environment.NewLine;

            lock (Sync)
            {
                Directory.CreateDirectory(LogDirectory);
                RotateIfNeeded(CurrentPath, PreviousPath, _maximumBytes, Encoding.UTF8.GetByteCount(line));
                File.AppendAllText(CurrentPath, line);
            }

            return null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return exception.Message;
        }
    }

    public static void Export(string destination)
    {
        lock (Sync)
        {
            Export(CurrentPath, PreviousPath, destination);
        }
    }

    internal static IEnumerable<string> ReadRecentLines()
    {
        const int bytesPerLog = 2 * 1024 * 1024;
        foreach (var path in new[] { PreviousPath, CurrentPath })
        {
            if (!File.Exists(path)) continue;
            StreamReader reader;
            lock (Sync)
            {
                FileStream stream;
                try { stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete); }
                catch (FileNotFoundException) { continue; }
                reader = new StreamReader(stream, Encoding.UTF8);
            }

            using (reader)
            {
                if (reader.BaseStream.Length > bytesPerLog)
                {
                    reader.BaseStream.Seek(-bytesPerLog, SeekOrigin.End);
                    reader.ReadLine();
                }
                while (reader.ReadLine() is { } line) yield return line;
            }
        }
    }

    internal static void Export(string current, string previous, string destination)
    {
        var sources = new[] { previous, current }.Where(File.Exists).ToArray();
        if (sources.Length == 0)
        {
            throw new FileNotFoundException("No SockTuner log is available yet.", current);
        }

        var destinationPath = Path.GetFullPath(destination);
        if (sources.Any(source => string.Equals(Path.GetFullPath(source), destinationPath, StringComparison.OrdinalIgnoreCase)))
        {
            throw new IOException("Choose an export path outside SockTuner's active log files.");
        }

        using var output = File.Create(destination);
        foreach (var source in sources)
        {
            using var input = File.OpenRead(source);
            input.CopyTo(output);
        }
    }

    internal static void RotateIfNeeded(string current, string previous, long maximumBytes, long pendingBytes)
    {
        var file = new FileInfo(current);
        if (!file.Exists || file.Length + pendingBytes <= maximumBytes)
        {
            return;
        }

        File.Move(current, previous, true);
        TrimToMaximum(previous, maximumBytes);
    }

    internal static void TrimToMaximum(string path, long maximumBytes)
    {
        var file = new FileInfo(path);
        if (!file.Exists || file.Length <= maximumBytes)
        {
            return;
        }

        using var input = File.OpenRead(path);
        input.Seek(-maximumBytes, SeekOrigin.End);
        using var reader = new StreamReader(input, Encoding.UTF8);
        reader.ReadLine();
        var retained = reader.ReadToEnd();
        input.Close();
        File.WriteAllText(path, retained);
    }
}
