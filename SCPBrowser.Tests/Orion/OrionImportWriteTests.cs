using System.Reflection;
using Microsoft.Data.Sqlite;
using SCPBrowser.Models;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;

namespace SCPBrowser.Tests.Orion;

/// <summary>
/// An Orion result goes into the project's imports folder as a report does: copied beside its final name under a name
/// the package still opens, read from there, recorded with its engine and hash in one transaction, and put in place just
/// before the commit. The same file again is recognised by its hash, and a failure halfway leaves no row and no file.
/// </summary>
[Collection(RunsAloneCollection.Name)] // sets the writer's static test hook
public sealed class OrionImportWriteTests : IDisposable
{
    private readonly ScratchFolder _scratch = TestData.Scratch("orionwrite");

    public void Dispose() => _scratch.Dispose();

    private sealed record Setup(string Project, string Imports, string Source, string Target, int Plate);

    private async Task<Setup> SetupAsync()
    {
        string folder = Path.Combine(_scratch.Path, "project");
        string imports = Path.Combine(folder, "imports");
        Directory.CreateDirectory(imports);
        string project = Path.Combine(folder, "project.db");
        await new ProjectDatabaseService(project).CreateProjectAsync("orion", "");
        int plate = await new PlateService(project).CreatePlateAsync(new PlateInfo { PlateName = "Plate 1" });
        string source = Path.Combine(_scratch.Path, "cells.orn");
        OrnFixture.Write(source);
        SqlitePools.Release(project);
        return new Setup(project, imports, source, Path.Combine(imports, "cells.orn"), plate);
    }

    private static ParquetImportInfo Record(Setup setup, string hash) => new()
    {
        PlateId = setup.Plate, FileName = "cells.orn", FileHash = hash, ImportTimestamp = new DateTime(2026, 12, 18, 11, 0, 0),
        CellCount = OrnFixture.Runs.Count, ColumnMappingJson = "{}", Engine = SearchEngines.Orion,
    };

    private static List<RawFileInfo> Runs(Setup setup) =>
        OrnFixture.Runs.Select(run => new RawFileInfo { RawFileName = run, PlateId = setup.Plate, BiologicalCondition = "A" }).ToList();

    /// <summary>The dialog's steps: the copy staged beside the final name, the write from it, the move into place before the commit.</summary>
    private static async Task<string> StageAndWriteAsync(Setup setup, string hash)
    {
        string staged = SearchResultFormat.FreeSiblingPath(setup.Target, ".importing");
        File.Copy(setup.Source, staged);
        await new ParquetDataService(setup.Project).WriteImportAsync(Record(setup, hash), Runs(setup), staged, replacedImportId: null,
            beforeCommit: () =>
            {
                File.Move(staged, setup.Target);
                return Task.CompletedTask;
            });
        return staged;
    }

    private static List<string> Rows(string project, string sql)
    {
        SqlitePools.Release(project);
        var rows = new List<string>();
        using var connection = new SqliteConnection($"Data Source={project};Pooling=False;Mode=ReadOnly");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        using var reader = command.ExecuteReader();
        while (reader.Read())
            rows.Add(string.Join('|', Enumerable.Range(0, reader.FieldCount).Select(i => reader.IsDBNull(i) ? "null" : Convert.ToString(reader.GetValue(i), System.Globalization.CultureInfo.InvariantCulture))));
        return rows;
    }

    private static void BeforeQuantityRows(Action? hook) =>
        typeof(ParquetDataService).GetField("_beforeQuantityRowsForTest", BindingFlags.Static | BindingFlags.NonPublic)!.SetValue(null, hook);

