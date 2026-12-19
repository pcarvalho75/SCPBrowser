using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using SCPBrowser.Models;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;
using SCPBrowser.Tests.Load;
using SCPBrowser.Tests.State;

namespace SCPBrowser.Tests.Orion;

/// <summary>
/// The Parallax choice in the import dialog: "Exclude IDs added by Parallax" and the grid's added count per run appear
/// only for an Orion result that records provenance. Ticking it reads the result again without those identifications,
/// so the run that had one loses exactly it from its counts, and the import records the choice. The dialog is built and
/// drawn to pictures (Renders), never shown; its messages are answered Yes.
/// </summary>
public sealed class ParallaxChoiceTests
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

    private sealed record Project(string Folder, string Path);

    private static async Task<Project> ProjectAsync()
    {
        string folder = TestData.NewScratchFolder("parallax-choice");
        string path = System.IO.Path.Combine(folder, "project.db");
        await new ProjectDatabaseService(path).CreateProjectAsync("parallax choice", "");
        await new PlateService(path).CreatePlateAsync(new PlateInfo { PlateName = "Plate 1" });
        SqlitePools.Release(path);
        return new Project(folder, path);
    }

    private sealed record Seen(bool BoxShown, bool ColumnShown, List<(string Run, int Proteins, int Peptides, int? Added)> Before,
        List<(string Run, int Proteins, int Peptides, int? Added)> After, string StripAfter, bool Written);

    /// <summary>
    /// Picks <paramref name="file"/>, notes what the dialog shows, ticks the box when <paramref name="tick"/> (waiting for
    /// the counts), draws the dialog to <paramref name="picture"/>, and writes the import.
    /// </summary>
    private static async Task<Seen> PickTickAndImportAsync(Project p, string file, bool tick, string picture)
    {
        var seen = await Sta.RunAsync(async () =>
        {
            var dialog = new ImportParquetDialog(new ParquetDataService(p.Path), new PlateService(p.Path), p.Folder);
            try
            {
                dialog.ShowMessage = (_, _, _, _) => MessageBoxResult.Yes;
                dialog.PickFasta = () => null;   // the twin carries no search database; no picker opens here
                await dialog.Loading;
                Assert.True(await LoadProject.UntilAsync(() => dialog.SelectedPlate != null), "The dialog did not load its plates.");
                await (Task)typeof(ImportParquetDialog).GetMethod("ValidateAndLoadParquetFileAsync", Private)!.Invoke(dialog, [file])!;
                List<(string, int, int, int?)> Rows() =>
                    dialog.RawFiles.Select(r => (r.RawFileName, r.ProteinCount, r.PeptideCount, r.ParallaxAdded)).ToList();

                var box = (CheckBox)dialog.FindName("ExcludeParallaxCheckBox");
                var column = (DataGridColumn)typeof(ImportParquetDialog).GetField("ParallaxColumn", Private)!.GetValue(dialog)!;
                bool boxShown = box.Visibility == Visibility.Visible, columnShown = column.Visibility == Visibility.Visible;
                var before = Rows();
                if (tick)
                {
                    var counted = new TaskCompletionSource();
                    typeof(ImportParquetDialog).GetField("_afterParallaxCountsForTest", Private)!
                        .SetValue(dialog, new Func<Task>(() => { counted.TrySetResult(); return Task.CompletedTask; }));
                    box.IsChecked = true;
                    await counted.Task;
                }
                var after = Rows();
                string strip = ((TextBlock)dialog.FindName("EngineDetails")).Text;
                await Renders.SaveAsync((FrameworkElement)dialog.Content, picture, 950, 750);

                foreach (var run in dialog.RawFiles)
                    run.BiologicalCondition = "A";
                bool written = await (Task<bool>)typeof(ImportParquetDialog).GetMethod("WriteImportAsync", Private)!.Invoke(dialog, [])!;
                return new Seen(boxShown, columnShown, before, after, strip, written);
            }
            finally
            {
                dialog.Close();
            }
        });
        SqlitePools.Release(p.Path);
        return seen;
    }

    private static async Task<(ImportOptions Options, List<RawFileInfo> Runs)> StoredAsync(Project p)
    {
        var service = new ParquetDataService(p.Path);
        var record = Assert.Single(await service.GetImportRecordsAsync());
        var runs = await service.GetRawFilesAsync();
        SqlitePools.Release(p.Path);
        return (ImportOptions.FromJson(record.ImportOptionsJson)!, runs);
    }

    [Fact]
    public async Task TickingTheBoxLeavesOutTheAddedIdentificationAndTheImportRecordsIt()
    {
        var project = await ProjectAsync();
        string orn = Path.Combine(TestData.NewScratchFolder("parallax-choice-file"), "cells.orn");
        OrnFixture.Write(orn);

        var seen = await PickTickAndImportAsync(project, orn, tick: true, "import-dialog-parallax-ticked");

        Assert.True(seen.BoxShown);
        Assert.True(seen.ColumnShown);
        Assert.Equal([0, 0, 1], seen.Before.Select(r => r.Added));
        // Run 3 had group A, and its peptide LSDQWNPER, only through the added identification: both go, nothing else moves.
        var (run3Before, run3After) = (seen.Before.Single(r => r.Run == OrnFixture.Run3), seen.After.Single(r => r.Run == OrnFixture.Run3));
        Assert.Equal((run3Before.Proteins - 1, run3Before.Peptides - 1), (run3After.Proteins, run3After.Peptides));
        Assert.Equal(seen.Before.Where(r => r.Run != OrnFixture.Run3), seen.After.Where(r => r.Run != OrnFixture.Run3));
        Assert.EndsWith("1 ID added by Parallax (excluded)", seen.StripAfter);

        Assert.True(seen.Written);
        var (options, runs) = await StoredAsync(project);
        Assert.True(options.ExcludeParallaxAdded);
        Assert.Equal(ImportOptions.ProteinGroupQuantity, options.ProteinQuantity);
        Assert.Equal(0.01, options.SearchQLimit);
        var stored = runs.Single(r => r.RawFileName == OrnFixture.Run3);
        Assert.Equal((run3After.Proteins, run3After.Peptides), (stored.ProteinCount, stored.PeptideCount));
    }

    [Fact]
    public async Task AResultWithoutProvenanceOffersNoChoiceAndRecordsIdentificationsKept()
    {
        var project = await ProjectAsync();
        string twin = Path.Combine(TestData.NewScratchFolder("parallax-choice-twin"), "twin.orn");
        OrnFixture.WriteTwin(twin);

        var seen = await PickTickAndImportAsync(project, twin, tick: false, "import-dialog-parallax-none");

        Assert.False(seen.BoxShown);
        Assert.False(seen.ColumnShown);
        Assert.All(seen.Before, r => Assert.Null(r.Added));
        Assert.True(seen.Written);
        var (options, _) = await StoredAsync(project);
        Assert.False(options.ExcludeParallaxAdded);
    }

    /// <summary>
    /// The result is replaced with bytes the reader refuses while the box is ticked, so the second read fails. The box
    /// returns to unticked, the grid keeps the counts it showed, and the import records those counts with the
    /// identifications kept.
    /// </summary>
    [Fact]
    public async Task AFailedRereadRestoresTheChoiceSoTheWrittenCountsMatchTheGrid()
    {
        var project = await ProjectAsync();
        string orn = Path.Combine(TestData.NewScratchFolder("parallax-choice-missing"), "cells.orn");
        OrnFixture.Write(orn);

        var grid = await Sta.RunAsync(async () =>
        {
            var dialog = new ImportParquetDialog(new ParquetDataService(project.Path), new PlateService(project.Path), project.Folder);
            try
            {
                dialog.ShowMessage = (_, _, _, _) => MessageBoxResult.Yes;
                dialog.PickFasta = () => null;
                await dialog.Loading;
                Assert.True(await LoadProject.UntilAsync(() => dialog.SelectedPlate != null), "The dialog did not load its plates.");
                await (Task)typeof(ImportParquetDialog).GetMethod("ValidateAndLoadParquetFileAsync", Private)!.Invoke(dialog, [orn])!;
                List<(string Run, int Proteins, int Peptides)> Rows() =>
                    dialog.RawFiles.Select(r => (r.RawFileName, r.ProteinCount, r.PeptideCount)).ToList();
                var before = Rows();
                var box = (CheckBox)dialog.FindName("ExcludeParallaxCheckBox");
                Assert.Equal(Visibility.Visible, box.Visibility);
                Assert.Equal(3, before.Count);

                var counted = new TaskCompletionSource();
                typeof(ImportParquetDialog).GetField("_afterParallaxCountsForTest", Private)!
                    .SetValue(dialog, new Func<Task>(() => { counted.TrySetResult(); return Task.CompletedTask; }));
                byte[] original = File.ReadAllBytes(orn);
                File.WriteAllBytes(orn, [0x00]);
                try
                {
                    box.IsChecked = true;
                    await Task.WhenAny(counted.Task, Task.Delay(TimeSpan.FromSeconds(8)));
                    Assert.True(counted.Task.IsCompleted, "the second read did not finish");
                }
                finally
                {
                    File.WriteAllBytes(orn, original);
                }

                Assert.False(box.IsChecked == true);
                Assert.Equal(before, Rows());
                foreach (var run in dialog.RawFiles)
                    run.BiologicalCondition = "A";
                Assert.True(await (Task<bool>)typeof(ImportParquetDialog).GetMethod("WriteImportAsync", Private)!.Invoke(dialog, [])!);
                return before;
            }
            finally
            {
                dialog.Close();
            }
        });
        SqlitePools.Release(project.Path);

        var (options, runs) = await StoredAsync(project);
        Assert.False(options.ExcludeParallaxAdded);
        foreach (var row in grid)
        {
            var stored = runs.Single(r => r.RawFileName == row.Run);
            Assert.Equal((row.Proteins, row.Peptides), (stored.ProteinCount, stored.PeptideCount));
        }
    }
}

