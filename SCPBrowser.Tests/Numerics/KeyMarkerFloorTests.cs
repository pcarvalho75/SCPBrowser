using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Data.Sqlite;
using SCPBrowser.Models;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;
using SCPBrowser.Tests.State;

namespace SCPBrowser.Tests.Numerics;

/// <summary>
/// A protein declared as a key marker of the project passes the embedding's detection floor however few cells measured
/// it, in the Explorer as in HeadlessEmbed: a marker seen in 5% of the cells stays in the PCA input with the floor at 20%.
/// The header counts the protein groups kept that way, and only when the floor took effect; a marker list that cannot be
/// read fails the redraw instead of reading as no markers.
/// </summary>
public class KeyMarkerFloorTests
{
    private const int Cells = 100;

    // Proteins measured in every cell, and P_MARK (gene VIM) measured in 5 of the 100 cells. With a second group, P_MARK2
    // (also gene VIM) is measured in 5 other cells.
    private static ProteomicsData WithARareMarker(int fullProteins = 30, bool secondGroup = false)
    {
        var rng = new Random(1313);
        var data = new ProteomicsData();
        for (int i = 0; i < Cells; i++)
        {
            string run = $"cell{i:D3}";
            data.RawFileNames.Add(run);
            data.ProteinCountPerFile[run] = fullProteins + (i < (secondGroup ? 10 : 5) ? 1 : 0);
            data.PeptideCountPerFile[run] = 1000 + i;
            data.TotalIonCurrentPerFile[run] = 1e8 * (1 + i % 5);
            data.TargetProteinRatioPerFile[run] = 0.01;
        }
        for (int p = 0; p < fullProteins; p++)
        {
            var row = new Dictionary<string, double>();
            for (int i = 0; i < Cells; i++) row[$"cell{i:D3}"] = Math.Exp(10 + 3 * rng.NextDouble());
            data.ProteinQuantMatrix[$"P{p:D2}"] = row;
            data.ProteinToGeneMap[$"P{p:D2}"] = $"GENE{p:D2}";
        }
        data.ProteinQuantMatrix["P_MARK"] = Enumerable.Range(0, 5).ToDictionary(i => $"cell{i:D3}", i => 5000.0 * (i + 1));
        data.ProteinToGeneMap["P_MARK"] = "VIM;VIM2";
        if (secondGroup)
        {
            data.ProteinQuantMatrix["P_MARK2"] = Enumerable.Range(5, 5).ToDictionary(i => $"cell{i:D3}", i => 3000.0 * (i + 1));
            data.ProteinToGeneMap["P_MARK2"] = "VIM";
        }
        data.TotalRawFiles = Cells;
        data.TotalProteinGroups = data.ProteinQuantMatrix.Count;
        return data;
    }

    private sealed record PcaInput(List<string> Proteins, int Kept, string? FloorWarning);

    private static PcaInput PcaInputOf(HashSet<string>? keyMarkers, ProteomicsData? data = null)
    {
        var settings = DimensionReductionSettings.CreateDefaults();
        settings.MinDetectionRate = 0.2;
        var engine = new EmbeddingEngine(new ScatterPlotOptions { DimRedSettings = settings, AlwaysKeepProteins = keyMarkers }, null, false);
        engine.PreparePcaInput(data ?? WithARareMarker(), out var proteins, out _);
        return new PcaInput(proteins, engine.MarkersRescued, engine.CoverageFloorWarning);
    }

    [Fact]
    public void AKeyMarkerSeenInFivePercentOfCellsPassesATwentyPercentFloor()
    {
        var none = PcaInputOf(null);
        Assert.DoesNotContain("P_MARK", none.Proteins);
        Assert.Equal(30, none.Proteins.Count);

        // Declared by gene, whatever the case, as the project stores key markers.
        var byGene = PcaInputOf(new HashSet<string> { "vim" });
        Assert.Contains("P_MARK", byGene.Proteins);
        Assert.Equal(1, byGene.Kept);

        // Declared by protein id, as HeadlessEmbed's --keep-markers does.
        Assert.Contains("P_MARK", PcaInputOf(new HashSet<string> { "P_MARK" }).Proteins);

        // Another gene does not keep it.
        Assert.DoesNotContain("P_MARK", PcaInputOf(new HashSet<string> { "KRT18" }).Proteins);
    }

    [Fact]
    public void OneMarkerGeneOnTwoProteinGroupsKeepsAndCountsBothGroups()
    {
        var kept = PcaInputOf(new HashSet<string> { "VIM" }, WithARareMarker(secondGroup: true));
        Assert.Contains("P_MARK", kept.Proteins);
        Assert.Contains("P_MARK2", kept.Proteins);
        Assert.Equal(2, kept.Kept);
    }

