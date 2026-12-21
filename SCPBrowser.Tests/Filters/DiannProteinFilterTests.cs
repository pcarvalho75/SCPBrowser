using Microsoft.Data.Sqlite;
using SCPBrowser.Models;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;

namespace SCPBrowser.Tests.Filters;

/// <summary>
/// The protein filters on a DIA-NN report: the group rule runs on the rows the reader's own per-row q-value cuts keep,
/// with the first present of Global.PG.Q.Value, PG.Q.Value and Protein.Q.Value; every row of a removed group leaves the
/// protein matrix, the peptide lists and every per-run count (a run left with no group stays a run); with every filter off
/// the report reads as before; the import's write and a reopen read the filters its record holds, each import its own.
/// </summary>
public sealed class DiannProteinFilterTests : IDisposable
{
    private readonly ScratchFolder _scratch = TestData.Scratch("diannfilter");

    public void Dispose() => _scratch.Dispose();

    // KEEP passes in CELL_2 only; KEEP2 shares the sequence SHARED with DROP in CELL_1; MISSING has an empty q cell; CUT's
    // lowest value is on a row the per-row Q.Value cut drops, so its own lowest value among the rows kept is 0.02. CELL_3
    // holds only DROP. Nine rows in row groups of four.
    private static readonly FilterRow[] Rows =
    [
        new("CELL_1", "KEEP", "KA", 10, 0.030f),
        new("CELL_2", "KEEP", "KB", 20, 0.008f),
        new("CELL_1", "DROP", "SHARED", 70, 0.020f),
        new("CELL_2", "DROP", "XB", 80, 0.020f),
        new("CELL_3", "DROP", "XC", 90, 0.020f),
        new("CELL_1", "KEEP2", "SHARED", 5, 0.005f),
        new("CELL_2", "MISSING", "MA", 100, 0, EmptyGroupQ: true),
        new("CELL_1", "CUT", "CA", 1000, 0.001f, Q: 0.5f),
        new("CELL_2", "CUT", "CB", 60, 0.020f),
    ];

    private static ImportOptions Options(double q, int peptides = 1) => new() { ProteinGroupQ = q, MinimumPeptides = peptides };

    private async Task<string> ReportAsync(string name = "report.parquet", IReadOnlyList<FilterRow>? rows = null,
        string? groupQColumn = "Global.PG.Q.Value", bool runSpecific = true)
    {
        string path = Path.Combine(_scratch.Path, name);
        await FilterReport.WriteAsync(path, rows ?? Rows, groupQColumn, runSpecific: runSpecific);
        return path;
    }

    private static Task<ProteomicsData> PreviewAsync(string path, ImportOptions? options) =>
        new ParquetDataService().ReadImportPreviewAsync(path, SearchEngines.DiaNn, options);

    [Fact]
    public async Task EveryRowOfAGroupTheQValueCutoffRemovesLeavesEveryCount()
    {
        var data = await PreviewAsync(await ReportAsync(), Options(0.01));

        Assert.Equal(["KEEP", "KEEP2"], data.ProteinQuantMatrix.Keys.Order());
        Assert.Equal(2, data.TotalProteinGroups);
        Assert.Equal(["CELL_1", "CELL_2", "CELL_3"], data.RawFileNames);   // CELL_3 keeps its place with no group
        Assert.Equal((2, 1, 0), (data.ProteinCountPerFile["CELL_1"], data.ProteinCountPerFile["CELL_2"], data.ProteinCountPerFile["CELL_3"]));
        Assert.Equal(["KA", "SHARED"], data.PeptidesPerFile["CELL_1"].Order());   // SHARED stays: KEEP2 has it in CELL_1
        Assert.Equal(["KB"], data.PeptidesPerFile["CELL_2"]);
        Assert.Empty(data.PeptidesPerFile["CELL_3"]);
        Assert.Equal((2, 1, 0), (data.PeptideCountPerFile["CELL_1"], data.PeptideCountPerFile["CELL_2"], data.PeptideCountPerFile["CELL_3"]));
        Assert.Equal(["KA", "KB", "SHARED"], data.AllPeptideSequences.Order());
        Assert.Equal(3, data.TotalPeptides);
        Assert.Equal((15.0, 20.0, 0.0), (data.TotalIonCurrentPerFile["CELL_1"], data.TotalIonCurrentPerFile["CELL_2"], data.TotalIonCurrentPerFile["CELL_3"]));
        Assert.Equal(10, data.ProteinQuantMatrix["KEEP"]["CELL_1"]);   // a kept group keeps its cell in the run where its q is 0.030
        Assert.Equal(20, data.ProteinQuantMatrix["KEEP"]["CELL_2"]);
        Assert.True(data.PeptideProteinGroupsPerFile["CELL_1"].TryGetValue("SHARED", out var groups));
        Assert.Equal(["KEEP2"], groups);   // DROP's row never made SHARED a sequence of two groups
        Assert.Equal(["KEEP2"], data.ProteinsPerFile["CELL_1"].Where(p => p != "KEEP"));
    }

