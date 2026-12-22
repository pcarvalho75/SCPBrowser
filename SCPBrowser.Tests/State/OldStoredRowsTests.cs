using System.Reflection;
using System.Windows.Controls;
using System.Windows.Documents;
using Microsoft.Data.Sqlite;
using SCPBrowser.Controls;
using SCPBrowser.Models;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;
using SCPBrowser.Tests.Load;
using SCPBrowser.Tests.Views;

namespace SCPBrowser.Tests.State;

/// <summary>
/// A project imported before the 1% FDR filter stores identifications above it (raw_files, protein_quant_summary). Every
/// view of it reads the data as loaded, which leaves them out: the plate table and the marker classifier too. And every
/// import records the q-value cutoffs it was read with, so a later default never changes a project's numbers again.
/// </summary>
[Collection(TimingLogCollection.Name)] // serial with the other tests that open the main window
public sealed class OldStoredRowsTests : IDisposable
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
    private readonly ScratchFolder _scratch = TestData.Scratch("oldstoredrows");

    public void Dispose() => _scratch.Dispose();

    private static readonly string[] Runs = ["cell1", "cell2", "cell3"];

    /// <summary>
    /// Three runs with P1 to P4 at 0.1% FDR; the markers of class Alpha (MK1, MK2) are identified at 5% FDR in every run,
    /// and in cell3 also at 0.1%. A report the earlier program accepted whole.
    /// </summary>
    private static List<ReportRow> Report()
    {
        var rows = new List<ReportRow>();
        foreach (string run in Runs)
        {
            for (int p = 1; p <= 4; p++)
                rows.Add(new ReportRow(run, $"P{p}", $"PEPTIDE{(char)('A' + p)}K", 1000 * p, Genes: $"GENE{p}"));
            float q = run == "cell3" ? 0.001f : 0.05f;
            rows.Add(new ReportRow(run, "MK1", "MARKERAAK", 90000, QValue: q, Genes: "MARK1"));
            rows.Add(new ReportRow(run, "MK2", "MARKERCCK", 80000, QValue: q, Genes: "MARK2"));
        }
        return rows;
    }

    private async Task<string> ProjectAsync(bool asTheEarlierProgramDid = true)
    {
        string imports = Path.Combine(_scratch.Path, "imports");
        Directory.CreateDirectory(imports);
        string project = Path.Combine(_scratch.Path, "project.db"), report = Path.Combine(imports, "report.parquet");
        var database = new ProjectDatabaseService(project);
        await database.CreateProjectAsync("before the filter", "");
        await database.SetSettingAsync("ProteinCutoff", "0");
        int plate = await new PlateService(project).CreatePlateAsync(new PlateInfo { PlateName = "Plate 1" });
        await SyntheticReport.WriteAsync(report, Report());
        var service = asTheEarlierProgramDid
            ? new ParquetDataService(project) { QValueThreshold = 0, ProteinQValueThreshold = 0 }
            : new ParquetDataService(project);
        await service.WriteImportAsync(
            new ParquetImportInfo { PlateId = plate, FileName = "report.parquet", FileHash = "h", ImportTimestamp = DateTime.Now, ColumnMappingJson = "{}" },
            Runs.Select(run => new RawFileInfo { RawFileName = run, PlateId = plate, BiologicalCondition = "cell" }).ToList(), report, replacedImportId: null);
        if (asTheEarlierProgramDid)
            Execute(project, "UPDATE parquet_imports SET import_options = NULL");   // it recorded no options
        Execute(project, @"INSERT INTO protein_annotations (accession, gene_name) VALUES
            ('P1', 'GENE1'), ('P2', 'GENE2'), ('P3', 'GENE3'), ('P4', 'GENE4'), ('MK1', 'MARK1'), ('MK2', 'MARK2')");
        await new MarkerClassificationService(project).SaveClassAsync(new MarkerClass { Name = "Alpha", Genes = ["MARK1", "MARK2"] });
        SqlitePools.Release(project);
        return project;
    }

    private static void Execute(string project, string sql)
    {
        using var connection = new SqliteConnection($"Data Source={project};Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    [Fact]
    public async Task EveryViewOfAnOldProjectShowsTheLoadedCountsAndTheStoredRowsStay()
    {
        string project = await ProjectAsync();
        var storedBefore = (await new ParquetDataService(project).GetRawFilesAsync()).ToDictionary(r => r.RawFileName, r => (r.ProteinCount, r.TotalIonCurrent));
        Assert.All(storedBefore.Values, stored => Assert.Equal((6, 180000.0), stored));   // the project of the finding
        // Labels a marker classification stored, so that the window classifies the cells again when it is asked to.
        await new CellTypeClassificationService(project).SaveCellTypeClassificationsAsync(
            Runs.ToDictionary(run => run, _ => new CellTypePredictionResult { TopCellType = "Alpha", Confidence = 1, ScorerMethod = MarkerClassificationService.MarkerScorerMethod }),
            MarkerClassificationService.MarkerScorerMethod);
        SqlitePools.Release(project);

        Dictionary<string, (int Proteins, int Peptides, double Signal)> loaded = [], grid = [];
        string total = "";
        await Sta.RunAsync(async () =>
        {
            MainWindow window = ProjectWindow.Create();
            try
            {
                await LoadProject.OpenAsync(window, project);
                var data = ProjectWindow.Field<MainControl>(window, "MainControlTab").LoadedData!;
                loaded = Runs.ToDictionary(run => run, run => (data.ProteinCountPerFile[run], data.PeptideCountPerFile[run], data.TotalIonCurrentPerFile[run]));

                await ProjectWindow.RunActionAsync(window, new ScriptAction { Do = "openProjectBrowser" });
                var browser = ProjectWindow.Field<ProjectBrowser2>(window, "ProjectBrowserDialog");
                var plates = ProjectWindow.Field<PlateBrowserControl>(browser, "PlateBrowser");
                ((ListBox)plates.FindName("PlateListBox")).SelectedIndex = 0;
                var totalText = (Run)plates.FindName("SelectedPlateTICText");
                Assert.True(await LoadProject.UntilAsync(() => totalText.Text.Length > 0
                    && ((DataGrid)plates.FindName("RawFilesGrid")).ItemsSource != null), "The plate's runs did not show.");
                grid = ((IEnumerable<RawFileInfo>)((DataGrid)plates.FindName("RawFilesGrid")).ItemsSource)
                    .ToDictionary(r => r.RawFileName, r => (r.ProteinCount, r.PeptideCount, r.TotalIonCurrent));
                Assert.True(await LoadProject.UntilAsync(() => totalText.Text is not ("" or "0" or "\u2026")), "The plate's total did not show.");   // the ellipsis: still being read
                total = totalText.Text;

                // Classify the cells on their markers again, as after a change of the negative controls.
                ProjectWindow.Field<ProjectSession>(window, "_session").MarkerLabelsStale = true;
                Assert.True(await (Task<bool>)typeof(MainWindow).GetMethod("ShowStoredMarkerLabelsAsync", Private)!.Invoke(window, [false, false])!);
            }
            finally
            {
                window.Close();
            }
        });
        var labels = (await new CellTypeClassificationService(project).LoadCellTypeClassificationsAsync()).ToDictionary(l => l.Key, l => l.Value.TopCellType);
        var storedAfter = (await new ParquetDataService(project).GetRawFilesAsync()).ToDictionary(r => r.RawFileName, r => (r.ProteinCount, r.TotalIonCurrent));
        SqlitePools.Release(project);

        Assert.Equal((4, 4, 10000.0), loaded["cell1"]);
        Assert.Equal((6, 6, 180000.0), loaded["cell3"]);
        Assert.Equal(loaded, grid);
        Assert.Equal(200000.0.ToString("N0"), total);
        // The markers of cell1 and cell2 are above 1% FDR: no view has them, so no class can rest on them.
        Assert.Equal(new Dictionary<string, string> { ["cell1"] = "Unassigned", ["cell2"] = "Unassigned", ["cell3"] = "Alpha" }, labels);
        Assert.Equal(storedBefore, storedAfter);   // nothing in the project was rewritten
    }

    /// <summary>A run whose report is missing is scored on what its import stored, and the plate table says its counts are those.</summary>
    [Fact]
    public async Task ARunThatIsNotLoadedKeepsWhatItsImportStoredAndSaysSo()
    {
        string project = await ProjectAsync();
        var loaded = await new ParquetDataService(project).LoadParquetFileAsync(Path.Combine(_scratch.Path, "imports", "report.parquet"), SyntheticReport.Mapping);
        RegisteredRuns.KeepOnly(loaded, new HashSet<string> { "cell2", "cell3" });

        var markers = new MarkerClassificationService(project) { LoadedData = loaded };
        await markers.ClassifyAndStoreAsync();
        var labels = (await new CellTypeClassificationService(project).LoadCellTypeClassificationsAsync()).ToDictionary(l => l.Key, l => l.Value.TopCellType);
        var notes = await Sta.RunAsync(async () =>
        {
            var plates = new PlateBrowserControl { LoadedDataSource = () => loaded };
            await plates.LoadDataAsync(project);
            ((ListBox)plates.FindName("PlateListBox")).SelectedIndex = 0;
            var grid = (DataGrid)plates.FindName("RawFilesGrid");
            Assert.True(await LoadProject.UntilAsync(() => grid.ItemsSource != null), "The plate's runs did not show.");
            Assert.Equal(System.Windows.Visibility.Visible, ((DataGridColumn)plates.FindName("AnalysisNoteColumn")).Visibility);
            return ((IEnumerable<RawFileInfo>)grid.ItemsSource).ToDictionary(r => r.RawFileName, r => (r.ProteinCount, r.AnalysisNote));
        });
        SqlitePools.Release(project);

        Assert.Equal(new Dictionary<string, string> { ["cell1"] = "Alpha", ["cell2"] = "Unassigned", ["cell3"] = "Alpha" }, labels);
        Assert.Equal((6, "Not loaded, counts of the import"), notes["cell1"]);
        Assert.Equal((4, ""), notes["cell2"]);
    }

    [Fact]
    public async Task AnImportRecordsItsCutoffsAndEveryLaterReadingUsesThem()
    {
        string project = await ProjectAsync(asTheEarlierProgramDid: false);
        string report = Path.Combine(_scratch.Path, "imports", "report.parquet");
        var record = Assert.Single(await new ParquetDataService(project).GetImportRecordsAsync());
        var options = ImportOptions.FromJson(record.ImportOptionsJson);
        Assert.Equal((0.01, 0.01), (options?.PrecursorQ, options?.ProteinQ));
        Assert.False(ProteinFilterValues.IsRecordedIn(options));   // no protein filter was chosen, and none is claimed

        // A program whose default has become 10% FDR reads this project's file as it was imported, in the data and in the
        // protein coverage alike; the file of an import that recorded no cutoffs is read at the default.
        var later = new ParquetDataService(project) { QValueThreshold = 0.1, ProteinQValueThreshold = 0.1 };
        var coverage = new ProteinCoverageService { ProjectDatabasePath = project, QValueThreshold = 0.1, ProteinQValueThreshold = 0.1 };
        async Task<(int Proteins, string Filter, int Runs)> ReadAsync()
        {
            var data = await later.LoadParquetFileAsync(report, SyntheticReport.Mapping);
            var peptides = await coverage.GetPeptidesFromParquetAsync([report], "MK1", null!);
            return (data.ProteinCountPerFile["cell1"], data.IdentificationFilter, peptides["MARKERAAK"].CellCount);
        }
        Assert.Equal((4, "1% FDR: precursor and protein-group q-values at or below 0.01", 1), await ReadAsync());
        Execute(project, "UPDATE parquet_imports SET import_options = NULL");
        Assert.Equal((6, "10% FDR: precursor and protein-group q-values at or below 0.1", 3), await ReadAsync());
        SqlitePools.Release(project);
    }
}
