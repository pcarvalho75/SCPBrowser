using System.Reflection;
using SCPBrowser.Controls;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;
using SCPBrowser.Tests.Load;

namespace SCPBrowser.Tests.State;

/// <summary>
/// Every route that reads a project's imports finds them the same way and says when the files are gone: the project
/// open, the reload, the refresh after an import, and the coverage panel, which takes the imports the load found and
/// reports nothing itself. The imports folder is removed whole, so the report's offer to open it finds no folder and
/// opens nothing on the desktop. The window is hidden; its message boxes are recorded.
/// </summary>
[Collection(TimingLogCollection.Name)] // serial with the other tests that open the main window
public sealed class ImportResolutionTests : IDisposable
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
    private readonly string _folder = TestData.NewScratchFolder("importresolution");

    public void Dispose()
    {
        try { Directory.Delete(_folder, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private string Imports => Path.Combine(_folder, "imports");

    /// <summary>The two-plate project, with a search database so the coverage panel is set up when the project loads.</summary>
    private async Task<string> ProjectAsync(string? folder = null)
    {
        folder ??= _folder;
        Directory.CreateDirectory(folder);
        string project = await LoadProject.CreateTwoPlateProjectAsync(folder);
        string fasta = Path.Combine(folder, "search.fasta");
        File.WriteAllLines(fasta, [">sp|P0000|PROT_HUMAN A protein", "MPEPTIDEKPEPTIDEK"]);
        await new ProjectDatabaseService(project).SetSettingAsync("fasta_path", fasta);
        SqlitePools.Release(project);
        return project;
    }

    private static Task Call(MainWindow window, string method) =>
        (Task)typeof(MainWindow).GetMethod(method, Private | BindingFlags.Public)!.Invoke(window, [])!;

    private static string? PartialNote(MainWindow window) =>
        (string?)typeof(MainWindow).GetField("_partialDataNote", Private)!.GetValue(window);

    private static List<string>? CoveragePaths(MainWindow window)
    {
        var explorer = ProjectWindow.Field<PeptideTicControl>(window, "PeptideTicTab");
        var panel = typeof(PeptideTicControl).GetField("ProteinCoveragePanel", Private)!.GetValue(explorer);
        return (List<string>?)typeof(ProteinCoverageControl).GetField("_parquetPaths", Private)!.GetValue(panel);
    }

    [Fact]
    public async Task AnOpenWithItsImportsGoneSaysSoAndLoadsNothing()
    {
        string project = await ProjectAsync();
        Directory.Delete(Imports, recursive: true);
        var captions = new List<string>();
        string? note = null;
        int runsLoaded = -1;

        await Sta.RunAsync(async () =>
        {
            MainWindow window = ProjectWindow.Create();
            void OnMessage(AppMessage message) => captions.Add(message.Caption);
            AppMessageBox.Recorded += OnMessage;   // raised on this thread, so only this test's messages
            try
            {
                await ProjectWindow.OpenAsync(window, project);
                note = PartialNote(window);
                runsLoaded = ProjectWindow.Field<MainControl>(window, "MainControlTab").LoadedData?.RawFileNames.Count ?? 0;
            }
            finally
            {
                AppMessageBox.Recorded -= OnMessage;
                window.Close();
            }
        });
        SqlitePools.Release(project);

        // The missing files, the folder that is gone too, then the load that found nothing to show.
        Assert.Equal(["Data Files Missing", "Folder Not Found", "No Data Available"], captions);
        Assert.Equal("PARTIAL DATA (0 of 1 imports)", note);
        Assert.Equal(0, runsLoaded);
    }

    [Fact]
    public async Task AReloadAndTheRefreshAfterAnImportSayWhenTheImportsAreGone()
    {
        string project = await ProjectAsync();
        var reloadCaptions = new List<string>();
        var refreshCaptions = new List<string>();
        string? noteBefore = "unset", noteAfter = null, noteAfterRemovingRecord = null;

        await Sta.RunAsync(async () =>
        {
            MainWindow window = ProjectWindow.Create();
            var captions = reloadCaptions;
            void OnMessage(AppMessage message) => captions.Add(message.Caption);
            try
            {
                await LoadProject.OpenAsync(window, project);
                noteBefore = PartialNote(window);
                SqlitePools.Release(project);
                Directory.Delete(Imports, recursive: true);

                AppMessageBox.Recorded += OnMessage;   // raised on this thread, so only this test's messages
                await Call(window, "ReloadProjectDataAsync");
                captions = refreshCaptions;
                await Call(window, "RefreshAfterImportAsync");
                noteAfter = PartialNote(window);

                // If the registered import is removed before a refresh, the old post-import path keeps the load's note.
                var imports = new ParquetDataService(project);
                var importId = await imports.GetMostRecentImportIdAsync();
                Assert.NotNull(importId);
                await imports.DeleteParquetImportByIdAsync(importId.Value);
                await Call(window, "RefreshAfterImportAsync");
                noteAfterRemovingRecord = PartialNote(window);
            }
            finally
            {
                AppMessageBox.Recorded -= OnMessage;
                window.Close();
            }
        });
        SqlitePools.Release(project);

        Assert.Null(noteBefore);
        Assert.Equal(["Data Files Missing", "Folder Not Found", "No Data Available"], reloadCaptions);
        Assert.Equal(["Data Files Missing", "Folder Not Found"], refreshCaptions);
        Assert.Equal("PARTIAL DATA (0 of 1 imports)", noteAfter);
        Assert.Equal(noteAfter, noteAfterRemovingRecord);
    }

    [Fact]
    public async Task TheCoveragePanelTakesTheImportsTheLoadFoundAndReportsNothingItself()
    {
        string project = await ProjectAsync();
        var captions = new List<string>();
        List<string>? pathsAfterOpen = null, pathsWithImportsGone = null;

        await Sta.RunAsync(async () =>
        {
            MainWindow window = ProjectWindow.Create();
            void OnMessage(AppMessage message) => captions.Add(message.Caption);
            try
            {
                await LoadProject.OpenAsync(window, project);
                pathsAfterOpen = CoveragePaths(window)?.ToList();
                SqlitePools.Release(project);
                Directory.Delete(Imports, recursive: true);

                AppMessageBox.Recorded += OnMessage;   // raised on this thread, so only this test's messages
                await Call(window, "InitializeProteinCoverageAsync");
                pathsWithImportsGone = CoveragePaths(window)?.ToList();
            }
            finally
            {
                AppMessageBox.Recorded -= OnMessage;
                window.Close();
            }
        });
        SqlitePools.Release(project);

        Assert.Equal([Path.Combine(_folder, "imports", "report.parquet")], pathsAfterOpen);
        Assert.Equal([], pathsWithImportsGone);
        Assert.Empty(captions);
    }

    [Fact]
    public async Task CoverageFromThePreviousProjectCannotReplaceTheCurrentCoverage()
    {
        string firstFolder = Path.Combine(_folder, "first");
        string secondFolder = Path.Combine(_folder, "second");
        string first = await ProjectAsync(firstFolder);
        string second = await ProjectAsync(secondFolder);
        string oldReport = Path.Combine(firstFolder, "imports", "report.parquet");
        string newReport = Path.Combine(secondFolder, "imports", "report.parquet");

        await Sta.RunAsync(async () =>
        {
            MainWindow window = ProjectWindow.Create();
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Task? oldCoverage = null;
            try
            {
                await LoadProject.OpenAsync(window, first);
                typeof(MainWindow).GetField("_importFileExistsAsync", Private)!.SetValue(window,
                    new Func<string, Task<bool>>(async path =>
                    {
                        if (path == oldReport)
                        {
                            entered.TrySetResult();
                            await release.Task;
                        }
                        return File.Exists(path);
                    }));

                oldCoverage = Call(window, "InitializeProteinCoverageAsync");
                await entered.Task.WaitAsync(TimeSpan.FromSeconds(15));
                await LoadProject.OpenAsync(window, second);
                Assert.Equal([newReport], CoveragePaths(window));

                release.SetResult();
                await oldCoverage;
                Assert.Equal([newReport], CoveragePaths(window));
            }
            finally
            {
                release.TrySetResult();
                if (oldCoverage != null)
                    await oldCoverage;
                window.Close();
            }
        });
        SqlitePools.Release(first);
        SqlitePools.Release(second);
    }
}
