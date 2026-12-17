using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Data.Sqlite;
using SCPBrowser.Models;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;
using SCPBrowser.Tests.Load;
using SCPBrowser.Tests.Views;

namespace SCPBrowser.Tests.State;

/// <summary>
/// The Parquet import dialog shows and writes one report at a time: a pick's preview is published whole and only when
/// it is the latest pick, a failed preview clears the pick, Browse is off while Import writes, and the runs written are
/// checked against the report they are read from. The dialog is built, never shown; its messages are answered through
/// its ShowMessage, and its picks and its import are the methods beneath Browse and Import.
/// </summary>
public sealed class ImportPreviewTests : IDisposable
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
    private readonly string _folder = TestData.NewScratchFolder("importpreview");
    private string Imports => Path.Combine(_folder, "imports");
    private string ProjectPath => Path.Combine(_folder, "project.db");

    public void Dispose()
    {
        try { Directory.Delete(_folder, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    /// <summary>A project with one plate, and in its imports folder report a (runs a1, a2) and report b (b1, b2, b3).</summary>
    private async Task<(string A, string B)> ProjectAsync()
    {
        Directory.CreateDirectory(Imports);
        string a = Path.Combine(Imports, "a.parquet"), b = Path.Combine(Imports, "b.parquet");
        await SyntheticReport.WriteAsync(a, [new("a1", "P1", "PEPTIDEA", 10), new("a2", "P1", "PEPTIDEA", 20)]);
        await SyntheticReport.WriteAsync(b, [new("b1", "P1", "PEPTIDEA", 1), new("b2", "P2", "PEPTIDEB", 2), new("b3", "P1", "PEPTIDEA", 3)]);
        await new ProjectDatabaseService(ProjectPath).CreateProjectAsync("preview", "");
        await new PlateService(ProjectPath).CreatePlateAsync(new PlateInfo { PlateName = "Plate 1" });
        SqlitePools.Release(ProjectPath);
        return (a, b);
    }

    private async Task<(ImportParquetDialog Dialog, List<string> Captions)> DialogAsync()
    {
        var captions = new List<string>();
        var dialog = new ImportParquetDialog(new ParquetDataService(ProjectPath), new PlateService(ProjectPath), _folder)
        {
            ShowMessage = (_, caption, _, _) =>
            {
                captions.Add(caption);
                return MessageBoxResult.OK;
            },
        };
        Assert.True(await LoadProject.UntilAsync(() => dialog.SelectedPlate != null), "The import dialog's plates did not load.");
        return (dialog, captions);
    }

    private static Task PickAsync(ImportParquetDialog dialog, string file) =>
        (Task)typeof(ImportParquetDialog).GetMethod("ValidateAndLoadParquetFileAsync", Private)!.Invoke(dialog, [file])!;

    private static T Field<T>(ImportParquetDialog dialog, string name) =>
        (T)typeof(ImportParquetDialog).GetField(name, Private)!.GetValue(dialog)!;

    private static string[] GridRuns(ImportParquetDialog dialog) => dialog.RawFiles.Select(r => r.RawFileName).OrderBy(r => r).ToArray();

    private static string? PickedFile(ImportParquetDialog dialog) =>
        (string?)typeof(ImportParquetDialog).GetField("_selectedParquetPath", Private)!.GetValue(dialog);

    /// <summary>
    /// Report a is picked; while its preview is still being read, report b is picked and taken. When a's preview ends
    /// it publishes nothing: the file, the grid and the run set the import checks are all b's.
    /// </summary>
    [Fact]
    public async Task APreviewThatEndsAfterALaterPickPublishesNothing()
    {
        var (a, b) = await ProjectAsync();
        string? picked = null, shownPath = null;
        string[] grid = [], previewRuns = [];

        await Sta.RunAsync(async () =>
        {
            var (dialog, _) = await DialogAsync();
            bool overtaken = false;
            typeof(ImportParquetDialog).GetField("_afterPreviewParsedForTest", Private)!.SetValue(dialog, new Func<string, Task>(async path =>
            {
                if (path == a && !overtaken)
                {
                    overtaken = true;
                    await PickAsync(dialog, b);   // Browse again while a's preview is being read
                }
            }));
            await PickAsync(dialog, a);
            picked = PickedFile(dialog);
            shownPath = ((TextBlock)dialog.FindName("FilePathTextBox")).Text;
            grid = GridRuns(dialog);
            previewRuns = Field<HashSet<string>>(dialog, "_previewRunNames").OrderBy(r => r).ToArray();
            dialog.Close();
        });

        Assert.Equal(b, picked);
        Assert.Equal(b, shownPath);
        Assert.Equal(["b1", "b2", "b3"], grid);
        Assert.Equal(["b1", "b2", "b3"], previewRuns);
    }

    /// <summary>Report a is picked, then a file that is not a report: the pick and the grid are cleared, Import is off.</summary>
    [Theory]
    [InlineData(true, "Preview Error")]
    [InlineData(false, "Validation Error")]
    public async Task AFailedPreviewClearsThePickAndTheGrid(bool fileExists, string expectedCaption)
    {
        var (a, _) = await ProjectAsync();
        string broken = Path.Combine(Imports, "broken.parquet");
        if (fileExists)
            File.WriteAllText(broken, "this is not a parquet file");
        List<string> captions = [];
        string? picked = "unset", shownPath = "unset";
        string[] gridBefore = [], gridAfter = [];
        bool importOn = true;

        await Sta.RunAsync(async () =>
        {
            var (dialog, recorded) = await DialogAsync();
            await PickAsync(dialog, a);
            gridBefore = GridRuns(dialog);
            await PickAsync(dialog, broken);
            captions = recorded;
            picked = PickedFile(dialog);
            shownPath = ((TextBlock)dialog.FindName("FilePathTextBox")).Text;
            gridAfter = GridRuns(dialog);
            importOn = ((Button)dialog.FindName("ImportButton")).IsEnabled;
            dialog.Close();
        });

        Assert.Equal(["a1", "a2"], gridBefore);
        Assert.Contains(expectedCaption, captions);
        Assert.Null(picked);
        Assert.Equal(string.Empty, shownPath);
        Assert.Empty(gridAfter);
        Assert.False(importOn);
    }

    /// <summary>
    /// Report a is imported. While the import writes, Browse is off and a pick of report b changes nothing: the
    /// project receives a's runs, and the dialog still shows a.
    /// </summary>
    [Fact]
    public async Task WhileTheImportWritesBrowseIsOffAndAPickChangesNothing()
    {
        var (a, b) = await ProjectAsync();
        bool written = false, browseOnDuringWrite = true, browseOnAfter = false;
        bool batchConditionOnDuringWrite = true, batchPlateOnDuringWrite = true;
        string? pickedAfter = null;
        string[] gridAfter = [];

        await Sta.RunAsync(async () =>
        {
            var (dialog, _) = await DialogAsync();
            await PickAsync(dialog, a);
            foreach (var run in dialog.RawFiles)
                run.BiologicalCondition = "A";
            Task? lateBrowse = null;
            typeof(ImportParquetDialog).GetField("_beforeImportCommitForTest", Private)!.SetValue(dialog, new Action(() =>
            {
                browseOnDuringWrite = ((Button)dialog.FindName("BrowseButton")).IsEnabled;
                batchConditionOnDuringWrite = ((ComboBox)dialog.FindName("BatchConditionComboBox")).IsEnabled;
                batchPlateOnDuringWrite = ((ComboBox)dialog.FindName("BatchPlateComboBox")).IsEnabled;
                lateBrowse = PickAsync(dialog, b);
            }));
            written = await (Task<bool>)typeof(ImportParquetDialog).GetMethod("ImportAsync", Private)!.Invoke(dialog, [])!;
            if (lateBrowse != null)
                await lateBrowse;
            pickedAfter = PickedFile(dialog);
            gridAfter = GridRuns(dialog);
            browseOnAfter = ((Button)dialog.FindName("BrowseButton")).IsEnabled;
            dialog.Close();
        });
        SqlitePools.Release(ProjectPath);

        Assert.True(written);
        Assert.False(browseOnDuringWrite);
        Assert.False(batchConditionOnDuringWrite);
        Assert.False(batchPlateOnDuringWrite);
        Assert.True(browseOnAfter);
        Assert.Equal(a, pickedAfter);
        Assert.Equal(["a1", "a2"], gridAfter);
        Assert.Equal(["a1", "a2"], StoredRuns());
    }

    /// <summary>The writer refuses a run list that is not its report's runs, before anything is written.</summary>
    [Fact]
    public async Task TheWriterRefusesRunsThatAreNotItsReports()
    {
        var (a, _) = await ProjectAsync();
        var plates = await new PlateService(ProjectPath).GetPlatesAsync();
        var runsOfB = new List<RawFileInfo>
        {
            new() { RawFileName = "b1", BiologicalCondition = "A", PlateId = plates[0].PlateId },
            new() { RawFileName = "b2", BiologicalCondition = "A", PlateId = plates[0].PlateId },
        };
        var import = new ParquetImportInfo
        {
            PlateId = plates[0].PlateId, FileName = "a.parquet", FileHash = "x", ImportTimestamp = DateTime.Now,
            CellCount = 2, ColumnMappingJson = "{}",
        };

        var refused = await Assert.ThrowsAsync<InvalidDataException>(() =>
            new ParquetDataService(ProjectPath).WriteImportAsync(import, runsOfB, a, replacedImportId: null));
        SqlitePools.Release(ProjectPath);

        Assert.Contains("a.parquet", refused.Message);
        Assert.Empty(StoredRuns());
        Assert.Equal(0L, Scalar("SELECT COUNT(*) FROM parquet_imports"));
    }

    [Fact]
    public async Task AReportRegeneratedWithTheSameRunsRequiresANewPreview()
    {
        var (a, _) = await ProjectAsync();
        await Sta.RunAsync(async () =>
        {
            var (dialog, captions) = await DialogAsync();
            await PickAsync(dialog, a);
            foreach (var run in dialog.RawFiles)
                run.BiologicalCondition = "A";

            await SyntheticReport.WriteAsync(a,
                [new("a1", "P2", "PEPTIDEB", 100), new("a2", "P1", "PEPTIDEA", 200)]);
            bool written = await (Task<bool>)typeof(ImportParquetDialog).GetMethod("ImportAsync", Private)!.Invoke(dialog, [])!;

            Assert.False(written);
            Assert.Contains("Report Changed", captions);
            Assert.Empty(GridRuns(dialog));
            dialog.Close();
        });
        SqlitePools.Release(ProjectPath);
        Assert.Empty(StoredRuns());
        Assert.Equal(0L, Scalar("SELECT COUNT(*) FROM parquet_imports"));
    }

    [Fact]
    public async Task APreviewThatFailsAfterCloseDoesNotShowAMessage()
    {
        var (a, _) = await ProjectAsync();
        await Sta.RunAsync(async () =>
        {
            var (dialog, captions) = await DialogAsync();
            typeof(ImportParquetDialog).GetField("_afterPreviewParsedForTest", Private)!.SetValue(dialog,
                new Func<string, Task>(_ =>
                {
                    dialog.Close();
                    return Task.FromException(new IOException("Late preview error"));
                }));

            await PickAsync(dialog, a);

            Assert.Empty(captions);
            Assert.Empty(GridRuns(dialog));
        });
    }

    private string[] StoredRuns()
    {
        using var connection = new SqliteConnection($"Data Source={ProjectPath};Mode=ReadOnly;Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT raw_file_name FROM raw_files ORDER BY raw_file_name";
        using var reader = command.ExecuteReader();
        var runs = new List<string>();
        while (reader.Read())
            runs.Add(reader.GetString(0));
        return runs.ToArray();
    }

    private long Scalar(string sql)
    {
        using var connection = new SqliteConnection($"Data Source={ProjectPath};Mode=ReadOnly;Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToInt64(command.ExecuteScalar());
    }
}
