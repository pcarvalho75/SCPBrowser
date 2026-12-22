using System.Globalization;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Data.Sqlite;
using SCPBrowser.Controls;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;

namespace SCPBrowser.Tests.Classification;

/// <summary>
/// Calls stored before a method's calculation changed are kept as they are and named as such where they are shown (the
/// Explorer's header and hover, the diagnostics export); classifying again replaces them.
/// </summary>
public sealed class EarlierCalculationTests
{
    /// <summary>
    /// Rewrites the stored calls as version 1 of the Standard method stored them: parameters that name no calculation, and
    /// the fingerprint made with those. The composite score is marked, so that a new pass shows.
    /// </summary>
    private static async Task StoreAsEarlierAsync(string path, ProteomicsData data, IEnumerable<string> runs)
    {
        var manager = new CellTypeClassificationManager();
        await manager.LoadDatabaseAsync(path);
        string parameters = ClassificationParameters.ForProfileMethod(
            ClassifierMethods.Create("Standard", manager.Database), manager.Database, null, null, null, calculation: 1);
        Assert.DoesNotContain("calculation", parameters);
        var fingerprints = ClassificationInputs.RunFingerprints(data, runs, parameters, ClassificationInputs.ReferenceDigest(manager.Database));

        using var connection = new SqliteConnection($"Data Source={path};Pooling=False");
        connection.Open();
        foreach (var (run, fingerprint) in fingerprints)
        {
            using var command = connection.CreateCommand();
            command.CommandText = @"UPDATE raw_file_cell_type_classifications SET parameters = @p, input_fingerprint = @f, confidence = 0.123
                                    WHERE raw_file_id = (SELECT raw_file_id FROM raw_files WHERE raw_file_name = @r)";
            command.Parameters.AddWithValue("@p", parameters);
            command.Parameters.AddWithValue("@f", fingerprint);
            command.Parameters.AddWithValue("@r", run);
            Assert.Equal(1, command.ExecuteNonQuery());
        }
    }

    private static async Task<(CellTypeClassificationManager Manager, Dictionary<string, CellTypePredictionResult> Labels)> OpenAsync(
        string path, ProteomicsData data, bool force = false)
    {
        var manager = new CellTypeClassificationManager();
        await manager.LoadDatabaseAsync(path);
        var labels = await manager.GetOrComputePredictionsAsync(data, path, importId: 1, forceRecompute: force);
        SqlitePools.Release(path);
        return (manager, labels);
    }

    [Fact]
    public async Task CallsOfAnEarlierCalculationAreKeptAndNamedUntilTheUserClassifiesAgain()
    {
        var (path, data) = await MissingImportLabelTests.ClassifiedProjectAsync("Standard");
        await StoreAsEarlierAsync(path, data, data.RawFileNames);
        var before = MissingImportLabelTests.StoredRows(path);

        var (manager, labels) = await OpenAsync(path, data);

        Assert.Equal(before, MissingImportLabelTests.StoredRows(path));                        // nothing recomputed, nothing written
        Assert.All(labels.Values, call => Assert.Equal(0.123, call.Confidence));
        Assert.All(labels.Values, call => Assert.True(ClassifierMethods.IsEarlierCalculation(call)));
        Assert.Equal("24 cell type calls were made with an earlier calculation of the Standard method; Reclassify All Cells updates them",
            ClassifierMethods.EarlierCalculationNote(labels.Values));
        Assert.EndsWith(" confidence (earlier calculation)", ClassifierMethods.DescribeConfidence(labels.Values.First()));
        var shown = ConfidenceThresholdView.Apply(labels, 0.9)!.Values.First();
        Assert.Equal("Undetermined", shown.TopCellType);
        Assert.True(ClassifierMethods.IsEarlierCalculation(shown));
        Assert.Equal(["yes"], (await ExportedAsync(manager, labels, data)).Distinct());
        // Asked for again in the same session, they are served from memory as what they are.
        Assert.Same(labels, await manager.GetOrComputePredictionsAsync(data, path, importId: 1));

        var (after, again) = await OpenAsync(path, data, force: true);
        Assert.All(again.Values, call => Assert.False(ClassifierMethods.IsEarlierCalculation(call)));
        Assert.Equal("", ClassifierMethods.EarlierCalculationNote(again.Values));
        Assert.Equal([""], (await ExportedAsync(after, again, data)).Distinct());

        var reopened = (await OpenAsync(path, data)).Labels;
        Assert.All(reopened.Values, call => Assert.Equal(2, call.CalculationVersion));
        Assert.Equal("", ClassifierMethods.EarlierCalculationNote(reopened.Values));
        foreach (var (run, call) in reopened)
            Assert.Equal(again[run].TopScore.MinusLog10PValue, call.TopScore.MinusLog10PValue);
    }

