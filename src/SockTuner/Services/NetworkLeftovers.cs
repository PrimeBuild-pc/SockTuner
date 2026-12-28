using System.Globalization;
using System.IO;
using Microsoft.Win32;
using SockTuner.Models;
using SockTuner.Persistence;

namespace SockTuner.Services;

/// <summary>
/// A network value other tuning scripts are known to leave behind. The only change SockTuner offers
/// for it is removing the value, which is what "Windows default" means for every entry here; the
/// previous value is kept in the audit, so Undo puts it back.
/// </summary>
/// <remarks>
/// Kept apart from <see cref="SettingCatalog"/> on purpose: the catalog lists what SockTuner is
/// willing to <em>set</em>, and several of these are inert or harmful to set
/// (<see cref="InertSettingCatalog"/>).
/// </remarks>
public sealed record NetworkLeftoverSpecification(
    string Id,
    string ValueName,
    string RegistryPath,
    string Note,
    string Source,
    // A value equal to this behaves exactly like an absent one, so it is not reported.
    uint? SameAsAbsent = null,
    bool PerInterface = false,
    bool IsPolicy = false,
    // The catalog entry that writes the same value, so SockTuner's own change is recognised.
    string? CatalogId = null) : ISettingSpecification
{
    public const string Prefix = "leftover.";

    private const string Services = @"SYSTEM\CurrentControlSet\Services\";
    private const string Tcpip = Services + @"Tcpip\Parameters";
    private const string Ndis = Services + @"NDIS\Parameters";
    private const string Afd = Services + @"AFD\Parameters";
    private const string DnsPolicy = @"SOFTWARE\Policies\Microsoft\Windows NT\DNSClient";
    private const string Server2003Tcpip =
        "https://learn.microsoft.com/en-us/previous-versions/windows/it-pro/windows-server-2003/cc739819(v=ws.10)";
    private const string Server2003Afd =
        "https://learn.microsoft.com/en-us/previous-versions/windows/it-pro/windows-server-2003/cc781532(v=ws.10)";
    private const string TcpRetransmissions =
        "https://learn.microsoft.com/en-us/previous-versions/windows/it-pro/windows-server-2003/cc780586(v=ws.10)";
    private const string Dnscache = Services + @"Dnscache\Parameters";
    private const string DnsPolicies =
        "https://learn.microsoft.com/en-us/windows/client-management/mdm/policy-csp-admx-dnsclient";
    private const string RssGlobals =
        "https://learn.microsoft.com/en-us/windows-hardware/drivers/network/";

    public static IReadOnlyList<NetworkLeftoverSpecification> All { get; } =
    [
        new(Prefix + "ipv6.disabled-components", "DisabledComponents", Services + @"Tcpip6\Parameters",
            "Windows default is 0. Microsoft advises against disabling IPv6; 32 (prefer IPv4) is its own alternative and may be deliberate.",
            "https://learn.microsoft.com/en-us/troubleshoot/windows-server/networking/configure-ipv6-in-windows",
            SameAsAbsent: 0),
        new(Prefix + "ndis.max-rss-cpus", "MaxNumRssCpus", Ndis,
            "Limits receive-side scaling processors for every adapter. When absent NDIS uses 4.",
            RssGlobals + "setting-the-number-of-rss-processors", SameAsAbsent: 4),
        new(Prefix + "ndis.rss-base-cpu", "RssBaseCpu", Ndis,
            "Moves the first receive-side scaling processor for every adapter. When absent NDIS uses 0.",
            RssGlobals + "reserving-processors-for-applications", SameAsAbsent: 0),
        new(Prefix + "tcp.ack-frequency", "TcpAckFrequency", Tcpip + @"\Interfaces",
            "Changes how often TCP acknowledges on this adapter. Windows default is 2.",
            "https://support.microsoft.com/kb/328890", SameAsAbsent: 2, PerInterface: true,
            CatalogId: "tcp.interface.ack-frequency"),
        new(Prefix + "tcp.delayed-ack-ticks", "TcpDelAckTicks", Tcpip + @"\Interfaces",
            "Changes the delayed acknowledgement timer on this adapter. Windows default is 2.",
            "https://technet.microsoft.com/en-us/library/cc938206.aspx", SameAsAbsent: 2, PerInterface: true,
            CatalogId: "tcp.interface.delayed-ack-ticks"),
        new(Prefix + "tcp.timed-wait-delay", "TcpTimedWaitDelay", Tcpip,
            "Changes how long closed connections are held. Documented default is 120 seconds.",
            Server2003Tcpip, SameAsAbsent: 120, CatalogId: "tcp.global.timed-wait-delay"),
        new(Prefix + "tcp.max-user-port", "MaxUserPort", Tcpip,
            "Legacy port limit, superseded by the dynamic port range.", Server2003Tcpip),
        new(Prefix + "tcp.default-ttl", "DefaultTTL", Tcpip,
            "Changes the TTL of outgoing packets. Documented default is 128.",
            Server2003Tcpip, SameAsAbsent: 128),
        new(Prefix + "tcp.rfc1323-options", "Tcp1323Opts", Tcpip,
            "Legacy window scaling and timestamp switch from Windows Server 2003 and earlier.", Server2003Tcpip),
        new(Prefix + "tcp.disable-task-offload", "DisableTaskOffload", Tcpip,
            "1 turns off every TCP/IP task offload, which moves that work to the processor. Windows default is 0.",
            "https://learn.microsoft.com/en-us/windows-hardware/drivers/network/using-registry-values-to-enable-and-disable-task-offloading",
            SameAsAbsent: 0),
        new(Prefix + "tcp.max-data-retransmissions", "TcpMaxDataRetransmissions", Tcpip,
            "Changes how many times TCP resends an unacknowledged segment before dropping the connection. Documented default is 5.",
            TcpRetransmissions, SameAsAbsent: 5),
        new(Prefix + "afd.default-receive-window", "DefaultReceiveWindow", Afd,
            "Legacy Winsock receive buffer override, documented only for Windows Server 2003.", Server2003Afd),
        new(Prefix + "afd.default-send-window", "DefaultSendWindow", Afd,
            "Legacy Winsock send buffer override, documented only for Windows Server 2003.", Server2003Afd),
        new(Prefix + "afd.fast-send-datagram-threshold", "FastSendDatagramThreshold", Afd,
            "Legacy Winsock datagram threshold, documented only for Windows Server 2003.", Server2003Afd),
        new(Prefix + "dns.max-negative-ttl", "MaxNegativeCacheTtl", Dnscache,
            "Changes how long failed name lookups are remembered.",
            "https://learn.microsoft.com/en-us/previous-versions/windows/it-pro/windows-server-2003/cc739819(v=ws.10)",
            CatalogId: "dns.cache.max-negative-ttl"),
        new(Prefix + "dns.negative-cache-time", "NegativeCacheTime", Dnscache,
            "Legacy time failed name lookups are remembered. Documented default is 300 seconds.",
            Server2003Afd, SameAsAbsent: 300),
        new(Prefix + "dns.negative-soa-cache-time", "NegativeSOACacheTime", Dnscache,
            "Legacy cache time for negative SOA records. Documented default is 120 seconds.",
            Server2003Afd, SameAsAbsent: 120),
        new(Prefix + "dns.net-failure-cache-time", "NetFailureCacheTime", Dnscache,
            "Legacy pause in name queries after every DNS server timed out. Documented default is 30 seconds.",
            Server2003Afd, SameAsAbsent: 30),
        new(Prefix + "dns.multicast", "EnableMulticast", DnsPolicy,
            "Group policy for multicast name resolution (LLMNR). Turning LLMNR off is a common security measure: keep it if someone set it on purpose.",
            DnsPolicies, IsPolicy: true),
        new(Prefix + "dns.smart-name-resolution", "DisableSmartNameResolution", DnsPolicy,
            "Group policy for smart multi-homed name resolution. Keep it if someone set it on purpose, for example to stop DNS leaking past a VPN.",
            DnsPolicies, IsPolicy: true)
    ];

    public static NetworkLeftoverSpecification Get(string id) =>
        All.FirstOrDefault(item => string.Equals(item.Id, id, StringComparison.Ordinal))
        ?? throw new KeyNotFoundException($"Unknown setting {id}.");

    public string Title => ValueName;
    public string Category => "Left by other tools";
    public EvidenceLevel Evidence => EvidenceLevel.Documented;

    // High asks for the typed confirmation, which a policy value deserves.
    public ChangeRisk Risk => IsPolicy ? ChangeRisk.High : ChangeRisk.Medium;
    public string RestartRequirement => "System reboot";
    public string TradeOff => Note;
    public bool SupportsAbsentValue => true;

    // Any DWORD, because Undo has to write back whatever was there. Which values may be written
    // at all is decided by the elevated worker: removal, or an audited Undo.
    public void Validate(string value)
    {
        if (!SettingDefinition.TryParseCanonical(value, out _))
        {
            throw new ArgumentOutOfRangeException(nameof(value), $"Value {value} is not valid for {Id}.");
        }
    }

    public SettingAddress ResolveAddress(string? targetId)
    {
        if (!PerInterface)
        {
            return targetId is null
                ? new SettingAddress(Id, null, RegistryPath, ValueName, RegistryValueKind.DWord)
                : throw new ArgumentException("A system setting cannot have an adapter target.", nameof(targetId));
        }

        if (!Guid.TryParse(targetId, out var guid))
        {
            throw new ArgumentException("A valid adapter GUID is required.", nameof(targetId));
        }

        var target = guid.ToString("B").ToUpperInvariant();
        return new SettingAddress(Id, target, $@"{RegistryPath}\{target}", ValueName, RegistryValueKind.DWord);
    }
}

