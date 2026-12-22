using System.Windows;
using System.Windows.Controls;
using Microsoft.Data.Sqlite;
using SCPBrowser.Models;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;

namespace SCPBrowser.Tests.Numerics;

/// <summary>
/// Z-scoring of the PCA input. A new project takes each protein's mean and standard deviation from the cells where it
/// was measured and leaves the other cells at 0, with a detection floor of 20%; a project saved without these
/// settings keeps the old rule, which takes both over every cell after missing values are filled and so inflates the
/// z-scores of sparsely measured proteins.
/// </summary>
public class ObservedScalingTests
{
    private const int Cells = 100;

    // Three proteins measured in every cell, and SPARSE measured in the first 5 cells only (5%), with log2 values
    // 10, 11, 12, 13, 14 there: mean 12, standard deviation sqrt(2) over the measured cells.
    private static ProteomicsData SparseAndDense()
    {
        var data = new ProteomicsData();
        for (int i = 0; i < Cells; i++)
        {
            string run = $"cell{i:D3}";
            data.RawFileNames.Add(run);
            data.ProteinCountPerFile[run] = i < 5 ? 4 : 3;
        }
        for (int d = 0; d < 3; d++)
        {
            var row = new Dictionary<string, double>();
            for (int i = 0; i < Cells; i++)
                row[$"cell{i:D3}"] = 1000.0 * (1 + (i * (d + 3)) % 11) * (d + 1);
            data.ProteinQuantMatrix[$"DENSE{d}"] = row;
        }
        var sparse = new Dictionary<string, double>();
        for (int k = 0; k < 5; k++)
            sparse[$"cell{k:D3}"] = Math.Pow(2, 10 + k) - 1;
        data.ProteinQuantMatrix["SPARSE"] = sparse;
        data.TotalRawFiles = Cells;
        return data;
    }

    private static DimensionReductionSettings Plain(bool observedOnly)
    {
        var s = DimensionReductionSettings.CreateDefaults();
        s.Normalization = CellNormalization.None;
        s.MissingValues = MissingValueMode.ProteinMean;
        s.MinDetectionRate = 0;
        s.ZScoreScale = true;
        s.ClipMaxValue = 10;
        s.ScaleOnObservedValues = observedOnly;
        return s;
    }

    private static double[] SparseColumn(ProteomicsData data, DimensionReductionSettings settings)
    {
        var engine = new EmbeddingEngine(new ScatterPlotOptions { DimRedSettings = settings }, hvpProteinIds: null, hideUnselected: false);
        var matrix = engine.PreparePcaInput(data, out var proteins, out var runs);
        Assert.Equal(data.RawFileNames, runs);
        int j = proteins.IndexOf("SPARSE");
        Assert.True(j >= 0);
        return Enumerable.Range(0, runs.Count).Select(i => matrix[i, j]).ToArray();
    }

    [Fact]
    public void ProteinMeasuredInFivePercentOfCellsIsScaledOnItsMeasuredValues()
    {
        var z = SparseColumn(SparseAndDense(), Plain(observedOnly: true));

        double sd = Math.Sqrt(2);
        for (int k = 0; k < 5; k++)
            Assert.Equal((10 + k - 12) / sd, z[k], 12);
        // The cells that did not measure it sit at its centre.
        Assert.All(z.Skip(5), v => Assert.Equal(0.0, v));
    }

    [Fact]
    public void OldRuleInflatesTheSameZScoresAboutFourAndAHalfTimes()
    {
        var data = SparseAndDense();
        var observed = SparseColumn(data, Plain(observedOnly: true));
        var old = SparseColumn(data, Plain(observedOnly: false));

        // Filled with its mean in 95 of 100 cells, the column's standard deviation shrinks by sqrt(5/100).
        double inflation = Math.Sqrt(Cells / 5.0);
        Assert.Equal(4.47, inflation, 2);
        for (int k = 0; k < 5; k++)
        {
            if (k == 2) continue; // the cell at the mean has z = 0 under both rules
            Assert.Equal(inflation, old[k] / observed[k], 9);
        }
    }

