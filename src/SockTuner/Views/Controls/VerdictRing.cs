using System.Windows;
using System.Windows.Controls;
using SockTuner.Services;
using SockTuner.Services.Diagnosis;

namespace SockTuner.Views.Controls;

/// <summary>The five states a verdict can be in; the colour follows from it, never from a number.</summary>
public enum VerdictLevel { Unknown, Excellent, Good, Borderline, Unplayable }

/// <summary>A large ring coloured by a verdict, with the verdict in words inside and one line under it.</summary>
public sealed class VerdictRing : Control, ITranslatable
{
    static VerdictRing() => DefaultStyleKeyProperty.OverrideMetadata(typeof(VerdictRing), new FrameworkPropertyMetadata(typeof(VerdictRing)));

    public static readonly DependencyProperty VerdictProperty = DependencyProperty.Register(
        nameof(Verdict), typeof(VerdictLevel), typeof(VerdictRing), new PropertyMetadata(VerdictLevel.Unknown));

    public static readonly DependencyProperty TitleProperty = DependencyProperty.Register(
        nameof(Title), typeof(string), typeof(VerdictRing), new PropertyMetadata(string.Empty));

    public static readonly DependencyProperty TextProperty = DependencyProperty.Register(
        nameof(Text), typeof(string), typeof(VerdictRing), new PropertyMetadata(string.Empty));

    public VerdictLevel Verdict { get => (VerdictLevel)GetValue(VerdictProperty); set => SetValue(VerdictProperty, value); }

    public string Title { get => (string)GetValue(TitleProperty); set => SetValue(TitleProperty, value); }

    public string Text { get => (string)GetValue(TextProperty); set => SetValue(TextProperty, value); }

    protected override System.Windows.Automation.Peers.AutomationPeer OnCreateAutomationPeer() =>
        new SummaryAutomationPeer(this, () => $"{Title}. {Text}");

    public void Translate()
    {
        UiTranslator.Local(this, TitleProperty);
        UiTranslator.Local(this, TextProperty);
    }

    /// <summary>
    /// The engine grades a path Good, Playable or Poor against the tick rate. It has no measured
    /// basis for "excellent", so the ring never claims it from a playability grade.
    /// </summary>
    public static VerdictLevel From(PlayabilityGrade grade) => grade switch
    {
        PlayabilityGrade.Good => VerdictLevel.Good,
        PlayabilityGrade.Playable => VerdictLevel.Borderline,
        PlayabilityGrade.Poor => VerdictLevel.Unplayable,
        _ => VerdictLevel.Unknown
    };
}
