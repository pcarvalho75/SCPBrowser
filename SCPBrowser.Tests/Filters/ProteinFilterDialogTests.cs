using System.Globalization;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using SCPBrowser.Models;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;
using SCPBrowser.Tests.Views;

namespace SCPBrowser.Tests.Filters;

public sealed class ProteinFilterDialogTests
{
    [Theory]
    [InlineData(true, "Use 0 to turn off. Unmeasured identifications are kept.")]
    [InlineData(false, "Orion files only")]
    public Task FiltersAreReachableAndTheFooterFits(bool orion, string fragmentHelp) =>
        WithPickedReportAsync(orion, async (dialog, _) =>
        {
            var tab = Assert.IsType<TabItem>(dialog.FindName("ProteinFiltersTab"));
            Assert.Equal("Protein filters", tab.Header);
            tab.IsSelected = true;
            var q = Editor(dialog, "ProteinGroupQEditor");
            var peptides = Editor(dialog, "MinimumPeptidesEditor");
            var fragments = Editor(dialog, "MinimumFragmentsEditor");
            Assert.True(q.IsEnabled);
            Assert.True(peptides.IsEnabled);
            Assert.Equal(orion, fragments.IsEnabled);
            Assert.Equal(fragmentHelp, Assert.IsType<TextBlock>(dialog.FindName("MinimumFragmentsHelp")).Text);
            Assert.Equal("0.01", Input(q).Text);
            Assert.Equal("1", Input(peptides).Text);
            Assert.Equal("3", Input(fragments).Text);

            var import = Assert.IsType<Button>(dialog.FindName("ImportButton"));
            var cancel = Assert.IsType<Button>(dialog.FindName("CancelButton"));
            var root = (FrameworkElement)dialog.Content;
            var size = new Size(dialog.Width, dialog.Height);
            string png = await Renders.SaveAsync(root, orion ? "protein-filters-orion" : "protein-filters-diann",
                size.Width, size.Height);
            Assert.True(File.Exists(png));
            AssertFooterFits(import, root, size);
            AssertFooterFits(cancel, root, size);

            Edit(q, "0.001");
            Assert.Equal("0.001", Input(q).Text);
            Step(q, "DecreaseButton");
            Assert.Equal("-1", Input(q).Text);
            Step(q, "IncreaseButton");
            Assert.Equal("0.01", Input(q).Text);
            Step(q, "IncreaseButton");
            Assert.Equal("0.02", Input(q).Text);
            Edit(q, "0,005");
            Assert.Equal("0.005", Input(q).Text);
            Edit(q, "0");
            Edit(q, "0.0009");
            Edit(q, "NaN");
            Assert.Equal("0.005", Input(q).Text);
            Edit(q, "-1");
            Assert.Equal("-1", Input(q).Text);
            Edit(q, "1");
            Step(q, "IncreaseButton");
            Edit(q, "1.001");
            Assert.Equal("1", Input(q).Text);

            Edit(peptides, "50");
            Step(peptides, "IncreaseButton");
            Edit(peptides, "51");
            Assert.Equal("50", Input(peptides).Text);
            Step(peptides, "DecreaseButton");
            Assert.Equal("49", Input(peptides).Text);
            Edit(peptides, "1");
            Step(peptides, "DecreaseButton");
            Edit(peptides, "0");
            Assert.Equal("1", Input(peptides).Text);

            if (orion)
            {
                Edit(fragments, "30");
                Step(fragments, "IncreaseButton");
                Edit(fragments, "31");
                Assert.Equal("30", Input(fragments).Text);
                Step(fragments, "DecreaseButton");
                Assert.Equal("29", Input(fragments).Text);
                Edit(fragments, "0");
                Step(fragments, "DecreaseButton");
                Edit(fragments, "-1");
                Assert.Equal("0", Input(fragments).Text);
            }
        });

