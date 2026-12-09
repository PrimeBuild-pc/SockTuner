# Interface text

How SockTuner's on-screen text is written. Applies to every new or reworded string.

## On the surface

- One sentence per option, under 90 characters, starting with a verb: "Run the check", "Undo the last change".
- No jargon on the surface. Terms like NDIS, RSS, p95 or MTU belong in a "Details" expander or a tooltip.
- A page opens with a verdict in plain words, then at most three numbers, then the details.
- One accent (primary) button per page. Every other button is secondary.

## Honesty

- No improvement is claimed without a measurement. "Before and after" only reports a difference larger
  than the measurement's own noise; otherwise it says there is no measurable difference.
- Estimates (region, location) are labelled as estimates.
- "Excellent" is never shown from a playability grade: the engine has no measured basis for it.

## Translation

- Every string shown to the user has an entry in `src/SockTuner/Assets/i18n/translations.json` for
  es, it, ru and zh-Hans. `LocalizationTests` fails on a XAML string without one.
- Strings set from code go through `Loc.T` or `Loc.F`.
- Navigation headers can be renamed freely: routing uses the section's `AutomationId`
  (`src/SockTuner/Models/Sections.cs`), never the header text.
