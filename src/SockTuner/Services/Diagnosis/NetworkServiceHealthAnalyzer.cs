using System.Globalization;
using SockTuner.Models;

namespace SockTuner.Services.Diagnosis;

public sealed record NetworkServiceRow(string Service, string StartType, string DefaultStart, string State);

/// <summary>
/// Diagnosis layer: grades disabled or locked network services and failed network devices. A start
/// type that merely differs from the default is not reported; only a disabled service is.
/// </summary>
public static class NetworkServiceHealthAnalyzer
{
    private const string Section = "Host diagnostics";
    private const int NeedsClassConfiguration = 56;
    private const int DisabledByUser = 22;

    /// <param name="localizeText">True for the screen; reports stay in English.</param>
    public static IReadOnlyList<HealthFinding> Analyze(NetworkServiceHealth health, int build, bool localizeText = false)
    {
        ArgumentNullException.ThrowIfNull(health);
        string Text(string english, params object[] values) => string.Format(
            CultureInfo.CurrentCulture, localizeText ? Loc.T(english) : english, values);
        var findings = new List<HealthFinding>();
        var services = NetworkServiceCatalog.All
            .Join(health.Services, definition => definition.Name, state => state.Name,
                (definition, state) => (Definition: definition, State: state))
            .ToArray();

        void Add(IEnumerable<(NetworkServiceDefinition Definition, NetworkServiceState State)> matches,
            string title, string? evidence, string action, ChangeRisk severity,
            Func<(NetworkServiceDefinition Definition, NetworkServiceState State), string> describe,
            DiagnosticConfidence confidence = DiagnosticConfidence.High)
        {
            var items = matches.ToArray();
            if (items.Length == 0) return;
            var names = string.Join("; ", items.Select(describe));
            findings.Add(new(Text(title, items.Length), evidence is null ? names : Text(evidence, names),
                Text(action), Section, confidence, severity));
        }

        string WithDefault((NetworkServiceDefinition Definition, NetworkServiceState State) item) =>
            $"{item.Definition.Name} ({Text(NetworkServiceDefinition.StartName(item.Definition.DefaultStart(build)))})";

        var locked = services.Where(item => item.State.IsLocked).ToArray();
        Add(locked,
            "Windows is locked out of {0} network service key(s)",
            null,
            "Create a restore point, remove only the Deny entries, then restart. Host diagnostics lists the steps.",
            locked.Any(item => item.Definition.Role == NetworkServiceRole.Essential) ? ChangeRisk.High : ChangeRisk.Medium,
            item => $"{item.State.Name}: {string.Join(", ", item.State.Denied.Select(deny => deny.Account).Distinct())}");
        Add(services.Where(item => item.State.IsDisabled && item.Definition.Role == NetworkServiceRole.Essential),
            "{0} network service(s) Windows relies on are disabled",
            "Disabled now (Windows default in brackets): {0}.",
            "Restore the default start type, then restart. Host diagnostics lists the steps.",
            ChangeRisk.High, WithDefault);
        Add(services.Where(item => item.State.Configuration == ServiceKeyRead.Missing
                && item.Definition.Role == NetworkServiceRole.Essential),
            "{0} core network service(s) are missing",
            null,
            "Repair Windows with an in-place upgrade before changing any network setting.",
            ChangeRisk.High, item => item.Definition.Name);
        Add(services.Where(item => item.State.IsDisabled && item.Definition.Role != NetworkServiceRole.Essential
                && health.IsFaultWhenDisabled(item.Definition.Role)),
            "{0} supporting network service(s) are disabled",
            "Disabled now (Windows default in brackets): {0}.",
            "Restore the default start type, then restart. Host diagnostics lists the steps.",
            ChangeRisk.Medium, WithDefault);
        Add(services.Where(item => item.State.IsUnreadable),
            "{0} network service key(s) could not be read",
            null,
            "Any user can normally read these keys, so their permissions may have been changed. Compare them with another PC.",
            ChangeRisk.Medium, item => item.Definition.Name, DiagnosticConfidence.Low);
        Add(services.Where(item => item.State.IsDisabled && item.Definition.Role == NetworkServiceRole.Optional),
            "{0} optional network service(s) are disabled",
            "Disabled now (Windows default in brackets): {0}.",
            "Fine if you chose this. They provide network discovery, packet capture and data usage figures.",
            ChangeRisk.Low, WithDefault);

        var servicesNeedRepair = locked.Length > 0 || services.Any(item =>
            item.Definition.Role == NetworkServiceRole.Essential && item.State.IsDisabled);
        foreach (var device in health.Devices.Where(item => item.ProblemCode != 0))
        {
            var isVirtual = device.InstanceId.StartsWith(@"ROOT\", StringComparison.OrdinalIgnoreCase)
                || device.InstanceId.StartsWith(@"SWD\", StringComparison.OrdinalIgnoreCase);
            // A disabled virtual adapter is how VPN clients and the kernel debug adapter rest.
            if (device.ProblemCode == DisabledByUser && isVirtual) continue;

            var (title, action, severity, confidence) = device.ProblemCode switch
            {
                // Microsoft calls the code frequently transient, so the state is certain but its
                // cause is not.
                NeedsClassConfiguration => ("{0}: Windows has not finished setting up this adapter (code 56)",
                    servicesNeedRepair
                        ? "Fix the locked or disabled network services first, then restart. A network reset can fail until then."
                        : "This can be temporary: restart first. If it stays, use Network reset in Windows Settings.",
                    ChangeRisk.High, DiagnosticConfidence.Medium),
                DisabledByUser => ("{0}: this adapter is turned off in Device Manager",
                    "Fine if you turned it off. Otherwise enable it in Device Manager.",
                    ChangeRisk.Low, DiagnosticConfidence.High),
                _ => ("{0}: Windows reports a problem with this adapter",
                    "Restart, then read the device status in Device Manager. If it stays, reinstall the vendor driver.",
                    isVirtual ? ChangeRisk.Medium : ChangeRisk.High, DiagnosticConfidence.High)
            };
            findings.Add(new(Text(title, device.Name), Text("Device Manager problem code {0}.", device.ProblemCode),
                Text(action), Section, confidence, severity));
        }

        return findings;
    }

    /// <summary>Every service with its state, for the table in Host diagnostics.</summary>
    public static IReadOnlyList<NetworkServiceRow> Rows(NetworkServiceHealth health, int build)
    {
        ArgumentNullException.ThrowIfNull(health);
        return NetworkServiceCatalog.All.Join(health.Services, definition => definition.Name, state => state.Name,
            (definition, state) => new NetworkServiceRow(
                definition.Name,
                state.StartType is { } start ? Loc.T(NetworkServiceDefinition.StartName(start)) : "—",
                Loc.T(NetworkServiceDefinition.StartName(definition.DefaultStart(build))),
                Loc.T(state switch
                {
                    { IsLocked: true } => "Locked",
                    { IsUnreadable: true } => "Could not be read",
                    { Configuration: ServiceKeyRead.Missing } => "Not installed",
                    { IsDisabled: true } => health.IsFaultWhenDisabled(definition.Role) ? "Needs repair" : "Not required",
                    _ => "OK"
                }))).ToArray();
    }
}
