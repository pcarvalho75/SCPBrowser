using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using SCPBrowser.Controls;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;
using SCPBrowser.Tests.Load;

namespace SCPBrowser.Tests.Views;

/// <summary>
/// The four tracks of the coverage view share one scale: a residue is at the same distance from the left in the coverage
/// bar, the UniProt features, the peptide map and the intensity profile, whole or zoomed, and the wheel holds the residue
/// under the mouse. Nothing is drawn in the margin left of the sequence but the intensity axis.
/// </summary>
public sealed class CoverageTracksTests
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
    private const string Sequence = "MKTAYIAKQRQISFVKSHFSRQLEERLGLIEVQAPILSRVGDGTQDNLSGAEKAVQVKVKALPDAQFEVVHSLAKWKRQTLGQHDFSAGEGLYTHMKALRPDEDRLSPLHSVYVDQWDWER";

    private static void LayOut(FrameworkElement element)
    {
        element.Measure(new Size(700, 2000));
        element.Arrange(new Rect(0, 0, 700, 2000));
        element.UpdateLayout();
    }

    private static object? Field(ProteinCoverageControl control, string name) => typeof(ProteinCoverageControl).GetField(name, Private)!.GetValue(control);

    private static void Redraw(ProteinCoverageControl control)
    {
        LayOut(control);
        typeof(ProteinCoverageControl).GetMethod("RedrawAll", Private)!.Invoke(control, null);
        LayOut(control);
    }

    /// <summary>A protein of 121 residues whose one peptide, and one UniProt domain, are residues 41 to 60.</summary>
    private static async Task<ProteinCoverageControl> LoadedAsync()
    {
        string folder = TestData.NewScratchFolder("coveragetracks");
        string fasta = System.IO.Path.Combine(folder, "proteins.fasta");
        await File.WriteAllTextAsync(fasta, $">sp|PAN0A|PANA_TEST Protein A\n{Sequence}\n");
        string report = System.IO.Path.Combine(folder, "report.parquet");
        await SyntheticReport.WriteAsync(report, [new("r1", "PAN0A", Sequence[40..60], 1000), new("r2", "PAN0A", Sequence[40..60], 3000)]);
        var data = await new ParquetDataService().LoadParquetFileAsync(report, SyntheticReport.Mapping);

        var control = new ProteinCoverageControl
        {
            FeatureSource = _ => Task.FromResult(new List<ProteinFeature> { new() { Type = "Domain", Description = "Test domain", Start = 41, End = 60 } }),
        };
        LayOut(control);
        control.Initialize(fasta, [report], data, null, () => null!);
        var combo = (ComboBox)control.FindName("ProteinComboBox");
        combo.SelectedItem = combo.Items.Cast<ComboBoxItem>().Single();
        await (Task)typeof(ProteinCoverageControl).GetMethod("LoadCoverage", Private)!.Invoke(control, null)!;
        Redraw(control);
        return control;
    }

    private static (double Left, double Right) Extent(Rectangle rect) => (Canvas.GetLeft(rect), Canvas.GetLeft(rect) + rect.Width);

    /// <summary>Where residues 41 to 60 are drawn in each track.</summary>
    private static Dictionary<string, (double Left, double Right)> Tracks(ProteinCoverageControl control)
    {
        var bar = ((Canvas)control.FindName("CoverageBarCanvas")).Children.OfType<Rectangle>().ToList();
        var profile = ((Canvas)control.FindName("IntensityCanvas")).Children.OfType<System.Windows.Shapes.Path>().Single().Data;
        // The profile is a filled outline: the residues with signal are where it is higher than a pixel above its base.
        var bounds = profile.Bounds;
        var raised = Enumerable.Range((int)bounds.Left * 4, (int)bounds.Width * 4 + 4).Select(x => x / 4.0)
            .Where(x => profile.FillContains(new Point(x, bounds.Top + bounds.Height / 2))).ToList();
        return new()
        {
            ["bar"] = Extent(bar.Single(r => ((SolidColorBrush)r.Fill).Opacity < 1)),
            ["features"] = Extent(((Canvas)control.FindName("DomainCanvas")).Children.OfType<Rectangle>().Single()),
            ["peptides"] = Extent(((Canvas)control.FindName("PeptideBarCanvas")).Children.OfType<Rectangle>().Single()),
            ["profile"] = (raised.First(), raised.Last()),
        };
    }

    [Theory]
    [InlineData(0, 121)]
    [InlineData(20, 100)]
    [InlineData(50, 90)]   // the peptide begins before the view
    public async Task AResidueIsAtTheSamePlaceInEveryTrack(int viewStart, int viewEnd)
    {
        await Sta.RunAsync(async () =>
        {
            var control = await LoadedAsync();
            typeof(ProteinCoverageControl).GetField("_viewStart", Private)!.SetValue(control, viewStart);
            typeof(ProteinCoverageControl).GetField("_viewEnd", Private)!.SetValue(control, viewEnd);
            Redraw(control);
            if (viewStart == 0)
                Renders.Save(control, "coverage_tracks", 700, 900);

            var tracks = Tracks(control);
            double residue = (((Canvas)control.FindName("IntensityCanvas")).ActualWidth - 50) / (viewEnd - viewStart);
            double left = 50 + Math.Max(0, 40 - viewStart) * residue, right = 50 + (60 - viewStart) * residue;
            foreach (var (track, drawn) in tracks)
            {
                // The profile joins the middle heights of neighbouring residues, so it may be a residue off.
                double within = track == "profile" ? residue + 0.5 : 0.01;
                Assert.True(Math.Abs(drawn.Left - left) <= within && Math.Abs(drawn.Right - right) <= within,
                    $"{track}: residues 41 to 60 from {drawn.Left:F1} to {drawn.Right:F1}, not {left:F1} to {right:F1}");
            }
        });
    }

    [Fact]
    public async Task TheWheelHoldsTheResidueUnderTheMouse()
    {
        await Sta.RunAsync(async () =>
        {
            var control = await LoadedAsync();
            double width = ((Canvas)control.FindName("IntensityCanvas")).ActualWidth;
            double residue = (width - 50) / 121, mouse = 50 + 60.5 * residue;   // in the middle of residue 61
            typeof(ProteinCoverageControl).GetMethod("ZoomAt", Private)!.Invoke(control, [mouse, width, 120]);
            int start = (int)Field(control, "_viewStart")!, end = (int)Field(control, "_viewEnd")!;
            Assert.True(end - start < 121);
            double under = start + (mouse - 50) / ((width - 50) / (end - start));
            Assert.InRange(under, 59.0, 62.0);
        });
    }

    [Fact]
    public void TheProfileIsNamedForWhatItIs()
    {
        var texts = Sta.Run(() => ScreenText.Of(new ProteinCoverageControl()));
        Assert.Contains("Summed precursor intensity along the sequence", texts);
        Assert.DoesNotContain(texts, t => t.Contains("XIC"));
    }
}
