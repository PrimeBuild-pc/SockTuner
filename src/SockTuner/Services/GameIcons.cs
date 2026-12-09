using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32;
using SockTuner.Models;

namespace SockTuner.Services;

/// <summary>An installed program as Windows or a launcher lists it.</summary>
public sealed record InstalledProgram(string Name, string? IconPath, string? InstallLocation);

/// <summary>
/// The game's own icon, taken at runtime from the copy installed on this PC: the running process,
/// Windows' list of installed programs (Steam registers each game's icon there) or the Epic launcher's
/// manifests. Nothing is bundled, downloaded or saved; a game not found keeps the generic tile.
/// </summary>
public static class GameIcons
{
    // Filled from a background read at startup and from the UI thread when a game starts.
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, ImageSource?> Cache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The icon found so far for a game, or null for the generic tile.</summary>
    public static ImageSource? For(GameTitle game) => Cache.GetValueOrDefault(game.Id);

    /// <summary>"Call of Duty (Warzone, Black Ops 6)" → "callofduty": letters and digits only, without the bracket.</summary>
    internal static string Key(string name) =>
        new([.. (name.IndexOf('(') is > 0 and var bracket ? name[..bracket] : name).Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant)]);

    /// <summary>"\"C:\\x\\game.exe\",0" → "C:\\x\\game.exe".</summary>
    internal static string? IconFile(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var path = value.Trim();
        if (path.StartsWith('"')) path = path[1..(path.IndexOf('"', 1) is > 0 and var end ? end : path.Length)];
        else if (path.LastIndexOf(',') is > 2 and var comma && int.TryParse(path[(comma + 1)..], out _)) path = path[..comma];
        return path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".ico", StringComparison.OrdinalIgnoreCase) ? path : null;
    }

    /// <summary>
    /// Where to read the game's icon from among the installed programs: an icon file that is one of
    /// the game's executables, else the icon of the program whose name is the game's name. Launchers
    /// and anti-cheat services carry other names and are never picked.
    /// </summary>
    public static string? Pick(GameTitle game, IEnumerable<InstalledProgram> programs)
    {
        var list = programs.ToList();
        var byExecutable = list.Select(program => IconFile(program.IconPath))
            .FirstOrDefault(path => path is not null && game.Matches(Path.GetFileName(path)));
        if (byExecutable is not null) return byExecutable;
        var key = Key(game.Name);
        return list.Where(program => Key(program.Name) == key).Select(program => IconFile(program.IconPath)).FirstOrDefault(path => path is not null);
    }

    /// <summary>Reads the installed programs and fills the cache; call off the UI thread.</summary>
    public static void Load(IEnumerable<GameTitle> games)
    {
        var programs = InstalledPrograms().ToList();
        foreach (var game in games)
        {
            if (Cache.GetValueOrDefault(game.Id) is not null) continue;
            if (Pick(game, programs) is { } path) Cache[game.Id] = Extract(path);
        }
    }

    /// <summary>The running game's own executable is the best source; remembered for this session only.</summary>
    public static bool Remember(GameTitle game, int processId)
    {
        if (Cache.GetValueOrDefault(game.Id) is not null || ProcessPath(processId) is not { } path) return false;
        Cache[game.Id] = Extract(path);
        return Cache[game.Id] is not null;
    }

    private static IEnumerable<InstalledProgram> InstalledPrograms()
    {
        foreach (var (hive, view) in new[] { (RegistryHive.LocalMachine, RegistryView.Registry64), (RegistryHive.LocalMachine, RegistryView.Registry32), (RegistryHive.CurrentUser, RegistryView.Default) })
        {
            using var root = RegistryKey.OpenBaseKey(hive, view).OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Uninstall");
            if (root is null) continue;
            foreach (var name in root.GetSubKeyNames())
            {
                using var entry = root.OpenSubKey(name);
                if (entry?.GetValue("DisplayName") is string display)
                    yield return new InstalledProgram(display, entry.GetValue("DisplayIcon") as string, entry.GetValue("InstallLocation") as string);
            }
        }

        var manifests = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Epic", "EpicGamesLauncher", "Data", "Manifests");
        if (!Directory.Exists(manifests)) yield break;
        foreach (var file in Directory.EnumerateFiles(manifests, "*.item").Take(500))
            if (EpicManifest(file) is { } program) yield return program;
    }

    /// <summary>An Epic launcher manifest: DisplayName, InstallLocation and LaunchExecutable.</summary>
    internal static InstalledProgram? EpicManifest(string file)
    {
        try
        {
            if (new FileInfo(file).Length > 1_000_000) return null;
            using var document = JsonDocument.Parse(File.ReadAllText(file));
            var root = document.RootElement;
            string? Text(string name) => root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
            if (Text("DisplayName") is not { } display || Text("InstallLocation") is not { } location) return null;
            var launch = Text("LaunchExecutable");
            return new InstalledProgram(display, launch is null ? null : Path.Combine(location, launch), location);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    private static ImageSource? Extract(string path)
    {
        if (!File.Exists(path)) return null;
        try
        {
            using var icon = path.EndsWith(".ico", StringComparison.OrdinalIgnoreCase)
                ? new System.Drawing.Icon(path, 48, 48)
                : System.Drawing.Icon.ExtractAssociatedIcon(path);
            if (icon is null) return null;
            var image = System.Windows.Interop.Imaging.CreateBitmapSourceFromHIcon(icon.Handle, System.Windows.Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
            image.Freeze();
            return image;
        }
        catch (Exception exception) when (exception is ArgumentException or IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or COMException)
        {
            return null;
        }
    }

    private const uint QueryLimitedInformation = 0x1000;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint access, bool inherit, int processId);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool QueryFullProcessImageName(IntPtr process, int flags, char[] name, ref int size);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr handle);

    /// <summary>The process's executable with the least access Windows offers, which games with anti-cheat still allow.</summary>
    private static string? ProcessPath(int processId)
    {
        var handle = OpenProcess(QueryLimitedInformation, false, processId);
        if (handle == IntPtr.Zero) return null;
        try
        {
            var buffer = new char[1024];
            var size = buffer.Length;
            return QueryFullProcessImageName(handle, 0, buffer, ref size) ? new string(buffer, 0, size) : null;
        }
        finally
        {
            CloseHandle(handle);
        }
    }
}
