using System.Globalization;
using SCPBrowser.Models;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;
using Xunit.Abstractions;

namespace SCPBrowser.Tests.Filters;

public sealed class RealProteinFilterMethodsReportTests(ITestOutputHelper output)
{
    [OrionDataFact]
    public async Task TheThirtyCellReportStatesTheRecordedDefaultProteinFilters()
    {
        using var scratch = TestData.Scratch("real-filter-methods");
        string source = OrionData.PathOf(OrionData.ThirtyCells);
        string project = Path.Combine(scratch.Path, "project.db");
        await new ProjectDatabaseService(project).CreateProjectAsync("Orion 30-cell protein filters", "");
        int plate = await new PlateService(project).CreatePlateAsync(new PlateInfo { PlateName = "Plate 1" });
        var description = OrionResultReader.Describe(source);
        var values = ProteinFilterValues.NewImportDefaults;
        var options = values.WriteTo(new ImportOptions
        {
            ProteinQuantity = ImportOptions.ProteinGroupQuantity,
            SearchQLimit = description.IdentificationQ,
        }, SearchEngines.Orion);
        var service = new ParquetDataService(project);
        try
        {
            await service.WriteImportAsync(new ParquetImportInfo
            {
                PlateId = plate,
                FileName = Path.GetFileName(source),
                FileHash = service.CalculateFileHash(source),
                ImportTimestamp = DateTime.Now,
                Engine = SearchEngines.Orion,
                CellCount = description.Runs.Count,
                ColumnMappingJson = "{}",
                ImportOptionsJson = options.ToJson(),
            }, description.Runs.Select(run => new RawFileInfo
            {
                RawFileName = run,
                PlateId = plate,
                BiologicalCondition = "Cell",
            }).ToList(), source, replacedImportId: null);

            var loaded = await service.LoadParquetFileAsync(source, ColumnMapping.CreateDiannDefault());
            var record = Assert.Single(loaded.FilterRecords());
            Assert.Equal(values, record.Values);
            Assert.True(record.HasFragmentCounts);
            foreach (string run in loaded.RawFileNames)
                loaded.BiologicalConditionPerFile[run] = "Cell";

            string path = Path.Combine(scratch.Path, "analysis.txt");
            await Sta.RunAsync(async () =>
            {
                var panel = new ExportPLPControl();
                var content = new ExportPanelContent(loaded, new(), new(), new(), new(), new(), new(), new(), new(),
                    loaded.RawFileNames, new(), null!, null);
                panel.FollowSession(new ProjectSession(project), () => Task.FromResult(content));
                Assert.True(await panel.ExportReportAsync(() => Task.FromResult(path)));
            });

            string report = await File.ReadAllTextAsync(path);
            string method = Assert.Single(ProteinFilterText.LinesForRuns(loaded));
            Assert.Contains(method, report);
            Assert.Contains("Protein groups filtered at group_q <= 0.01.", method);
            Assert.Contains("fewer than 3 measured co-eluting fragments", method);

            int groupsWithCells = loaded.ProteinQuantMatrix.Count(group => group.Value.Count > 0);
            Assert.Contains("Proteins in this selection".PadRight(30) + groupsWithCells.ToString(CultureInfo.InvariantCulture), report);

            string artifacts = TestData.PathOf("out-SBFront", "n9");
            Directory.CreateDirectory(artifacts);
            string artifact = Path.Combine(artifacts, "orion-30cell-defaults-analysis.txt");
            File.Copy(path, artifact, overwrite: true);
            output.WriteLine($"Protein-table groups kept {loaded.TotalProteinGroups}; groups with quantity cells in this selection {groupsWithCells}.");
            output.WriteLine(method);
            output.WriteLine(artifact);
        }
        finally
        {
            SqlitePools.Release(project);
        }
    }
}
