using System.Reflection;
using System.Security.Cryptography;
using OrionMS.OrnReading;
using SCPBrowser.Models;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;
using SCPBrowser.Tests.Load;
using SCPBrowser.Tests.State;
using SCPBrowser.Tests.Views;

namespace SCPBrowser.Tests.Orion;

/// <summary>
/// The analysis report of an open project names where its numbers came from: the search engine and its version, the
/// q limit and the protein filter, the FASTA and its SHA-256, the identifications Parallax added and whether they were
/// kept, and the protein quantity label. An old DIA-NN project says DIA-NN. Two Orion results also say that their
/// protein values were not normalised together.
/// </summary>
[Collection(TimingLogCollection.Name)] // serial with the other tests that open the main window
public sealed class AnalysisReportSourceTests : IDisposable
{
    private readonly ScratchFolder _scratch = TestData.Scratch("reportsource");

    public void Dispose() => _scratch.Dispose();

    private static string Line(string label, string value) => label.PadRight(30) + value;

    /// <summary>A project the main window opens: one plate, the protein cutoff at 0, and one import written as the import writes it.</summary>
    private async Task<(string Project, int Plate)> ProjectAsync(string name)
    {
        string folder = Path.Combine(_scratch.Path, name);
        Directory.CreateDirectory(Path.Combine(folder, "imports"));
        string project = Path.Combine(folder, "project.db");
        await new ProjectDatabaseService(project).CreateProjectAsync(name, "");
        await new ProjectDatabaseService(project).SetSettingAsync("ProteinCutoff", "0");
        int plate = await new PlateService(project).CreatePlateAsync(new PlateInfo { PlateName = "Plate 1" });
        return (project, plate);
    }

    /// <summary>Writes <paramref name="source"/> into the project's imports under <paramref name="fileName"/> and records the import.</summary>
    private static async Task ImportAsync(string project, int plate, string source, string fileName, IReadOnlyList<string> runs, string engine,
        string? importOptionsJson = null)
    {
        string target = Path.Combine(Path.GetDirectoryName(project)!, "imports", fileName);
        string staged = SearchResultFormat.FreeSiblingPath(target, ".importing");
        File.Copy(source, staged);
        var service = new ParquetDataService(project);
        await service.WriteImportAsync(
            new ParquetImportInfo
            {
                PlateId = plate, FileName = fileName, FileHash = service.CalculateFileHash(source), ImportTimestamp = DateTime.Now,
                CellCount = runs.Count, ColumnMappingJson = "{}", Engine = engine, ImportOptionsJson = importOptionsJson,
            },
            runs.Select(run => new RawFileInfo { RawFileName = run, PlateId = plate, BiologicalCondition = "A" }).ToList(),
            staged, replacedImportId: null, beforeCommit: () =>
            {
                File.Move(staged, target);
                return Task.CompletedTask;
            });
    }

