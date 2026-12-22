using Microsoft.Data.Sqlite;
using SCPBrowser.Controls;
using SCPBrowser.Models;
using SCPBrowser.Services;
using SCPBrowser.Tests.Classification;
using SCPBrowser.Tests.Infrastructure;
using SCPBrowser.Tests.Load;
using SCPBrowser.Tests.State;

namespace SCPBrowser.Tests.Orion;

/// <summary>
/// A reopened Orion project is read with the options its import recorded: the project open and the coverage panel read
/// the .orn as the import did, so the Parallax counts, the exclusion choice and the filter sentence are what the import
/// showed; and a changed option changes the data, so the stored labels' input fingerprints no longer match and the
/// labels are not served.
/// </summary>
[Collection(TimingLogCollection.Name)] // serial with the other tests that open the main window
public sealed class OrionReopenOptionsTests : IDisposable
{
    private readonly ScratchFolder _scratch = TestData.Scratch("orionreopenoptions");

    public void Dispose() => _scratch.Dispose();

    private static readonly ImportOptions Including = new()
    {
        ProteinQuantity = ImportOptions.ProteinGroupQuantity, ExcludeParallaxAdded = false, PrecursorQ = 0.01, ProteinQ = 0.01, SearchQLimit = 0.01,
    };

    private static readonly ImportOptions Excluding = new()
    {
        ProteinQuantity = ImportOptions.ProteinGroupQuantity, ExcludeParallaxAdded = true, PrecursorQ = 0.01, ProteinQ = 0.01, SearchQLimit = 0.01,
    };

    /// <summary>Records progress messages from a classification pass, to tell a served cache hit from a new pass.</summary>
    private sealed class ProgressRecorder : IProgressReporter
    {
        public List<string> Messages { get; } = [];
        public void ReportMessage(string message) { lock (Messages) Messages.Add(message); }
        public void ReportProgress(string progressDetail) { }
        public bool Classified { get { lock (Messages) return Messages.Contains("Computing cell type predictions..."); } }
    }

    /// <summary>A project holding one import of the fixture, written by the import write with <paramref name="options"/>.</summary>
    private async Task<(string Project, string Orn)> ProjectAsync(ImportOptions options, bool importEmbeddedFasta = false)
    {
        string folder = Path.Combine(_scratch.Path, "project");
        string imports = Path.Combine(folder, "imports");
        Directory.CreateDirectory(imports);
        string project = Path.Combine(folder, "project.db");
        await new ProjectDatabaseService(project).CreateProjectAsync("orion", "");
        int plate = await new PlateService(project).CreatePlateAsync(new PlateInfo { PlateName = "Plate 1" });
        string orn = Path.Combine(imports, "cells.orn");
        OrnFixture.Write(orn);
        await new ParquetDataService(project).WriteImportAsync(new ParquetImportInfo
            {
                PlateId = plate, FileName = "cells.orn", FileHash = "h", ImportTimestamp = DateTime.Now, CellCount = OrnFixture.Runs.Count,
                ColumnMappingJson = "{}", Engine = SearchEngines.Orion, ImportOptionsJson = options.ToJson(),
            },
            OrnFixture.Runs.Select(run => new RawFileInfo { RawFileName = run, PlateId = plate, BiologicalCondition = "A" }).ToList(),
            orn, replacedImportId: null);
        if (importEmbeddedFasta)
            await EmbeddedFasta.ImportAsync(project, orn);
        SqlitePools.Release(project);
        return (project, orn);
    }