public sealed class NetworkLeftoverStore : ISettingStore
{
    private readonly RegistryKey _root;

    internal NetworkLeftoverStore(RegistryKey? root = null) => _root = root ?? Registry.LocalMachine;

    public Task<StoredSettingValue> ReadAsync(SettingAddress address, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        EnsureKnown(address);
        using var key = _root.OpenSubKey(address.RegistryPath, writable: false);
        var raw = key?.GetValue(address.ValueName, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
        if (raw is null)
        {
            return Task.FromResult(StoredSettingValue.Missing);
        }

        return raw is int signed && key!.GetValueKind(address.ValueName) == RegistryValueKind.DWord
            ? Task.FromResult(new StoredSettingValue(true, unchecked((uint)signed).ToString(CultureInfo.InvariantCulture)))
            : throw new InvalidDataException($"Unexpected registry type for {address.SettingId}.");
    }

    public Task WriteAsync(SettingAddress address, StoredSettingValue value, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        EnsureKnown(address);
        using var key = _root.OpenSubKey(address.RegistryPath, writable: true);
        if (!value.Exists)
        {
            key?.DeleteValue(address.ValueName, throwOnMissingValue: false);
            return Task.CompletedTask;
        }

        if (!SettingDefinition.TryParseCanonical(value.Value, out var number))
        {
            throw new InvalidDataException($"{address.SettingId} requires a canonical DWORD value.");
        }

        if (key is null)
        {
            throw new InvalidOperationException($@"Registry key does not exist: HKLM\{address.RegistryPath}");
        }

        key.SetValue(address.ValueName, unchecked((int)number), RegistryValueKind.DWord);
        return Task.CompletedTask;
    }

    private static void EnsureKnown(SettingAddress address)
    {
        if (address != NetworkLeftoverSpecification.Get(address.SettingId).ResolveAddress(address.TargetId))
        {
            throw new InvalidOperationException($"Address does not match {address.SettingId}.");
        }
    }
}

public enum LeftoverKind
{
    NonDefault,
    Policy,
    ReportOnly
}

/// <summary>One thing found. <see cref="SettingId"/> is null when SockTuner only reports it.</summary>
public sealed record NetworkLeftover(
    LeftoverKind Kind,
    string? SettingId,
    string? TargetId,
    string Setting,
    string Value,
    string Note)
{
    public bool CanRestore => SettingId is not null;

    public string KindDisplay => Loc.T(Kind switch
    {
        LeftoverKind.Policy => "Policy",
        LeftoverKind.ReportOnly => "Report only",
        _ => "Not default"
    });
}

/// <summary>Read-only look for non-default network values that SockTuner did not write itself.</summary>
public static class NetworkLeftoverScanner
{
    private static readonly string[] CheckedServices =
        ["Dhcp", "Dnscache", "NlaSvc", "nsi", "Ndu", "NetSetupSvc", "lltdio", "rspndr"];

