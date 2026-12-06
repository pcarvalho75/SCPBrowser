using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using SCPBrowser.Controls;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;

namespace SCPBrowser.Tests.Views;

/// <summary>
/// The coverage view names the protein it draws: choosing another protein without Load says the drawing is stale, and
/// Copy and Export PNG keep naming the drawn protein. The PNG is drawn again at its own width, not cut from the screen.
/// </summary>
public class CoverageExportTests
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

    // 121 residues each; two peptides cover every residue of each protein.
    private const string SequenceA = "MKTAYIAKQRQISFVKSHFSRQLEERLGLIEVQAPILSRVGDGTQDNLSGAEKAVQVKVKALPDAQFEVVHSLAKWKRQTLGQHDFSAGEGLYTHMKALRPDEDRLSPLHSVYVDQWDWER";
    private const string SequenceB = "MSDNGPQNQRNAPRITFGGPSDSTGSNQNGERSGARSKQRRPQGLPNNTASWFTALTQHGKEDLKFPRGQGVPINTNSSPDDQIGYYRRATRRIRGGDGKMKDLSPRWYFYYLGTGPEAGL";

    private static async Task<(string Fasta, string Report, ProteomicsData Data)> FixtureAsync()
    {
        string folder = TestData.NewScratchFolder("coverage");
        string fasta = Path.Combine(folder, "proteins.fasta");
        await File.WriteAllTextAsync(fasta,
            $">sp|P11111|PROTA_HUMAN Protein A OS=Homo sapiens GN=PROTA\n{SequenceA}\n" +
            $">sp|P22222|PROTB_HUMAN Protein B OS=Homo sapiens GN=PROTB\n{SequenceB}\n");
        string report = Path.Combine(folder, "report.parquet");
        var rows = new List<ReportRow>();
        foreach (string run in new[] { "r1", "r2", "r3" })
        {
            rows.Add(new(run, "P11111", SequenceA[..60], 1000));
            rows.Add(new(run, "P11111", SequenceA[60..], 2000));
            rows.Add(new(run, "P22222", SequenceB[..60], 1500));
            rows.Add(new(run, "P22222", SequenceB[60..], 2500));
        }
        await SyntheticReport.WriteAsync(report, rows);
        var data = await new ParquetDataService().LoadParquetFileAsync(report, SyntheticReport.Mapping);
        return (fasta, report, data);
    }

    private static void LayOut(FrameworkElement element, double width)
    {
        element.Measure(new Size(width, 2000));
        element.Arrange(new Rect(0, 0, width, 2000));
        element.UpdateLayout();
    }

    private static void Choose(ProteinCoverageControl control, string proteinGroup)
    {
        var combo = (ComboBox)control.FindName("ProteinComboBox");
        combo.SelectedItem = combo.Items.Cast<ComboBoxItem>().Single(i => (string)i.Tag == proteinGroup);
    }

    /// <summary>
    /// A coverage control laid out 600 units wide on the screen, with protein A loaded through Load and drawn at that
    /// width. Call on the STA thread.
    /// </summary>
    private static async Task<ProteinCoverageControl> LoadedAsync(string fasta, string report, ProteomicsData data,
        Func<string, Task<List<ProteinFeature>>>? features = null, Func<HashSet<string>?>? selectedRuns = null)
    {
        var control = new ProteinCoverageControl
        {
            FeatureSource = features ?? (_ => Task.FromResult<List<ProteinFeature>>(null!)),
        };
        LayOut(control, 600);
        control.Initialize(fasta, new List<string> { report }, data, null, () => selectedRuns?.Invoke()!);
        await LoadAsync(control, "P11111");
        return control;
    }

    /// <summary>Chooses <paramref name="proteinGroup"/> and presses Load, waiting until it is drawn at 600 units.</summary>
    private static async Task LoadAsync(ProteinCoverageControl control, string proteinGroup)
    {
        Choose(control, proteinGroup);
        var result = typeof(ProteinCoverageControl).GetField("_currentResult", Private)!;
        var before = result.GetValue(control);
        typeof(ProteinCoverageControl).GetMethod("LoadCoverage", Private)!.Invoke(control, null);
        await ViewWait.UntilAsync(() => !ReferenceEquals(result.GetValue(control), before), "the coverage of " + proteinGroup);
        LayOut(control, 600);
        typeof(ProteinCoverageControl).GetMethod("RedrawAll", Private)!.Invoke(control, null);
        LayOut(control, 600);
    }

    private static List<ProteinFeature>? ShownFeatures(ProteinCoverageControl control) =>
        (List<ProteinFeature>?)typeof(ProteinCoverageControl).GetField("_currentFeatures", Private)!.GetValue(control);

    /// <summary>
    /// The right end, in pixels, of the coverage bar in an exported image: the first band of rows holding the bar's
    /// blue, and the rightmost blue pixel in it.
    /// </summary>
    private static int CoverageBarRightEnd(BitmapSource image)
    {
        var bgra = new FormatConvertedBitmap(image, PixelFormats.Bgra32, null, 0);
        int width = bgra.PixelWidth, height = bgra.PixelHeight;
        var pixels = new byte[width * height * 4];
        bgra.CopyPixels(pixels, width * 4, 0);
        bool Blue(int x, int y)
        {
            int i = (y * width + x) * 4;
            byte b = pixels[i], g = pixels[i + 1], r = pixels[i + 2];
            return b - r > 60 && b - g > 30;
        }
        int top = Enumerable.Range(0, height).First(y => Enumerable.Range(0, width).Any(x => Blue(x, y)));
        int right = 0;
        for (int y = top; y < Math.Min(height, top + 20); y++)
            for (int x = 0; x < width; x++)
                if (Blue(x, y)) right = Math.Max(right, x);
        return right;
    }

    [Fact]
    public async Task ChoosingAnotherProteinWithoutLoadKeepsCopyAndPngOnTheDrawnProtein()
    {
        var (fasta, report, data) = await FixtureAsync();

        var result = await Sta.RunAsync(async () =>
        {
            var control = await LoadedAsync(fasta, report, data);
            var stale = (TextBlock)control.FindName("StaleText");
            bool staleBefore = stale.Visibility == Visibility.Visible;

            Choose(control, "P22222");
            return (staleBefore, StaleShown: stale.Visibility == Visibility.Visible, StaleText: stale.Text,
                    Copy: control.CopyText(), File: control.ExportFileName(300), Caption: control.ExportCaption());
        });

        Assert.False(result.staleBefore);
        Assert.True(result.StaleShown);
        Assert.Equal("Showing P11111. Press Load to show P22222.", result.StaleText);
        Assert.StartsWith("P11111\n", result.Copy);
        Assert.Contains("P11111: 100.0% coverage | 2 peptides | 121 aa", result.Copy.Replace(',', '.'));
        Assert.Equal("P11111_coverage_300dpi.png", result.File);
        Assert.StartsWith("P11111: 100.0% coverage | 2 peptides | 121 aa from 3 cells", result.Caption);
    }

    [Fact]
    public async Task TheExportedPngIsDrawnAtItsOwnWidth()
    {
        var (fasta, report, data) = await FixtureAsync();

        int right = await Sta.RunAsync(async () =>
        {
            var control = await LoadedAsync(fasta, report, data);
            return CoverageBarRightEnd(control.RenderExportImage(96));
        });

        // At 96 DPI the image is 1200 pixels wide; the full-coverage bar spans its canvas, not the 600-unit screen.
        Assert.True(right > 1100, $"the coverage bar ends at x = {right} of 1200");
    }

    [Fact]
    public async Task RefreshingTheProteinListForANewSelectionKeepsTheDrawingsStatsLine()
    {
        var (fasta, report, data) = await FixtureAsync();
        HashSet<string>? selection = null;

        var result = await Sta.RunAsync(async () =>
        {
            var control = await LoadedAsync(fasta, report, data, selectedRuns: () => selection);
            var stats = (TextBlock)control.FindName("StatsText");
            string drawn = stats.Text;

            // The Explorer selection changes while Coverage is shown: its refresh route repopulates the list.
            selection = new HashSet<string> { "r1" };
            control.RefreshForSelection();

            var combo = (ComboBox)control.FindName("ProteinComboBox");
            return (Drawn: drawn, After: stats.Text, Chosen: (string?)((ComboBoxItem?)combo.SelectedItem)?.Tag,
                    Available: combo.ToolTip as string, Stale: ((TextBlock)control.FindName("StaleText")).Visibility);
        });

        Assert.StartsWith("P11111: 100", result.Drawn);
        Assert.Equal(result.Drawn, result.After);
        Assert.Equal("P11111", result.Chosen);
        Assert.Equal("2 proteins available", result.Available);
        Assert.Equal(Visibility.Visible, result.Stale);   // drawn for all three cells, one selected now: out of date
    }

    [Fact]
    public async Task AFeatureResponseForAnEarlierProteinIsNotShownOrExportedUnderTheNextOne()
    {
        var (fasta, report, data) = await FixtureAsync();
        var pending = new Dictionary<string, TaskCompletionSource<List<ProteinFeature>>>();
        Task<List<ProteinFeature>> Source(string accession)
        {
            var request = new TaskCompletionSource<List<ProteinFeature>>(TaskCreationOptions.RunContinuationsAsynchronously);
            pending[accession] = request;
            return request.Task;
        }
        var featuresOfA = new List<ProteinFeature> { new() { Type = "Domain", Description = "A domain", Start = 60, End = 120 } };
        var featuresOfB = new List<ProteinFeature> { new() { Type = "Domain", Description = "B domain", Start = 1, End = 50 } };

        var result = await Sta.RunAsync(async () =>
        {
            var control = await LoadedAsync(fasta, report, data, Source);   // A requested, still on its way
            await LoadAsync(control, "P22222");                               // B loaded, its request on its way too

            pending["P11111"].SetResult(featuresOfA);                         // A's answer arrives first
            await Task.Delay(50);
            var afterA = ShownFeatures(control);

            pending["P22222"].SetResult(featuresOfB);
            await ViewWait.UntilAsync(() => ShownFeatures(control) != null, "B's features to be shown");
            var afterB = ShownFeatures(control);

            pending.Remove("P11111");
            await LoadAsync(control, "P11111");                               // load A again: B's features go with B
            var reloadedA = ShownFeatures(control);
            return (afterA, afterB, reloadedA, Caption: control.ExportCaption(),
                    Status: ((TextBlock)control.FindName("DomainStatusText")).Text);
        });

        Assert.Null(result.afterA);
        Assert.Same(featuresOfB, result.afterB);
        Assert.Null(result.reloadedA);
        Assert.StartsWith("P11111:", result.Caption);
        Assert.Equal("(loading from UniProt...)", result.Status);
    }
}