/// <summary>
/// The Parallax choice survives a reopen: an Orion result imported with "Exclude IDs added by Parallax" ticked opens
/// in the main window with the counts the import wrote, the added identification still left out.
/// </summary>
[Collection(TimingLogCollection.Name)] // serial with the other tests that open the main window
public sealed class ParallaxChoiceReopenTests
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

    [Fact]
    public async Task AnImportWithTheExclusionReopensWithTheCountsAsImported()
    {
        string folder = TestData.NewScratchFolder("parallax-reopen");
        string project = Path.Combine(folder, "project.db");
        await new ProjectDatabaseService(project).CreateProjectAsync("parallax reopen", "");
        await new PlateService(project).CreatePlateAsync(new PlateInfo { PlateName = "Plate 1" });
        SqlitePools.Release(project);
        string orn = Path.Combine(TestData.NewScratchFolder("parallax-reopen-file"), "cells.orn");
        OrnFixture.Write(orn);

        // Imported with the box ticked.
        await Sta.RunAsync(async () =>
        {
            var dialog = new ImportParquetDialog(new ParquetDataService(project), new PlateService(project), folder);
            try
            {
                dialog.ShowMessage = (_, _, _, _) => MessageBoxResult.Yes;
                dialog.PickFasta = () => null;
                await dialog.Loading;
                Assert.True(await LoadProject.UntilAsync(() => dialog.SelectedPlate != null), "The dialog did not load its plates.");
                await (Task)typeof(ImportParquetDialog).GetMethod("ValidateAndLoadParquetFileAsync", Private)!.Invoke(dialog, [orn])!;
                var counted = new TaskCompletionSource();
                typeof(ImportParquetDialog).GetField("_afterParallaxCountsForTest", Private)!
                    .SetValue(dialog, new Func<Task>(() => { counted.TrySetResult(); return Task.CompletedTask; }));
                ((CheckBox)dialog.FindName("ExcludeParallaxCheckBox")).IsChecked = true;
                await counted.Task;
                foreach (var run in dialog.RawFiles)
                    run.BiologicalCondition = "A";
                Assert.True(await (Task<bool>)typeof(ImportParquetDialog).GetMethod("WriteImportAsync", Private)!.Invoke(dialog, [])!);
            }
            finally
            {
                dialog.Close();
            }
        });
        var stored = (await new ParquetDataService(project).GetRawFilesAsync())
            .ToDictionary(r => r.RawFileName, r => (r.ProteinCount, r.PeptideCount));
        SqlitePools.Release(project);

        // Closed and opened again in the main window.
        var (opened, parallax) = await Sta.RunAsync(async () =>
        {
            MainWindow window = ProjectWindow.Create();
            try
            {
                await LoadProject.OpenAsync(window, project);
                var data = ProjectWindow.Field<MainControl>(window, "MainControlTab").LoadedData!;
                return (data.RawFileNames.ToDictionary(run => run, run => (data.ProteinCountPerFile[run], data.PeptideCountPerFile[run])),
                    data.DescribeParallax());
            }
            finally
            {
                window.Close();
            }
        });
        SqlitePools.Release(project);

        Assert.Equal(stored, opened);
        Assert.Equal("1 ID added by Parallax (excluded)", parallax);
    }
}
