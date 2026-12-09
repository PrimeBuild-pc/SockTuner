using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using Microsoft.Win32;
using SockTuner.Models;

namespace SockTuner.Services;

/// <summary>
/// An outbound Windows Firewall rule that blocks one game executable from reaching a list of game
/// server addresses: the region filter, as a typed setting the transaction engine can snapshot,
/// apply, verify by re-reading and roll back.
/// </summary>
/// <remarks>
/// <para>
/// The rule never blocks a process outright. It names the game's executable and only the server
/// addresses the filter rejected, so login, store, voice and anti-cheat keep working. Each address
/// is a single host or at most a /24, so a rule cannot grow into "block the internet for this game".
/// </para>
/// <para>
/// SockTuner only manages rules it created: every name carries a fixed prefix and every rule the
/// same group, which is also how the full removal finds them.
/// </para>
/// </remarks>
public sealed class FirewallRuleSpecification : ISettingSpecification
{
    public const string SettingId = "firewall.geofilter";
    public const string NamePrefix = "SockTuner GeoFilter ";
    public const string Group = "SockTuner GeoFilter";
    public const int MaximumAddresses = 2000;
    public const int NarrowestIPv4Prefix = 24;
    public const int NarrowestIPv6Prefix = 48;

    public string Id => SettingId;
    public string Title => "Region filter rule";
    public string Category => "Firewall";
    public EvidenceLevel Evidence => EvidenceLevel.Documented;

    // Blocking a server can make matchmaking slower or fail; it cannot affect anything but the game.
    public ChangeRisk Risk => ChangeRisk.Medium;
    public string RestartRequirement => "None";

    public string TradeOff =>
        "Blocking servers outside your filter makes the game look elsewhere. Queues can get longer, and a game with "
        + "few servers near you can fail to find a match. Relays shared by several regions can block more than you expect. "
        + "Turn the filter off when matchmaking stops working.";

    /// <summary>Absent is "no rule", which is what turning the filter off restores.</summary>
    public bool SupportsAbsentValue => true;

    public void Validate(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        var rule = FirewallRuleValue.Parse(value);
        if (!Path.IsPathFullyQualified(rule.Application) || !rule.Application.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
            || rule.Application.IndexOfAny([';', '=', ',']) >= 0)
            throw new ArgumentOutOfRangeException(nameof(value), "A rule needs the game's full .exe path.");
        if (rule.Protocol is not ("UDP" or "TCP" or "ANY"))
            throw new ArgumentOutOfRangeException(nameof(value), "Protocol is UDP, TCP or ANY.");
        if (rule.RemoteAddresses.Count is 0 or > MaximumAddresses)
            throw new ArgumentOutOfRangeException(nameof(value), $"A rule blocks 1 to {MaximumAddresses} addresses.");
        foreach (var address in rule.RemoteAddresses)
        {
            if (!FirewallAddress.TryParse(address, out var ip, out var prefix))
                throw new ArgumentOutOfRangeException(nameof(value), $"'{address}' is not an address or a network.");
            var narrowest = ip.AddressFamily == AddressFamily.InterNetwork ? NarrowestIPv4Prefix : NarrowestIPv6Prefix;
            if (prefix < narrowest)
                throw new ArgumentOutOfRangeException(nameof(value), $"'{address}' is wider than a /{narrowest}.");
            if (GeoIpDatabase.IsPrivate(ip))
                throw new ArgumentOutOfRangeException(nameof(value), $"'{address}' is a local address; the filter never blocks the local network.");
        }

        if (!string.Equals(FirewallRuleValue.Create(rule.Application, rule.Protocol, rule.RemoteAddresses).Canonical, value, StringComparison.Ordinal))
            throw new ArgumentOutOfRangeException(nameof(value), "Value is not in canonical form.");
    }

