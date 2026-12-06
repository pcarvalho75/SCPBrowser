using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using SCPBrowser.Controls;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;
using SCPBrowser.Tests.Views;

namespace SCPBrowser.Tests.Load;

/// <summary>
/// Zooming, panning and resetting the coverage view redraw what follows the view range (coverage bar, peptide bars,
/// intensity profile) and leave the sequence text, which shows the whole sequence, as it is. Loading a protein draws
/// the text again. The control is laid out but never shown; the mouse handlers are called as the canvases call them.
/// </summary>
public sealed class CoveragePanTests
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

    // 121 and 120 residues; two peptides cover every residue of each protein.
    private const string SequenceA = "MKTAYIAKQRQISFVKSHFSRQLEERLGLIEVQAPILSRVGDGTQDNLSGAEKAVQVKVKALPDAQFEVVHSLAKWKRQTLGQHDFSAGEGLYTHMKALRPDEDRLSPLHSVYVDQWDWER";
    private const string SequenceB = "MSDNGPQNQRNAPRITFGGPSDSTGSNQNGERSGARSKQRRPQGLPNNTASWFTALTQHGKEDLKFPRGQGVPINTNSSPDDQIGYYRRATRRIRGGDGKMKDLSPRWYFYYLGTGPEAGL";

    private static async Task<(string Fasta, string Report, ProteomicsData Data)> FixtureAsync()
    {
        string folder = TestData.NewScratchFolder("coveragepan");
        string fasta = Path.Combine(folder, "proteins.fasta");
        await File.WriteAllTextAsync(fasta,
            $">sp|PAN0A|PANA_TEST Protein A\n{SequenceA}\n>sp|PAN0B|PANB_TEST Protein B\n{SequenceB}\n");
        string report = Path.Combine(folder, "report.parquet");
        var rows = new List<ReportRow>();
        foreach (string run in new[] { "r1", "r2" })
        {
            rows.Add(new(run, "PAN0A", SequenceA[..60], 1000));
            rows.Add(new(run, "PAN0A", SequenceA[60..], 2000));
            rows.Add(new(run, "PAN0B", SequenceB[..60], 1500));
            rows.Add(new(run, "PAN0B", SequenceB[60..], 2500));
        }
        await SyntheticReport.WriteAsync(report, rows);
        var data = await new ParquetDataService().LoadParquetFileAsync(report, SyntheticReport.Mapping);
        return (fasta, report, data);
    }

    private static void LayOut(FrameworkElement element)
    {
        element.Measure(new Size(600, 2000));
        element.Arrange(new Rect(0, 0, 600, 2000));
        element.UpdateLayout();
    }

    /// <summary>Chooses <paramref name="proteinGroup"/> and loads it as Load does, waiting until it is drawn.</summary>
    private static async Task LoadAsync(ProteinCoverageControl control, string proteinGroup)
    {
        var combo = (ComboBox)control.FindName("ProteinComboBox");
        combo.SelectedItem = combo.Items.Cast<ComboBoxItem>().Single(i => (string)i.Tag == proteinGroup);
        var result = typeof(ProteinCoverageControl).GetField("_currentResult", Private)!;
        var before = result.GetValue(control);
        typeof(ProteinCoverageControl).GetMethod("LoadCoverage", Private)!.Invoke(control, null);
        for (int i = 0; i < 200 && ReferenceEquals(result.GetValue(control), before); i++)
            await Task.Delay(25);
        Assert.NotSame(before, result.GetValue(control));
        // Drawn again once laid out, as the control does when it gets its size on the screen.
        LayOut(control);
        typeof(ProteinCoverageControl).GetMethod("RedrawAll", Private)!.Invoke(control, null);
        LayOut(control);
    }

    private static int Field(ProteinCoverageControl control, string name) =>
        (int)typeof(ProteinCoverageControl).GetField(name, Private)!.GetValue(control)!;

    private static void Call(ProteinCoverageControl control, string handler, object sender, EventArgs e) =>
        typeof(ProteinCoverageControl).GetMethod(handler, Private)!.Invoke(control, [sender, e]);

    [Fact]
    public async Task ZoomPanAndResetRedrawTheViewButNotTheSequenceText()
    {
        var (fasta, report, data) = await FixtureAsync();
        var log = new List<string>();

        await Sta.RunAsync(async () =>
        {
            var control = new ProteinCoverageControl { FeatureSource = _ => Task.FromResult<List<ProteinFeature>>(null!) };
            LayOut(control);
            control.Initialize(fasta, new List<string> { report }, data, null, () => null!);
            await LoadAsync(control, "PAN0A");

            var text = (TextBlock)control.FindName("SequenceTextBlock");
            var bar = (Canvas)control.FindName("CoverageBarCanvas");
            Inline firstInline = text.Inlines.FirstInline;
            int inlineCount = text.Inlines.Count;
            UIElement barElement = bar.Children[0];

            void Step(string name)
            {
                bool viewRedrawn = !ReferenceEquals(bar.Children[0], barElement);
                bool textKept = ReferenceEquals(text.Inlines.FirstInline, firstInline) && text.Inlines.Count == inlineCount;
                log.Add($"{name}: view {Field(control, "_viewStart")}-{Field(control, "_viewEnd")}, view redrawn {viewRedrawn}, text kept {textKept}");
                barElement = bar.Children[0];
            }

            // Wheel up over the coverage bar: zoom in.
            Call(control, "SyncedCanvas_MouseWheel", bar,
                new MouseWheelEventArgs(Mouse.PrimaryDevice, 0, 120) { RoutedEvent = UIElement.MouseWheelEvent, Source = bar });
            Step("zoom");

            // Press, drag 200 units to the left, release: the view moves towards the end of the sequence.
            Call(control, "SyncedCanvas_MouseLeftButtonDown", bar,
                new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left) { RoutedEvent = UIElement.MouseLeftButtonDownEvent, Source = bar });
            typeof(ProteinCoverageControl).GetField("_panStartPoint", Private)!.SetValue(control, new Point(200, 0));
            Call(control, "SyncedCanvas_MouseMove", bar,
                new MouseEventArgs(Mouse.PrimaryDevice, 0) { RoutedEvent = UIElement.MouseMoveEvent, Source = bar });
            Call(control, "SyncedCanvas_MouseLeftButtonUp", bar,
                new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left) { RoutedEvent = UIElement.MouseLeftButtonUpEvent, Source = bar });
            Step("pan");

            Call(control, "ResetZoomButton_Click", control.FindName("ResetZoomButton"), new RoutedEventArgs());
            Step("reset");

            // Another protein is loaded: its sequence text is drawn.
            await LoadAsync(control, "PAN0B");
            log.Add($"load: text redrawn {!ReferenceEquals(text.Inlines.FirstInline, firstInline)}, " +
                    $"text starts {((Run)text.Inlines.FirstInline).Text[..3]}");
        });

        Assert.Equal(4, log.Count);
        var (zoomStart, zoomEnd) = View(log[0], "zoom");
        var (panStart, panEnd) = View(log[1], "pan");
        Assert.Equal(96, zoomEnd - zoomStart);           // 80% of the 121 residues
        Assert.True(panStart > zoomStart, log[1]);       // dragged left: towards the end of the sequence
        Assert.Equal(96, panEnd - panStart);
        Assert.Equal("reset: view 0-121, view redrawn True, text kept True", log[2]);
        Assert.Equal("load: text redrawn True, text starts MSD", log[3]);
    }

    /// <summary>The view range of a step's line, which must say the view was redrawn and the text kept.</summary>
    private static (int Start, int End) View(string line, string step)
    {
        var match = System.Text.RegularExpressions.Regex.Match(line, $@"^{step}: view (\d+)-(\d+), view redrawn True, text kept True$");
        Assert.True(match.Success, line);
        return (int.Parse(match.Groups[1].Value), int.Parse(match.Groups[2].Value));
    }

    [Fact]
    public async Task GivingTheViewItsFilesAgainDropsTheCoverageIndexes()
    {
        var (fasta, report, data) = await FixtureAsync();
        object? afterLoad = null, afterReinitialize = "not read", afterNextLoad = null;

        await Sta.RunAsync(async () =>
        {
            var control = new ProteinCoverageControl { FeatureSource = _ => Task.FromResult<List<ProteinFeature>>(null!) };
            LayOut(control);
            var service = typeof(ProteinCoverageControl).GetField("_coverageService", Private)!.GetValue(control)!;
            var index = typeof(ProteinCoverageService).GetField("_peptideIndex", Private)!;

            control.Initialize(fasta, new List<string> { report }, data, null, () => null!);
            await LoadAsync(control, "PAN0A");
            afterLoad = index.GetValue(service);

            // A reload hands the view the same files again: what was read before it is not served after it.
            control.Initialize(fasta, new List<string> { report }, data, null, () => null!);
            afterReinitialize = index.GetValue(service);
            await LoadAsync(control, "PAN0A");
            afterNextLoad = index.GetValue(service);
        });

        Assert.NotNull(afterLoad);
        Assert.Null(afterReinitialize);
        Assert.NotNull(afterNextLoad);
        Assert.NotSame(afterLoad, afterNextLoad);
    }
}
