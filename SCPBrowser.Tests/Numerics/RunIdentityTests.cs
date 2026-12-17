using Microsoft.Data.Sqlite;
using SCPBrowser.Models;
using SCPBrowser.Services;
using SCPBrowser.Tests.Classification;
using SCPBrowser.Tests.Infrastructure;

namespace SCPBrowser.Tests.Numerics;

/// <summary>
/// Runs are told apart as the project database tells them apart: by their names compared ordinally. Two runs named
/// Sample01 and sample01 stay two runs, each with its own class, through the classifier evaluation (cross-validation,
/// leave one out, leave one plate out, leave one class out, the learning curve and the subset stability), the confidence
/// map and the marker classification.
/// </summary>
public class RunIdentityTests
{
    private const string Upper = "Sample01", Lower = "sample01";

    /// <summary>
    /// Three classes of eight cells over two plates, plus Sample01 (a copy of a C0 cell, class C0) and sample01 (a copy
    /// of a C1 cell, class C1), both on plate P1 so that leaving that plate out tests the two together.
    /// </summary>
    private static (ProteomicsData Data, Dictionary<string, string> Plates) TwoRunsDifferingByCase()
    {
        var data = TestProjects.ClassData(classes: 3, cellsPerClass: 8, genes: 150, seed: 31);
        var plates = data.RawFileNames.ToDictionary(r => r, r => int.Parse(r[^2..]) < 4 ? "P1" : "P2");
        foreach (var (run, copyOf, plate) in new[] { (Upper, "C0_cell01", "P1"), (Lower, "C1_cell05", "P1") })
        {
            data.RawFileNames.Add(run);
            data.BiologicalConditionPerFile[run] = data.BiologicalConditionPerFile[copyOf];
            foreach (var row in data.ProteinQuantMatrix.Values)
                if (row.TryGetValue(copyOf, out double value))
                    row[run] = value;
            plates[run] = plate;
        }
        data.TotalRawFiles = data.RawFileNames.Count;
        return (data, plates);
    }

    private static IEnumerable<(string, string)> CallsOfTheTwo(IEnumerable<ClassifierEvaluationService.CellPrediction> cells) =>
        cells.Where(p => p.RunName is Upper or Lower).Select(p => (p.RunName, p.TrueLabel)).Distinct().Order();

    [Fact]
    public void TheEvaluationKeepsTwoRunsThatDifferOnlyByCase()
    {
        var (data, plates) = TwoRunsDifferingByCase();
        var expected = new[] { (Upper, "C0"), (Lower, "C1") }.Order().ToList();

        var report = ClassifierEvaluationService.Run(data, new ClassifierEvaluationService.Options
        {
            Folds = 3, Repeats = 1, RunLoocv = true, LearningCurveSizes = [3], RunSubsetStability = true, SubsetRepeats = 3,
            RunPlates = plates,
        });

        var openSet = ClassifierEvaluationService.Run(data, new ClassifierEvaluationService.Options
        {
            Folds = 3, Repeats = 1, RunLoocv = false, LearningCurveSizes = [], RunSubsetStability = false,
            LeaveOneClassOut = true,
        });

        // Each check on its own, so that every collection that could merge the two runs is seen.
        Assert.Multiple(
            () => Assert.Equal(data.RawFileNames.Count, report.EvaluatedCells),
            () => Assert.Equal(expected, CallsOfTheTwo(report.PerCell)),
            () => Assert.Equal(expected, CallsOfTheTwo(report.LoocvPerCell)),
            () => Assert.Equal(data.RawFileNames.Count, report.LoocvTotal),
            () => Assert.Equal(expected, CallsOfTheTwo(report.LeaveOnePlateOutPerCell)),
            () => Assert.Equal(data.RawFileNames.Count, report.LeaveOnePlateOutTotal),
            () => Assert.Contains(Upper, report.SubsetStability.Keys),
            () => Assert.Contains(Lower, report.SubsetStability.Keys),
            () => Assert.Equal(data.RawFileNames.Count, openSet.EvaluatedCells),
            () => Assert.Equal(expected, CallsOfTheTwo(openSet.PerCell)));
    }

