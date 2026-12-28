using System.Globalization;
using System.Management;
using System.Runtime.InteropServices;
using System.Security;
using System.Security.AccessControl;
using Microsoft.Win32;
using SockTuner.Models;

namespace SockTuner.Services;

/// <summary>
/// Reads the start type and access list of the core network services, and the problem code of every
/// present network device. Read-only: keys are never opened for writing.
/// </summary>
internal static class WindowsNetworkServiceInventory
{
    private const int WirelessInterfaceType = 71;

    // Reading, changing or unlocking the key. A deny on anything else does not stop Windows from
    // reconfiguring the service.
    private const int BlockingRights = (int)(RegistryRights.QueryValues | RegistryRights.SetValue
        | RegistryRights.CreateSubKey | RegistryRights.ChangePermissions)
        | unchecked((int)0x80000000) /* GENERIC_READ */ | 0x40000000 /* GENERIC_WRITE */ | 0x10000000 /* GENERIC_ALL */;

    // The identities in the token of the service control manager and of Windows setup. Fixed English
    // names, so a report reads the same whatever language Windows uses.
    private static readonly Dictionary<string, string> WindowsAccounts = new(StringComparer.Ordinal)
    {
        ["S-1-1-0"] = "Everyone",
        ["S-1-5-11"] = "Authenticated Users",
        ["S-1-5-18"] = "SYSTEM",
        ["S-1-5-32-544"] = "Administrators",
        ["S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464"] = "TrustedInstaller"
    };

    internal static NetworkServiceHealth Read() => Read(ReadStart, ReadSecurity, ReadDevices);

    /// <param name="readStart">The start type, or null when the service does not exist.</param>
    /// <param name="readSecurity">The access list, or null when the service does not exist.</param>
    internal static NetworkServiceHealth Read(
        Func<string, int?> readStart,
        Func<string, RawSecurityDescriptor?> readSecurity,
        Func<IReadOnlyList<NetworkDevice>> readDevices)
    {
        var services = NetworkServiceCatalog.All.Select(definition =>
        {
            // Two reads, because an access list can forbid one and allow the other.
            var (configuration, start) = Attempt(() => readStart(definition.Name));
            var (permissions, security) = Attempt(() => readSecurity(definition.Name));
            return new NetworkServiceState(definition.Name, configuration, start, permissions, DeniedAccounts(security));
        }).ToArray();

        try
        {
            return new(services, readDevices(), null);
        }
        catch (Exception exception) when (exception is ManagementException or UnauthorizedAccessException or COMException)
        {
            return new(services, [], exception.Message);
        }
    }

    private static (ServiceKeyRead Outcome, T? Value) Attempt<T>(Func<T?> read)
    {
        try
        {
            var value = read();
            return (value is null ? ServiceKeyRead.Missing : ServiceKeyRead.Read, value);
        }
        catch (Exception exception) when (exception is SecurityException or UnauthorizedAccessException)
        {
            return (ServiceKeyRead.AccessDenied, default);
        }
    }

    private static ServiceKeyDeny[] DeniedAccounts(RawSecurityDescriptor? security) =>
        (security?.DiscretionaryAcl?.Cast<GenericAce>() ?? [])
            .OfType<CommonAce>()
            .Where(ace => ace.AceQualifier == AceQualifier.AccessDenied
                && !ace.PropagationFlags.HasFlag(PropagationFlags.InheritOnly)
                && (ace.AccessMask & BlockingRights) != 0
                && WindowsAccounts.ContainsKey(ace.SecurityIdentifier.Value))
            .Select(ace => new ServiceKeyDeny(WindowsAccounts[ace.SecurityIdentifier.Value], ace.IsInherited))
            .Distinct()
            .ToArray();

    private static int? ReadStart(string service)
    {
        using var key = Registry.LocalMachine.OpenSubKey(NetworkServiceCatalog.KeyPath + service, RegistryRights.QueryValues);
        return key?.GetValue("Start") as int?;
    }

    private static RawSecurityDescriptor? ReadSecurity(string service)
    {
        using var key = Registry.LocalMachine.OpenSubKey(NetworkServiceCatalog.KeyPath + service, RegistryRights.ReadPermissions);
        return key is null
            ? null
            : new RawSecurityDescriptor(key.GetAccessControl(AccessControlSections.Access).GetSecurityDescriptorBinaryForm(), 0);
    }

    private static List<NetworkDevice> ReadDevices()
    {
        using var searcher = new ManagementObjectSearcher(
            "SELECT Name, PNPDeviceID, ConfigManagerErrorCode FROM Win32_PnPEntity WHERE PNPClass='Net'");
        using var results = searcher.Get();
        var devices = new List<NetworkDevice>();
        foreach (var item in results.Cast<ManagementBaseObject>())
        {
            using (item)
            {
                var instance = item["PNPDeviceID"] as string ?? string.Empty;
                devices.Add(new(
                    item["Name"] as string ?? instance,
                    instance,
                    Convert.ToInt32(item["ConfigManagerErrorCode"] ?? 0, CultureInfo.InvariantCulture),
                    IsWireless(instance)));
            }
        }

        return devices;
    }

    // The driver key says what the device is even when it failed to start, which is when the
    // network interface list no longer contains it.
    private static bool? IsWireless(string instanceId)
    {
        try
        {
            using var device = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Enum\{instanceId}");
            if (device?.GetValue("Driver") is not string driver) return null;
            using var driverKey = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Control\Class\{driver}");
            return driverKey?.GetValue("*IfType") is int type ? type == WirelessInterfaceType : null;
        }
        catch (Exception exception) when (exception is SecurityException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
