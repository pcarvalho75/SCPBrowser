using System.Windows;
using System.Windows.Controls;
using SCPBrowser.Models;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;
using SCPBrowser.Tests.State;

namespace SCPBrowser.Tests.Numerics;

/// <summary>
/// A protein declared as a key marker of the project passes the embedding's detection floor however few cells measured
/// it, in the Explorer as in HeadlessEmbed: a marker seen in 5% of the cells stays in the PCA input with the floor at 20%.
/// </summary>
public class KeyMarkerFloorTests
{
    private const int Cells = 100;

    // 30 proteins measured in every cell, and P_MARK (gene VIM) measured in 5 of the 100 cells.
    private static ProteomicsData WithARareMarker()
    {
        var rng = new Random(1313);
        var data = new ProteomicsData();
        for (int i = 0; i < Cells; i++)
        {
            string run = $"cell{i:D3}";
            data.RawFileNames.Add(run);
            data.ProteinCountPerFile[run] = i < 5 ? 31 : 30;
            data.PeptideCountPerFile[run] = 1000 + i;
            data.TotalIonCurrentPerFile[run] = 1e8 * (1 + i % 5);
            data.TargetProteinRatioPerFile[run] = 0.01;
        }
        for (int p = 0; p < 30; p++)
        {
            var row = new Dictionary<string, double>();
            for (int i = 0; i < Cells; i++) row[$"cell{i:D3}"] = Math.Exp(10 + 3 * rng.NextDouble());
            data.ProteinQuantMatrix[$"P{p:D2}"] = row;
            data.ProteinToGeneMap[$"P{p:D2}"] = $"GENE{p:D2}";
        }
        data.ProteinQuantMatrix["P_MARK"] = Enumerable.Range(0, 5).ToDictionary(i => $"cell{i:D3}", i => 5000.0 * (i + 1));
        data.ProteinToGeneMap["P_MARK"] = "VIM;VIM2";
        data.TotalRawFiles = Cells;
        data.TotalProteinGroups = 31;
        return data;
    }

    private static (List<string> Proteins, int Kept) PcaInputProteins(HashSet<string>? keyMarkers)
    {
        var settings = DimensionReductionSettings.CreateDefaults();
        settings.MinDetectionRate = 0.2;
        var engine = new EmbeddingEngine(new ScatterPlotOptions { DimRedSettings = settings, AlwaysKeepProteins = keyMarkers }, null, false);
        engine.PreparePcaInput(WithARareMarker(), out var proteins, out _);
        return (proteins, engine.MarkersRescued);
    }

    [Fact]
    public void AKeyMarkerSeenInFivePercentOfCellsPassesATwentyPercentFloor()
    {
        var none = PcaInputProteins(null);
        Assert.DoesNotContain("P_MARK", none.Proteins);
        Assert.Equal(30, none.Proteins.Count);

        // Declared by gene, whatever the case, as the project stores key markers.
        var byGene = PcaInputProteins(new HashSet<string> { "vim" });
        Assert.Contains("P_MARK", byGene.Proteins);
        Assert.Equal(1, byGene.Kept);

        // Declared by protein id, as HeadlessEmbed's --keep-markers does.
        Assert.Contains("P_MARK", PcaInputProteins(new HashSet<string> { "P_MARK" }).Proteins);

        // Another gene does not keep it.
        Assert.DoesNotContain("P_MARK", PcaInputProteins(new HashSet<string> { "KRT18" }).Proteins);
    }

    [Fact]
    public async Task KeyMarkerGenesAreReadFromTheProject()
    {
        string path = Path.Combine(TestData.NewScratchFolder("key-markers"), "project.db");
        var db = new ProjectDatabaseService(path);
        await db.CreateProjectAsync("markers", "");
        Assert.Null(await EmbeddingEngine.KeyMarkerGenesAsync(db));
        await db.SaveKeyMarkersAsync("R67", ["VIM", " CD44 "]);
        await db.SaveKeyMarkersAsync("HepG2", ["ALB"]);
        var genes = await EmbeddingEngine.KeyMarkerGenesAsync(db);

        Assert.Equal(["ALB", "CD44", "VIM"], genes!.OrderBy(g => g));
        Assert.Contains("vim", genes);
        Assert.Null(await EmbeddingEngine.KeyMarkerGenesAsync(null!));
    }

    private sealed record ExplorerShows(string Header, List<string> PcaProteins);

    // The Explorer of a new project (its floor is 20%) over the data with the rare marker, in PCA view.
    private static async Task<ExplorerShows> ExplorerAsync(bool declareMarker)
    {
        string path = Path.Combine(TestData.NewScratchFolder("key-marker-explorer"), "project.db");
        var db = new ProjectDatabaseService(path);
        await db.CreateProjectAsync("markers", "");
        if (declareMarker)
            await db.SaveKeyMarkersAsync("R67", ["VIM"]);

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
            control.UpdateChart(WithARareMarker());
            var view = (ComboBox)control.FindName("ViewModeComboBox");
            view.SelectedItem = view.Items.OfType<ComboBoxItem>().First(i => (string)i.Tag == "PCA");
        });
        await Sta.RunAsync(() => control.WhenChartIdleAsync());
        var shown = Sta.Run(() =>
        {
            var plot = ProjectWindow.Field<ScatterPlotControl>(control, "ScatterPlot");
            var embedding = ProjectWindow.Field<EmbeddingEngine>(plot, "_embedding");
            return new ExplorerShows(((TextBlock)control.FindName("PlotGroupBoxHeader")).Text, embedding.PcaProteinNames.ToList());
        });
        return shown;
    }

    [Fact]
    public async Task TheExplorerKeepsTheProjectsKeyMarkersAndSaysSo()
    {
        var declared = await ExplorerAsync(declareMarker: true);
        Assert.Contains("P_MARK", declared.PcaProteins);
        Assert.Contains("1 key marker(s) kept below the floor", declared.Header);

        var undeclared = await ExplorerAsync(declareMarker: false);
        Assert.DoesNotContain("P_MARK", undeclared.PcaProteins);
        Assert.DoesNotContain("key marker", undeclared.Header);
    }
}
