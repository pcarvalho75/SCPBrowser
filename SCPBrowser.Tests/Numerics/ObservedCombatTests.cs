using System.Windows;
using System.Windows.Controls;
using Microsoft.Data.Sqlite;
using SCPBrowser.Models;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;
using Xunit.Abstractions;

namespace SCPBrowser.Tests.Numerics;

/// <summary>
/// Batch correction of the PCA input. A new project estimates and applies ComBat on the measured values and fills the
/// missing ones afterwards from the corrected values; a project saved without this setting keeps the old order, which
/// fills first and so leaves part of a plate offset in place.
/// </summary>
public class ObservedCombatTests(ITestOutputHelper output)
{
    private const double Offset = 2.0;

    // Two plates of 60 cells and 300 proteins. A protein's log2 level is its own base plus cell noise, and every
    // protein reads Offset higher on plate 2. Each value is missing with the given probability.
    private static (ProteomicsData Data, Dictionary<string, int> PlateOf) TwoPlates(double missing, int seed)
    {
        var rng = new Random(seed);
        var data = new ProteomicsData();
        var plateOf = new Dictionary<string, int>(StringComparer.Ordinal);
        for (int i = 0; i < 120; i++)
        {
            string run = $"cell{i:D3}";
            data.RawFileNames.Add(run);
            plateOf[run] = i < 60 ? 1 : 2;
        }
        for (int j = 0; j < 300; j++)
        {
            double level = 10 + 10 * rng.NextDouble();
            var row = new Dictionary<string, double>();
            foreach (var run in data.RawFileNames)
            {
                double noise = 0.3 * Gaussian(rng);
                bool measured = rng.NextDouble() >= missing;
                if (!measured) continue;
                double log2 = level + noise + (plateOf[run] == 2 ? Offset : 0);
                row[run] = Math.Pow(2, log2) - 1;
            }
            data.ProteinQuantMatrix[$"P{j:D3}"] = row;
        }
        foreach (var run in data.RawFileNames)
            data.ProteinCountPerFile[run] = data.ProteinQuantMatrix.Values.Count(r => r.ContainsKey(run));
        data.TotalRawFiles = data.RawFileNames.Count;
        return (data, plateOf);
    }

    private static double Gaussian(Random rng)
    {
        double u1 = 1.0 - rng.NextDouble(), u2 = rng.NextDouble();
        return Math.Sqrt(-2 * Math.Log(u1)) * Math.Cos(2 * Math.PI * u2);
    }

    private static DimensionReductionSettings Settings(bool onMeasured)
    {
        var s = DimensionReductionSettings.CreateDefaults();
        s.Normalization = CellNormalization.None;
        s.MissingValues = MissingValueMode.ProteinMean;
        s.ZScoreScale = false;
        s.MinDetectionRate = 0;
        s.CombatOnObservedValues = onMeasured;
        return s;
    }

    // The PCA input after batch correction, and the plate-2 minus plate-1 mean of the measured entries, averaged over
    // proteins: what is left of the offset.
    private static (double Residual, double[,] Matrix, List<string> Proteins, List<string> Runs, string? Warning) Corrected(
        ProteomicsData data, Dictionary<string, int> plateOf, bool onMeasured)
    {
        var options = new ScatterPlotOptions
        {
            DimRedSettings = Settings(onMeasured),
            ApplyBatchCorrection = true,
            BatchLabelPerFile = plateOf,
        };
        var engine = new EmbeddingEngine(options, hvpProteinIds: null, hideUnselected: false);
        var matrix = engine.PreparePcaInput(data, out var proteins, out var runs);
        double total = 0;
        for (int j = 0; j < proteins.Count; j++)
        {
            var row = data.ProteinQuantMatrix[proteins[j]];
            double s1 = 0, s2 = 0;
            int n1 = 0, n2 = 0;
            for (int i = 0; i < runs.Count; i++)
            {
                if (!row.ContainsKey(runs[i])) continue;
                if (plateOf[runs[i]] == 1) { s1 += matrix[i, j]; n1++; } else { s2 += matrix[i, j]; n2++; }
            }
            total += s2 / n2 - s1 / n1;
        }
        return (total / proteins.Count, matrix, proteins, runs, engine.BatchCorrectionWarning);
    }