    [Fact]
    public async Task TheRecordOfThePickedFileCountsOtherValuesWithoutReadingItAgain()
    {
        string path = await ReportAsync();
        var filter = (await PreviewAsync(path, Options(0.01))).ProteinFilter!;
        File.Delete(path);   // a value change must not need the file

        Assert.Equal("Global.PG.Q.Value", filter.QColumn);
        var atDefaults = filter.Summarize(ProteinFilterValues.NewImportDefaults, runMinimum: 1);
        Assert.Equal((5, 2, 3, 3), (atDefaults.TotalGroups, atDefaults.KeptGroups, atDefaults.RemovedByQ, atDefaults.RemovedAcrossAll));
        Assert.Equal(["CELL_3"], atDefaults.RunsBelowMinimum);   // its only group goes
        var peptides = filter.Summarize(new ProteinFilterValues(-1, 2, 0), runMinimum: 1);
        Assert.Equal((5, 2, 3), (peptides.TotalGroups, peptides.KeptGroups, peptides.RemovedByPeptides));   // KEEP2, MISSING, CUT (CB only)
        Assert.Equal(new PeptideBin(1, 0, 3), peptides.PeptideBins.Single(bin => bin.Peptides == 1));
        Assert.Equal(new PeptideBin(3, 1, 0), peptides.PeptideBins.Single(bin => bin.Peptides == 3));   // DROP: SHARED, XB, XC
    }

    [Fact]
    public async Task WithEveryFilterOffTheReportReadsAsBefore()
    {
        string path = await ReportAsync();
        var before = await new ParquetDataService().LoadParquetFileAsync(path, ColumnMapping.CreateDiannDefault());

        foreach (var options in new ImportOptions?[] { null, Options(-1), new ImportOptions() })
        {
            var off = await PreviewAsync(path, options);
            Assert.Equal(before.ProteinQuantMatrix.Keys.Order(), off.ProteinQuantMatrix.Keys.Order());
            foreach (var (protein, cells) in before.ProteinQuantMatrix)
                Assert.Equal(cells, off.ProteinQuantMatrix[protein]);
            Assert.Equal(before.ProteinCountPerFile, off.ProteinCountPerFile);
            Assert.Equal(before.PeptideCountPerFile, off.PeptideCountPerFile);
            Assert.Equal(before.TotalIonCurrentPerFile, off.TotalIonCurrentPerFile);
            Assert.Equal(before.AllPeptideSequences.Order(), off.AllPeptideSequences.Order());
            Assert.Equal(before.IdentificationFilter, off.IdentificationFilter);
        }
        Assert.Equal(5, before.TotalProteinGroups);
        Assert.Equal((85.0, 260.0, 90.0), (before.TotalIonCurrentPerFile["CELL_1"], before.TotalIonCurrentPerFile["CELL_2"], before.TotalIonCurrentPerFile["CELL_3"]));
        Assert.Null(before.ProteinFilter);   // only the import dialog's read keeps the record
    }

    [Theory]
    [InlineData("PG.Q.Value", "PG.Q.Value")]
    [InlineData("protein.q.value", "protein.q.value")]
    [InlineData(null, "PG.Q.Value")]
    public async Task WithoutGlobalPgQValueTheNextColumnPresentIsRead(string? column, string expected)
    {
        // LOW is at 0.004 in every column; HIGH is at 0.2 in the column named (at 0.004 with none).
        FilterRow[] rows =
        [
            new("CELL_1", "LOW", "LA", 1, 0.004f, PgQ: 0.004f),
            new("CELL_1", "HIGH", "HA", 1, column == null ? 0.004f : 0.2f, PgQ: 0.004f),
        ];
        // Protein.Q.Value is read only when the report has no PG.Q.Value column.
        var data = await PreviewAsync(await ReportAsync(rows: rows, groupQColumn: column, runSpecific: column != "protein.q.value"), Options(0.01));

        Assert.Equal(expected, data.ProteinFilter!.QColumn);
        // HIGH goes by the group rule on Protein.Q.Value, and already by the per-row cut when PG.Q.Value holds 0.2.
        Assert.Equal(column == null ? ["HIGH", "LOW"] : ["LOW"], data.ProteinQuantMatrix.Keys.Order());
    }

    [Fact]
    public async Task TheMinimumPeptidesCountsDistinctSequencesOfTheRowsTheCutsKeep()
    {
        var data = await PreviewAsync(await ReportAsync(), Options(-1, peptides: 2));

        Assert.Equal(["DROP", "KEEP"], data.ProteinQuantMatrix.Keys.Order());
        Assert.Equal(1, data.ProteinCountPerFile["CELL_3"]);
        Assert.Equal(["KA", "SHARED"], data.PeptidesPerFile["CELL_1"].Order());   // SHARED stays, now under DROP
    }

