using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using OrionMS.OrnReading;
using SCPBrowser.Controls;
using SCPBrowser.Models;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;
using Xunit.Abstractions;
using Line = System.Windows.Shapes.Line;
using Rectangle = System.Windows.Shapes.Rectangle;

namespace SCPBrowser.Tests.Filters;

public sealed class ImportProteinFilterCountTests(ITestOutputHelper output)
{
    [Fact]
    public async Task EditingDiannFiltersRecountsTheUnionAndRunMinimumWithTheReportLocked()
    {
        using var folder = TestData.Scratch("import-filter-counts");
        string path = await WritePlantedReportAsync(folder.Path);

        await WithPickedReportAsync(folder.Path, path, runMinimum: 2, async dialog =>
        {
            Assert.Equal("2 of 3 protein groups kept", Text(dialog, "ProteinFiltersHeadline"));
            Assert.Equal("q-value removes 1 (Global.PG.Q.Value <= 0.01)", Text(dialog, "ProteinFilterQCount"));
            Assert.Equal("minimum peptides removes 0", Text(dialog, "ProteinFilterPeptideCount"));
            Assert.Equal("1 removed across all filters", Text(dialog, "ProteinFilterUnionCount"));
            Assert.Equal("0 runs pushed below the run minimum (2 protein groups)", Text(dialog, "ProteinFilterRunCount"));
            Assert.Equal([2, 2, 0], dialog.RawFiles.Select(run => run.ProteinCount));

            using var locked = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None);
            Edit(dialog, "MinimumPeptidesEditor", "2");
            Assert.Equal("1 of 3 protein groups kept", Text(dialog, "ProteinFiltersHeadline"));
            Assert.Equal("q-value removes 1 (Global.PG.Q.Value <= 0.01)", Text(dialog, "ProteinFilterQCount"));
            Assert.Equal("minimum peptides removes 2", Text(dialog, "ProteinFilterPeptideCount"));
            Assert.Equal("2 removed across all filters", Text(dialog, "ProteinFilterUnionCount"));
            Assert.Equal("2 runs pushed below the run minimum (2 protein groups)", Text(dialog, "ProteinFilterRunCount"));
            Assert.Equal([1, 1, 0], dialog.RawFiles.Select(run => run.ProteinCount));
            Assert.Equal(Visibility.Collapsed, Assert.IsType<TextBlock>(dialog.FindName("ProteinFilterFragmentCount")).Visibility);
            await Renders.SaveAsync((FrameworkElement)dialog.Content, "protein-filter-counts-diann-planted", dialog.Width, dialog.Height);

            Edit(dialog, "ProteinGroupQEditor", "-1");
            Assert.Equal("q-value removes 0 (Global.PG.Q.Value, off)", Text(dialog, "ProteinFilterQCount"));
            Edit(dialog, "MinimumPeptidesEditor", "1");
            Assert.Equal("3 of 3 protein groups kept", Text(dialog, "ProteinFiltersHeadline"));
            Assert.Equal("0 removed across all filters", Text(dialog, "ProteinFilterUnionCount"));
            Assert.Equal([3, 2, 1], dialog.RawFiles.Select(run => run.ProteinCount));
        });
    }

    [Fact]
    public async Task ThePeptideHistogramMarkerFollowsTheImportSpinner()
    {
        using var folder = TestData.Scratch("import-peptide-histogram");
        string path = await WritePlantedReportAsync(folder.Path);
        await WithPickedReportAsync(folder.Path, path, runMinimum: 2, async dialog =>
        {
            var plot = Assert.IsType<ProteinFilterHistogram>(dialog.FindName("PeptideFilterHistogram"));
            await Renders.SaveAsync((FrameworkElement)dialog.Content, "protein-filter-peptide-marker-before",
                dialog.Width, dialog.Height);

            Assert.Contains(plot.Children.OfType<TextBlock>(), label => label.Text == "Minimum 1");
            double initial = Marker(plot).X1;
            var editor = Assert.IsAssignableFrom<FrameworkElement>(dialog.FindName("MinimumPeptidesEditor"));
            var increase = Assert.IsType<RepeatButton>(editor.FindName("IncreaseButton"));
            increase.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            Assert.Contains(plot.Children.OfType<TextBlock>(), label => label.Text == "Minimum 2");
            Assert.True(Marker(plot).X1 > initial);
            Assert.Equal("1 of 3 protein groups kept", Text(dialog, "ProteinFiltersHeadline"));
            await Renders.SaveAsync((FrameworkElement)dialog.Content, "protein-filter-peptide-marker-after",
                dialog.Width, dialog.Height);
        });
    }

    [Fact]
    public async Task OrionQCountNamesRowsRemovedOutsideTheProteinTable()
    {
        using var folder = TestData.Scratch("import-orion-precursor-counts");
        string imports = Directory.CreateDirectory(Path.Combine(folder.Path, "imports")).FullName;
        string path = Path.Combine(imports, "groups.orn");
        OrnFixture.Write(path, new OrnFixture.Options { Rows = OrionProteinFilterTests.Planted });

        await WithPickedReportAsync(folder.Path, path, runMinimum: 0, dialog =>
        {
            Assert.Equal("q-value removes 0 (group_q <= 0.01) \u00b7 2 precursor rows of groups without a protein value",
                Text(dialog, "ProteinFilterQCount"));
            Edit(dialog, "ProteinGroupQEditor", "0.005");
            Assert.Equal("q-value removes 1 (group_q <= 0.005) \u00b7 4 precursor rows removed by q-value",
                Text(dialog, "ProteinFilterQCount"));
            return Task.CompletedTask;
        });
    }

    [Fact]
    public async Task TheOrionFragmentChartShowsParallaxAndFollowsTheFragmentMinimum()
    {
        using var folder = TestData.Scratch("import-fragment-chart");
        string imports = Directory.CreateDirectory(Path.Combine(folder.Path, "imports")).FullName;
        string path = Path.Combine(imports, "fragments.orn");
        OrnFixture.Write(path, new OrnFixture.Options
        {
            Fragments = true,
            Rows =
            [
                new(OrnFixture.Run1, "AAAK", 2, "P1", "GA", 0.001, 100f, 0.001, 0.001, 1000f,
                    Provenance: OrnProvenance.Added, EvidenceFragments: 2),
                new(OrnFixture.Run1, "BBBK", 2, "P1", "GA", 0.001, 200f, 0.001, 0.001, 1000f,
                    EvidenceFragments: 3),
                new(OrnFixture.Run2, "CCCK", 2, "P2", "GB", 0.001, 300f, 0.001, 0.001, 2000f,
                    EvidenceFragments: 0),
            ],
        });
        await WithPickedReportAsync(folder.Path, path, runMinimum: 0, async dialog =>
        {
            var plot = Assert.IsType<ProteinFilterHistogram>(dialog.FindName("FragmentFilterHistogram"));
            await RenderFragmentChartAsync(dialog, "fragment-chart-marker-before");

            Assert.Contains(plot.Children.OfType<TextBlock>(), label => label.Text == "Minimum 3");
            Assert.Contains(plot.Children.OfType<Rectangle>(), bar => Equals(bar.ToolTip,
                "2 co-eluting fragments: 0 kept, 1 removed\nParallax added: 1 (0 kept, 1 removed)"));
            Assert.Contains(plot.Children.OfType<Rectangle>(), bar => Equals(bar.ToolTip,
                "Not measured: 1 kept, 0 removed\nParallax added: 0 (0 kept, 0 removed)"));
            double initial = Marker(plot).X1;
            var editor = Assert.IsAssignableFrom<FrameworkElement>(dialog.FindName("MinimumFragmentsEditor"));
            Assert.IsType<RepeatButton>(editor.FindName("IncreaseButton")).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            Assert.Contains(plot.Children.OfType<TextBlock>(), label => label.Text == "Minimum 4");
            Assert.True(Marker(plot).X1 > initial);
        });
    }

    [OrionDataTheory]
    [InlineData(OrionData.K562DiaNn, SearchEngines.DiaNn)]
    [InlineData(OrionData.ThirtyCells, SearchEngines.Orion)]
    public async Task KeptReportCountsAgreeWithTheReaderAtDefaultsAndTwoPeptides(string file, string engine)
    {
        string path = OrionData.PathOf(file);
        bool orion = engine == SearchEngines.Orion;
        int minimum = DataFilterService.DefaultProteinCutoff;
        var defaults = ProteinFilterValues.NewImportDefaults;
        var options = defaults.WriteTo(new ImportOptions(), engine);
        var preview = await new ParquetDataService().ReadImportPreviewAsync(path, engine, options);
        var filter = Assert.IsType<ProteinGroupFilter>(preview.ProteinFilter);
        var first = ProteinFilterValues.From(options);
        var second = new ProteinFilterValues(first.ProteinGroupQ, 2, first.MinimumFragments);
        using var folder = TestData.Scratch("import-filter-kept-report");
        await WithPickedReportAsync(folder.Path, path, minimum, async dialog =>
        {
            output.WriteLine($"{file} at defaults");
            CheckSummary(dialog, filter.Summarize(first, minimum), minimum, filter.HasFragmentCounts, orion);
            Edit(dialog, "MinimumPeptidesEditor", "2");
            output.WriteLine($"{file} at two peptides");
            var summary = filter.Summarize(second, minimum);
            CheckSummary(dialog, summary, minimum, filter.HasFragmentCounts, orion);
            await Renders.SaveAsync((FrameworkElement)dialog.Content,
                orion ? "protein-filter-counts-orion-30cells" : "protein-filter-counts-diann-f1", dialog.Width, dialog.Height);
            var fragments = Assert.IsType<ProteinFilterHistogram>(dialog.FindName("FragmentFilterHistogram"));
            if (orion)
            {
                Assert.Equal(Visibility.Visible, fragments.Visibility);
                Assert.Equal(17, summary.FragmentBins.Count);
                var notMeasured = summary.FragmentBins[0];
                Assert.Equal((30, 18), (notMeasured.Total, notMeasured.ParallaxKept + notMeasured.ParallaxRemoved));
                Assert.Equal(331_929, summary.FragmentBins.Sum(bin => bin.Total));
                Assert.Equal(17_458, summary.FragmentBins.Sum(bin => bin.ParallaxKept + bin.ParallaxRemoved));
                CheckHistogramBars(fragments, summary.FragmentBins.Select(bin => (bin.Kept, bin.Removed)).ToArray());
                var slots = fragments.Children.OfType<Rectangle>().Where(rectangle => rectangle.ToolTip != null).ToArray();
                Assert.Equal("Not measured: 30 kept, 0 removed\nParallax added: 18 (18 kept, 0 removed)", slots[0].ToolTip);
                for (int index = 0; index < slots.Length; index++)
                {
                    var bin = summary.FragmentBins[index];
                    Assert.EndsWith($"Parallax added: {bin.ParallaxKept + bin.ParallaxRemoved:N0} ({bin.ParallaxKept:N0} kept, {bin.ParallaxRemoved:N0} removed)",
                        Assert.IsType<string>(slots[index].ToolTip));
                }
                output.WriteLine("Fragment bins: 331,929 listed; 17,458 added by Parallax; 30 not measured (18 added by Parallax).");
                await RenderFragmentChartAsync(dialog, "protein-filter-fragment-chart-orion-30cells");
            }
            else
            {
                Assert.Equal(Visibility.Collapsed, fragments.Visibility);
                Assert.False(fragments.HasData);
                var peptides = Assert.IsType<ProteinFilterHistogram>(dialog.FindName("PeptideFilterHistogram"));
                CheckHistogramBars(peptides, summary.PeptideBins.Select(bin => (bin.Kept, bin.Removed)).ToArray());
            }
        });
    }

    private static Line Marker(ProteinFilterHistogram plot) =>
        Assert.Single(plot.Children.OfType<Line>(), line => line.StrokeDashArray is { Count: > 0 });

    private void CheckHistogramBars(ProteinFilterHistogram plot, IReadOnlyList<(int Kept, int Removed)> bins)
    {
        var slots = plot.Children.OfType<Rectangle>().Where(rectangle => rectangle.ToolTip != null).ToArray();
        Assert.Equal(bins.Count, slots.Length);

        var grid = plot.Children.OfType<Line>().Where(line => line.Y1 == line.Y2).ToArray();
        double top = grid.Min(line => line.Y1);
        double bottom = grid.Max(line => line.Y1);
        double left = Canvas.GetLeft(slots[0]);
        double highestTick = plot.Children.OfType<TextBlock>().Where(label => Canvas.GetLeft(label) < left)
            .Max(label => double.Parse(label.Text, NumberStyles.Number, CultureInfo.CurrentCulture));
        double scale = (bottom - top) / highestTick;

        for (int index = 0; index < bins.Count; index++)
        {
            double start = Canvas.GetLeft(slots[index]);
            double end = start + slots[index].Width;
            var bars = plot.Children.OfType<Rectangle>().Where(bar => bar.ToolTip == null
                && Canvas.GetTop(bar) >= top - 0.01 && Canvas.GetLeft(bar) >= start && Canvas.GetLeft(bar) < end)
                .OrderByDescending(Canvas.GetTop).ToArray();
            var bin = bins[index];
            var counts = new[] { bin.Kept, bin.Removed }.Where(count => count > 0).ToArray();
            Assert.Equal(counts.Length, bars.Length);
            for (int segment = 0; segment < counts.Length; segment++)
                Assert.Equal(counts[segment] * scale, bars[segment].Height, 7);
        }

        output.WriteLine($"Verified all {bins.Count} histogram bins against the reader at {scale.ToString("0.######", CultureInfo.InvariantCulture)} DIPs per group.");
    }

    private static async Task RenderFragmentChartAsync(ImportParquetDialog dialog, string name)
    {
        var root = (FrameworkElement)dialog.Content;
        var size = new Size(dialog.Width, dialog.Height);
        root.Measure(size);
        root.Arrange(new Rect(size));
        root.UpdateLayout();
        var scroll = Assert.IsType<ScrollViewer>(dialog.FindName("ProteinFiltersScroll"));
        scroll.ScrollToBottom();
        await Renders.SaveAsync(root, name, size.Width, size.Height);
    }

    private static async Task<string> WritePlantedReportAsync(string folder)
    {
        string imports = Directory.CreateDirectory(Path.Combine(folder, "imports")).FullName;
        string path = Path.Combine(imports, "cells.parquet");
        await FilterReport.WriteAsync(path,
        [
            new("run1", "P1", "PEPTIDEA", 10, 0.001f),
            new("run2", "P1", "PEPTIDEB", 10, 0.001f),
            new("run1", "P2", "PEPTIDEC", 10, 0.001f),
            new("run2", "P2", "PEPTIDEC", 10, 0.001f),
            new("run1", "P3", "PEPTIDED", 10, 0.02f),
            new("run3", "P3", "PEPTIDED", 10, 0.02f),
        ]);
        return path;
    }

    private void CheckSummary(ImportParquetDialog dialog, ProteinFilterSummary summary, int minimum, bool hasFragmentCounts, bool orion)
    {
        Assert.Equal($"{summary.KeptGroups:N0} of {summary.TotalGroups:N0} protein groups kept", Text(dialog, "ProteinFiltersHeadline"));
        string qCount = $"q-value removes {summary.RemovedByQ:N0} ({summary.QColumn} <= 0.01)";
        if (orion && summary.PrecursorsRemovedByQ > 0)
        {
            int rows = summary.PrecursorsRemovedByQ;
            string scope = summary.RemovedByQ == 0 ? "of groups without a protein value" : "removed by q-value";
            qCount += $" \u00b7 {rows:N0} precursor {(rows == 1 ? "row" : "rows")} {scope}";
        }
        Assert.Equal(qCount, Text(dialog, "ProteinFilterQCount"));
        Assert.Equal($"minimum peptides removes {summary.RemovedByPeptides:N0}", Text(dialog, "ProteinFilterPeptideCount"));
        Assert.Equal($"{summary.RemovedAcrossAll:N0} removed across all filters", Text(dialog, "ProteinFilterUnionCount"));
        int runs = summary.RunsBelowMinimum.Count;
        Assert.Equal($"{runs:N0} {(runs == 1 ? "run" : "runs")} pushed below the run minimum ({minimum:N0} protein groups)",
            Text(dialog, "ProteinFilterRunCount"));
        var fragments = Assert.IsType<TextBlock>(dialog.FindName("ProteinFilterFragmentCount"));
        Assert.Equal(hasFragmentCounts ? Visibility.Visible : Visibility.Collapsed, fragments.Visibility);
        if (hasFragmentCounts)
        {
            int ids = summary.IdentificationsRemovedByFragments;
            int groups = summary.RemovedByFragments;
            Assert.Equal($"fragment minimum removes {ids:N0} {(ids == 1 ? "identification" : "identifications")} "
                + $"({groups:N0} protein {(groups == 1 ? "group" : "groups")})", fragments.Text);
            output.WriteLine(fragments.Text);
        }
        Assert.All(dialog.RawFiles, row => Assert.Equal(summary.ProteinsPerRun[row.RawFileName], row.ProteinCount));
        foreach (string name in new[] { "ProteinFiltersHeadline", "ProteinFilterQCount", "ProteinFilterPeptideCount", "ProteinFilterUnionCount", "ProteinFilterRunCount" })
            output.WriteLine(Text(dialog, name));
    }

    private static async Task WithPickedReportAsync(string folder, string report, int runMinimum,
        Func<ImportParquetDialog, Task> verify)
    {
        string project = Path.Combine(folder, "project.db");
        var database = new ProjectDatabaseService(project);
        await database.CreateProjectAsync("Import filter counts", "");
        await database.SetSettingAsync("ProteinCutoff", runMinimum.ToString(CultureInfo.InvariantCulture));
        await new PlateService(project).CreatePlateAsync(new PlateInfo { PlateName = "Plate 1" });
        try
        {
            await Sta.RunAsync(async () =>
            {
                var dialog = new ImportParquetDialog(new ParquetDataService(project), new PlateService(project), folder)
                {
                    ShowMessage = (message, caption, _, _) => caption == "File Not in Imports Folder"
                        ? MessageBoxResult.Yes
                        : throw new InvalidOperationException($"{caption}: {message}"),
                };
                var culture = CultureInfo.CurrentCulture;
                try
                {
                    CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("en-US");
                    await FilterDialogPreview.PickAsync(dialog, report);
                    Assert.IsType<TabItem>(dialog.FindName("ProteinFiltersTab")).IsSelected = true;
                    await verify(dialog);
                }
                finally
                {
                    CultureInfo.CurrentCulture = culture;
                    dialog.Close();
                }
            });
        }
        finally
        {
            SqlitePools.Release(project);
        }
    }

    private static string Text(ImportParquetDialog dialog, string name) =>
        Assert.IsType<TextBlock>(dialog.FindName(name)).Text;

    private static void Edit(ImportParquetDialog dialog, string editorName, string text)
    {
        var editor = Assert.IsAssignableFrom<FrameworkElement>(dialog.FindName(editorName));
        var input = Assert.IsType<TextBox>(editor.FindName("ValueTextBox"));
        input.Text = text;
        input.RaiseEvent(new RoutedEventArgs(UIElement.LostFocusEvent));
    }
}