    [Fact]
    public void PlateOffsetIsRemovedWithinFivePercentAtSixtyPercentMissing()
    {
        var (data, plateOf) = TwoPlates(missing: 0.6, seed: 707);
        var (residual, matrix, proteins, runs, _) = Corrected(data, plateOf, onMeasured: true);
        output.WriteLine($"measured-value order: {residual:0.0000} of the {Offset} offset left ({residual / Offset:P1})");

        Assert.True(Math.Abs(residual) <= 0.05 * Offset, $"offset left after correction: {residual:0.000} of {Offset}");

        // Missing values are filled afterwards with the protein's mean over its corrected measured values.
        for (int j = 0; j < proteins.Count; j++)
        {
            var row = data.ProteinQuantMatrix[proteins[j]];
            var measured = Enumerable.Range(0, runs.Count).Where(i => row.ContainsKey(runs[i])).Select(i => matrix[i, j]).ToList();
            double mean = measured.Average();
            for (int i = 0; i < runs.Count; i++)
                if (!row.ContainsKey(runs[i]))
                    Assert.Equal(mean, matrix[i, j], 9);
        }
    }

    [Fact]
    public void FillingFirstLeavesMostOfTheOffset()
    {
        var (data, plateOf) = TwoPlates(missing: 0.6, seed: 707);
        var (residual, _, _, _, _) = Corrected(data, plateOf, onMeasured: false);
        output.WriteLine($"fill-first order: {residual:0.0000} of the {Offset} offset left ({residual / Offset:P1})");

        // The stored projects' order: each plate's mean is pulled toward the global mean by the 60% filled with it,
        // so only about 40% of the offset is estimated and removed.
        Assert.InRange(residual / Offset, 0.45, 0.75);
    }

    [Fact]
    public void WithNothingMissingBothOrdersAgree()
    {
        var (data, plateOf) = TwoPlates(missing: 0, seed: 708);
        var onMeasured = Corrected(data, plateOf, onMeasured: true);
        var filledFirst = Corrected(data, plateOf, onMeasured: false);

        Assert.True(Math.Abs(onMeasured.Residual) <= 0.05 * Offset);
        for (int i = 0; i < onMeasured.Runs.Count; i++)
            for (int j = 0; j < onMeasured.Proteins.Count; j++)
                Assert.Equal(filledFirst.Matrix[i, j], onMeasured.Matrix[i, j], 9);
    }

    [Fact]
    public void MeasuredValueCombatEqualsComBatOnACompleteMatrixWithACovariate()
    {
        var rng = new Random(709);
        const int n = 48, p = 70;
        var data = new double[n, p];
        var observed = new bool[n, p];
        var batches = new List<int>();
        var covariate = new List<int>();
        for (int i = 0; i < n; i++)
        {
            batches.Add(i % 3);
            covariate.Add((i / 3) % 2);
        }
        for (int j = 0; j < p; j++)
            for (int i = 0; i < n; i++)
            {
                data[i, j] = 12 + j * 0.05 + batches[i] * (0.5 + 0.01 * j) + covariate[i] * 1.5 + Gaussian(rng) * (0.2 + 0.1 * batches[i]);
                observed[i, j] = true;
            }

        var combat = new ComBatService();
        var reference = combat.Apply(data, batches, covariate);
        var measured = combat.ApplyOnObserved(data, observed, batches, covariate);

        Assert.True(reference.Success);
        Assert.True(measured.Success);
        Assert.Equal(0, measured.FeaturesNotCorrected);
        for (int i = 0; i < n; i++)
            for (int j = 0; j < p; j++)
                Assert.Equal(reference.CorrectedData[i, j], measured.CorrectedData[i, j], 9);
    }

    [Fact]
    public void ProteinMeasuredOnOnePlateIsLeftAsItIsAndCounted()
    {
        var rng = new Random(710);
        const int n = 20, p = 12;
        var data = new double[n, p];
        var observed = new bool[n, p];
        var batches = Enumerable.Range(0, n).Select(i => i < 10 ? 0 : 1).ToList();
        for (int i = 0; i < n; i++)
            for (int j = 0; j < p; j++)
            {
                data[i, j] = 10 + j + batches[i] + 0.2 * Gaussian(rng);
                // Protein 0 is measured on the first plate only.
                observed[i, j] = j != 0 || batches[i] == 0;
            }

        var result = new ComBatService().ApplyOnObserved(data, observed, batches);

        Assert.True(result.Success);
        Assert.Equal(1, result.FeaturesNotCorrected);
        for (int i = 0; i < n; i++)
            Assert.Equal(data[i, 0], result.CorrectedData[i, 0]);
        // Unmeasured entries come back unchanged for the caller to fill.
        Assert.Equal(data[15, 0], result.CorrectedData[15, 0]);
        // The other proteins lose the plate offset.
        double plate0 = Enumerable.Range(0, 10).Average(i => result.CorrectedData[i, 5]);
        double plate1 = Enumerable.Range(10, 10).Average(i => result.CorrectedData[i, 5]);
        Assert.True(Math.Abs(plate1 - plate0) < 0.2);
    }

