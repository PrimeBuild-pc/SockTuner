using System.Windows;
using System.Windows.Automation.Peers;

namespace SockTuner.Views.Controls;

/// <summary>Gives a drawn component one readable name, so Narrator says the verdict or the number.</summary>
internal sealed class SummaryAutomationPeer(FrameworkElement owner, Func<string> name) : FrameworkElementAutomationPeer(owner)
{
    protected override string GetNameCore() => name();

    protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Text;

    protected override string GetClassNameCore() => Owner.GetType().Name;

    // The parts are drawn; the name already says what they say.
    protected override List<AutomationPeer>? GetChildrenCore() => null;
}