    [Fact]
    public void NoRescueIsReportedWhenTheFloorFallsBackToEveryProtein()
    {
        // 18 proteins pass the floor and the marker makes 19, under the 20 the floor needs: the floor is ignored, every
        // protein is the PCA input, and no protein was kept by a floor that did not take effect.
        var fellBack = PcaInputOf(new HashSet<string> { "VIM" }, WithARareMarker(fullProteins: 18));
        Assert.NotNull(fellBack.FloorWarning);
        Assert.Equal(19, fellBack.Proteins.Count);
        Assert.Equal(0, fellBack.Kept);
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
        SqlitePools.Release(path);

        Assert.Equal(["ALB", "CD44", "VIM"], genes!.OrderBy(g => g));
        Assert.Contains("vim", genes);
        Assert.Null(await EmbeddingEngine.KeyMarkerGenesAsync(null!));
    }

    // Replaces the project's key-marker table by one without its gene column, so reading the markers fails.
    private static void BreakMarkerTable(string path)
    {
        using var connection = new SqliteConnection($"Data Source={path}");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "DROP TABLE cell_type_key_markers; CREATE TABLE cell_type_key_markers (cell_type TEXT)";
        command.ExecuteNonQuery();
    }

    [Fact]
    public async Task AMarkerTableThatCannotBeReadThrowsInsteadOfReadingAsNoMarkers()
    {
        string path = Path.Combine(TestData.NewScratchFolder("key-markers-unreadable"), "project.db");
        var db = new ProjectDatabaseService(path);
        await db.CreateProjectAsync("markers", "");
        await db.SaveKeyMarkersAsync("R67", ["VIM"]);
        BreakMarkerTable(path);

        await Assert.ThrowsAnyAsync<SqliteException>(() => EmbeddingEngine.KeyMarkerGenesAsync(db));
        SqlitePools.Release(path);
    }

    private sealed record ExplorerShows(string DefaultHeader, string PcaHeader, List<string>? PcaProteins);

    // The Explorer of a new project (its floor is 20%) over the data with the rare marker on two protein groups: the
    // header of its default view, then the header and PCA proteins once switched to the PCA view.
    private static async Task<ExplorerShows> ExplorerAsync(bool declareMarker, bool breakMarkerTable = false)
    {
        string path = Path.Combine(TestData.NewScratchFolder("key-marker-explorer"), "project.db");
        var db = new ProjectDatabaseService(path);
        await db.CreateProjectAsync("markers", "");
        if (declareMarker)
            await db.SaveKeyMarkersAsync("R67", ["VIM"]);
        if (breakMarkerTable)
            BreakMarkerTable(path);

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
        string Header() => ((TextBlock)control.FindName("PlotGroupBoxHeader")).Text;
        Sta.Run(() => control.UpdateChart(WithARareMarker(secondGroup: true)));
        await Sta.RunAsync(() => control.WhenChartIdleAsync());
        string defaultHeader = Sta.Run(Header);
        Sta.Run(() =>
        {
            var view = (ComboBox)control.FindName("ViewModeComboBox");
            view.SelectedItem = view.Items.OfType<ComboBoxItem>().First(i => (string)i.Tag == "PCA");
        });
        await Sta.RunAsync(() => control.WhenChartIdleAsync());
        var shown = Sta.Run(() =>
        {
            var plot = ProjectWindow.Field<ScatterPlotControl>(control, "ScatterPlot");
            // No embedding at all when none was computed.
            var embedding = typeof(ScatterPlotControl).GetField("_embedding", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(plot) as EmbeddingEngine;
            return new ExplorerShows(defaultHeader, Header(), embedding?.PcaProteinNames?.ToList());
        });
        SqlitePools.Release(path);
        return shown;
    }

    [Fact]
    public async Task TheExplorerKeepsTheProjectsKeyMarkersAndCountsTheirProteinGroups()
    {
        var declared = await ExplorerAsync(declareMarker: true);
        Assert.Contains("P_MARK", declared.PcaProteins!);
        Assert.Contains("P_MARK2", declared.PcaProteins!);
        Assert.Contains("2 key-marker protein groups kept below the floor", declared.PcaHeader);

        var undeclared = await ExplorerAsync(declareMarker: false);
        Assert.DoesNotContain("P_MARK", undeclared.PcaProteins!);
        Assert.DoesNotContain("key-marker", undeclared.PcaHeader);
        Assert.DoesNotContain("key marker", undeclared.PcaHeader);
    }

    [Fact]
    public async Task MarkersThatCannotBeReadFailTheEmbeddingAndTheHeaderSaysSo()
    {
        var shown = await ExplorerAsync(declareMarker: true, breakMarkerTable: true);

        // The default view does not use the markers and draws as usual.
        Assert.DoesNotContain("Drawing failed", shown.DefaultHeader);

        // The PCA view is not drawn without the declared marker: the redraw fails and the header says why.
        Assert.Contains("Drawing failed", shown.PcaHeader);
        Assert.Contains("gene_name", shown.PcaHeader);
        Assert.DoesNotContain("kept below the floor", shown.PcaHeader);
        Assert.True(shown.PcaProteins is null || shown.PcaProteins.Contains("P_MARK"),
            "the PCA was computed without the declared marker");
    }
}
