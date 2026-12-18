using System.Reflection;
using System.Windows;
using Microsoft.Data.Sqlite;
using SCPBrowser.Models;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;
using SCPBrowser.Tests.State;
using SCPBrowser.Tests.Views;

namespace SCPBrowser.Tests.Load;

/// <summary>
/// An Excel gene-matrix import is written in one transaction with the plate it makes: a failure leaves nothing of it in
/// the project and never touches another import, even one that names the same file.
/// </summary>
public sealed class GeneMatrixImportTests : IDisposable
{
    private readonly string _folder = TestData.NewScratchFolder("genematriximport");

    public void Dispose()
    {
        try { Directory.Delete(_folder, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private static void Execute(string project, string sql)
    {
        using var connection = new SqliteConnection($"Data Source={project};Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    /// <summary>Every row of the tables an import writes, as text, table by table.</summary>
    private static List<string> ImportTables(string project)
    {
        var rows = new List<string>();
        using var connection = new SqliteConnection($"Data Source={project};Pooling=False");
        connection.Open();
        foreach (var (table, sql) in new[]
        {
            ("plate", "SELECT plate_id, plate_name FROM plates ORDER BY plate_id"),
            ("import", "SELECT import_id, plate_id, file_name FROM parquet_imports ORDER BY import_id"),
            ("run", "SELECT raw_file_id, import_id, raw_file_name, plate_id FROM raw_files ORDER BY raw_file_id"),
            ("quantity", "SELECT protein_id, raw_file_id, median_intensity FROM protein_quant_summary ORDER BY raw_file_id, protein_id"),
        })
        {
            using var command = connection.CreateCommand();
            command.CommandText = sql;
            using var reader = command.ExecuteReader();
            while (reader.Read())
                rows.Add(table + " " + string.Join("|", Enumerable.Range(0, reader.FieldCount).Select(i => Convert.ToString(reader.GetValue(i), System.Globalization.CultureInfo.InvariantCulture))));
        }
        return rows;
    }

    /// <summary>
    /// A project with one plate and an earlier import named matrix.xlsx whose file is no longer in the imports folder: two
    /// runs, s1.raw and s2.raw, with one quantity each. Run names are unique, as opening a project makes them.
    /// </summary>
    private async Task<(string Project, int Plate)> ProjectWithAnEarlierImportAsync()
    {
        string project = Path.Combine(_folder, "project.db");
        await new ProjectDatabaseService(project).CreateProjectAsync("gene matrix", "");
        int plate = await new PlateService(project).CreatePlateAsync(new PlateInfo { PlateName = "Plate 1" });
        var runs = await SyntheticReport.StoreImportAsync(project, "matrix.xlsx", plate,
            new Dictionary<string, int> { ["s1.raw"] = plate, ["s2.raw"] = plate });
        foreach (var run in runs)
            Execute(project, $"INSERT INTO protein_quant_summary (protein_id, raw_file_id, median_intensity, mean_intensity, detection_count) VALUES ('GENE1', {run.RawFileId}, 5, 5, 1)");
        Execute(project, "CREATE UNIQUE INDEX IF NOT EXISTS idx_raw_files_name_unique ON raw_files(raw_file_name)");
        SqlitePools.Release(project);
        return (project, plate);
    }

    /// <summary>A gene matrix named matrix.xlsx, outside the project, with the given samples (each in folder A549).</summary>
    private string MatrixFile(params string[] samples)
    {
        string source = Path.Combine(_folder, "source");
        Directory.CreateDirectory(source);
        string path = Path.Combine(source, "matrix.xlsx");
        File.Delete(path);
        var header = new List<object?> { "Genes" };
        header.AddRange(samples.Select(s => (object?)$@"C:\data\A549\{s}"));
        GeneMatrixAnnotationTests.WriteMatrix(path,
        [
            header,
            new List<object?> { "GENE1" }.Concat(samples.Select((_, i) => (object?)(100.0 * (i + 1)))).ToList(),
            new List<object?> { "GENE2" }.Concat(samples.Select((_, i) => (object?)(i == 0 ? null : 7.0))).ToList(),
        ]);
        return path;
    }

    /// <summary>
    /// An error another test class raises meanwhile on the shared dispatcher, in a flow of its own (Views/MatrixContaminantTests
    /// raises this one when it makes the contaminants' save fail).
    /// </summary>
    private static Task AnotherTestRaisesAnErrorAsync()
    {
        using (ExecutionContext.SuppressFlow())
            return Task.Run(() => Sta.Run(() => AppMessageBox.Show("The contaminants could not be saved in the project: disk full",
                "Apply Contaminants", MessageBoxButton.OK, MessageBoxImage.Error)));
    }

    [Fact]
    public async Task AnImportThatFailsMidwayLeavesTheEarlierImportOfItsFileNameAndNoPlate()
    {
        using var ownMessages = TestMessages.Start();
        var (project, _) = await ProjectWithAnEarlierImportAsync();
        // Its first sample has the name of a run already in the project: the run rows cannot be written.
        string source = MatrixFile("s1.raw", "s3.raw");
        var before = ImportTables(project);

        List<string> problems = [];
        await Sta.RunAsync(async () =>
        {
            const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
            var dialog = new ImportGeneMatrixDialog(new ParquetDataService(project), new PlateService(project), _folder);
            try
            {
                // As after Browse: the file picked and read, its samples in the grid; no plate chosen, so one is made.
                var data = XlsxGeneMatrixParser.Parse(source);
                typeof(ImportGeneMatrixDialog).GetField("_selectedFilePath", Private)!.SetValue(dialog, source);
                typeof(ImportGeneMatrixDialog).GetField("_parsedData", Private)!.SetValue(dialog, data);
                typeof(ImportGeneMatrixDialog).GetMethod("PopulateGrid", Private)!.Invoke(dialog, [data]);

                int seen = ownMessages.Count;
                typeof(ImportGeneMatrixDialog).GetMethod("Import_Click", Private)!.Invoke(dialog, [dialog, new RoutedEventArgs()]);
                await AnotherTestRaisesAnErrorAsync();
                Assert.True(await LoadProject.UntilAsync(() => ownMessages.Count > seen), "The import did not end.");
                problems = ownMessages.Skip(seen).Select(m => $"{m.Caption}: {m.Text.Split('\n')[0]}").ToList();
            }
            finally
            {
                dialog.Close();
            }
        });
        SqlitePools.Release(project);

        Assert.Equal(["Import: Import failed:"], problems);
        // The earlier import, its runs and quantities are as they were, and no plate, import or run of the failed one is left.
        Assert.Equal(before, ImportTables(project));
        Assert.Empty(Directory.Exists(Path.Combine(_folder, "imports")) ? Directory.GetFiles(Path.Combine(_folder, "imports")) : Array.Empty<string>());
    }

    [Fact]
    public async Task AnImportIsWrittenWholeUnderANameNoOtherImportHas()
    {
        var (project, plate) = await ProjectWithAnEarlierImportAsync();
        string source = MatrixFile("s3.raw", "s4.raw");
        var before = ImportTables(project);
        var data = XlsxGeneMatrixParser.Parse(source);
        var runs = data.RawFileNames.Select(r => new RawFileInfo { RawFileName = r, BiologicalCondition = "A549",
            ProteinCount = data.ProteinCountPerFile[r], PeptideCount = data.PeptideCountPerFile[r], TotalIonCurrent = data.TotalIonCurrentPerFile[r] }).ToList();

        // No plate chosen: one is made, named after the file.
        int importId = await GeneMatrixImport.ImportAsync(new ParquetDataService(project), _folder, source, data, runs, plateId: null);
        SqlitePools.Release(project);

        var added = ImportTables(project).Except(before).ToList();
        int newPlate = plate + 1;
        Assert.Equal([$"plate {newPlate}|matrix", $"import {importId}|{newPlate}|matrix_1.xlsx"],
            added.Where(r => r.StartsWith("plate ") || r.StartsWith("import ")));
        // The earlier import keeps matrix.xlsx; the new file sits beside it under the name its import gives.
        Assert.True(File.Exists(Path.Combine(_folder, "imports", "matrix_1.xlsx")));
        Assert.False(File.Exists(Path.Combine(_folder, "imports", "matrix.xlsx")));
        // Each run on the new plate, and one quantity per gene and run with a value above 0, as the matrix holds it.
        Assert.Equal(["s3.raw", "s4.raw"], added.Where(r => r.StartsWith("run ")).Select(r => r.Split('|')[2]));
        Assert.All(added.Where(r => r.StartsWith("run ")), r => Assert.Equal(newPlate.ToString(), r.Split('|')[3]));
        Assert.Equal(["GENE1|100", "GENE1|200", "GENE2|7"],
            added.Where(r => r.StartsWith("quantity ")).Select(r => r["quantity ".Length..].Split('|')).Select(f => $"{f[0]}|{f[2]}").Order());

        // A plate chosen: no plate is made, and the runs go to it.
        string other = MatrixFile("s5.raw");
        var otherData = XlsxGeneMatrixParser.Parse(other);
        var otherRuns = otherData.RawFileNames.Select(r => new RawFileInfo { RawFileName = r }).ToList();
        await GeneMatrixImport.ImportAsync(new ParquetDataService(project), _folder, other, otherData, otherRuns, plateId: plate);
        SqlitePools.Release(project);
        var after = ImportTables(project);
        Assert.Equal(2, after.Count(r => r.StartsWith("plate ")));
        Assert.Contains(after, r => r.StartsWith("run ") && r.Split('|')[2] == "s5.raw" && r.Split('|')[3] == plate.ToString());
    }
}