    [Theory]
    [InlineData(true, 0.01, 1, 3, false)]
    [InlineData(false, 0.01, 1, null, false)]
    [InlineData(true, -1, 1, 0, true)]
    [InlineData(false, -1, 1, null, true)]
    [InlineData(true, 0.005, 2, 4, true)]
    [InlineData(false, 0.005, 2, null, true)]
    public Task ImportStoresTheSelectedFilterValues(bool orion, double q, int peptides, int? fragments, bool edit) =>
        WithPickedReportAsync(orion, async (dialog, service) =>
        {
            if (edit)
            {
                Assert.IsType<TabItem>(dialog.FindName("ProteinFiltersTab")).IsSelected = true;
                Edit(Editor(dialog, "ProteinGroupQEditor"), q.ToString(CultureInfo.InvariantCulture));
                Edit(Editor(dialog, "MinimumPeptidesEditor"), peptides.ToString(CultureInfo.InvariantCulture));
                if (fragments is int minimum)
                    Edit(Editor(dialog, "MinimumFragmentsEditor"), minimum.ToString(CultureInfo.InvariantCulture));
            }

            foreach (var run in dialog.RawFiles)
                run.BiologicalCondition = "A";
            var import = typeof(ImportParquetDialog).GetMethod("ImportAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
            Assert.True(await (Task<bool>)import.Invoke(dialog, [])!);

            var record = Assert.Single(await service.GetImportRecordsAsync());
            Assert.Equal(orion ? SearchEngines.Orion : SearchEngines.DiaNn, record.Engine);
            var options = Assert.IsType<ImportOptions>(ImportOptions.FromJson(record.ImportOptionsJson));
            Assert.Equal(q, options.ProteinGroupQ);
            Assert.Equal(peptides, options.MinimumPeptides);
            Assert.Equal(fragments, options.MinimumFragments);
            Assert.Equal(new ProteinFilterValues(q, peptides, fragments ?? ProteinFilterValues.FragmentsOff),
                ProteinFilterValues.From(options));
        });

    [Fact]
    public Task ThePublishedRunsUseThePlateSelectedWhileReadingTheReport() =>
        WithPickedReportAsync(false, (_, _) => Task.CompletedTask, selectPlateAfterRead: true);

    [Fact]
    public Task AnOrionFileWithoutFragmentCountsDisablesTheFragmentEditor() =>
        WithPickedReportAsync(true, (dialog, _) =>
        {
            Assert.False(Editor(dialog, "MinimumFragmentsEditor").IsEnabled);
            Assert.Equal("No co-eluting fragment counts in this input.",
                Assert.IsType<TextBlock>(dialog.FindName("MinimumFragmentsHelp")).Text);
            return Task.CompletedTask;
        }, includeFragmentCounts: false);

    private static async Task WithPickedReportAsync(bool orion, Func<ImportParquetDialog, ParquetDataService, Task> run,
        bool selectPlateAfterRead = false, bool includeFragmentCounts = true)
    {
        string folder = TestData.NewScratchFolder("protein-filter-dialog");
        string project = Path.Combine(folder, "project.db");
        string imports = Directory.CreateDirectory(Path.Combine(folder, "imports")).FullName;
        string report = Path.Combine(imports, orion ? "cells.orn" : "cells.parquet");
        if (orion)
            OrnFixture.Write(report, new OrnFixture.Options { Fragments = includeFragmentCounts });
        else
            await SyntheticReport.WriteAsync(report, [new("run1", "P1", "PEPTIDEA", 100)]);

        await new ProjectDatabaseService(project).CreateProjectAsync("Protein filters", "");
        await new PlateService(project).CreatePlateAsync(new PlateInfo { PlateName = "Plate 1" });
        try
        {
            await Sta.RunAsync(async () =>
            {
                var service = new ParquetDataService(project);
                var dialog = new ImportParquetDialog(service, new PlateService(project), folder)
                {
                    ShowMessage = (message, caption, _, icon) => icon == MessageBoxImage.Information
                        ? MessageBoxResult.OK
                        : throw new InvalidOperationException($"{caption}: {message}"),
                };
                try
                {
                    await FilterDialogPreview.PickAsync(dialog, report, selectPlateAfterRead);
                    await run(dialog, service);
                }
                finally
                {
                    dialog.Close();
                }
            });
        }
        finally
        {
            SqlitePools.Release(project);
        }
    }

    private static FrameworkElement Editor(ImportParquetDialog dialog, string name) =>
        Assert.IsAssignableFrom<FrameworkElement>(dialog.FindName(name));

    private static TextBox Input(FrameworkElement editor) => Assert.IsType<TextBox>(editor.FindName("ValueTextBox"));

    private static void Edit(FrameworkElement editor, string text)
    {
        var input = Input(editor);
        input.Text = text;
        input.RaiseEvent(new RoutedEventArgs(UIElement.LostFocusEvent));
    }

    private static void Step(FrameworkElement editor, string buttonName)
    {
        var button = Assert.IsAssignableFrom<ButtonBase>(editor.FindName(buttonName));
        button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
    }

    private static void AssertFooterFits(Button button, FrameworkElement root, Size size)
    {
        Assert.True(button.ActualWidth > 0 && button.ActualHeight > 0);
        var bounds = button.TransformToAncestor(root).TransformBounds(new Rect(button.RenderSize));
        Assert.True(new Rect(size).Contains(bounds), $"Footer button '{button.Content}' falls outside the dialog: {bounds}.");
    }
}