    public SettingAddress ResolveAddress(string? targetId)
    {
        if (string.IsNullOrWhiteSpace(targetId) || !targetId.StartsWith(NamePrefix, StringComparison.Ordinal))
            throw new ArgumentException($"SockTuner only manages rules named \"{NamePrefix}…\".", nameof(targetId));
        if (targetId.Length > 80 || !targetId.All(character => char.IsAsciiLetterOrDigit(character) || character is ' ' or '-' or '_'))
            throw new ArgumentException("A rule name may hold letters, digits, spaces, hyphens and underscores only.", nameof(targetId));

        // Not a registry value: the path only labels the rule in the plan and the audit.
        return new SettingAddress(SettingId, targetId, $@"Windows Firewall\{targetId}", "RemoteAddresses", RegistryValueKind.String);
    }

    public static string NameFor(string gameId) => NamePrefix + gameId;
}

/// <summary>The three fields of a region filter rule, as one canonical value.</summary>
public sealed record FirewallRuleValue(string Application, string Protocol, IReadOnlyList<string> RemoteAddresses)
{
    /// <summary>Addresses sorted and canonical, so a re-read rule compares equal to the one written.</summary>
    public static FirewallRuleValue Create(string application, string protocol, IEnumerable<string> addresses) =>
        new(application, protocol, [.. addresses.Select(FirewallAddress.Canonical).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)]);

    public string Canonical => $"app={Application};protocol={Protocol};remote={string.Join(",", RemoteAddresses)}";

    public static FirewallRuleValue Parse(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var pair in value.Split(';').Select(part => part.Split('=', 2)).Where(pair => pair.Length == 2))
            fields.TryAdd(pair[0], pair[1]);
        return new(
            fields.GetValueOrDefault("app", string.Empty),
            fields.GetValueOrDefault("protocol", string.Empty),
            fields.GetValueOrDefault("remote", string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries));
    }
}

/// <summary>
/// Windows reports rule addresses as "1.2.3.4/255.255.255.255" or "1.2.3.0/255.255.255.0"; this turns
/// either spelling into "1.2.3.4" or "1.2.3.0/24", the form SockTuner writes and compares.
/// </summary>
public static class FirewallAddress
{
    public static bool TryParse(string text, out IPAddress address, out int prefix)
    {
        address = IPAddress.None;
        prefix = 0;
        var parts = text.Trim().Split('/');
        if (parts.Length > 2 || !IPAddress.TryParse(parts[0], out var parsed)) return false;
        var bits = parsed.AddressFamily == AddressFamily.InterNetwork ? 32 : 128;
        prefix = bits;
        if (parts.Length == 2)
        {
            if (int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var length))
            {
                if (length > bits) return false;
                prefix = length;
            }
            else if (IPAddress.TryParse(parts[1], out var mask) && mask.AddressFamily == AddressFamily.InterNetwork && bits == 32)
            {
                var value = (uint)IPAddress.NetworkToHostOrder(BitConverter.ToInt32(mask.GetAddressBytes()));
                var ones = System.Numerics.BitOperations.PopCount(value);
                if (value != (ones == 0 ? 0 : uint.MaxValue << (32 - ones))) return false; // not a contiguous mask
                prefix = ones;
            }
            else return false;
        }

        address = parsed;
        return true;
    }

    public static string Canonical(string text)
    {
        if (!TryParse(text, out var address, out var prefix)) return text.Trim();
        var bits = address.AddressFamily == AddressFamily.InterNetwork ? 32 : 128;
        return prefix == bits ? address.ToString() : $"{Network(address, prefix)}/{prefix}";
    }

    private static IPAddress Network(IPAddress address, int prefix)
    {
        var bytes = address.GetAddressBytes();
        for (var index = 0; index < bytes.Length; index++)
        {
            var keep = Math.Clamp(prefix - index * 8, 0, 8);
            bytes[index] &= (byte)(0xFF << (8 - keep));
        }

        return new IPAddress(bytes);
    }
}