    [Fact]
    public void EngineSaysWhichProteinsWereLeftUncorrected()
    {
        var (data, plateOf) = TwoPlates(missing: 0.3, seed: 711);
        // One protein seen only on plate 1.
        data.ProteinQuantMatrix["P000"] = data.ProteinQuantMatrix["P000"]
            .Where(kv => plateOf[kv.Key] == 1).ToDictionary(kv => kv.Key, kv => kv.Value);
        var (_, _, _, _, warning) = Corrected(data, plateOf, onMeasured: true);

        Assert.NotNull(warning);
        Assert.Contains("1 protein(s) measured in only one plate", warning);
    }

    [Fact]
    public async Task NewProjectStartsWithMeasuredValueCombatAndStoredProjectsDoNot()
    {
        string created = Path.Combine(TestData.NewScratchFolder("combat-new"), "project.db");
        await new ProjectDatabaseService(created).CreateProjectAsync("combat", "");
        string old = Path.Combine(TestData.NewScratchFolder("combat-old"), "project.db");
        await new ProjectDatabaseService(old).CreateSchemaOnlyAsync();

        var fresh = await DimensionReductionSettings.LoadAsync(new ProjectDatabaseService(created));
        var stored = await DimensionReductionSettings.LoadAsync(new ProjectDatabaseService(old));
        var switched = stored.Clone();
        switched.CombatOnObservedValues = true;
        await switched.SaveAsync(new ProjectDatabaseService(old));
        var reloaded = await DimensionReductionSettings.LoadAsync(new ProjectDatabaseService(old));
        SqlitePools.Release(created, old);

        Assert.True(fresh.CombatOnObservedValues);
        Assert.False(stored.CombatOnObservedValues);
        Assert.True(switched.DiffersFrom(stored));
        Assert.True(reloaded.CombatOnObservedValues);
    }

    private sealed record ExplorerShows(bool? Switch, string Header);

    // The Explorer of a project with Batch Correction ticked, in PCA view over 12 cells on two plates and 20 proteins.
    private static async Task<ExplorerShows> ExplorerWithBatchCorrectionAsync(string projectPath)
    {
        var control = Sta.Run(() =>
        {
            var c = new PeptideTicControl();
            c.Measure(new Size(1400, 900));
            c.Arrange(new Rect(0, 0, 1400, 900));
            c.UpdateLayout();
            c.SetDatabaseService(new ProjectDatabaseService(projectPath));
            return c;
        });
        Sta.WaitForIdle();
        Sta.Run(() =>
        {
            // Ticked before there is data, so the box only records the setting and the chart is drawn once.
            ((CheckBox)control.FindName("BatchCorrectionCheckBox")).IsChecked = true;
            var data = Plot.SyntheticProject.Create(12, 20, seed: 62);
            // The header names a correction only when plates were corrected.
            control.SetPlateMapping(data.RawFileNames.Select((run, i) => (run, i)).ToDictionary(x => x.run, x => 1 + x.i % 2),
                new Dictionary<int, string> { [1] = "Plate 1", [2] = "Plate 2" });
            control.UpdateChart(data);
            var view = (ComboBox)control.FindName("ViewModeComboBox");
            view.SelectedItem = view.Items.OfType<ComboBoxItem>().First(i => (string)i.Tag == "PCA");
        });
        Sta.WaitForIdle();
        await Sta.RunAsync(() => control.WhenChartIdleAsync());
        var shown = Sta.Run(() => new ExplorerShows(
            ((CheckBox)control.FindName("ObservedCombatCheckBox")).IsChecked,
            ((TextBlock)control.FindName("PlotGroupBoxHeader")).Text));
        SqlitePools.Release(projectPath);
        return shown;
    }

    [Fact]
    public async Task ExplorerHeaderNamesTheBatchCorrectionRule()
    {
        string created = Path.Combine(TestData.NewScratchFolder("combat-explorer-new"), "project.db");
        await new ProjectDatabaseService(created).CreateProjectAsync("combat", "");
        string old = Path.Combine(TestData.NewScratchFolder("combat-explorer-old"), "project.db");
        await new ProjectDatabaseService(old).CreateSchemaOnlyAsync();
        SqlitePools.Release(created, old);

        var fresh = await ExplorerWithBatchCorrectionAsync(created);
        var stored = await ExplorerWithBatchCorrectionAsync(old);

        Assert.True(fresh.Switch);
        Assert.Contains("batch correction on measured values", fresh.Header);
        Assert.False(stored.Switch);
        Assert.Contains("batch correction after filling", stored.Header);
    }
}
