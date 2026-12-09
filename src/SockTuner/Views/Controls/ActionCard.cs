using System.Windows;
using System.Windows.Controls;
using SockTuner.Services;

namespace SockTuner.Views.Controls;

/// <summary>
/// A card with a title, one line, its buttons (the content) and a status line. With a glyph and
/// "what changes" details it is the preset card: same shape, so one control serves both.
/// </summary>
public sealed class ActionCard : ContentControl, ITranslatable
{
    static ActionCard() => DefaultStyleKeyProperty.OverrideMetadata(typeof(ActionCard), new FrameworkPropertyMetadata(typeof(ActionCard)));

    public static readonly DependencyProperty TitleProperty = DependencyProperty.Register(
        nameof(Title), typeof(string), typeof(ActionCard), new PropertyMetadata(string.Empty));

    public static readonly DependencyProperty TextProperty = DependencyProperty.Register(
        nameof(Text), typeof(string), typeof(ActionCard), new PropertyMetadata(string.Empty));

    public static readonly DependencyProperty StatusProperty = DependencyProperty.Register(
        nameof(Status), typeof(string), typeof(ActionCard), new PropertyMetadata(string.Empty));

    public static readonly DependencyProperty GlyphProperty = DependencyProperty.Register(
        nameof(Glyph), typeof(string), typeof(ActionCard), new PropertyMetadata(null));

    public static readonly DependencyProperty DetailsProperty = DependencyProperty.Register(
        nameof(Details), typeof(string), typeof(ActionCard), new PropertyMetadata(string.Empty));

    public static readonly DependencyProperty BadgeProperty = DependencyProperty.Register(
        nameof(Badge), typeof(string), typeof(ActionCard), new PropertyMetadata(string.Empty));

    public string Title { get => (string)GetValue(TitleProperty); set => SetValue(TitleProperty, value); }

    /// <summary>One sentence, verb first, under 90 characters.</summary>
    public string Text { get => (string)GetValue(TextProperty); set => SetValue(TextProperty, value); }

    public string Status { get => (string)GetValue(StatusProperty); set => SetValue(StatusProperty, value); }

    public string? Glyph { get => (string?)GetValue(GlyphProperty); set => SetValue(GlyphProperty, value); }

    /// <summary>What changes, in detail; shown in a "What changes" expander only when set.</summary>
    public string Details { get => (string)GetValue(DetailsProperty); set => SetValue(DetailsProperty, value); }

    /// <summary>A short pill next to the title, such as whether the adapter is verified.</summary>
    public string Badge { get => (string)GetValue(BadgeProperty); set => SetValue(BadgeProperty, value); }

    // A template is not in the logical tree the translator walks, so its one fixed label is set here.
    // A named group, so a screen reader says which card a "Preview changes" button belongs to.
    protected override System.Windows.Automation.Peers.AutomationPeer OnCreateAutomationPeer() => new CardPeer(this);

    private sealed class CardPeer(ActionCard owner) : System.Windows.Automation.Peers.FrameworkElementAutomationPeer(owner)
    {
        protected override string GetNameCore() => owner.Title ?? string.Empty;
        protected override System.Windows.Automation.Peers.AutomationControlType GetAutomationControlTypeCore() =>
            System.Windows.Automation.Peers.AutomationControlType.Group;
        protected override string GetClassNameCore() => nameof(ActionCard);
    }

    public override void OnApplyTemplate()
    {
        base.OnApplyTemplate();
        if (GetTemplateChild("DetailsExpander") is Expander details) details.Header = Loc.T("What changes");
    }

    public void Translate()
    {
        UiTranslator.Local(this, TitleProperty);
        UiTranslator.Local(this, TextProperty);
        UiTranslator.Local(this, StatusProperty);
        UiTranslator.Local(this, DetailsProperty);
        UiTranslator.Local(this, BadgeProperty);
    }
}
