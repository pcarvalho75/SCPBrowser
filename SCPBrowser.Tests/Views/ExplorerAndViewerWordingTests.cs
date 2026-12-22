using System.Reflection;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using SCPBrowser.Controls;
using SCPBrowser.Models;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;
using SCPBrowser.Tests.Load;

namespace SCPBrowser.Tests.Views;

/// <summary>
/// Small things a user reads or tries in the Explorer, the plate bar and the coverage panel: a gene name finds its
/// protein, a text that finds none is answered, features on their way are not lost to a load that fails, and the words
/// on screen say what the program does.
/// </summary>
public sealed class ExplorerAndViewerWordingTests
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

    // ---- the protein box ----

    private const string SequenceA = "MKTAYIAKQRQISFVKSHFSRQLEERLGLIEVQAPILSRVGDGTQDNLSGAEKAVQVKVKALPDAQFEVVHSLAKWKRQTLGQHDFSAGEGLYTHMKALRPDEDRLSPLHSVYVDQWDWER";
    private const string SequenceB = "MSDNGPQNQRNAPRITFGGPSDSTGSNQNGERSGARSKQRRPQGLPNNTASWFTALTQHGKEDLKFPRGQGVPINTNSSPDDQIGYYRRATRRIRGGDGKMKDLSPRWYFYYLGTGPEAGL";

    /// <summary>A coverage panel over two proteins: P08670 with gene VIM and P60709 with gene ACTB. Call on the STA thread.</summary>
    private static async Task<ProteinCoverageControl> CoverageAsync(Func<string, Task<List<ProteinFeature>>>? features = null)
    {
        string folder = TestData.NewScratchFolder("coveragebox");
        string fasta = Path.Combine(folder, "proteins.fasta");
        await File.WriteAllTextAsync(fasta, $">sp|P08670|VIME_TEST Vimentin GN=VIM\n{SequenceA}\n>sp|P60709|ACTB_TEST Actin GN=ACTB\n{SequenceB}\n");
        string report = Path.Combine(folder, "report.parquet");
        await SyntheticReport.WriteAsync(report, [new("r1", "P08670", SequenceA[..60], 1000), new("r1", "P60709", SequenceB[..60], 3000)]);
        var data = await new ParquetDataService().LoadParquetFileAsync(report, SyntheticReport.Mapping);
        var annotations = new Dictionary<string, FastaParserService.ProteinAnnotation>
        {
            ["P08670"] = new() { ProteinName = "Vimentin", GeneName = "VIM" },
            ["P60709"] = new() { ProteinName = "Actin", GeneName = "ACTB" },
        };
        var control = new ProteinCoverageControl { FeatureSource = features ?? (_ => Task.FromResult<List<ProteinFeature>>(null!)) };
        control.Measure(new Size(700, 1500));
        control.Arrange(new Rect(0, 0, 700, 1500));
        control.UpdateLayout();
        control.Initialize(fasta, [report], data, annotations, () => null!);
        return control;
    }

    private static Task LoadAsync(ProteinCoverageControl control, string typed)
    {
        var box = (ComboBox)control.FindName("ProteinComboBox");
        box.SelectedItem = null;
        box.Text = typed;
        return (Task)typeof(ProteinCoverageControl).GetMethod("LoadCoverage", Private)!.Invoke(control, null)!;
    }

    private static string Text(FrameworkElement control, string name) => ((TextBlock)control.FindName(name)).Text;

    [Theory]
    [InlineData("VIM", "P08670")]
    [InlineData("actb", "P60709")]
    [InlineData("P60709", "P60709")]
    [InlineData(" p08670 ", "P08670")]
    public async Task AGeneNameFindsItsProtein(string typed, string drawn)
    {
        await Sta.RunAsync(async () =>
        {
            var control = await CoverageAsync();
            await LoadAsync(control, typed);
            Assert.StartsWith(drawn + ":", control.ExportCaption() ?? "nothing was drawn");
        });
    }

    [Theory]
    [InlineData("VIMX")]
    [InlineData("")]
    public async Task ATextThatFindsNoProteinIsAnswered(string typed)
    {
        await Sta.RunAsync(async () =>
        {
            var control = await CoverageAsync();
            await LoadAsync(control, typed);
            Assert.Null(control.ExportCaption());
            Assert.Contains(typed.Length == 0 ? "Choose a protein" : "\"VIMX\"", Text(control, "ProteinInfoText"));
        });
    }

    [Fact]
    public async Task FeaturesOnTheirWayAreShownWhenTheNextLoadFails()
    {
        await Sta.RunAsync(async () =>
        {
            var pending = new TaskCompletionSource<List<ProteinFeature>>();
            var control = await CoverageAsync(_ => pending.Task);
            await LoadAsync(control, "P08670");
            var compute = typeof(ProteinCoverageControl).GetField("_computeCoverage", Private)!;
            var failing = Delegate.CreateDelegate(compute.FieldType, typeof(ExplorerAndViewerWordingTests).GetMethod(nameof(Fails), BindingFlags.Static | BindingFlags.NonPublic)!);
            compute.SetValue(control, failing);
            await LoadAsync(control, "P60709");
            Assert.Contains("the report is away", Text(control, "ProteinInfoText"));

            pending.SetResult([new ProteinFeature { Type = "Domain", Description = "Rod", Start = 10, End = 40 }]);
            await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.ApplicationIdle);

            Assert.StartsWith("P08670:", control.ExportCaption());
            Assert.Equal("(1 features)", Text(control, "DomainStatusText"));
        });
    }

    private static Task<ProteinCoverageResult> Fails(string fasta, List<string> reports, string group, string accession, HashSet<string> runs) =>
        Task.FromException<ProteinCoverageResult>(new IOException("the report is away"));

    // ---- the words ----

    [Fact]
    public void TheProteinRankingIsCreditedToTheMethodUsed()
    {
        var tips = Sta.Run(() =>
        {
            var explorer = new PeptideTicControl();
            var count = (StackPanel)((FrameworkElement)explorer.FindName("HvpCountTextBox")).Parent;
            return (Use: (string)((CheckBox)explorer.FindName("UseHvpCheckBox")).ToolTip, Count: (string)count.Children.OfType<TextBlock>().First().ToolTip);
        });
        Assert.Contains("Stuart et al., Cell 2019", tips.Count);
        Assert.DoesNotContain("Brennecke", tips.Count);
        Assert.DoesNotContain("Usually unnecessary", tips.Use);
        Assert.Contains("Z-score scaling", tips.Use);
    }

    [Fact]
    public void TheHintsSayWhatTheMouseDoes()
    {
        var (empty, one) = Sta.Run(() =>
        {
            var grid = new SelectedPointsGridControl();
            grid.UpdateGrid([]);
            string nothing = Text(grid, "SelectionStatusText");
            grid.UpdateGrid([new SelectedPointData { RunName = "run1", IsIncluded = true }]);
            return (nothing, Text(grid, "SelectionStatusText"));
        });
        Assert.Equal("Draw a lasso to select cells. Hover over a point for its details; click it to open its map.", empty);
        Assert.Equal("1 selected run. Click a row to find its point in the plot. Uncheck to leave the run out of the analyses.", one);
    }

    [Fact]
    public void TheMarkerTabAndTheWaitScreenAreWrittenPlainly()
    {
        var (marker, hints) = Sta.Run(() => (ScreenText.Of(new MarkerClassesControl()),
            (string[])typeof(LoadingOverlay).GetFields(BindingFlags.Static | BindingFlags.NonPublic).Single(f => f.FieldType == typeof(string[])).GetValue(null)!));

        Assert.DoesNotContain(marker, t => Regex.IsMatch(t, "[\u2013\u2014]"));
        Assert.DoesNotContain(marker.Concat(hints), t => t.Contains("olour"));
        Assert.DoesNotContain(hints, t => t.Contains("PatternLab / BioTessera"));
        Assert.DoesNotContain("\u2014", new MarkerStat { Enabled = false }.WeightText);
    }

    [Fact]
    public void TheCutoffsAreNamedInFull()
    {
        var texts = Sta.Run(() => ScreenText.Of(new MainControl()));
        Assert.Contains("Min protein groups", texts);
        Assert.Contains("Max protein groups", texts);
        Assert.DoesNotContain(texts, t => t.Contains("Proteins G."));
    }

    [Theory]
    [InlineData(false, "Peptides vs Summed Precursor Quantity")]
    [InlineData(true, "Proteins vs Total Intensity")]
    public void TheListAndTheHeaderNameTheViewAlike(bool geneMatrix, string name)
    {
        var (item, header) = Sta.Run(() =>
        {
            var data = Plot.SyntheticProject.Create(4, 10, seed: 3);
            data.IsGeneMatrix = geneMatrix;
            var explorer = new PeptideTicControl();
            explorer.UpdateChart(data);
            var views = (ComboBox)explorer.FindName("ViewModeComboBox");
            return ((string)views.Items.OfType<ComboBoxItem>().Single(i => (string)i.Tag == "PeptideTic").Content,
                (string)typeof(PeptideTicControl).GetMethod("XyAxisLabel", Private)!.Invoke(explorer, null)!);
        });
        Assert.Equal((name, name), (item, header));
    }

    // ---- the plate bar ----

    [Fact]
    public async Task ThePlateBarIsRedOnlyWithNoPlateSelected()
    {
        string path = Path.Combine(TestData.NewScratchFolder("platebar"), "project.db");
        await new ProjectDatabaseService(path).CreateProjectAsync("test project", "");
        foreach (string name in new[] { "A", "B" })
            await new PlateService(path).CreatePlateAsync(new PlateInfo { PlateName = name });
        var red = Color.FromRgb(220, 38, 38);
        await Sta.RunAsync(async () =>
        {
            var bar = new PlateFilterControl();
            await bar.LoadPlatesAsync(path);
            var summary = (TextBlock)bar.FindName("SummaryText");
            (string, bool) Shown() => (summary.Text, summary.Foreground is SolidColorBrush brush && brush.Color == red);
            void Tick(string plate, bool on) => typeof(PlateFilterControl).GetMethod("SetPlateSelected", Private)!.Invoke(bar, [plate, on]);

            Assert.Equal(("All plates selected", false), Shown());
            Tick("A", false);
            Tick("B", false);
            Assert.Equal(("No plates selected", true), Shown());
            Tick("A", true);
            Assert.Equal(("1 of 2 plates selected", false), Shown());
            Tick("B", true);
            Assert.Equal(("All plates selected", false), Shown());
        });
        SqlitePools.Release(path);

        // With one plate, "all" follows "none" directly.
        string single = Path.Combine(TestData.NewScratchFolder("platebar"), "project.db");
        await new ProjectDatabaseService(single).CreateProjectAsync("test project", "");
        await new PlateService(single).CreatePlateAsync(new PlateInfo { PlateName = "A" });
        await Sta.RunAsync(async () =>
        {
            var bar = new PlateFilterControl();
            await bar.LoadPlatesAsync(single);
            foreach (bool on in new[] { false, true })
                typeof(PlateFilterControl).GetMethod("SetPlateSelected", Private)!.Invoke(bar, ["A", on]);
            var summary = (TextBlock)bar.FindName("SummaryText");
            Assert.Equal("All plates selected", summary.Text);
            Assert.NotEqual(red, ((SolidColorBrush)summary.Foreground).Color);
        });
        SqlitePools.Release(single);
    }

    [Theory]
    [InlineData(1, "(1 file)", "1 raw file:")]
    [InlineData(2, "(2 files)", "2 raw files:")]
    public void OneFileIsOneFile(int files, string caption, string tip)
    {
        var item = new PlateFilterItem { PlateName = "A", FileCount = files };
        Assert.Equal(caption, item.FileCountText);
        Assert.Contains(tip, item.ToolTip);
    }

    // ---- the reset for the next project ----

    [Fact]
    public void TheCardsOfTheLastProjectGoWithIt()
    {
        var (runs, card) = Sta.Run(() =>
        {
            var tab = new MainControl();
            ((TextBlock)tab.FindName("TotalRunsText")).Text = "431";
            ((UIElement)tab.FindName("StatusPanel")).Visibility = Visibility.Visible;
            tab.ResetForProjectSwitch();
            return (Text(tab, "TotalRunsText"), ((UIElement)tab.FindName("StatusPanel")).Visibility);
        });
        Assert.Equal(("0", Visibility.Collapsed), (runs, card));
    }

    // ---- typed cutoffs ----

    [Theory]
    [InlineData("0,05", "0.05")]
    [InlineData("0.05", "0.05")]
    [InlineData("1,000", "0.01")]   // a thousand or one: refused, as in every other box
    [InlineData("abc", "0.01")]
    [InlineData("1e300", "0.01")]
    public void ACutoffIsReadByTheRuleOfTypedNumbers(string typed, string shown)
    {
        string text = Sta.Run(() =>
        {
            var control = new FilterThresholdControl();
            typeof(FilterThresholdControl).GetMethod("Configure", Private)!.Invoke(control, [0.01m, 0.0001m, 1m, 0.01m, false, null]);
            var box = (TextBox)control.FindName("ValueTextBox");
            box.Text = typed;
            typeof(FilterThresholdControl).GetMethod("CommitEdit", Private)!.Invoke(control, null);
            return box.Text;
        });
        Assert.Equal(shown, text);
    }

    // ---- dashes in a saved drawing ----

    [Fact]
    public void ADashedLineIsSavedDashed()
    {
        string svg = Sta.Run(() =>
        {
            var drawing = new DrawingGroup();
            using (var dc = drawing.Open())
            {
                dc.DrawLine(new Pen(Brushes.Black, 2) { DashStyle = new DashStyle([4, 1.5], 3) }, new Point(0, 0), new Point(50, 0));
                dc.DrawLine(new Pen(Brushes.Black, 2), new Point(0, 9), new Point(50, 9));
            }
            return (string)typeof(App).Assembly.GetType("SCPBrowser.DrawingSvgWriter")!.GetMethod("Write", BindingFlags.Static | BindingFlags.Public)!
                .Invoke(null, [drawing, new Size(50, 10)])!;
        });
        // The pen gives dashes in units of its thickness, SVG in units of the drawing.
        Assert.Contains("stroke-dasharray=\"8,3\" stroke-dashoffset=\"6\"", svg);
        Assert.Single(Regex.Matches(svg, "stroke-dasharray"));
    }
}
