using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using SCPBrowser.Controls;
using SCPBrowser.Models;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;
using SCPBrowser.Tests.Load;
using SCPBrowser.Tests.State;
using Xunit.Abstractions;

namespace SCPBrowser.Tests.Filters;

/// <summary>
/// One count everywhere (opt-in, <see cref="OrionDataFactAttribute"/>): the 30-cell Orion project imported with every
/// filter off, at the defaults (q 0.01, 3 fragments) and at the defaults with 2 peptides, opened in a hidden main window.
/// Among the protein groups the reader keeps, those with a quantity in the runs analysed are the filter pass's groups, the
/// Protein Matrix's rows, the CSV's rows, the classification input's groups with a value, the PLP export's groups and the
/// analysis report's count; the classification input also carries the groups listed with no quantity cell, as the reader
/// gives them. No view counts a group the filters removed. The counts go to the data folder's out-SBData/N7 folder.
/// </summary>
[Collection(TimingLogCollection.Name)] // serial with the other tests that open the main window
public sealed class OneCountTests(ITestOutputHelper output) : IDisposable
{
    private readonly ScratchFolder _scratch = TestData.Scratch("onecount");

    public void Dispose() => _scratch.Dispose();

    private async Task<string> ProjectAsync(string orn, string label, ImportOptions options)
    {
        string folder = Path.Combine(_scratch.Path, label);
        string imports = Path.Combine(folder, "imports");
        Directory.CreateDirectory(imports);
        string project = Path.Combine(folder, "project.db");
        await new ProjectDatabaseService(project).CreateProjectAsync("30 cells " + label, "");
        await new ProjectDatabaseService(project).SetSettingAsync("ProteinCutoff", "0");   // every cell reaches the views
        int plate = await new PlateService(project).CreatePlateAsync(new PlateInfo { PlateName = "Plate 1" });
        string target = Path.Combine(imports, Path.GetFileName(orn));
        File.Copy(orn, target);
        var runs = OrionResultReader.Describe(target).Runs;
        var service = new ParquetDataService(project);
        await service.WriteImportAsync(new ParquetImportInfo
            {
                PlateId = plate, FileName = Path.GetFileName(target), FileHash = label, ImportTimestamp = DateTime.Now,
                CellCount = runs.Count, ColumnMappingJson = "{}", Engine = SearchEngines.Orion, ImportOptionsJson = options.ToJson(),
            },
            runs.Select((run, i) => new RawFileInfo { RawFileName = run, PlateId = plate, BiologicalCondition = i % 2 == 0 ? "A" : "B" }).ToList(),
            target, replacedImportId: null);
        SqlitePools.Release(project);
        return project;
    }

    /// <summary>The protein groups of a written .plp file, read with PatternLab's own reader (reached by reflection, as the test project has no reference to it).</summary>
    private static int PlpGroups(string path)
    {
        var type = typeof(PLPExportService).GetMethod(nameof(PLPExportService.Export))!.ReturnType;
        object plp = Activator.CreateInstance(type, new FileInfo(path))!;
        object index = type.GetProperty("MyIndex")!.GetValue(plp)!;
        var ids = (System.Collections.IEnumerable)index.GetType().GetMethod("allIDs")!.Invoke(index, null)!;
        return ids.Cast<object>().Count();
    }

    private sealed record Counts(int Reader, int Filtered, int WithValues, int Matrix, int Csv, int Classification, int ClassificationWithValues,
        int Plp, int Report, int Contaminants);