    /// <summary>The analysis report of <paramref name="project"/>, from the export panel of a hidden main window.</summary>
    private static async Task<string> ReportAsync(string project)
    {
        string report = null!;
        await Sta.RunAsync(async () =>
        {
            MainWindow window = ProjectWindow.Create();
            try
            {
                await LoadProject.OpenAsync(window, project);
                var export = ProjectWindow.Field<ExportPLPControl>(window, "ExportPLPControl");
                Assert.True(await export.RebuildNowAsync(), "The export panel found no data.");
                report = await (Task<string>)typeof(ExportPLPControl)
                    .GetMethod("BuildAnalysisReportAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .Invoke(export, null)!;
            }
            finally
            {
                window.Close();
            }
        });
        SqlitePools.Release(project);
        return report;
    }

    [Fact]
    public async Task TheFixtureProjectsReportNamesTheSearchTheFastaAndTheParallaxChoice()
    {
        var (project, plate) = await ProjectAsync("fixture");
        string source = Path.Combine(_scratch.Path, "cells.orn");
        OrnFixture.Write(source);
        await ImportAsync(project, plate, source, "cells.orn", OrnFixture.Runs, SearchEngines.Orion);
        var fasta = await EmbeddedFasta.ImportAsync(project, Path.Combine(Path.GetDirectoryName(project)!, "imports", "cells.orn"));
        var read = OrionResultReader.Read(Path.Combine(Path.GetDirectoryName(project)!, "imports", "cells.orn"));
        string sha;
        await using (var stream = File.OpenRead(fasta.FastaPath!))
            sha = Convert.ToHexString(await SHA256.HashDataAsync(stream));
        string packageSha;
        using (var orn = OrnFile.Open(source))
            packageSha = orn.ReadEmbeddedFasta(EmbeddedFasta.MaxBytes).Sha256!;
        SqlitePools.Release(project);

        string report = await ReportAsync(project);
        string[] lines = report.Split('\n').Select(l => l.TrimEnd('\r')).ToArray();

        Assert.Equal(packageSha, sha, ignoreCase: true);
        Assert.Equal("Orion 1.0.0.7", await new ParquetDataService(project).DescribeSearchEnginesAsync());
        Assert.Contains(Line("Search engine", "Orion 1.0.0.7"), lines);
        Assert.Equal("Orion identifications at the search's 1% FDR; protein-group q at or below 0.01", read.IdentificationFilter);
        Assert.Contains(Line("Identification filter", read.IdentificationFilter), lines);
        Assert.Contains(Line("FASTA", OrnFixture.FastaName), lines);
        Assert.Contains(Line("FASTA SHA-256", sha), lines);
        Assert.Equal("1 ID added by Parallax (included)", read.DescribeParallax());
        Assert.Contains(Line("Parallax", read.DescribeParallax()), lines);
        Assert.StartsWith("Orion protein-group quantity: ", read.ProteinQuantityLabel);
        Assert.Contains(Line("Protein values", read.ProteinQuantityLabel), lines);
        Assert.DoesNotContain(OrionSearches.SeparateSearchesNote, report);
        SqlitePools.Release(project);
    }

    [Fact]
    public async Task AnOldProjectsReportSaysDiann()
    {
        var (project, plate) = await ProjectAsync("diann");
        string reportFile = Path.Combine(_scratch.Path, "report.parquet");
        await SyntheticReport.WriteAsync(reportFile, [new("r1", "P1", "PEPTIDEA", 100), new("r2", "P1", "PEPTIDEA", 200)]);
        await ImportAsync(project, plate, reportFile, "report.parquet", ["r1", "r2"], SearchEngines.DiaNn);
        var loaded = await new ParquetDataService(project).LoadParquetFileAsync(
            Path.Combine(Path.GetDirectoryName(project)!, "imports", "report.parquet"), ColumnMapping.CreateDiannDefault());
        SqlitePools.Release(project);

        string report = await ReportAsync(project);
        string[] lines = report.Split('\n').Select(l => l.TrimEnd('\r')).ToArray();

        Assert.Equal("DIA-NN", await new ParquetDataService(project).DescribeSearchEnginesAsync());
        Assert.Contains(Line("Search engine", "DIA-NN"), lines);
        Assert.Contains(Line("Identification filter", loaded.IdentificationFilter), lines);
        Assert.Contains(Line("FASTA", "(not recorded)"), lines);
        Assert.Contains(Line("FASTA SHA-256", "(not recorded)"), lines);
        Assert.Contains(Line("Parallax", "(not recorded)"), lines);
        Assert.Contains(Line("Protein values", "(not recorded)"), lines);
        Assert.DoesNotContain("Orion", report);
        Assert.DoesNotContain(OrionSearches.SeparateSearchesNote, report);
        SqlitePools.Release(project);
    }

    [Fact]
    public async Task TwoOrionResultsSayTheirProteinValuesWereNotNormalisedTogether()
    {
        var (project, plate) = await ProjectAsync("two");
        string first = Path.Combine(_scratch.Path, "cells-a.orn");
        string second = Path.Combine(_scratch.Path, "cells-b.orn");
        OrnFixture.Write(first);
        var otherRuns = OrnFixture.Rows.Select(r => r with { Run = r.Run.Replace("Cell_0", "Cell_1") }).ToList();
        OrnFixture.Write(second, new OrnFixture.Options { Rows = otherRuns });
        await ImportAsync(project, plate, first, "cells-a.orn", OrnFixture.Runs, SearchEngines.Orion);
        await ImportAsync(project, plate, second, "cells-b.orn", otherRuns.Select(r => r.Run).Distinct().ToList(), SearchEngines.Orion);
        SqlitePools.Release(project);

        string report = await ReportAsync(project);

        Assert.Contains(Line("Search engine", "Orion 1.0.0.7"), report);
        Assert.Contains(Line("Separate searches", OrionSearches.SeparateSearchesNote), report);
        SqlitePools.Release(project);
    }

    [Fact]
    public async Task AMissingFastaFileStillNamesTheRecordedFastaAndMarksItsChecksumNotFound()
    {
        var (project, plate) = await ProjectAsync("missingfasta");
        string source = Path.Combine(_scratch.Path, "missing-cells.orn");
        OrnFixture.Write(source);
        await ImportAsync(project, plate, source, "cells.orn", OrnFixture.Runs, SearchEngines.Orion);
        string missingFasta = Path.Combine(_scratch.Path, "gone", "human_reviewed.fasta");
        await new ProjectDatabaseService(project).SetSettingAsync("fasta_path", missingFasta);
        SqlitePools.Release(project);

        string report = await ReportAsync(project);
        string[] lines = report.Split('\n').Select(l => l.TrimEnd('\r')).ToArray();

        Assert.Contains(Line("FASTA", "human_reviewed.fasta"), lines);
        Assert.Contains(Line("FASTA SHA-256", "(file not found)"), lines);
        SqlitePools.Release(project);
    }

    [Fact]
    public async Task AnExportPanelFollowingASessionWritesTheSearchRecordAndKeepsParallaxChoiceAfterBackgroundRemoval()
    {
        var (project, plate) = await ProjectAsync("sessionpanel");
        string source = Path.Combine(_scratch.Path, "session-cells.orn");
        OrnFixture.Write(source);
        var options = new ImportOptions { ProteinQuantity = ImportOptions.ProteinGroupQuantity, ExcludeParallaxAdded = true, SearchQLimit = 0.01 };
        await ImportAsync(project, plate, source, "cells.orn", OrnFixture.Runs, SearchEngines.Orion, options.ToJson());
        string imported = Path.Combine(Path.GetDirectoryName(project)!, "imports", "cells.orn");
        var fasta = await EmbeddedFasta.ImportAsync(project, imported);
        string sha;
        await using (var stream = File.OpenRead(fasta.FastaPath!))
            sha = Convert.ToHexString(await SHA256.HashDataAsync(stream));

        var raw = OrionResultReader.Read(imported, options);
        raw.BiologicalConditionPerFile["Cell_01"] = "Blank";
        raw.BiologicalConditionPerFile["Cell_02"] = "Cell";
        raw.BiologicalConditionPerFile["Cell_03"] = "Cell";
        var bgSettings = new NegativeControlSettings
        {
            Conditions = ["Blank"],
            ExcludeBlankRunsFromAnalysis = true,
            PerPlate = false,
            RemovalEnabled = false,
        };
        var plan = BackgroundRemovalService.BuildPlan(raw, bgSettings, null, null);
        var bg = BackgroundRemovalService.Apply(raw, plan);
        var cleaned = bg.Cleaned!;

        string report = null!;
        await Sta.RunAsync(async () =>
        {
            var session = new ProjectSession(project);
            var panel = new ExportPLPControl();
            var content = new ExportPanelContent(
                cleaned, new HashSet<string>(), new Dictionary<string, CellTypePredictionResult>(),
                new Dictionary<string, int>(), new Dictionary<int, string>(), new(),
                new HashSet<string>(), new HashSet<string>(), new HashSet<string>(),
                cleaned.RawFileNames.ToList(), new Dictionary<string, string>(), bg, null);
            panel.FollowSession(session, () => Task.FromResult(content));
            Assert.True(await panel.RebuildNowAsync(), "The export panel found no data.");
            report = await (Task<string>)typeof(ExportPLPControl)
                .GetMethod("BuildAnalysisReportAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(panel, null)!;
        });
        SqlitePools.Release(project);

        string[] lines = report.Split('\n').Select(l => l.TrimEnd('\r')).ToArray();
        Assert.Contains(Line("Search engine", "Orion 1.0.0.7"), lines);
        Assert.Contains(Line("Identification filter", raw.IdentificationFilter), lines);
        Assert.Contains(Line("FASTA", OrnFixture.FastaName), lines);
        Assert.Contains(Line("FASTA SHA-256", sha), lines);
        Assert.Contains(Line("Parallax", "1 ID added by Parallax (excluded)"), lines);
        Assert.Contains(Line("Protein values", raw.ProteinQuantityLabel), lines);
    }
}
