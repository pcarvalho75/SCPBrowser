using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using SCPBrowser.Models;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;
using SCPBrowser.Tests.Load;
using SCPBrowser.Tests.Views;
using Xunit.Abstractions;

namespace SCPBrowser.Tests.Filters;

/// <summary>
/// The run list of the import dialog shows one setting at a time: after a filter value changes, a run's peptides and signal
/// are dimmed with a note, then counted with the new value, and they are the numbers the import stores.
/// </summary>
public sealed class ImportGridFollowsFiltersTests(ITestOutputHelper output)
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

    private static void SetMinimumPeptides(ImportParquetDialog dialog, int value)
    {
        var input = (TextBox)((FrameworkElement)dialog.FindName("MinimumPeptidesEditor")).FindName("ValueTextBox");
        input.Text = value.ToString(System.Globalization.CultureInfo.InvariantCulture);
        input.RaiseEvent(new RoutedEventArgs(UIElement.LostFocusEvent));
    }

    private static List<(string Run, int Proteins, int Peptides, double Signal)> Grid(ImportParquetDialog dialog) =>
        dialog.RawFiles.Select(run => (run.RawFileName, run.ProteinCount, run.PeptideCount, run.TotalIonCurrent)).ToList();

    private static bool Pending(ImportParquetDialog dialog) => dialog.FindName("RecountNote") is UIElement { Visibility: Visibility.Visible };

    /// <summary>
    /// Picks <paramref name="report"/>, sets 2 peptides, waits for the counts, imports, and returns the grid before, right
    /// after and in the end, and what the project stores.
    /// </summary>
    private static async Task<(List<(string Run, int Proteins, int Peptides, double Signal)> Before, bool Dimmed,
        List<(string Run, int Proteins, int Peptides, double Signal)> After, List<(string Run, int Proteins, int Peptides, double Signal)> Stored)>
        ChangeAndImportAsync(Func<string, Task> writeReport, string? picture = null)
    {
        string folder = TestData.NewScratchFolder("gridfollows"), project = Path.Combine(folder, "project.db");
        string report = Path.Combine(Directory.CreateDirectory(Path.Combine(folder, "imports")).FullName, "report.parquet");
        await writeReport(report);
        await new ProjectDatabaseService(project).CreateProjectAsync("grid", "");
        await new PlateService(project).CreatePlateAsync(new PlateInfo { PlateName = "Plate 1" });
        var service = new ParquetDataService(project);
        var seen = await Sta.RunAsync(async () =>
        {
            var dialog = new ImportParquetDialog(service, new PlateService(project), folder) { ShowMessage = (_, _, _, _) => MessageBoxResult.OK };
            try
            {
                await FilterDialogPreview.PickAsync(dialog, report, false);
                var before = Grid(dialog);
                Assert.False(Pending(dialog));
                SetMinimumPeptides(dialog, 3);
                SetMinimumPeptides(dialog, 2);   // the value left last is the one counted
                bool dimmed = Pending(dialog);
                Assert.True(await LoadProject.UntilAsync(() => !Pending(dialog)), "The runs were not counted again.");
                var after = Grid(dialog);
                if (picture != null)
                {
                    var show = typeof(ImportParquetDialog).GetMethod("ShowRecountPending", Private)!;
                    show.Invoke(dialog, [true]);
                    await Renders.SaveAsync((FrameworkElement)dialog.Content, picture, dialog.Width, dialog.Height);
                    show.Invoke(dialog, [false]);
                }
                foreach (var run in dialog.RawFiles)
                    run.BiologicalCondition = "A";
                Assert.True(await (Task<bool>)typeof(ImportParquetDialog).GetMethod("ImportAsync", Private)!.Invoke(dialog, [])!);
                return (before, dimmed, after);
            }
            finally
            {
                dialog.Close();
            }
        });
        var stored = (await service.GetRawFilesAsync()).Select(run => (run.RawFileName, run.ProteinCount, run.PeptideCount, run.TotalIonCurrent)).ToList();
        SqlitePools.Release(project);
        return (seen.before, seen.dimmed, seen.after, stored);
    }

    [Fact]
    public async Task AChangedMinimumCountsPeptidesAndSignalAgain()
    {
        var (before, dimmed, after, stored) = await ChangeAndImportAsync(report => SyntheticReport.WriteAsync(report,
        [
            new("run1", "P1", "PEPTIDEAK", 100), new("run1", "P1", "PEPTIDECK", 200), new("run1", "P2", "PEPTIDEDK", 4000),   // P2: one peptide
            new("run2", "P2", "PEPTIDEDK", 5000),
        ]), Environment.GetEnvironmentVariable("SCPBROWSER_RENDERS") == null ? null : "import-recount-pending");

        Assert.Equal([("run1", 2, 3, 4300.0), ("run2", 1, 1, 5000.0)], before);
        Assert.Equal([("run1", 1, 2, 300.0), ("run2", 0, 0, 0.0)], after);
        Assert.Equal(stored, after);
        Assert.True(dimmed);
    }

    /// <summary>The numbers of the finding: diann-12743 with 2 peptides, in the grid and in the project.</summary>
    [OrionDataFact]
    [Trait(TestCategory.Name, TestCategory.Slow)]
    public async Task ARealReportShowsWhatTheImportStores()
    {
        string source = OrionData.PathOf(OrionData.HelaDiaNn);
        var (before, _, after, stored) = await ChangeAndImportAsync(report => { File.Copy(source, report); return Task.CompletedTask; });

        output.WriteLine($"picked {before[0]}; with 2 peptides {after[0]}; stored {stored[0]}");
        Assert.Equal(stored, after);
        Assert.Equal((845, 4352), (after[0].Proteins, after[0].Peptides));
    }
}
