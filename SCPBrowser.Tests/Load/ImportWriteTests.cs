using System.ComponentModel;
using System.Diagnostics;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Microsoft.Data.Sqlite;
using SCPBrowser.Models;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;
using SCPBrowser.Tests.State;
using SCPBrowser.Tests.Views;
using Xunit.Abstractions;

namespace SCPBrowser.Tests.Load;

/// <summary>
/// An import writes every positive value of its runs, read straight from the parsed matrix, and does it off the
/// caller's thread: a dialog that awaits it leaves the screen free while the rows are written.
/// </summary>
[Collection(RunsAloneCollection.Name)]
public sealed class ImportWriteTests : IDisposable
{
    private readonly string _folder = TestData.NewScratchFolder("importwrite");
    private readonly ITestOutputHelper _output;

    public ImportWriteTests(ITestOutputHelper output) => _output = output;

    public void Dispose()
    {
        try { Directory.Delete(_folder, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    /// <summary>A project with one plate and a report of <paramref name="runs"/> runs and <paramref name="proteins"/> protein groups, some values missing.</summary>
    private async Task<(string Project, string Report, List<RawFileInfo> Runs, int Plate)> ProjectAndReportAsync(int runs, int proteins)
    {
        string project = Path.Combine(_folder, "project.db");
        await new ProjectDatabaseService(project).CreateProjectAsync("import write", "");
        int plate = await new PlateService(project).CreatePlateAsync(new PlateInfo { PlateName = "Plate 1" });
        var rows = new List<ReportRow>();
        for (int r = 0; r < runs; r++)
            for (int p = 0; p < proteins; p++)
                if ((r + 3 * p) % 7 != 0)   // a gap in every seventh place
                    rows.Add(new ReportRow($"run{r:D4}", $"P{p:D5}", $"PEP{p:D5}K", 100.0 + 13 * r + p));
        string report = Path.Combine(_folder, "report.parquet");
        await SyntheticReport.WriteAsync(report, rows);
        var parsed = await new ParquetDataService().LoadParquetFileAsync(report, ColumnMapping.CreateDiannDefault());
        var runList = parsed.RawFileNames.Select(r => new RawFileInfo { RawFileName = r, PlateId = plate }).ToList();
        SqlitePools.Release(project);
        return (project, report, runList, plate);
    }

    private static ParquetImportInfo Import(int plate) => new()
    {
        PlateId = plate,
        FileName = "report.parquet",
        FileHash = "hash",
        ImportTimestamp = new DateTime(2026, 12, 17, 12, 0, 0),
    };

    /// <summary>The stored quantity rows as text (protein, run, median, mean, count), sorted.</summary>
    private static List<string> StoredRows(string project)
    {
        var rows = new List<string>();
        using var connection = new SqliteConnection($"Data Source={project};Pooling=False;Mode=ReadOnly");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT q.protein_id, rf.raw_file_name, q.median_intensity, q.mean_intensity, q.detection_count " +
                              "FROM protein_quant_summary q JOIN raw_files rf ON rf.raw_file_id = q.raw_file_id ORDER BY q.protein_id, rf.raw_file_name";
        using var reader = command.ExecuteReader();
        while (reader.Read())
            rows.Add(string.Join('|', Enumerable.Range(0, 5).Select(i => Convert.ToString(reader.GetValue(i), System.Globalization.CultureInfo.InvariantCulture))));
        return rows;
    }

    [Fact]
    public async Task AReportImportWritesEveryPositiveValueOfItsRuns()
    {
        var (project, report, runs, plate) = await ProjectAndReportAsync(runs: 12, proteins: 40);
        var parsed = await new ParquetDataService().LoadParquetFileAsync(report, ColumnMapping.CreateDiannDefault());

        await new ParquetDataService(project).WriteImportAsync(Import(plate), runs, report, replacedImportId: null);
        SqlitePools.Release(project);

        var expected = parsed.ProteinQuantMatrix
            .SelectMany(p => p.Value.Where(v => v.Value > 0).Select(v => (Protein: p.Key, Run: v.Key, v.Value)))
            .OrderBy(x => x.Protein, StringComparer.Ordinal).ThenBy(x => x.Run, StringComparer.Ordinal)
            .Select(x => string.Join('|', x.Protein, x.Run, Text(x.Value), Text(x.Value), "1"))
            .ToList();
        var stored = StoredRows(project);
        Assert.Equal(expected.Count, stored.Count);
        Assert.Equal(expected.Order(StringComparer.Ordinal), stored.Order(StringComparer.Ordinal));
        _output.WriteLine($"rows {stored.Count}, SHA-256 {Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', stored))))}");
    }

    [Fact]
    public async Task AReportImportKeepsQuantityInsertionOrderAndTypes()
    {
        var (project, report, runs, plate) = await ProjectAndReportAsync(runs: 2, proteins: 8);
        await SyntheticReport.WriteAsync(report,
            [new("run0001", "P1", "PEPTIDEA", 12), new("run0000", "P1", "PEPTIDEA", 34)]);

        await new ParquetDataService(project).WriteImportAsync(Import(plate), runs, report, replacedImportId: null);
        SqlitePools.Release(project);

        var rows = new List<string>();
        using var connection = new SqliteConnection($"Data Source={project};Pooling=False;Mode=ReadOnly");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT rf.raw_file_name, q.median_intensity, q.mean_intensity, q.detection_count,
                   typeof(q.protein_id), typeof(q.raw_file_id), typeof(q.median_intensity),
                   typeof(q.mean_intensity), typeof(q.detection_count)
            FROM protein_quant_summary q JOIN raw_files rf ON rf.raw_file_id = q.raw_file_id
            ORDER BY q.rowid
            """;
        using var reader = command.ExecuteReader();
        while (reader.Read())
            rows.Add(string.Join('|', Enumerable.Range(0, 9).Select(i =>
                Convert.ToString(reader.GetValue(i), System.Globalization.CultureInfo.InvariantCulture))));

        Assert.Equal([
            "run0000|34|34|1|text|integer|real|real|integer",
            "run0001|12|12|1|text|integer|real|real|integer",
        ], rows);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BackgroundWritesDoNotNotifyTheCallersRunRows(bool excel)
    {
        var (project, report, runs, plate) = await ProjectAndReportAsync(runs: 2, proteins: 8);
        string matrix = Path.Combine(_folder, "matrix.xlsx");
        GeneMatrixAnnotationTests.WriteMatrix(matrix, [["Genes", "x1.raw"], ["GENE1", 5.0]]);
        var matrixData = XlsxGeneMatrixParser.Parse(matrix);
        var matrixRun = new RawFileInfo { RawFileName = Assert.Single(matrixData.RawFileNames) };

        try
        {
            await Sta.RunAsync(async () =>
            {
                var dispatcher = Dispatcher.CurrentDispatcher;
                foreach (var row in runs.Append(matrixRun))
                    row.PropertyChanged += (_, _) => dispatcher.VerifyAccess();

                var service = new ParquetDataService(project);
                if (excel)
                    await GeneMatrixImport.ImportAsync(service, _folder, matrix, matrixData, [matrixRun], plate);
                else
                    await service.WriteImportAsync(Import(plate), runs, report, replacedImportId: null);
            });
        }
        finally
        {
            SqlitePools.Release(project);
        }

        Assert.NotEmpty(StoredRows(project));
    }

    private static string Text(double value) => Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture)!;

    /// <summary>Sets the hook that runs just before an import writes its quantity rows; null clears it.</summary>
    private static void BeforeQuantityRows(Action? hook) =>
        typeof(ParquetDataService).GetField("_beforeQuantityRowsForTest", BindingFlags.Static | BindingFlags.NonPublic)!.SetValue(null, hook);

    [Fact]
    public async Task BothImportsWriteTheirRowsOffTheCallersThreadAndCommitOnIt()
    {
        var (project, report, runs, plate) = await ProjectAndReportAsync(runs: 6, proteins: 20);
        string matrix = Path.Combine(_folder, "matrix.xlsx");
        GeneMatrixAnnotationTests.WriteMatrix(matrix, [["Genes", @"C:\data\A549\x1.raw"], ["GENE1", 5.0]]);

        int caller = -1, reportRows = -1, reportCommit = -1, matrixRows = -1;
        try
        {
            await Sta.RunAsync(async () =>
            {
                caller = Environment.CurrentManagedThreadId;
                BeforeQuantityRows(() => reportRows = Environment.CurrentManagedThreadId);
                await new ParquetDataService(project).WriteImportAsync(Import(plate), runs, report, replacedImportId: null,
                    beforeCommit: () => { reportCommit = Environment.CurrentManagedThreadId; return Task.CompletedTask; });

                BeforeQuantityRows(() => matrixRows = Environment.CurrentManagedThreadId);
                var data = XlsxGeneMatrixParser.Parse(matrix);
                await GeneMatrixImport.ImportAsync(new ParquetDataService(project), _folder, matrix, data,
                    [new RawFileInfo { RawFileName = "x1.raw" }], plate);
            });
        }
        finally
        {
            BeforeQuantityRows(null);
            SqlitePools.Release(project);
        }

        Assert.NotEqual(-1, reportRows);
        Assert.NotEqual(caller, reportRows);
        Assert.NotEqual(-1, matrixRows);
        Assert.NotEqual(caller, matrixRows);
        // The commit callback (the dialog puts the new file in place there) still runs on the caller's thread.
        Assert.Equal(caller, reportCommit);
    }

    [Fact]
    public async Task TheExcelDialogWaitsForTheWriteBeforeItCanClose()
    {
        string project = Path.Combine(_folder, "project.db");
        await new ProjectDatabaseService(project).CreateProjectAsync("Excel dialog write", "");
        string matrix = Path.Combine(_folder, "matrix.xlsx");
        GeneMatrixAnnotationTests.WriteMatrix(matrix, [["Genes", "x1.raw"], ["GENE1", 5.0]]);
        var data = XlsxGeneMatrixParser.Parse(matrix);
        var writing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        BeforeQuantityRows(() =>
        {
            writing.SetResult();
            if (!release.Wait(TimeSpan.FromSeconds(15)))
                throw new TimeoutException("The test did not release the import.");
        });
        try
        {
            await Sta.RunAsync(async () =>
            {
                var dialog = new ImportGeneMatrixDialog(new ParquetDataService(project), new PlateService(project), _folder);
                var type = typeof(ImportGeneMatrixDialog);
                const BindingFlags instance = BindingFlags.NonPublic | BindingFlags.Instance;
                type.GetField("_selectedFilePath", instance)!.SetValue(dialog, matrix);
                type.GetField("_parsedData", instance)!.SetValue(dialog, data);
                type.GetMethod("PopulateGrid", instance)!.Invoke(dialog, [data]);
                var import = (Button)dialog.FindName("ImportButton");
                import.IsEnabled = true;
                var write = (Task<bool>)type.GetMethod("ImportAsync", instance)!.Invoke(dialog, [null])!;

                try
                {
                    await writing.Task.WaitAsync(TimeSpan.FromSeconds(15));
                    var closing = new CancelEventArgs();
                    type.GetMethod("OnClosing", instance)!.Invoke(dialog, [closing]);
                    Assert.True(closing.Cancel);
                    Assert.False(((Button)dialog.FindName("BrowseButton")).IsEnabled);
                    Assert.False(((DataGrid)dialog.FindName("RawFilesDataGrid")).IsEnabled);
                    Assert.False(((Button)dialog.FindName("CancelButton")).IsEnabled);
                    Assert.False(import.IsEnabled);
                    type.GetMethod("Cancel_Click", instance)!.Invoke(dialog, [dialog, new RoutedEventArgs()]);
                }
                finally
                {
                    release.Set();
                    try { Assert.True(await write); }
                    finally { dialog.Close(); }
                }
            });
        }
        finally
        {
            BeforeQuantityRows(null);
            SqlitePools.Release(project);
        }
        Assert.Single(StoredRows(project));
    }

    /// <summary>
    /// The longest the screen's thread is held while a large report is imported from it, and the import's time: a
    /// dispatcher operation is queued every 10 ms during the import and the largest gap between two of them is taken.
    /// </summary>
    [BenchmarkFact]
    public async Task TheScreenStaysFreeWhileALargeReportIsWritten()
    {
        var (project, report, runs, plate) = await ProjectAndReportAsync(runs: 300, proteins: 1000);
        double longestGap = 0, total = 0;
        await Sta.RunAsync(async () =>
        {
            var clock = Stopwatch.StartNew();
            var write = new ParquetDataService(project).WriteImportAsync(Import(plate), runs, report, replacedImportId: null);
            double last = clock.Elapsed.TotalMilliseconds;
            bool done;
            do
            {
                await Task.Delay(10);
                await Dispatcher.CurrentDispatcher.InvokeAsync(() => { }, DispatcherPriority.Background);
                // Measured each time the screen's thread gets back to this loop, the last time included: a write that
                // holds the thread ends before the loop runs again, and that wait is the hold.
                done = write.IsCompleted;
                double now = clock.Elapsed.TotalMilliseconds;
                longestGap = Math.Max(longestGap, now - last);
                last = now;
            }
            while (!done);
            await write;
            total = clock.Elapsed.TotalMilliseconds;
        });
        SqlitePools.Release(project);
        _output.WriteLine($"import of {StoredRows(project).Count} rows: {total:F0} ms; longest hold of the screen's thread: {longestGap:F0} ms");
    }
}