    private async Task<Counts> CountAsync(string project, string orn, ImportOptions options, string label)
    {
        int reader = OrionResultReader.Read(orn, options).TotalProteinGroups;
        string csv = Path.Combine(_scratch.Path, label + ".csv"), plp = Path.Combine(_scratch.Path, label + ".plp"),
            report = Path.Combine(_scratch.Path, label + "-report.txt");
        var counts = await Sta.RunAsync(async () =>
        {
            MainWindow window = ProjectWindow.Create();
            try
            {
                await LoadProject.OpenAsync(window, project);
                var filtered = LoadProject.Filters(window).FilteredData!;
                await ProjectWindow.RunActionAsync(window, new ScriptAction { Do = "showTab", Tab = "Protein Matrix" });
                var matrix = ProjectWindow.Field<ProteinMatrixControl>(window, "ProteinMatrixTab");
                await matrix.WhenBuilt;
                int matrixRows = int.Parse(matrix.DescribeState().Facts["proteinRows"], CultureInfo.InvariantCulture);
                matrix.WriteCsv(csv);
                var analysis = ProjectWindow.Field<MainControl>(window, "MainControlTab").AnalysisData!;
                int analysisWithValues = analysis.ProteinQuantMatrix.Count(row => row.Value.Keys.Any(analysis.RawFileNames.Contains));
                await ProjectWindow.RunActionAsync(window, new ScriptAction { Do = "openExportPanel" });
                var export = ProjectWindow.Field<ExportPLPControl>(window, "ExportPLPControl");
                Assert.True(await export.ExportPlpAsync(() => Task.FromResult(plp)), "the PLP export was not written");
                Assert.True(await export.ExportReportAsync(() => Task.FromResult(report)), "the analysis report was not written");
                int withValues = filtered.ProteinQuantMatrix.Count(row => row.Value.Keys.Any(filtered.RawFileNames.Contains));
                int contaminants = LoadProject.Filters(window).OriginalData!.ContaminantIds.Count;
                return (filtered.ProteinQuantMatrix.Count, withValues, matrixRows, analysis.ProteinQuantMatrix.Count, analysisWithValues, contaminants);
            }
            finally
            {
                window.Close();
            }
        });
        SqlitePools.Release(project);
        int csvRows = File.ReadAllLines(csv).Length - 1;
        var match = Regex.Match(File.ReadAllText(report), @"Proteins in this selection\s+([\d,]+)");
        Assert.True(match.Success, "the report states no protein count");
        int reportCount = int.Parse(match.Groups[1].Value, NumberStyles.AllowThousands, CultureInfo.InvariantCulture);
        return new Counts(reader, counts.Item1, counts.Item2, counts.Item3, csvRows, counts.Item4, counts.Item5, PlpGroups(plp), reportCount, counts.Item6);
    }

    [OrionDataFact]
    [Trait(TestCategory.Name, TestCategory.Slow)]
    public async Task TheMatrixTheCsvThePlpTheReportAndTheClassificationCountTheGroupsTheFiltersKeep()
    {
        string orn = OrionData.PathOf(OrionData.ThirtyCells);
        var settings = new[]
        {
            ("off", ProteinFilterValues.Off),
            ("defaults", ProteinFilterValues.NewImportDefaults),
            ("defaults-2-peptides", new ProteinFilterValues(0.01, 2, 3)),
        };
        var log = new StringBuilder();
        var all = new List<Counts>();
        foreach (var (label, values) in settings)
        {
            var options = values.WriteTo(new ImportOptions { ProteinQuantity = ImportOptions.ProteinGroupQuantity }, SearchEngines.Orion);
            string project = await ProjectAsync(orn, label, options);
            var counts = await CountAsync(project, Path.Combine(Path.GetDirectoryName(project)!, "imports", Path.GetFileName(orn)), options, label);
            all.Add(counts);
            log.AppendLine(CultureInfo.InvariantCulture,
                $"{label}: reader {counts.Reader}, filter pass {counts.Filtered} ({counts.WithValues} with a value in its runs), Protein Matrix {counts.Matrix}, CSV {counts.Csv}, " +
                $"classification input {counts.Classification} ({counts.ClassificationWithValues} with a value), PLP {counts.Plp}, analysis report {counts.Report}; contaminants marked {counts.Contaminants}");
            string folder = TestData.PathOf("out-SBData", "N7");
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, "one-count.txt"), log.ToString());

            // One count: the groups with a quantity in the runs analysed. The classification input also carries the groups
            // the reader lists with no quantity cell in any run (Orion lists them; they hold no value to classify by).
            Assert.Equal(0, counts.Contaminants);
            Assert.Equal(counts.Reader, counts.Classification);
            Assert.Equal(counts.Filtered, counts.WithValues);
            Assert.Equal(counts.WithValues, counts.Matrix);
            Assert.Equal(counts.Matrix, counts.Csv);
            Assert.Equal(counts.Matrix, counts.ClassificationWithValues);
            Assert.Equal(counts.Matrix, counts.Plp);
            Assert.Equal(counts.Plp, counts.Report);
        }
        Assert.True(all[1].Reader <= all[0].Reader && all[2].Reader < all[1].Reader);

        output.WriteLine(log.ToString());
    }
}