/// <summary>
/// Reads and writes region filter rules through the Windows Firewall COM API (<c>HNetCfg.FwPolicy2</c>),
/// which reports the same values in every display language, unlike <c>netsh</c>.
/// </summary>
public sealed class FirewallRuleStore : ISettingStore
{
    private const int Outbound = 2;
    private const int Block = 0;
    private const int AllProfiles = 0x7FFFFFFF;
    private readonly FirewallRuleSpecification _specification = new();

    public Task<StoredSettingValue> ReadAsync(SettingAddress address, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        EnsureOwned(address);
        var rule = Rules().FirstOrDefault(item => (string)item.Name == address.TargetId);
        if (rule is null) return Task.FromResult(StoredSettingValue.Missing);

        string protocol = (int)rule.Protocol switch { 17 => "UDP", 6 => "TCP", _ => "ANY" };
        var value = FirewallRuleValue.Create((string)rule.ApplicationName, protocol, ((string?)rule.RemoteAddresses ?? string.Empty)
            .Split(',', StringSplitOptions.RemoveEmptyEntries));
        return Task.FromResult(new StoredSettingValue(true, value.Canonical));
    }

    public Task WriteAsync(SettingAddress address, StoredSettingValue value, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        EnsureOwned(address);
        if (_specification.ResolveAddress(address.TargetId) != address)
            throw new InvalidOperationException("The firewall rule address does not match the resolved rule name.");
        if (value.Exists) _specification.Validate(value.Value);

        var policy = Policy();
        // Every rule of this name goes first, so a re-apply never leaves a duplicate behind.
        while (Rules().Any(item => (string)item.Name == address.TargetId)) policy.Rules.Remove(address.TargetId);
        if (!value.Exists) return Task.CompletedTask;

        var parsed = FirewallRuleValue.Parse(value.Value);
        var rule = Activator.CreateInstance(Type.GetTypeFromProgID("HNetCfg.FWRule", throwOnError: true)!)!;
        dynamic created = rule;
        created.Name = address.TargetId;
        created.Description = "Created by SockTuner's region filter. Turn the filter off in SockTuner to remove it.";
        created.Grouping = FirewallRuleSpecification.Group;
        created.ApplicationName = parsed.Application;
        created.Protocol = parsed.Protocol switch { "UDP" => 17, "TCP" => 6, _ => 256 };
        created.RemoteAddresses = string.Join(",", parsed.RemoteAddresses);
        created.Direction = Outbound;
        created.Action = Block;
        created.Profiles = AllProfiles;
        created.Enabled = true;
        policy.Rules.Add(created);
        return Task.CompletedTask;
    }

    /// <summary>Names of every rule SockTuner's region filter created; readable without administrator rights.</summary>
    public static IReadOnlyList<string> ExistingRuleNames()
    {
        try
        {
            return [.. Rules().Where(rule => (string?)rule.Grouping == FirewallRuleSpecification.Group).Select(rule => (string)rule.Name).Distinct()];
        }
        catch (Exception exception) when (exception is System.Runtime.InteropServices.COMException or UnauthorizedAccessException
            or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException)
        {
            return [];
        }
    }

    /// <summary>Removes every rule in SockTuner's group: the full removal's last step. Needs administrator rights.</summary>
    public static int RemoveAll()
    {
        var names = ExistingRuleNames();
        var policy = Policy();
        foreach (var name in names)
            while (Rules().Any(item => (string)item.Name == name)) policy.Rules.Remove(name);
        return names.Count;
    }

    private static dynamic Policy() =>
        Activator.CreateInstance(Type.GetTypeFromProgID("HNetCfg.FwPolicy2", throwOnError: true)!)!;

    private static IEnumerable<dynamic> Rules()
    {
        foreach (var rule in (System.Collections.IEnumerable)Policy().Rules) yield return rule;
    }

    private static void EnsureOwned(SettingAddress address)
    {
        if (!string.Equals(address.SettingId, FirewallRuleSpecification.SettingId, StringComparison.Ordinal))
            throw new InvalidOperationException($"{address.SettingId} is not a region filter rule.");
    }
}