    private async Task<(string Project, int Plate)> ProjectAsync()
    {
        string project = Path.Combine(_scratch.Path, "project.db");
        await new ProjectDatabaseService(project).CreateProjectAsync("diann filters", "");
        int plate = await new PlateService(project).CreatePlateAsync(new PlateInfo { PlateName = "Plate 1" });
        SqlitePools.Release(project);
        return (project, plate);
    }

    private static async Task WriteImportAsync(string project, int plate, string report, ImportOptions? options)
    {
        var runs = (await new ParquetDataService().LoadParquetFileAsync(report, ColumnMapping.CreateDiannDefault())).RawFileNames
            .Select(run => new RawFileInfo { RawFileName = run, PlateId = plate }).ToList();
        await new ParquetDataService(project).WriteImportAsync(new ParquetImportInfo
        {
            PlateId = plate,
            FileName = Path.GetFileName(report),
            FileHash = Path.GetFileName(report),
            ImportTimestamp = new DateTime(2026, 12, 20, 20, 0, 0),
            Engine = SearchEngines.DiaNn,
            ImportOptionsJson = options?.ToJson(),
        }, runs, report, replacedImportId: null);
        SqlitePools.Release(project);
    }

    private static List<string> StoredProteins(string project)
    {
        using var connection = new SqliteConnection($"Data Source={project};Pooling=False;Mode=ReadOnly");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT DISTINCT protein_id FROM protein_quant_summary ORDER BY protein_id";
        using var reader = command.ExecuteReader();
        var proteins = new List<string>();
        while (reader.Read())
            proteins.Add(reader.GetString(0));
        return proteins;
    }

    [Fact]
    public async Task TheImportWritesAndTheProjectReopensWithTheFiltersItsRecordHolds()
    {
        var (project, plate) = await ProjectAsync();
        string report = await ReportAsync();
        await WriteImportAsync(project, plate, report, Options(0.01));

        Assert.Equal(["KEEP", "KEEP2"], StoredProteins(project));
        var reopened = await new ParquetDataService(project).LoadParquetFileAsync(report, ColumnMapping.CreateDiannDefault());
        SqlitePools.Release(project);
        Assert.Equal(["KEEP", "KEEP2"], reopened.ProteinQuantMatrix.Keys.Order());
        Assert.Equal(0, reopened.ProteinCountPerFile["CELL_3"]);
        var noProject = await new ParquetDataService().LoadParquetFileAsync(report, ColumnMapping.CreateDiannDefault());
        Assert.Equal(5, noProject.TotalProteinGroups);   // a read outside the project (a reference, a preview) is not filtered
    }

    [Fact]
    public async Task AnImportThatRecordsNoFiltersReopensAsBefore()
    {
        var (project, plate) = await ProjectAsync();
        string report = await ReportAsync();
        await WriteImportAsync(project, plate, report, options: null);

        Assert.Equal(["CUT", "DROP", "KEEP", "KEEP2", "MISSING"], StoredProteins(project));
        var reopened = await new ParquetDataService(project).LoadParquetFileAsync(report, ColumnMapping.CreateDiannDefault());
        SqlitePools.Release(project);
        Assert.Equal(5, reopened.TotalProteinGroups);
        Assert.Equal(90, reopened.TotalIonCurrentPerFile["CELL_3"]);
    }

    [Fact]
    public async Task EachImportOfAProjectIsFilteredByItsOwnRecordOverItsOwnRows()
    {
        var (project, plate) = await ProjectAsync();
        string first = await ReportAsync("first.parquet");
        // The second report sees DROP at 0.001: its import keeps DROP, the first import's DROP still goes.
        string second = await ReportAsync("second.parquet", [new("CELL_9", "DROP", "XZ", 7, 0.001f), new("CELL_9", "MISSING", "MZ", 8, 0.5f)]);
        await WriteImportAsync(project, plate, first, Options(0.01));
        await WriteImportAsync(project, plate, second, Options(0.01));

        var merged = await new ParquetDataService(project).LoadMultipleParquetFilesAsync([first, second], ColumnMapping.CreateDiannDefault());
        SqlitePools.Release(project);

        Assert.Equal(["DROP", "KEEP", "KEEP2"], merged.ProteinQuantMatrix.Keys.Order());
        Assert.Equal(["CELL_9"], merged.ProteinQuantMatrix["DROP"].Keys);
        Assert.Equal((2, 0, 1), (merged.ProteinCountPerFile["CELL_1"], merged.ProteinCountPerFile["CELL_3"], merged.ProteinCountPerFile["CELL_9"]));
        Assert.Null(merged.ProteinFilter);
    }
}
