using System.IO;
using System.Runtime.InteropServices;
using System.Security;
using System.Security.Principal;
using System.Xml.Linq;

namespace SockTuner.Services;

/// <summary>
/// "Start with Windows". The app requires elevation, which a Run key or a Startup shortcut cannot
/// give without a prompt at every logon, so this is a scheduled task with highest privileges, one
/// per user. The task itself is the setting: nothing is stored beside it.
/// </summary>
internal static class StartupTask
{
    private static readonly XNamespace Schema = "http://schemas.microsoft.com/windows/2004/02/mit/task";

    /// <summary>Also what the clean removal deletes, see <c>AppDataRemoval</c>.</summary>
    public static string Name => $"SockTuner startup {UserSid}";

    private static string UserSid
    {
        get
        {
            using var identity = WindowsIdentity.GetCurrent();
            return identity.User!.Value;
        }
    }

    /// <summary>Only the published executable can be registered, never a host such as dotnet.exe.</summary>
    public static string? ExecutablePath =>
        Environment.ProcessPath is { } path && string.Equals(Path.GetFileName(path), "SockTuner.exe", StringComparison.OrdinalIgnoreCase)
            ? path
            : null;

    internal static string BuildXml(string executable, string userSid) => new XElement(Schema + "Task",
        new XAttribute("version", "1.2"),
        new XElement(Schema + "RegistrationInfo",
            new XElement(Schema + "Description", "Starts SockTuner minimised when you sign in. Turn it off in SockTuner Preferences.")),
        new XElement(Schema + "Triggers",
            new XElement(Schema + "LogonTrigger", new XElement(Schema + "UserId", userSid))),
        new XElement(Schema + "Principals",
            new XElement(Schema + "Principal", new XAttribute("id", "Author"),
                new XElement(Schema + "UserId", userSid),
                new XElement(Schema + "LogonType", "InteractiveToken"),
                new XElement(Schema + "RunLevel", "HighestAvailable"))),
        // The scheduler's defaults would skip a laptop on battery, stop the app after three days
        // and run it below normal priority, which would skew what it measures.
        new XElement(Schema + "Settings",
            new XElement(Schema + "MultipleInstancesPolicy", "IgnoreNew"),
            new XElement(Schema + "DisallowStartIfOnBatteries", false),
            new XElement(Schema + "StopIfGoingOnBatteries", false),
            new XElement(Schema + "ExecutionTimeLimit", "PT0S"),
            new XElement(Schema + "Priority", 5)),
        new XElement(Schema + "Actions", new XAttribute("Context", "Author"),
            new XElement(Schema + "Exec",
                new XElement(Schema + "Command", executable),
                new XElement(Schema + "Arguments", App.MinimizedArgument)))).ToString();

    /// <summary>True when the definition is switched on and starts <paramref name="executable"/>.</summary>
    internal static bool Starts(string taskXml, string executable)
    {
        var root = XElement.Parse(taskXml);
        return root.Element(Schema + "Settings")?.Element(Schema + "Enabled")?.Value != "false"
            && string.Equals(root.Element(Schema + "Actions")?.Element(Schema + "Exec")?.Element(Schema + "Command")?.Value,
                executable, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>False too for a task left pointing at a copy that has since moved.</summary>
    public static bool IsEnabled(string executable)
    {
        try
        {
            return Starts((string)RootFolder().GetTask(Name).Xml, executable);
        }
        catch (Exception exception) when (IsSchedulerError(exception))
        {
            return false;
        }
    }

    /// <summary>Creates, replaces or deletes the task. Throws what <see cref="IsSchedulerError"/> accepts.</summary>
    public static void Set(bool enabled, string executable)
    {
        var folder = RootFolder();
        if (enabled)
        {
            const int createOrUpdate = 6, interactiveToken = 3;
            folder.RegisterTask(Name, BuildXml(executable, UserSid), createOrUpdate, null, null, interactiveToken);
            return;
        }

        try
        {
            folder.DeleteTask(Name, 0);
        }
        catch (FileNotFoundException)
        {
            // Already gone, which is what was asked for.
        }
    }

    internal static bool IsSchedulerError(Exception exception) =>
        exception is COMException or IOException or UnauthorizedAccessException or SecurityException or ArgumentException;

    /// <summary>The Task Scheduler's own COM API: no temporary XML file that another process could swap.</summary>
    internal static dynamic Connect()
    {
        dynamic service = Activator.CreateInstance(Type.GetTypeFromProgID("Schedule.Service", throwOnError: true)!)!;
        service.Connect();
        return service;
    }

    private static dynamic RootFolder() => Connect().GetFolder("\\");
}
