namespace SockTuner.Models;

/// <summary>One page of the welcome tour: what it is, one line, and where its button goes (null: run the check).</summary>
public sealed record WelcomeStep(string Glyph, string Title, string Text, string Action, string? Section);

/// <summary>The four things a new user can do, in the order Home shows them. Shown once; Preferences reopens it.</summary>
public static class WelcomeTour
{
    public static IReadOnlyList<WelcomeStep> Steps { get; } =
    [
        new("", "Check your connection", "One check measures ping, DNS and your network. You can choose a speed test from Home.", "Check my connection", null),
        new("", "Pick your game", "See your game's server on the map and how well it plays.", "Open Games", Sections.Games),
        new("", "Optimize in a few clicks", "Presets and a faster DNS, each previewed first and undoable.", "Open Optimize", Sections.Optimize),
        new("", "Look after your home network", "Find devices, check Wi-Fi and see what slows the line.", "Open Home network", Sections.HomeNetwork)
    ];
}
