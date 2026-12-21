using System.Globalization;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using SCPBrowser.Models;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;
using Xunit.Abstractions;

namespace SCPBrowser.Tests.Filters;

public sealed class ImportProteinFilterCountTests(ITestOutputHelper output)
{
    [Fact]
    public async Task EditingDiannFiltersRecountsTheUnionAndRunMinimumWithTheReportLocked()
    {
        using var folder = TestData.Scratch("import-filter-counts");
        string imports = Directory.CreateDirectory(Path.Combine(folder.Path, "imports")).FullName;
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
            CheckSummary(dialog, filter.Summarize(first, minimum), minimum, filter.HasFragmentCounts);
            Edit(dialog, "MinimumPeptidesEditor", "2");
            output.WriteLine($"{file} at two peptides");
            CheckSummary(dialog, filter.Summarize(second, minimum), minimum, filter.HasFragmentCounts);
            await Renders.SaveAsync((FrameworkElement)dialog.Content,
                orion ? "protein-filter-counts-orion-30cells" : "protein-filter-counts-diann-f1", dialog.Width, dialog.Height);
        });
    }

    private void CheckSummary(ImportParquetDialog dialog, ProteinFilterSummary summary, int minimum, bool hasFragmentCounts)
    {
        Assert.Equal($"{summary.KeptGroups:N0} of {summary.TotalGroups:N0} protein groups kept", Text(dialog, "ProteinFiltersHeadline"));
        Assert.Equal($"q-value removes {summary.RemovedByQ:N0} ({summary.QColumn} <= 0.01)", Text(dialog, "ProteinFilterQCount"));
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
                    await dialog.Loading;
                    var pick = typeof(ImportParquetDialog).GetMethod("ValidateAndLoadParquetFileAsync",
                        BindingFlags.Instance | BindingFlags.NonPublic)!;
                    await (Task)pick.Invoke(dialog, [report])!;
                    Assert.NotEmpty(dialog.RawFiles);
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