    [Fact]
    public void AStagedOrionResultKeepsItsExtensionAndAReportKeepsItsFormerName()
    {
        string folder = _scratch.Path;
        string orn = Path.Combine(folder, "cells.orn"), report = Path.Combine(folder, "report.parquet");

        Assert.Equal(Path.Combine(folder, "cells.importing.orn"), SearchResultFormat.FreeSiblingPath(orn, ".importing"));
        Assert.Equal(Path.Combine(folder, "report.parquet.importing"), SearchResultFormat.FreeSiblingPath(report, ".importing"));
        File.WriteAllText(Path.Combine(folder, "cells.importing.orn"), "");
        File.WriteAllText(Path.Combine(folder, "report.parquet.importing"), "");
        Assert.Equal(Path.Combine(folder, "cells.importing2.orn"), SearchResultFormat.FreeSiblingPath(orn, ".importing"));
        Assert.Equal(Path.Combine(folder, "report.parquet.importing2"), SearchResultFormat.FreeSiblingPath(report, ".importing"));
    }

    [Fact]
    public async Task AnOrionResultIsWrittenFromItsStagedCopyWithItsEngineVersionAndOptions()
    {
        var setup = await SetupAsync();
        var service = new ParquetDataService(setup.Project);
        string hash = service.CalculateFileHash(setup.Source);

        string staged = await StageAndWriteAsync(setup, hash);

        Assert.EndsWith(".importing.orn", staged);
        Assert.False(File.Exists(staged));
        Assert.Equal(File.ReadAllBytes(setup.Source), File.ReadAllBytes(setup.Target));
        var record = Assert.Single(await service.GetImportRecordsAsync());
        Assert.Equal(("cells.orn", hash, SearchEngines.Orion, "1.0.0.7"), (record.FileName, record.FileHash, record.Engine, record.EngineVersion));
        Assert.Equal(new ImportOptions
        {
            ProteinQuantity = ImportOptions.ProteinGroupQuantity, PrecursorQ = 0.01, ProteinQ = 0.01, SearchQLimit = 0.01,
        }, ImportOptions.FromJson(record.ImportOptionsJson));
        Assert.Equal(OrnFixture.Runs, Rows(setup.Project, "SELECT raw_file_name FROM raw_files ORDER BY raw_file_name"));
        Assert.NotEmpty(Rows(setup.Project, "SELECT 1 FROM protein_quant_summary"));
    }

    [Fact]
    public async Task TheSameResultAgainIsRecognisedByItsHashWhateverItsName()
    {
        var setup = await SetupAsync();
        var service = new ParquetDataService(setup.Project);
        await StageAndWriteAsync(setup, service.CalculateFileHash(setup.Source));
        string renamed = Path.Combine(_scratch.Path, "renamed.orn");
        File.Copy(setup.Source, renamed);

        Assert.Equal("cells.orn", await service.GetImportedFileNameByHashAsync(service.CalculateFileHash(renamed)));
        SqlitePools.Release(setup.Project);
    }

    [Fact]
    public async Task AFailureHalfwayLeavesNoRowAndNoFile()
    {
        var setup = await SetupAsync();
        var service = new ParquetDataService(setup.Project);
        string hash = service.CalculateFileHash(setup.Source);
        string staged = SearchResultFormat.FreeSiblingPath(setup.Target, ".importing");
        File.Copy(setup.Source, staged);
        bool moved = false;
        BeforeQuantityRows(() => throw new IOException("the disk is full"));
        try
        {
            var failure = await Assert.ThrowsAsync<IOException>(() => service.WriteImportAsync(Record(setup, hash), Runs(setup), staged,
                replacedImportId: null, beforeCommit: () =>
                {
                    moved = true;
                    File.Move(staged, setup.Target);
                    return Task.CompletedTask;
                }));
            Assert.Equal("the disk is full", failure.Message);
        }
        finally
        {
            BeforeQuantityRows(null);
        }

        Assert.False(moved);                                  // the file is put in place only before the commit
        Assert.False(File.Exists(setup.Target));
        Assert.Empty(Rows(setup.Project, "SELECT 1 FROM parquet_imports"));
        Assert.Empty(Rows(setup.Project, "SELECT 1 FROM raw_files"));
        Assert.Empty(Rows(setup.Project, "SELECT 1 FROM protein_quant_summary"));
        Assert.Null(await service.GetImportedFileNameByHashAsync(hash));
        SqlitePools.Release(setup.Project);
    }
}
