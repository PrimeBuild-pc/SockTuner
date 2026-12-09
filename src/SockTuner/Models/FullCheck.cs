namespace SockTuner.Models;

/// <summary>The measurements Home's single check runs, in order. Anything needing administrator rights is not here.</summary>
public enum FullCheckStep
{
    Connection,
    DnsResolvers,
    Devices,
    Wifi,
    Speed
}

public enum FullCheckState
{
    Waiting,
    Running,
    Done,
    Skipped,
    Failed,
    Cancelled
}

/// <summary>One row of the progress list: the step, its state and a short reason when it did not run.</summary>
public sealed record FullCheckRow(FullCheckStep Step, FullCheckState State, string Detail = "")
{
    public string Title => Step switch
    {
        FullCheckStep.Connection => "Path, ping and DNS",
        FullCheckStep.DnsResolvers => "Fastest DNS",
        FullCheckStep.Devices => "Devices on your network",
        FullCheckStep.Wifi => "Wi-Fi",
        _ => "Bufferbloat and speed"
    };

    /// <summary>Segoe Fluent glyph for the state; the state's name is the accessible text.</summary>
    public string Glyph => State switch
    {
        FullCheckState.Running => "",
        FullCheckState.Done => "",
        FullCheckState.Skipped => "",
        FullCheckState.Failed => "",
        FullCheckState.Cancelled => "",
        _ => ""
    };
}

/// <summary>Which steps run and what the list says before, during and after; the window does the measuring.</summary>
public static class FullCheckPlan
{
    public static IReadOnlyList<FullCheckRow> Start() =>
        [.. Enum.GetValues<FullCheckStep>().Select(step => new FullCheckRow(step, FullCheckState.Waiting))];

    /// <summary>Why a step does not run, or null when it should. Wi-Fi is known only after the connection step.</summary>
    public static string? SkipReason(FullCheckStep step, bool? onWifi, bool includeSpeed) => step switch
    {
        FullCheckStep.Wifi when onWifi == false => "Connected by cable: check Wi-Fi on its own page.",
        FullCheckStep.Speed when !includeSpeed => "Speed test turned off.",
        _ => null
    };

    public static IReadOnlyList<FullCheckRow> With(IReadOnlyList<FullCheckRow> rows, FullCheckStep step, FullCheckState state, string detail = "") =>
        [.. rows.Select(row => row.Step == step ? row with { State = state, Detail = detail } : row)];

    /// <summary>After a cancel, the step that was running is cancelled and every later one never started.</summary>
    public static IReadOnlyList<FullCheckRow> Cancel(IReadOnlyList<FullCheckRow> rows) =>
        [.. rows.Select(row => row.State is FullCheckState.Running or FullCheckState.Waiting
            ? row with { State = FullCheckState.Cancelled, Detail = string.Empty } : row)];
}
