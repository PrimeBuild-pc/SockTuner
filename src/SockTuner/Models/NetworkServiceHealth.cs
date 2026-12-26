namespace SockTuner.Models;

/// <summary>How much a disabled service matters, which decides the severity of a finding.</summary>
public enum NetworkServiceRole
{
    /// <summary>Connectivity, adapter setup or the firewall stops working without it.</summary>
    Essential,

    /// <summary>Windows works without it, with visible gaps such as a wrong network status.</summary>
    Supporting,

    /// <summary>Needed only on a PC that has Wi-Fi hardware.</summary>
    Wireless,

    /// <summary>Discovery, capture or accounting; turning it off can be a deliberate choice.</summary>
    Optional
}

/// <param name="Start">The registry start type Windows ships: 1 system, 2 automatic, 3 manual.</param>
public sealed record NetworkServiceDefinition(string Name, NetworkServiceRole Role, int Start)
{
    public const int Disabled = 4;

    // Microsoft documents Automatic; the component manifest in build 26100 declares demand start.
    public int DefaultStart(int build) => Name == "NlaSvc" && build >= 26100 ? 3 : Start;

    public static string StartName(int start) => start switch
    {
        0 or 1 => "At system start",
        2 => "Automatic",
        3 => "Manual",
        Disabled => "Disabled",
        _ => "Unknown"
    };
}

/// <summary>
/// The services and drivers the check covers. Start types come from the component manifests of
/// Windows build 26100 and Microsoft's service guidance; see docs/HOST-DIAGNOSTICS.md.
/// </summary>
public static class NetworkServiceCatalog
{
    public const string KeyPath = @"SYSTEM\CurrentControlSet\Services\";

    public static IReadOnlyList<NetworkServiceDefinition> All { get; } =
    [
        new("NetSetupSvc", NetworkServiceRole.Essential, 3),
        new("Dhcp", NetworkServiceRole.Essential, 2),
        new("Dnscache", NetworkServiceRole.Essential, 2),
        new("nsi", NetworkServiceRole.Essential, 2),
        new("BFE", NetworkServiceRole.Essential, 2),
        new("mpssvc", NetworkServiceRole.Essential, 2),
        new("Netman", NetworkServiceRole.Supporting, 3),
        new("netprofm", NetworkServiceRole.Supporting, 3),
        new("NlaSvc", NetworkServiceRole.Supporting, 2),
        new("Wcmsvc", NetworkServiceRole.Supporting, 2),
        // The manifest declares demand start; Windows makes it automatic once Wi-Fi hardware is
        // installed, and this check only looks at it on such a PC.
        new("WlanSvc", NetworkServiceRole.Wireless, 2),
        new("Ndu", NetworkServiceRole.Optional, 2),
        new("NdisCap", NetworkServiceRole.Optional, 1),
        new("lltdio", NetworkServiceRole.Optional, 2),
        new("rspndr", NetworkServiceRole.Optional, 2),
        new("MsLldp", NetworkServiceRole.Optional, 2)
    ];
}

public enum ServiceKeyRead
{
    Read,
    Missing,
    AccessDenied
}

/// <summary>An account Windows runs as, or belongs to, that an access list forbids from using a key.</summary>
public sealed record ServiceKeyDeny(string Account, bool Inherited);

public sealed record NetworkServiceState(
    string Name,
    ServiceKeyRead Configuration,
    int? StartType,
    ServiceKeyRead Permissions,
    IReadOnlyList<ServiceKeyDeny> Denied)
{
    public bool IsLocked => Denied.Count > 0;
    public bool IsDisabled => StartType == NetworkServiceDefinition.Disabled;
    public bool IsUnreadable => Configuration == ServiceKeyRead.AccessDenied || Permissions == ServiceKeyRead.AccessDenied;
}

/// <param name="ProblemCode">The Device Manager problem code; 0 means the device works.</param>
/// <param name="IsWireless">Null when the driver key does not say.</param>
public sealed record NetworkDevice(string Name, string InstanceId, int ProblemCode, bool? IsWireless);

public sealed record NetworkServiceHealth(
    IReadOnlyList<NetworkServiceState> Services,
    IReadOnlyList<NetworkDevice> Devices,
    string? DeviceError)
{
    public bool HasWirelessHardware => Devices.Any(device => device.IsWireless == true);

    /// <summary>A disabled service that is a fault here: not optional, and Wi-Fi only with Wi-Fi hardware.</summary>
    public bool IsFaultWhenDisabled(NetworkServiceRole role) => role switch
    {
        NetworkServiceRole.Optional => false,
        NetworkServiceRole.Wireless => HasWirelessHardware,
        _ => true
    };
}
