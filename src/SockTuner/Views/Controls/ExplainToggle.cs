using System.Windows.Controls.Primitives;
using System.Windows.Input;

namespace SockTuner.Views.Controls;

/// <summary>
/// The "i" of an explanation: a toggle button that opens the explanation in a small panel below it.
/// Click, Enter or Space opens and closes it, Escape closes it, and screen readers get the button's
/// name with the explanation as its help text, so nothing depends on hovering.
/// </summary>
public sealed class ExplainToggle : ToggleButton
{
    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.Escape && IsChecked == true)
        {
            IsChecked = false;
            e.Handled = true;
            return;
        }

        if (e.Key == Key.Enter)
        {
            OnClick();
            e.Handled = true;
            return;
        }

        base.OnKeyDown(e);
    }
}
