using System.Reflection;
using System.Windows;
using Microsoft.Data.Sqlite;
using SCPBrowser.Models;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;
using SCPBrowser.Tests.Load;
using SCPBrowser.Tests.Views;

namespace SCPBrowser.Tests.Orion;

/// <summary>
/// A project takes one search engine's results: an Orion result picked for a DIA-NN project, or a DIA-NN report for
/// an Orion project, is refused when it is picked, with a message that names both engines and suggests a new project,
/// and nothing is written, no row and no file. An import of the other engine that reaches the project after a pick
/// stops the write the same way. The import dialog is built, never shown; its messages are answered through
/// <see cref="ImportParquetDialog.ShowMessage"/>.
/// </summary>
public sealed class OneEnginePerProjectTests
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

    private sealed record Project(string Folder, string Path, int PlateId);

    /// <summary>A project with one plate and, when <paramref name="engine"/> is given, an import of runs r1 and r2 recorded as that engine's.</summary>
    private static async Task<Project> ProjectAsync(string? engine)
    {
        string folder = TestData.NewScratchFolder("one-engine");
        Directory.CreateDirectory(Path.Combine(folder, "imports"));
        string path = Path.Combine(folder, "project.db");
        await new ProjectDatabaseService(path).CreateProjectAsync("one engine", "");
        int plate = await new PlateService(path).CreatePlateAsync(new PlateInfo { PlateName = "Plate 1" });
        if (engine != null)
        {
            var service = new ParquetDataService(path);
            int import = await service.InsertParquetImportAsync(new ParquetImportInfo
            {
                PlateId = plate, FileName = engine == SearchEngines.Orion ? "earlier.orn" : "earlier.parquet",
                FileHash = Guid.NewGuid().ToString("N"), ImportTimestamp = DateTime.Now, Engine = engine,
            });
            await service.InsertRawFilesAsync(import,
                [new RawFileInfo { RawFileName = "r1", PlateId = plate }, new RawFileInfo { RawFileName = "r2", PlateId = plate }]);
        }
        SqlitePools.Release(path);
        return new Project(folder, path, plate);
    }

    /// <summary>The number of rows of every table of the project, by table name.</summary>
    private static Dictionary<string, long> RowCounts(string project)
    {
        var counts = new Dictionary<string, long>();
        using (var connection = new SqliteConnection($"Data Source={project};Mode=ReadOnly;Pooling=False"))
        {
            connection.Open();
            var tables = new List<string>();
            using (var list = connection.CreateCommand())
            {
                list.CommandText = "SELECT name FROM sqlite_master WHERE type = 'table' ORDER BY name";
                using var reader = list.ExecuteReader();
                while (reader.Read())
                    tables.Add(reader.GetString(0));
            }
            foreach (string table in tables)
            {
                using var count = connection.CreateCommand();
                count.CommandText = $"SELECT COUNT(*) FROM \"{table}\"";
                counts[table] = (long)count.ExecuteScalar()!;
            }
        }
        return counts;
    }

    /// <summary>The project folder's files, relative to it.</summary>
    private static List<string> Files(Project p) =>
        Directory.GetFiles(p.Folder, "*", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(p.Folder, f)).Order().ToList();

    /// <summary>The dialog on the project (not shown), with <paramref name="file"/> picked as Browse picks; Yes to every question.</summary>
    private static async Task<(ImportParquetDialog Dialog, List<(string Caption, string Text)> Messages)> PickAsync(Project p, string file)
    {
        var messages = new List<(string, string)>();
        var dialog = await Sta.RunAsync(async () =>
        {
            var d = new ImportParquetDialog(new ParquetDataService(p.Path), new PlateService(p.Path), p.Folder);
            d.ShowMessage = (text, caption, _, _) => { messages.Add((caption, text)); return MessageBoxResult.Yes; };
            Assert.True(await LoadProject.UntilAsync(() => d.SelectedPlate != null), "The dialog did not load its plates.");
            await (Task)typeof(ImportParquetDialog).GetMethod("ValidateAndLoadParquetFileAsync", Private)!.Invoke(d, [file])!;
            return d;
        });
        return (dialog, messages);
    }

    private static async Task<string> DiannReportAsync()
    {
        string report = Path.Combine(TestData.NewScratchFolder("one-engine-report"), "report.parquet");
        await SyntheticReport.WriteAsync(report, [new("r3", "P1", "PEPTIDEA", 100), new("r4", "P1", "PEPTIDEA", 200)]);
        return report;
    }

    [Fact]
    public async Task AnOrionResultPickedForADiannProjectIsRefusedAndNothingIsWritten()
    {
        var project = await ProjectAsync(SearchEngines.DiaNn);
        string orion = Path.Combine(TestData.NewScratchFolder("one-engine-orn"), "cells.orn");
        OrnFixture.Write(orion);
        var rows = RowCounts(project.Path);
        var files = Files(project);

        var (dialog, messages) = await PickAsync(project, orion);

        Assert.Equal([(OneEnginePerProject.Caption,
            "This project holds DIA-NN results, and cells.orn is an Orion result.\n\n" +
            "A project takes the results of one search engine only: DIA-NN and Orion quantities are not comparable, " +
            "and the classifier would mix them.\n\nCreate a new project for the Orion result.")], messages);
        Assert.Equal(0, Sta.Run(() => dialog.RawFiles.Count));
        Assert.Equal(rows, RowCounts(project.Path));
        Assert.Equal(files, Files(project));
        Sta.Run(dialog.Close);
    }

    [Fact]
    public async Task ADiannReportPickedForAnOrionProjectIsRefusedAndNothingIsWritten()
    {
        var project = await ProjectAsync(SearchEngines.Orion);
        string report = await DiannReportAsync();
        var rows = RowCounts(project.Path);
        var files = Files(project);

        var (dialog, messages) = await PickAsync(project, report);

        Assert.Equal([(OneEnginePerProject.Caption,
            "This project holds Orion results, and report.parquet is a DIA-NN result.\n\n" +
            "A project takes the results of one search engine only: Orion and DIA-NN quantities are not comparable, " +
            "and the classifier would mix them.\n\nCreate a new project for the DIA-NN result.")], messages);
        Assert.Equal(0, Sta.Run(() => dialog.RawFiles.Count));
        Assert.Equal(rows, RowCounts(project.Path));
        Assert.Equal(files, Files(project));
        Sta.Run(dialog.Close);
    }

    [Fact]
    public async Task AnOrionImportThatArrivesAfterADiannPickStopsItsWrite()
    {
        var project = await ProjectAsync(engine: null);
        string report = await DiannReportAsync();
        var (dialog, messages) = await PickAsync(project, report);
        Assert.Equal(["File Not in Imports Folder"], messages.Select(m => m.Caption));
        Assert.Equal(2, Sta.Run(() => dialog.RawFiles.Count));

        // Another import, of Orion's, reaches the project before Import is pressed.
        var service = new ParquetDataService(project.Path);
        await service.InsertParquetImportAsync(new ParquetImportInfo
        {
            PlateId = project.PlateId, FileName = "cells.orn", FileHash = "orion", ImportTimestamp = DateTime.Now, Engine = SearchEngines.Orion,
        });
        SqlitePools.Release(project.Path);
        var rows = RowCounts(project.Path);
        var files = Files(project);

        bool written = await Sta.RunAsync(async () =>
        {
            foreach (var run in dialog.RawFiles)
                run.BiologicalCondition = "A";
            return await (Task<bool>)typeof(ImportParquetDialog).GetMethod("WriteImportAsync", Private)!.Invoke(dialog, [])!;
        });

        Assert.False(written);
        Assert.Equal(OneEnginePerProject.Caption, messages[^1].Caption);
        Assert.StartsWith("This project holds Orion results, and report.parquet is a DIA-NN result.", messages[^1].Text);
        Assert.Equal(rows, RowCounts(project.Path));
        Assert.Equal(files, Files(project));
        Sta.Run(dialog.Close);
    }

    [Fact]
    public void AProjectWithNoImportOrTheSameEnginesImportsTakesTheResult()
    {
        Assert.Null(OneEnginePerProject.Refusal([], SearchEngines.Orion, "cells.orn"));
        Assert.Null(OneEnginePerProject.Refusal([SearchEngines.Orion, SearchEngines.Orion], SearchEngines.Orion, "cells.orn"));
        Assert.Null(OneEnginePerProject.Refusal([SearchEngines.DiaNn], SearchEngines.DiaNn, "report.parquet"));
        Assert.NotNull(OneEnginePerProject.Refusal([SearchEngines.DiaNn, SearchEngines.Orion], SearchEngines.Orion, "cells.orn"));
    }
}