    /// <summary>A pass while an import is missing leaves that import's calls as they were; back together, each is served as what it is.</summary>
    [Fact]
    public async Task CallsOfTwoCalculationsWithOneSettingAreServedTogether()
    {
        var (path, data) = await MissingImportLabelTests.ClassifiedProjectAsync("Standard");
        var earlier = data.RawFileNames.Take(5).ToList();
        await StoreAsEarlierAsync(path, data, earlier);
        var before = MissingImportLabelTests.StoredRows(path);

        var labels = (await OpenAsync(path, data)).Labels;

        Assert.Equal(before, MissingImportLabelTests.StoredRows(path));
        Assert.Equal(earlier.Order(), labels.Where(kv => ClassifierMethods.IsEarlierCalculation(kv.Value)).Select(kv => kv.Key).Order());
        Assert.StartsWith("5 cell type calls were made", ClassifierMethods.EarlierCalculationNote(labels.Values));
    }

    /// <summary>The methods whose calculation has not changed store the same text as before, so none of their calls is touched.</summary>
    [Theory]
    [InlineData("Profile")]
    [InlineData("Quantitative")]
    public async Task OtherMethodsNameNoCalculation(string method)
    {
        var (path, data) = await MissingImportLabelTests.ClassifiedProjectAsync(method);
        var labels = (await OpenAsync(path, data)).Labels;
        Assert.All(labels.Values, call => Assert.Equal((1, false), (call.CalculationVersion, ClassifierMethods.IsEarlierCalculation(call))));
        Assert.DoesNotContain("earlier", ClassifierMethods.DescribeConfidence(labels.Values.First()));
    }

    [Theory]
    [InlineData(null, 1)]
    [InlineData("", 1)]
    [InlineData("not json", 1)]
    [InlineData("[]", 1)]
    [InlineData("{\"method\":\"Standard\"}", 1)]
    [InlineData("{\"calculation\":\"x\"}", 1)]
    [InlineData("{\"calculation\":3}", 3)]
    public void TheStoredParametersNameTheirCalculation(string? parameters, int version) =>
        Assert.Equal(version, ClassificationParameters.CalculationOf(parameters));

    [Fact]
    public async Task TheExplorersHeaderAndHoverNameThem()
    {
        var cells = SCPBrowser.Tests.Plot.SyntheticProject.Create(4, 30, seed: 77);
        CellTypePredictionResult Call(string type, int version) => new()
        {
            TopCellType = type, ScorerMethod = "Standard", Confidence = 0.6, CalculationVersion = version,
            TopScore = new CellTypeScore { CompositeScore = 0.6, HypergeometricPValue = 1e-20, MinusLog10PValue = 20 },
            Scores = new() { [type] = new CellTypeScore { CompositeScore = 0.6, HypergeometricPValue = 1e-20, MinusLog10PValue = 20 } },
        };
        var colours = new Dictionary<string, Color> { ["T"] = Colors.SteelBlue };

        Task<(string Header, string Hover)> Show(int version) => Sta.RunAsync(async () =>
        {
            var control = new PeptideTicControl();
            control.Measure(new Size(1400, 900));
            control.Arrange(new Rect(0, 0, 1400, 900));
            control.UpdateLayout();
            control.UpdateChart(cells);
            control.SetCellTypePredictions(cells.RawFileNames.ToDictionary(r => r, _ => Call("T", version)), colours, selectCellTypeMode: true);
            await control.WhenChartIdleAsync();
            var plot = (ScatterPlotControl)control.FindName("ScatterPlot");
            typeof(ScatterPlotControl).GetMethod("ShowHoverEffectAndTooltip", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(plot, [plot.DataPoints[0], new Point(0, 0)]);
            await Renders.SaveAsync(control, "explorer-calculation-" + version, 1400, 900);
            return (((TextBlock)control.FindName("PlotGroupBoxHeader")).Text, ((TextBlock)plot.FindName("TooltipText")).Text);
        });

        var earlier = await Show(1);
        Assert.Contains("  |  4 cell type calls were made with an earlier calculation of the Standard method; Reclassify All Cells updates them", earlier.Header);
        Assert.Contains("(earlier calculation)", earlier.Hover);
        Assert.Contains("-log(p): " + 20.0.ToString("F1", CultureInfo.CurrentCulture), earlier.Hover);
        var current = await Show(2);
        Assert.DoesNotContain("earlier calculation", current.Header + current.Hover);
    }

    private static async Task<IEnumerable<string>> ExportedAsync(CellTypeClassificationManager manager,
        Dictionary<string, CellTypePredictionResult> labels, ProteomicsData data)
    {
        string file = Path.Combine(TestData.NewScratchFolder("earlier"), "diagnostics.tsv");
        await manager.ExportClassificationDiagnosticsAsync(file, labels, data);
        var lines = File.ReadAllLines(file);
        int column = Array.IndexOf(lines[0].Split('\t'), "EarlierCalculation");
        Assert.True(column > 0);
        return lines.Skip(1).Select(line => line.Split('\t')[column]).ToList();
    }
}
