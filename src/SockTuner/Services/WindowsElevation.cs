using System.Diagnostics;
using System.Security.Principal;

namespace SockTuner.Services;

internal static class WindowsElevation
{
    internal static ProcessStartInfo StartInfo(string executable)
    {
        using var identity = WindowsIdentity.GetCurrent();
        var isAdministrator = new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        return new ProcessStartInfo(executable)
        {
            UseShellExecute = !isAdministrator,
            Verb = isAdministrator ? string.Empty : "runas"
        };
    }
}