    [Fact]
    public void TheConfidenceMapKeepsTwoRunsThatDifferOnlyByCase()
    {
        var (data, _) = TwoRunsDifferingByCase();

        var map = ConfidenceMapBuilder.Compute(data, ClassifierMethods.Profile);

        Assert.Equal(data.RawFileNames.Count, map.Rows.Count);
        Assert.Equal(new[] { (Upper, "C0"), (Lower, "C1") }.Order(),
            map.Rows.Where(r => r.Run is Upper or Lower).Select(r => (r.Run, r.TrueLabel)).Order());
        // Each was also classified against a reference built without it.
        Assert.All(map.Rows.Where(r => r.Run is Upper or Lower), r => Assert.True(r.HeldOutEvaluated, $"{r.Run} has no held-out call"));
    }

    [Fact]
    public async Task MarkerClassificationKeepsTwoRunsThatDifferOnlyByCase()
    {
        // run00 to run03 (even Alpha, odd Beta), then Sample01 with the Alpha genes and sample01 with the Beta genes.
        var runs = Enumerable.Range(0, 4).Select(r => $"run{r:D2}").Concat(new[] { Upper, Lower }).ToList();
        string path = Path.Combine(TestData.NewScratchFolder("runidentity"), "project.db");
        await new ProjectDatabaseService(path).CreateProjectAsync("run identity test", "");
        await TestProjects.AddRunsAsync(path, runs, MarkerClassificationService.MarkerScorerMethod);
        const int genes = 12;
        using (var connection = new SqliteConnection($"Data Source={path};Pooling=False"))
        {
            connection.Open();
            using var tx = connection.BeginTransaction();
            using (var annotation = connection.CreateCommand())
            {
                annotation.Transaction = tx;
                annotation.CommandText = "INSERT INTO protein_annotations (accession, gene_name) VALUES (@accession, @gene)";
                var accession = annotation.Parameters.Add("@accession", SqliteType.Text);
                var gene = annotation.Parameters.Add("@gene", SqliteType.Text);
                for (int g = 0; g < genes; g++)
                {
                    accession.Value = $"P{g:D4}";
                    gene.Value = TestProjects.Gene(g);
                    annotation.ExecuteNonQuery();
                }
            }
            using (var quant = connection.CreateCommand())
            {
                quant.Transaction = tx;
                quant.CommandText = @"INSERT INTO protein_quant_summary (protein_id, raw_file_id, median_intensity)
                                      SELECT @protein, raw_file_id, @level FROM raw_files WHERE raw_file_name = @run";
                var protein = quant.Parameters.Add("@protein", SqliteType.Text);
                var level = quant.Parameters.Add("@level", SqliteType.Real);
                var run = quant.Parameters.Add("@run", SqliteType.Text);
                for (int r = 0; r < runs.Count; r++)
                    for (int g = 0; g < genes; g++)
                    {
                        // Each class's markers are detected in its own cells only (half of the cells, so they are
                        // trusted on detection); genes 8 to 11 are detected everywhere.
                        bool alpha = runs[r] == Upper || (runs[r] != Lower && r % 2 == 0);
                        bool marker = g < 8;
                        if (marker && alpha != g < 4) continue;
                        protein.Value = $"P{g:D4}";
                        level.Value = (marker ? 100000.0 : 5000.0) + 10 * g + r;
                        run.Value = runs[r];
                        quant.ExecuteNonQuery();
                    }
            }
            tx.Commit();
        }
        var markers = new MarkerClassificationService(path);
        await markers.SaveClassAsync(new MarkerClass { Name = "Alpha", Genes = Enumerable.Range(0, 4).Select(TestProjects.Gene).ToList() });
        await markers.SaveClassAsync(new MarkerClass { Name = "Beta", Genes = Enumerable.Range(4, 4).Select(TestProjects.Gene).ToList() });

        var summary = await markers.ClassifyAndStoreAsync();
        var stored = StoredCalls(path);
        SqlitePools.Release(path);

        Assert.Equal(runs.Count, summary.Values.Sum());
        Assert.Equal(runs.Count, stored.Count);
        Assert.Equal("Alpha", stored[Upper]);
        Assert.Equal("Beta", stored[Lower]);
    }

    /// <summary>The stored call of each run, by its name as the database holds it.</summary>
    private static Dictionary<string, string> StoredCalls(string path)
    {
        using var connection = new SqliteConnection($"Data Source={path};Mode=ReadOnly;Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = @"SELECT rf.raw_file_name, c.predicted_cell_type FROM raw_file_cell_type_classifications c
                                JOIN raw_files rf ON rf.raw_file_id = c.raw_file_id";
        var calls = new Dictionary<string, string>(StringComparer.Ordinal);
        using var reader = command.ExecuteReader();
        while (reader.Read())
            calls[reader.GetString(0)] = reader.GetString(1);
        return calls;
    }
}
