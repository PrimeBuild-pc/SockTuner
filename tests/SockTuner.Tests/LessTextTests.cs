using System.IO;
using System.Windows.Automation.Peers;
using System.Windows.Input;
using System.Xml.Linq;
using SockTuner.Views.Controls;

namespace SockTuner.Tests;

/// <summary>The surface of the basic pages stays short, and every explanation opens without a mouse.</summary>
public sealed class LessTextTests
{
    private static readonly string[] BaseTabs = ["Home", "GamesPlay", "GamesMatch", "GamesRegionFilter", "GamesDiagnosis", "Presets"];
    private static readonly string[] BaseViews = ["Devices", "WifiDiagnostics", "Throughput", "Interfaces", "DnsResolvers", "Recommendations", "Paths"];
    private static readonly string[] HoverOnly = ["TextBlock", "Border", "StackPanel", "Grid", "Image", "Viewbox", "MetricTile", "VerdictRing", "DockPanel", "WrapPanel"];

    private static string Source(string file)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "SockTuner.sln"))) directory = directory.Parent;
        return Path.Combine(directory!.FullName, "src", "SockTuner", file);
    }

    private static IEnumerable<(string Page, XElement Root)> BasePages()
    {
        var window = XDocument.Load(Source("MainWindow.xaml"));
        foreach (var tab in window.Descendants().Where(element => element.Name.LocalName == "TabItem"))
            if ((string?)tab.Attribute("AutomationProperties.AutomationId") is { } id && BaseTabs.Contains(id)) yield return (id, tab);
        foreach (var view in BaseViews) yield return (view, XDocument.Load(Source(Path.Combine("Views", view + "View.xaml"))).Root!);
    }

    private static IEnumerable<XElement> Surface(XElement element)
    {
        if (element.Name.LocalName == "Expander") yield break; // "Details" may be as long as they need
        yield return element;
        foreach (var child in element.Elements().SelectMany(Surface)) yield return child;
    }

    [Fact]
    public void BasePagesKeepEverySurfaceSentenceUnder90Characters()
    {
        var tooLong = BasePages()
            .SelectMany(page => Surface(page.Root).SelectMany(element => new[] { "Text", "Content", "Title" }
                .Select(name => (string?)element.Attribute(name))
                .Where(value => value is { Length: > 90 } && !value.StartsWith('{'))
                .Select(value => $"{page.Page}: {value}")))
            .ToArray();
        Assert.Empty(tooLong);
    }

    [Fact]
    public void BasePagesPutNoExplanationOnAnElementOnlyAMouseCanReach()
    {
        var hoverOnly = BasePages()
            .SelectMany(page => page.Root.DescendantsAndSelf()
                .Where(element => HoverOnly.Contains(element.Name.LocalName) && (string?)element.Attribute("ToolTip") is { } tip && !tip.StartsWith('{'))
                .Select(element => $"{page.Page}: {element.Name.LocalName} {(string?)element.Attribute("ToolTip")}"))
            .ToArray();
        Assert.Empty(hoverOnly);
    }

    [Fact]
    public void EveryExplanationHasTextAndAnAccessibleName()
    {
        var files = Directory.GetFiles(Path.GetDirectoryName(Source("MainWindow.xaml"))!, "*.xaml", SearchOption.AllDirectories)
            .Where(file => !file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}") && !file.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}"));
        var broken = files.SelectMany(file => XDocument.Load(file).Descendants()
                .Where(element => ((string?)element.Attribute("Style"))?.Contains("ExplainTip") == true
                    || ((string?)element.Attribute("Style"))?.Contains("InfoTip") == true)
                .Where(element => element.Attribute("ToolTip") is null
                    || (((string?)element.Attribute("Style"))!.Contains("ExplainTip") && element.Attribute("AutomationProperties.Name") is null))
                .Select(element => $"{Path.GetFileName(file)}: {element}"))
            .ToArray();
        Assert.Empty(broken);
    }

    private static T OnSta<T>(Func<T> body)
    {
        T result = default!;
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try { result = body(); }
            catch (Exception exception) { failure = exception; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (failure is not null) throw failure;
        return result;
    }

    private static void Press(ExplainToggle toggle, Key key) =>
        toggle.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, new FakeSource(), 0, key) { RoutedEvent = Keyboard.KeyDownEvent });

    private sealed class FakeSource : System.Windows.PresentationSource
    {
        public override System.Windows.Media.Visual? RootVisual { get; set; }
        public override bool IsDisposed => false;
        protected override System.Windows.Media.CompositionTarget? GetCompositionTargetCore() => null;
    }

    [Fact]
    public void EnterOpensAndEscapeClosesTheExplanation()
    {
        var states = OnSta(() =>
        {
            var toggle = new ExplainToggle();
            Press(toggle, Key.Enter);
            var afterEnter = toggle.IsChecked;
            Press(toggle, Key.Escape);
            var afterEscape = toggle.IsChecked;
            Press(toggle, Key.Escape);
            return (afterEnter, afterEscape, toggle.IsChecked);
        });
        Assert.Equal((true, false, false), states);
    }

    [Fact]
    public void ScreenReadersSeeAButtonWithTheExplanationAsHelp()
    {
        var seen = OnSta(() =>
        {
            var toggle = new ExplainToggle();
            System.Windows.Automation.AutomationProperties.SetName(toggle, "What the check does");
            System.Windows.Automation.AutomationProperties.SetHelpText(toggle, "One check after another.");
            var peer = UIElementAutomationPeer.CreatePeerForElement(toggle);
            return (peer.GetName(), peer.GetHelpText(), peer.GetAutomationControlType());
        });
        Assert.Equal(("What the check does", "One check after another.", AutomationControlType.Button), seen);
    }
}