    public static IReadOnlyList<NetworkLeftover> Scan(
        RegistryKey root,
        IReadOnlyList<(Guid Id, string Name)> adapters,
        IReadOnlyList<TransactionAuditEntry> audit,
        bool domainJoined)
    {
        var owned = OwnedValues(audit);
        var found = new List<NetworkLeftover>();
        foreach (var specification in NetworkLeftoverSpecification.All)
        {
            var targets = specification.PerInterface
                ? adapters.Select(adapter => (Id: (string?)adapter.Id.ToString("B"), Name: (string?)adapter.Name))
                : [(null, null)];
            foreach (var (targetId, name) in targets)
            {
                var address = specification.ResolveAddress(targetId);
                using var key = root.OpenSubKey(address.RegistryPath, writable: false);
                var raw = key?.GetValue(address.ValueName, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
                if (raw is null) continue;

                var label = name is null ? address.ValueName : $"{address.ValueName} ({name})";
                if (raw is not int signed || key!.GetValueKind(address.ValueName) != RegistryValueKind.DWord)
                {
                    found.Add(new(LeftoverKind.ReportOnly, null, address.TargetId, label,
                        Convert.ToString(raw, CultureInfo.InvariantCulture) ?? string.Empty,
                        $"Unexpected registry type, so SockTuner leaves it alone. {specification.Note}"));
                    continue;
                }

                var number = unchecked((uint)signed);
                if (number == specification.SameAsAbsent) continue;

                var value = number.ToString(CultureInfo.InvariantCulture);
                if (IsOwn(owned, specification.Id, address.TargetId, value)
                    || (specification.CatalogId is { } catalogId && IsOwn(owned, catalogId, address.TargetId, value)))
                {
                    continue;
                }

                // On a domain the policy comes back at the next refresh, and it is not ours to remove.
                var managed = specification.IsPolicy && domainJoined;
                found.Add(new(
                    specification.IsPolicy ? LeftoverKind.Policy : LeftoverKind.NonDefault,
                    managed ? null : specification.Id,
                    address.TargetId,
                    label,
                    value,
                    managed
                        ? $"This computer is in a domain: ask its administrator. {specification.Note}"
                        : specification.Note));
            }
        }

        foreach (var service in CheckedServices)
        {
            using var key = root.OpenSubKey($@"SYSTEM\CurrentControlSet\Services\{service}", writable: false);
            if (key?.GetValue("Start") is 4)
            {
                found.Add(new(LeftoverKind.ReportOnly, null, null, service, "Disabled",
                    "This Windows network service or driver is disabled. Its default start type differs between Windows builds, so SockTuner does not change it."));
            }
        }

        // Looked up in the task cache: the files under System32\Tasks are not readable without elevation.
        const string realtekTask = "Disable Realtek CLKREQ at Boot";
        using (var task = root.OpenSubKey(
            $@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Schedule\TaskCache\Tree\{realtekTask}", writable: false))
        {
            if (task is not null)
            {
                found.Add(new(LeftoverKind.ReportOnly, null, null, realtekTask, "Scheduled task",
                    "A tuning tool left this startup task for a Realtek adapter. SockTuner does not delete tasks: review it in Task Scheduler."));
            }
        }

        return found;
    }

    private static bool IsOwn(
        Dictionary<(string, string), Stack<StoredSettingValue>> owned, string settingId, string? targetId, string value) =>
        owned.TryGetValue((settingId, Target(targetId)), out var values)
        && values.TryPeek(out var latest) && latest.Exists && latest.Value == value;

    private static string Target(string? targetId) =>
        Guid.TryParse(targetId, out var guid) ? guid.ToString("N") : string.Empty;

    // What SockTuner itself set and has not undone. An Undo hands the previous value back to whoever
    // wrote it, so it stops counting as ours.
    private static Dictionary<(string, string), Stack<StoredSettingValue>> OwnedValues(
        IReadOnlyList<TransactionAuditEntry> audit)
    {
        var owned = new Dictionary<(string, string), Stack<StoredSettingValue>>();
        foreach (var entry in audit.OrderBy(item => item.RecordedAt))
        {
            foreach (var change in entry.Changes)
            {
                var key = (change.SettingId, Target(change.TargetId));
                if (!owned.TryGetValue(key, out var values)) owned[key] = values = new();
                if (TransactionAuditStore.CanUndo(entry))
                {
                    values.Push(new StoredSettingValue(change.After.Exists, change.After.Value));
                }
                else if (entry.Outcome == TransactionAuditOutcome.RollbackSucceeded)
                {
                    values.TryPop(out _);
                }
            }
        }

        return owned;
    }
}
