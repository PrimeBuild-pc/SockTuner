using System.Globalization;
using SockTuner.Models;

namespace SockTuner.Services.Remediation;

/// <summary>
/// Remediation layer: manual steps for locked or disabled network services. SockTuner does not
/// write these itself: an access list is security-sensitive, which ARCHITECTURE.md section 5 makes
/// never writable, and undoing the repair would mean locking Windows out again.
/// </summary>
public static class NetworkServiceGuidance
{
    /// <returns>Null when nothing needs repair.</returns>
    /// <param name="localizeText">True for the screen; the exported checklist stays in English.</param>
    public static HostGuidanceItem? Build(NetworkServiceHealth health, int build, bool localizeText = false)
    {
        ArgumentNullException.ThrowIfNull(health);
        string Text(string english, params object[] values) => string.Format(
            CultureInfo.CurrentCulture, localizeText ? Loc.T(english) : english, values);
        var locked = health.Services.Where(item => item.IsLocked).ToArray();
        var disabled = NetworkServiceCatalog.All
            .Where(definition => health.IsFaultWhenDisabled(definition.Role)
                && health.Services.Any(state => state.Name == definition.Name && state.IsDisabled))
            .ToArray();
        if (locked.Length == 0 && disabled.Length == 0) return null;

        var steps = new List<HostInstruction>
        {
            new(Text("Create a restore point and export each key below from Registry Editor"),
                Text("SockTuner does not make this change, so its Undo cannot reverse it."))
        };
        steps.AddRange(locked.Select(state => new HostInstruction(
            Text("{0}: remove only the Deny entries for {1} (Permissions, Advanced)", Key(state.Name),
                string.Join(", ", state.Denied.Select(deny => deny.Account).Distinct())),
            state.Denied.Any(deny => deny.Inherited)
                ? Text("Keep every Allow entry. A Deny here is inherited: remove it from the parent key that sets it.")
                : Text("Keep every Allow entry. If Windows refuses, take ownership, then return it to SYSTEM."))));
        steps.AddRange(disabled.Select(definition => new HostInstruction(
            Text("{0}: set Start to {1} ({2})", Key(definition.Name), definition.DefaultStart(build),
                Text(NetworkServiceDefinition.StartName(definition.DefaultStart(build)))),
            Text("This is the start type Windows ships with."))));
        steps.Add(new(Text("Restart Windows"), Text("Services and adapters read these keys at startup.")));

        return new(Text("Repair the Windows network services"), steps,
            Text("No service is locked or needs repair."));
    }

    private static string Key(string service) => $@"HKLM\{NetworkServiceCatalog.KeyPath}{service}";
}