    // The scaling loop as it was before measured-value scaling existed, kept verbatim as the reference.
    private static void OldZScore(double[,] matrix, double clipMax)
    {
        int nSamples = matrix.GetLength(0), nProteins = matrix.GetLength(1);
        for (int j = 0; j < nProteins; j++)
        {
            double sum = 0;
            for (int i = 0; i < nSamples; i++)
                sum += matrix[i, j];
            double mean = sum / nSamples;
            double sumSq = 0;
            for (int i = 0; i < nSamples; i++)
            {
                double diff = matrix[i, j] - mean;
                sumSq += diff * diff;
            }
            double std = Math.Sqrt(sumSq / nSamples);
            if (std > 1e-12)
            {
                for (int i = 0; i < nSamples; i++)
                {
                    double scaled = (matrix[i, j] - mean) / std;
                    matrix[i, j] = Math.Clamp(scaled, -clipMax, clipMax);
                }
            }
            else
            {
                for (int i = 0; i < nSamples; i++)
                    matrix[i, j] = 0;
            }
        }
    }

    [Fact]
    public void OldRuleGivesTheSameBitsAsBefore()
    {
        var rng = new Random(606);
        const int n = 57, p = 41;
        var matrix = new double[n, p];
        var observed = new bool[n, p];
        for (int i = 0; i < n; i++)
            for (int j = 0; j < p; j++)
            {
                observed[i, j] = rng.NextDouble() < 0.4 + 0.5 * j / p;
                matrix[i, j] = observed[i, j] ? 8 + 10 * rng.NextDouble() : 13.0 + j * 0.01;
            }
        for (int i = 0; i < n; i++) matrix[i, 3] = 5.5;        // no spread
        matrix[0, 7] = 1e6;                                      // clipped
        var reference = (double[,])matrix.Clone();

        OldZScore(reference, 4.0);
        EmbeddingEngine.ZScoreColumns(matrix, observed, 4.0, observedOnly: false);

        for (int i = 0; i < n; i++)
            for (int j = 0; j < p; j++)
                Assert.Equal(BitConverter.DoubleToInt64Bits(reference[i, j]), BitConverter.DoubleToInt64Bits(matrix[i, j]));
    }

    [Fact]
    public void MeasuredValueScalingHandlesColumnsWithOneOrNoMeasurement()
    {
        var matrix = new double[,] { { 3, 7, 1 }, { 4, 7, 2 }, { 5, 7, 3 } };
        var observed = new bool[,] { { true, false, true }, { false, false, true }, { false, false, true } };
        EmbeddingEngine.ZScoreColumns(matrix, observed, 10, observedOnly: true);

        for (int i = 0; i < 3; i++)
        {
            Assert.Equal(0.0, matrix[i, 0]); // one measurement: no spread
            Assert.Equal(0.0, matrix[i, 1]); // never measured
        }
        Assert.Equal(-Math.Sqrt(1.5), matrix[0, 2], 12);
        Assert.Equal(0.0, matrix[1, 2], 12);
        Assert.Equal(Math.Sqrt(1.5), matrix[2, 2], 12);
    }

    private static async Task<string> NewProjectAsync()
    {
        string path = Path.Combine(TestData.NewScratchFolder("scaling-new"), "project.db");
        await new ProjectDatabaseService(path).CreateProjectAsync("scaling", "");
        SqlitePools.Release(path);
        return path;
    }

    private static async Task<string> OldProjectAsync()
    {
        string path = Path.Combine(TestData.NewScratchFolder("scaling-old"), "project.db");
        await new ProjectDatabaseService(path).CreateSchemaOnlyAsync();
        SqlitePools.Release(path);
        return path;
    }

    [Fact]
    public async Task NewProjectStartsWithMeasuredValueScalingAndTheTwentyPercentFloor()
    {
        string path = await NewProjectAsync();
        var settings = await DimensionReductionSettings.LoadAsync(new ProjectDatabaseService(path));
        SqlitePools.Release(path);

        Assert.True(settings.ScaleOnObservedValues);
        Assert.Equal(0.2, settings.MinDetectionRate);
        Assert.True(settings.ClassifiedLabelsOnly);
        Assert.True(settings.FastPca);
        // Everything else is the factory default, apart from batch correction and every other step on measured values, the embedding
        // reading only classified labels, and the fast PCA.
        var expected = DimensionReductionSettings.CreateDefaults();
        expected.ScaleOnObservedValues = true;
        expected.CombatOnObservedValues = true;
        expected.AllStepsOnMeasuredValues = true;
        expected.ClassifiedLabelsOnly = true;
        expected.FastPca = true;
        expected.MinDetectionRate = 0.2;
        Assert.False(expected.DiffersFrom(settings));
    }

