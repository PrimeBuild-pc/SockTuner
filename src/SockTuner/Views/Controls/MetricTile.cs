using System.Windows;
using System.Windows.Controls;
using SockTuner.Services;

namespace SockTuner.Views.Controls;

/// <summary>One number large, its unit, what it is, and an optional trend line under it.</summary>
public sealed class MetricTile : Control, ITranslatable
{
    static MetricTile() => DefaultStyleKeyProperty.OverrideMetadata(typeof(MetricTile), new FrameworkPropertyMetadata(typeof(MetricTile)));

    public static readonly DependencyProperty TitleProperty = DependencyProperty.Register(
        nameof(Title), typeof(string), typeof(MetricTile), new PropertyMetadata(string.Empty));

    public static readonly DependencyProperty ValueProperty = DependencyProperty.Register(
        nameof(Value), typeof(string), typeof(MetricTile), new PropertyMetadata("—"));

    public static readonly DependencyProperty UnitProperty = DependencyProperty.Register(
        nameof(Unit), typeof(string), typeof(MetricTile), new PropertyMetadata(string.Empty));

    public static readonly DependencyProperty TextProperty = DependencyProperty.Register(
        nameof(Text), typeof(string), typeof(MetricTile), new PropertyMetadata(string.Empty));

    public static readonly DependencyProperty TrendProperty = DependencyProperty.Register(
        nameof(Trend), typeof(IReadOnlyList<double?>), typeof(MetricTile), new PropertyMetadata(null));

    public string Title { get => (string)GetValue(TitleProperty); set => SetValue(TitleProperty, value); }

    public string Value { get => (string)GetValue(ValueProperty); set => SetValue(ValueProperty, value); }

    public string Unit { get => (string)GetValue(UnitProperty); set => SetValue(UnitProperty, value); }

    /// <summary>One line under the number: what it measures, or why it is empty.</summary>
    public string Text { get => (string)GetValue(TextProperty); set => SetValue(TextProperty, value); }

    public IReadOnlyList<double?>? Trend { get => (IReadOnlyList<double?>?)GetValue(TrendProperty); set => SetValue(TrendProperty, value); }

    protected override System.Windows.Automation.Peers.AutomationPeer OnCreateAutomationPeer() =>
        new SummaryAutomationPeer(this, () => $"{Title}: {Value} {Unit}. {Text}");

    public void Translate()
    {
        UiTranslator.Local(this, TitleProperty);
        UiTranslator.Local(this, TextProperty);
    }
}
