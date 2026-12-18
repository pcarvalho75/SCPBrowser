using System.Globalization;
using System.Reflection;
using Microsoft.Data.Sqlite;
using SCPBrowser.Controls;
using SCPBrowser.Models;
using SCPBrowser.Services;
using SCPBrowser.Tests.Classification;
using SCPBrowser.Tests.Infrastructure;
using SCPBrowser.Tests.Load;
using SCPBrowser.Tests.State;
using SCPBrowser.Tests.Views;

namespace SCPBrowser.Tests.Plot;

/// <summary>
/// The classifier benchmark and the confidence map run on one cohort, the cells the filters keep, and their reports
/// carry the same name for it: a run below the protein cutoff is in neither, although the main tab's copy still holds it.
/// </summary>
[Collection(TimingLogCollection.Name)] // serial with the other tests that open the main window
public sealed class ClassifierCohortTests : IDisposable
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
    private const int Runs = 12, Genes = 60, Cutoff = 40;

    /// <summary>The one run that measures 20 genes, below the project's protein cutoff of 40.</summary>
    private const string ShortRun = "run05";

    private readonly string _folder = TestData.NewScratchFolder("classifiercohort");

    public void Dispose()
    {
        try { Directory.Delete(_folder, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    /// <summary>
    /// A one-plate project of <see cref="Runs"/> runs, condition A (even runs) and B (odd runs), every run measuring
    /// <see cref="Genes"/> genes but <see cref="ShortRun"/>, and a stored protein cutoff of <see cref="Cutoff"/>.
    /// </summary>
    private async Task<string> CreateProjectAsync()
    {
        string project = Path.Combine(_folder, "project.db");
        await new ProjectDatabaseService(project).CreateProjectAsync("cohort test", "");
        await new ProjectDatabaseService(project).SetSettingAsync("ProteinCutoff", Cutoff.ToString(CultureInfo.InvariantCulture));
        int plate = await new PlateService(project).CreatePlateAsync(new PlateInfo { PlateName = "Plate 1" });

        string[] runs = Enumerable.Range(0, Runs).Select(r => $"run{r:D2}").ToArray();
        var rows = new List<ReportRow>();
        for (int r = 0; r < Runs; r++)
        {
            int measured = runs[r] == ShortRun ? 20 : Genes;
            for (int g = 0; g < measured; g++)
            {
                // Class A (even runs) is higher on every third gene, class B (odd runs) on the next one.
                double lift = (g % 3) == r % 2 ? 3.0 : 1.0;
                rows.Add(new ReportRow(runs[r], $"P{g:D4}", $"PEPTIDE{g:D4}K", 1000.0 * (Genes - g) * lift + 7 * r,
                    Genes: TestProjects.Gene(g)));
            }
        }
        string imports = Path.Combine(_folder, "imports");
        Directory.CreateDirectory(imports);
        await SyntheticReport.WriteAsync(Path.Combine(imports, "report.parquet"), rows);
        await SyntheticReport.StoreImportAsync(project, "report.parquet", plate, runs.ToDictionary(r => r, _ => plate));

        using (var connection = new SqliteConnection($"Data Source={project};Pooling=False"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText =
                "UPDATE raw_files SET biological_condition = CASE WHEN CAST(substr(raw_file_name, 4) AS INTEGER) % 2 = 0 THEN 'A' ELSE 'B' END";
            command.ExecuteNonQuery();
        }
        SqlitePools.Release(project);
        return project;
    }

    [Fact]
    public async Task ARunBelowTheProteinCutoff_IsInNeitherTheBenchmarkNorTheConfidenceMap()
    {
        string project = await CreateProjectAsync();
        List<string>? mainTab = null, benchmark = null, map = null;
        string? benchmarkName = null, mapName = null;

        await Sta.RunAsync(async () =>
        {
            MainWindow window = ProjectWindow.Create();
            try
            {
                await LoadProject.OpenAsync(window, project);
                mainTab = ProjectWindow.Field<MainControl>(window, "MainControlTab").GetCurrentData()?.RawFileNames.ToList();

                // The benchmark's input, as Evaluate Classifier hands it to its dialog.
                var input = await (Task<(ProteomicsData?, string?)>)typeof(MainWindow).GetMethod("EvaluationInputAsync", Private)!.Invoke(window, null)!;
                benchmark = input.Item1?.RawFileNames.ToList();
                benchmarkName = input.Item2;

                // The map the Classification Confidence Map command saves, up to its Save dialog.
                var built = await (Task<(ConfidenceMapBuilder.Result Result, string? DatasetName)?>)
                    typeof(MainWindow).GetMethod("BuildConfidenceMapAsync", Private)!.Invoke(window, null)!;
                map = built?.Result.Rows.Select(r => r.Run).ToList();
                mapName = built?.DatasetName;
            }
            finally
            {
                window.Close();
            }
        });

        // The main tab's copy keeps every run the plates keep, so a map built from it would hold the short run.
        Assert.Contains(ShortRun, mainTab!);

        Assert.NotNull(benchmark);
        Assert.Equal(Runs - 1, benchmark!.Count);
        Assert.DoesNotContain(ShortRun, benchmark);

        Assert.NotNull(map);
        Assert.Equal(benchmark.OrderBy(r => r, StringComparer.Ordinal), map!.OrderBy(r => r, StringComparer.Ordinal));

        Assert.Contains($"filtered cohort: {Runs - 1} of {Runs} runs", benchmarkName);
        Assert.Contains($"protein groups {Cutoff} or more", benchmarkName);
        Assert.Equal(benchmarkName, mapName);
    }
}