    [Fact]
    public async Task ProjectWithoutTheSettingsKeepsTheOldScalingAndNoFloor()
    {
        string path = await OldProjectAsync();
        var settings = await DimensionReductionSettings.LoadAsync(new ProjectDatabaseService(path));
        SqlitePools.Release(path);

        Assert.False(settings.ScaleOnObservedValues);
        Assert.Equal(0.0, settings.MinDetectionRate);
        Assert.False(DimensionReductionSettings.CreateDefaults().DiffersFrom(settings));
    }

    [DataFact]
    public async Task GroundTruth2ProjectKeepsTheOldScaling()
    {
        string copy = Path.Combine(TestData.NewScratchFolder("scaling-gt2"), "project.db");
        File.Copy(TestData.RequireFile("groundtruth2", "project.db"), copy);
        var settings = await DimensionReductionSettings.LoadAsync(new ProjectDatabaseService(copy));
        SqlitePools.Release(copy);

        Assert.False(settings.ScaleOnObservedValues);
        Assert.Equal(0.0, settings.MinDetectionRate);
        Assert.True(settings.ZScoreScale);
    }

    [Fact]
    public async Task SwitchIsSavedComparedAndCopied()
    {
        string path = await OldProjectAsync();
        var db = new ProjectDatabaseService(path);
        var settings = await DimensionReductionSettings.LoadAsync(db);
        var switched = settings.Clone();
        switched.ScaleOnObservedValues = true;

        Assert.True(switched.DiffersFrom(settings));
        Assert.True(switched.Clone().ScaleOnObservedValues);

        await switched.SaveAsync(db);
        var reloaded = await DimensionReductionSettings.LoadAsync(db);
        SqlitePools.Release(path);
        Assert.True(reloaded.ScaleOnObservedValues);
        Assert.False(reloaded.DiffersFrom(switched));
    }

    private sealed record ExplorerShows(bool? Switch, string Floor, string Header);

    // The Explorer of a project, in PCA view over 12 cells and 20 proteins, with its embedding settings loaded from the
    // project.
    private static async Task<ExplorerShows> ExplorerOfAsync(string projectPath)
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
            var data = Plot.SyntheticProject.Create(12, 20, seed: 61);
            control.UpdateChart(data);
            var view = (ComboBox)control.FindName("ViewModeComboBox");
            view.SelectedItem = view.Items.OfType<ComboBoxItem>().First(i => (string)i.Tag == "PCA");
        });
        await Sta.RunAsync(() => control.WhenChartIdleAsync());
        var shown = Sta.Run(() => new ExplorerShows(
            ((CheckBox)control.FindName("ObservedScalingCheckBox")).IsChecked,
            ((TextBox)control.FindName("MinDetectionTextBox")).Text,
            ((TextBlock)control.FindName("PlotGroupBoxHeader")).Text));
        SqlitePools.Release(projectPath);
        return shown;
    }

    [Fact]
    public async Task ExplorerOfANewProjectShowsAndUsesMeasuredValueScaling()
    {
        var shown = await ExplorerOfAsync(await NewProjectAsync());

        Assert.True(shown.Switch);
        Assert.Equal("20", shown.Floor);
        Assert.Contains("z-scored on measured values", shown.Header);
        Assert.Contains("12 cells in embedding", shown.Header);
    }

    [Fact]
    public async Task ExplorerOfAnOldProjectShowsTheOldRule()
    {
        var shown = await ExplorerOfAsync(await OldProjectAsync());

        Assert.False(shown.Switch);
        Assert.Equal("0", shown.Floor);
        Assert.Contains("z-scored with missing values filled", shown.Header);
    }
}