    private static void UpdateStoredOptions(string project, ImportOptions options)
    {
        using var connection = new SqliteConnection($"Data Source={project};Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE parquet_imports SET import_options = @json WHERE file_name = 'cells.orn'";
        command.Parameters.AddWithValue("@json", options.ToJson());
        Assert.Equal(1, command.ExecuteNonQuery());
    }

    private static List<string> Facts(ProteomicsData data) =>
    [
        data.DescribeParallax(), data.IdentificationFilter, data.ProteinQuantityLabel,
        .. data.RawFileNames.Select(run =>
            $"{run}: {string.Join(",", data.ProteinsPerFile[run].Order())} | {string.Join(",", data.PeptidesPerFile[run].Order())} | {data.TotalIonCurrentPerFile[run]:R}"),
        .. data.ProteinQuantMatrix.OrderBy(kv => kv.Key, StringComparer.Ordinal)
            .Select(kv => kv.Key + ": " + string.Join(",", kv.Value.OrderBy(c => c.Key, StringComparer.Ordinal).Select(c => $"{c.Key}={c.Value:R}"))),
    ];

    [Fact]
    public async Task TheProjectOpensWithTheImportsExclusionCountsAndSentence()
    {
        var (project, orn) = await ProjectAsync(Excluding, importEmbeddedFasta: true);
        var imported = Facts(OrionResultReader.Read(orn, Excluding));
        List<string>? opened = null;
        string? coverageProject = null;
        Dictionary<string, (double Intensity, int CellCount)>? panelPeptides = null;

        await Sta.RunAsync(async () =>
        {
            MainWindow window = ProjectWindow.Create();
            try
            {
                await LoadProject.OpenAsync(window, project);
                opened = Facts(ProjectWindow.Field<ProjectSession>(window, "_session").Filters.OriginalData);
                var explorer = ProjectWindow.Field<PeptideTicControl>(window, "PeptideTicTab");
                var coveragePanel = ProjectWindow.Field<ProteinCoverageControl>(explorer, "ProteinCoveragePanel");
                var coverageService = ProjectWindow.Field<ProteinCoverageService>(coveragePanel, "_coverageService");
                coverageProject = coverageService.ProjectDatabasePath;
                panelPeptides = await coverageService.GetPeptidesFromParquetAsync([orn], OrnFixture.GroupA, null);
            }
            finally
            {
                window.Close();
            }
        });
        SqlitePools.Release(project);

        Assert.Equal("1 ID added by Parallax (excluded)", imported[0]);
        Assert.Equal(imported, opened);
        Assert.Equal(project, coverageProject);
        Assert.Equal((2000.0, 1), panelPeptides!["LSDQWNPER"]);
    }

    [Fact]
    public async Task TheCoveragePanelReadsTheOrionResultWithTheImportsOptions()
    {
        var (project, orn) = await ProjectAsync(Excluding);

        var withProject = new ProteinCoverageService { ProjectDatabasePath = project };
        var asImported = await withProject.GetPeptidesFromParquetAsync([orn], OrnFixture.GroupA, null);
        var withoutProject = await new ProteinCoverageService().GetPeptidesFromParquetAsync([orn], OrnFixture.GroupA, null);
        SqlitePools.Release(project);

        // LSDQWNPER in run 3 is the row Parallax added: left out as the import chose, kept by the reader's defaults.
        Assert.Equal((2000.0, 1), asImported["LSDQWNPER"]);
        Assert.Equal((3200.0, 2), withoutProject["LSDQWNPER"]);
    }

    [Fact]
    public async Task TheCoverageIndexRebuildsWhenTheProjectsStoredOptionsChange()
    {
        var (project, orn) = await ProjectAsync(Including);
        var service = new ProteinCoverageService { ProjectDatabasePath = project };

        var before = await service.GetPeptidesFromParquetAsync([orn], OrnFixture.GroupA, null);
        UpdateStoredOptions(project, Excluding);
        var after = await service.GetPeptidesFromParquetAsync([orn], OrnFixture.GroupA, null);
        SqlitePools.Release(project);

        Assert.Equal((3200.0, 2), before["LSDQWNPER"]);
        Assert.Equal((2000.0, 1), after["LSDQWNPER"]);
    }

    [Fact]
    public void AChangedOptionChangesTheInputFingerprintsOfTheRunsItTouches()
    {
        string orn = Path.Combine(_scratch.Path, "cells.orn");
        OrnFixture.Write(orn);

        var kept = ClassificationInputs.RunFingerprints(OrionResultReader.Read(orn), OrnFixture.Runs, "parameters", "reference");
        var excluded = ClassificationInputs.RunFingerprints(OrionResultReader.Read(orn, Excluding), OrnFixture.Runs, "parameters", "reference");

        Assert.Equal(kept[OrnFixture.Run1], excluded[OrnFixture.Run1]);
        Assert.Equal(kept[OrnFixture.Run2], excluded[OrnFixture.Run2]);
        Assert.NotEqual(kept[OrnFixture.Run3], excluded[OrnFixture.Run3]);   // run 3's stored label is no longer served
    }

    [Fact]
    public async Task ChangingAStoredOptionKeepsTheStoredCallsAndSaysTheyWereMadeOtherwise()
    {
        // At least 50 genes are needed for the profile classifier's overlap check; run 3 gets one extra Parallax-added protein.
        const int genes = 55;
        var featureNames = Enumerable.Range(0, genes).Select(TestProjects.Gene).ToList();
        var rows = new List<OrnFixture.Row>();
        foreach (string run in OrnFixture.Runs)
            for (int g = 0; g < genes; g++)
            {
                if (g == 0 && run == OrnFixture.Run3)
                    rows.Add(new OrnFixture.Row(run, $"PEPA{g:D3}K", 2, $"Q9ST{g:D2}", featureNames[g], 0.002, 1200f, 0.002, 0.002, 1200f,
                        Provenance: OrionMS.OrnReading.OrnProvenance.Added));
                else
                    rows.Add(new OrnFixture.Row(run, $"PEPA{g:D3}K", 2, $"Q9ST{g:D2}", featureNames[g], 0.002, 1000f + g * 10f, 0.002, 0.002, 1000f + g * 10f));
            }

        string folder = Path.Combine(_scratch.Path, "stale");
        string imports = Path.Combine(folder, "imports");
        Directory.CreateDirectory(imports);
        string project = Path.Combine(folder, "project.db");
        await new ProjectDatabaseService(project).CreateProjectAsync("orion-stale", "");
        int plate = await new PlateService(project).CreatePlateAsync(new PlateInfo { PlateName = "Plate 1" });
        string orn = Path.Combine(imports, "cells.orn");
        OrnFixture.Write(orn, new OrnFixture.Options { Rows = rows, EmbedFasta = false });
        await new ParquetDataService(project).WriteImportAsync(new ParquetImportInfo
            {
                PlateId = plate, FileName = "cells.orn", FileHash = "h", ImportTimestamp = DateTime.Now, CellCount = OrnFixture.Runs.Count,
                ColumnMappingJson = "{}", Engine = SearchEngines.Orion, ImportOptionsJson = Including.ToJson(),
            },
            OrnFixture.Runs.Select(run => new RawFileInfo { RawFileName = run, PlateId = plate, BiologicalCondition = "A" }).ToList(),
            orn, replacedImportId: null);

        var reference = TestProjects.Reference(featureNames);
        await new ReferenceDataService().WriteTranscriptomicDataAsync(project, new ParsedTranscriptomicData
        {
            CellTypeProfiles = reference.CellTypeProfiles.Values.ToList(),
            CellTypeMetadata = reference.CellTypeMetadata.Values.ToList(),
            ExpressionScale = reference.ExpressionScale,
            DetectionScale = reference.DetectionScale,
        });
        await new ProjectDatabaseService(project).SetSettingAsync("classification_method", "Standard");

        var initialData = await new ParquetDataService(project).LoadParquetFileAsync(orn, ColumnMapping.CreateDiannDefault());
        var initialManager = new CellTypeClassificationManager();
        await initialManager.LoadDatabaseAsync(project);
        var first = new ProgressRecorder();
        await initialManager.GetOrComputePredictionsAsync(initialData, project, importId: 1, first, forceRecompute: true);
        Assert.True(first.Classified);

        // Reopen with the same stored option: stored labels are served.
        var unchangedData = await new ParquetDataService(project).LoadParquetFileAsync(orn, ColumnMapping.CreateDiannDefault());
        var unchangedManager = new CellTypeClassificationManager();
        await unchangedManager.LoadDatabaseAsync(project);
        var served = new ProgressRecorder();
        await unchangedManager.GetOrComputePredictionsAsync(unchangedData, project, importId: 1, served);
        Assert.False(served.Classified);

        // Change the stored option and reopen: run 3's input fingerprint changes, so the stored calls stay and are named as made from other values.
        UpdateStoredOptions(project, Excluding);
        var changedData = await new ParquetDataService(project).LoadParquetFileAsync(orn, ColumnMapping.CreateDiannDefault());
        var changedManager = new CellTypeClassificationManager();
        await changedManager.LoadDatabaseAsync(project);
        var recomputed = new ProgressRecorder();
        var kept = await changedManager.GetOrComputePredictionsAsync(changedData, project, importId: 1, recomputed);
        SqlitePools.Release(project);

        Assert.False(recomputed.Classified);
        Assert.NotEqual("", ClassifierMethods.StoredCallsNote(kept.Values));
    }
}
