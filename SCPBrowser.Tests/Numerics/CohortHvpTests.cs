using System.Windows;
using System.Windows.Controls;
using Microsoft.Data.Sqlite;
using SCPBrowser.Models;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;
using Xunit.Abstractions;

namespace SCPBrowser.Tests.Numerics;

/// <summary>
/// With Hide Grey Dots on and a population unticked, the highly variable proteins of the embedding are ranked over
/// the cells left in it, not over every cell the filters kept, and the Explorer header says how many cells ranked them.
/// </summary>
public class CohortHvpTests(ITestOutputHelper output)
{
    private const int HvpCount = 40;

    // 30 cells of "A" and 30 of "B", 200 proteins measured everywhere. MARK proteins (0 to 49) separate A from B, VAR
    // proteins (50 to 99) vary a lot inside A and barely in B, the rest are quiet: the ranking over all 60 cells and
    // the ranking over A alone pick different proteins.
    private static ProteomicsData TwoPopulations()
    {
        var rng = new Random(1212);
        var data = new ProteomicsData();
        for (int i = 0; i < 60; i++)
        {
            string run = $"cell{i:D2}";
            data.RawFileNames.Add(run);
            data.BiologicalConditionPerFile[run] = i < 30 ? "A" : "B";
            data.ProteinCountPerFile[run] = 200;
            data.PeptideCountPerFile[run] = 1000 + i;
            data.TotalIonCurrentPerFile[run] = 1e8 * (1 + i % 7);
            data.TargetProteinRatioPerFile[run] = 0.01;
        }
        for (int p = 0; p < 200; p++)
        {
            var row = new Dictionary<string, double>();
            for (int i = 0; i < 60; i++)
            {
                bool a = i < 30;
                double log2 = 12 + 0.1 * rng.NextDouble();
                if (p < 50) log2 += a ? 3 : 0;
                else if (p < 100 && a) log2 += 2.5 * rng.NextDouble();
                row[$"cell{i:D2}"] = Math.Pow(2, log2);
            }
            data.ProteinQuantMatrix[p < 50 ? $"MARK{p:D3}" : p < 100 ? $"VAR{p:D3}" : $"BG{p:D3}"] = row;
        }
        data.TotalRawFiles = 60;
        data.TotalProteinGroups = 200;
        return data;
    }

    private static List<string> Cells(ProteomicsData data, string population) =>
        data.RawFileNames.Where(r => data.BiologicalConditionPerFile[r] == population).ToList();

    private static DimensionReductionSettings HvpSettings()
    {
        var s = DimensionReductionSettings.CreateDefaults();
        s.UseHvpFilter = true;
        s.HvpCount = HvpCount;
        return s;
    }

    [Fact]
    public void OverEveryCellTheRankingIsTheOneTheExplorerTakes()
    {
        var data = TwoPopulations();
        // As the filter pass ranks and the Explorer then takes the top of it.
        var results = new HighlyVariableProteinsService().FindHighlyVariableProteins(
            data.ProteinQuantMatrix, nTopProteins: 2000, loessSpan: 0.3, minDetectionRate: 0.05, minAbsoluteDetections: 20);
        var explorer = results.Where(h => h.IsScored).OrderByDescending(h => h.VarianceStandardized).Take(HvpCount)
            .Select(h => h.ProteinId).ToHashSet();

        var all = HighlyVariableProteinsService.TopProteinsOver(data, data.RawFileNames, HvpCount);

        Assert.NotNull(all);
        Assert.Equal(explorer.OrderBy(p => p), all!.OrderBy(p => p));
    }

    private static (HashSet<string> Proteins, int RankedOn, int Cohort) Embedded(ProteomicsData data, HashSet<string> givenHvps, bool hideUnselected)
    {
        var options = new ScatterPlotOptions
        {
            DimRedSettings = HvpSettings(),
            UseUmapView = true,
            BioConditionPerFile = new Dictionary<string, string>(data.BiologicalConditionPerFile),
            CheckedBioConditions = new HashSet<string> { "A" },
        };
        var engine = new EmbeddingEngine(options, givenHvps, hideUnselected);
        engine.PreparePcaInput(data, out var proteins, out var runs);
        return (proteins.ToHashSet(), engine.HvpRankedOnCells, runs.Count);
    }

