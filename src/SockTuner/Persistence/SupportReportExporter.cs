using System.Text.Json;
using System.Text.Json.Serialization;
using SockTuner.Models;
using SockTuner.Services;

namespace SockTuner.Persistence;

internal static class SupportReportExporter
{
    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter() }
    };

    internal static string Serialize(NetworkSnapshot snapshot, GamingDiagnosticReport? report, IEnumerable<string> logLines) =>
        JsonSerializer.Serialize(new
        {
            SchemaVersion = 1,
            AppVersion = AppUpdateService.CurrentVersion,
            OsVersion = Version.TryParse(snapshot.System.Version, out var version) ? version.ToString() : null,
            snapshot.System.LogicalProcessors,
            snapshot.System.IsAdministrator,
            Adapters = snapshot.Adapters.Select(adapter => new
            {
                adapter.Kind,
                adapter.Status,
                adapter.SpeedBitsPerSecond,
                adapter.Ipv4Mtu,
                adapter.Ipv6Mtu,
                adapter.SupportsIPv4,
                adapter.SupportsIPv6,
                DriverVersion = Version.TryParse(adapter.Driver?.Version, out var driver) ? driver.ToString() : null,
                DnsServerCount = adapter.DnsServers.Count,
                InventoryIncomplete = adapter.InventoryError is not null || adapter.NdisInventoryError is not null
            }),
            RouteCount = snapshot.Routes.Count,
            Diagnostic = report is null ? null : new
            {
                DurationSeconds = report.Duration.TotalSeconds,
                report.LoadCondition,
                Gateway = Probe(report.Gateway),
                Reference = Probe(report.Reference),
                Endpoint = Probe(report.GameTarget),
                Dns = new { report.Dns.Duration.TotalMilliseconds, AddressCount = report.Dns.Addresses.Count, report.Dns.FailureKind },
                Connection = report.Connection is { } connection ? new
                {
                    DurationMs = connection.Duration?.TotalMilliseconds,
                    connection.FailureKind
                } : null,
                LinkSpeed = report.Interface?.LinkSpeed,
                FindingCount = report.Findings.Count
            },
            RecentLogEvents = CountEvents(logLines)
        }, Options);

    private static object Probe(ProbeStatistics probe) => new
    {
        probe.Sent,
        probe.Received,
        probe.LossPercent,
        probe.MedianMs,
        probe.P95Ms,
        probe.JitterMs
    };

    private static SortedDictionary<string, int> CountEvents(IEnumerable<string> lines)
    {
        var counts = new SortedDictionary<string, int>(StringComparer.Ordinal);
        foreach (var line in lines)
        {
            try
            {
                using var document = JsonDocument.Parse(line);
                if (document.RootElement.ValueKind != JsonValueKind.Object
                    || !document.RootElement.TryGetProperty("eventName", out var value)
                    || value.ValueKind != JsonValueKind.String) continue;

                var name = value.GetString();
                if (name is "app.started" or "inventory.completed" or "inventory.failed"
                    or "diagnostic.started" or "diagnostic.completed" or "diagnostic.canceled" or "diagnostic.failed"
                    or "fullcheck.completed" or "fullcheck.step_failed" or "verify.completed")
                    counts[name] = counts.GetValueOrDefault(name) + 1;
            }
            catch (JsonException)
            {
                // A rotation or an interrupted append can leave a partial line.
            }
        }

        return counts;
    }
}
