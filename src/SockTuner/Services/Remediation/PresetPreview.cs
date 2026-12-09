using SockTuner.Models;
using SockTuner.Services.Diagnosis;

namespace SockTuner.Services.Remediation;

/// <summary>
/// The compact preview a preset card shows before applying: what changes, how risky it is, and
/// whether the connection drops or Windows must restart. Read from the same dry-run plan the full
/// tuning plan shows; it decides nothing.
/// </summary>
public sealed record PresetPreview(
    IReadOnlyList<string> Lines,
    int HighRisk,
    bool NeedsConfirmation,
    bool DropsLink,
    bool NeedsReboot)
{
    public const string SystemReboot = "System reboot";

    public static PresetPreview From(ChangePlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        return new(
            [.. plan.Changes.Select(change => $"{change.Definition.Title}: {change.BeforeDisplay} → {change.AfterDisplay}")],
            plan.Changes.Count(change => change.Definition.Risk == ChangeRisk.High),
            plan.Changes.Any(change => change.RequiresExplicitConfirmation) || RemoteSessionGuard.WarningFor(plan.Changes) is not null,
            plan.Changes.Any(change => RemoteSessionGuard.Disrupts(change.Definition)),
            plan.Changes.Any(change => change.Definition.RestartRequirement == SystemReboot));
    }
}