    [Fact]
    public void HidingAPopulationRanksTheProteinsOverTheCellsLeft()
    {
        var data = TwoPopulations();
        var overAll = HighlyVariableProteinsService.TopProteinsOver(data, data.RawFileNames, HvpCount)!;
        var overA = HighlyVariableProteinsService.TopProteinsOver(data, Cells(data, "A"), HvpCount)!;
        Assert.NotEqual(overAll.OrderBy(p => p), overA.OrderBy(p => p));
        output.WriteLine($"{overAll.Intersect(overA).Count()} of the {HvpCount} proteins ranked over all 60 cells are also in the top {HvpCount} over A's 30");

        var hidden = Embedded(data, overAll, hideUnselected: true);
        Assert.Equal(30, hidden.Cohort);
        Assert.Equal(30, hidden.RankedOn);
        Assert.Equal(overA.OrderBy(p => p), hidden.Proteins.OrderBy(p => p));

        // Greyed but not hidden, B still belongs to the embedding and to the ranking.
        var shown = Embedded(data, overAll, hideUnselected: false);
        Assert.Equal(60, shown.Cohort);
        Assert.Equal(60, shown.RankedOn);
        Assert.Equal(overAll.OrderBy(p => p), shown.Proteins.OrderBy(p => p));
    }

    [Fact]
    public void WithoutTheHvpFilterNoRankingIsReported()
    {
        var data = TwoPopulations();
        var hidden = Embedded(data, givenHvps: null!, hideUnselected: true);
        Assert.Equal(0, hidden.RankedOn);
        Assert.Equal(200, hidden.Proteins.Count);
    }

    [Fact]
    public async Task ExplorerHeaderSaysHowManyCellsRankedTheProteins()
    {
        var data = TwoPopulations();
        string path = Path.Combine(TestData.NewScratchFolder("cohort-hvp"), "project.db");
        await new ProjectDatabaseService(path).CreateSchemaOnlyAsync();
        await HvpSettings().SaveAsync(new ProjectDatabaseService(path));
        SqliteConnection.ClearAllPools();
        var ranking = new HighlyVariableProteinsService().FindHighlyVariableProteins(
            data.ProteinQuantMatrix, nTopProteins: 2000, loessSpan: 0.3, minDetectionRate: 0.05, minAbsoluteDetections: 20);

        var control = Sta.Run(() =>
        {
            var c = new PeptideTicControl();
            c.Measure(new Size(1400, 900));
            c.Arrange(new Rect(0, 0, 1400, 900));
            c.UpdateLayout();
            c.SetDatabaseService(new ProjectDatabaseService(path));
            return c;
        });
        Sta.WaitForIdle();
        Sta.Run(() =>
        {
            control.EnableBioConditionClassification(true);
            control.SetHvpResults(ranking);
            control.UpdateChart(data);
            var view = (ComboBox)control.FindName("ViewModeComboBox");
            view.SelectedItem = view.Items.OfType<ComboBoxItem>().First(i => (string)i.Tag == "PCA");
            var colour = (ComboBox)control.FindName("ColorModeComboBox");
            colour.SelectedItem = colour.Items.OfType<ComboBoxItem>().First(i => (string)i.Tag == "BioCondition");
            ((CheckBox)control.FindName("HideGreyDotsCheckBox")).IsChecked = true;
        });
        await Sta.RunAsync(() => control.WhenChartIdleAsync());
        string before = Sta.Run(() => ((TextBlock)control.FindName("PlotGroupBoxHeader")).Text);

        Sta.Run(() =>
        {
            var legend = (Panel)control.FindName("BioConditionCheckboxes");
            legend.Children.OfType<CheckBox>().First(c => (string)c.Tag == "B").IsChecked = false;
        });
        await Sta.RunAsync(() => control.WhenChartIdleAsync());
        string after = Sta.Run(() => ((TextBlock)control.FindName("PlotGroupBoxHeader")).Text);
        SqliteConnection.ClearAllPools();

        Assert.Contains($"{HvpCount} proteins in embedding (top HVPs of 60 cells)", before);
        Assert.Contains($"{HvpCount} proteins in embedding (top HVPs of 30 cells)", after);
        Assert.Contains("30 cells in embedding", after);
    }
}
