using System.Windows.Controls;
using Microsoft.Data.Sqlite;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;
using SCPBrowser.Tests.State;

namespace SCPBrowser.Tests.Load;

/// <summary>
/// Opening a project filters its data once and computes the Explorer's embedding once, with the cutoffs and the
/// contaminants saved in the project already in force for that one pass; the Protein Matrix shows that pass's runs with
/// every protein row, contaminants included, and that pass's highly variable proteins.
/// </summary>
[Collection(TimingLogCollection.Name)] // the timing log is process-wide, and the main window opens one at a time
public sealed class LoadTimingTests : IDisposable
{
    private readonly string _folder = TestData.NewScratchFolder("loadtiming");

    public void Dispose()
    {
        PerfLog.Stop();
        try { Directory.Delete(_folder, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    [Fact]
    public async Task OpeningAProjectWithSavedCutoffsFiltersOnceAndEmbedsOnce()
    {
        string project = await LoadProject.CreateTwoPlateProjectAsync(_folder, contaminatedRuns: true);
        var db = new ProjectDatabaseService(project);
        await db.SetSettingAsync("ProteinCutoff", "5");
        await db.SetSettingAsync("UpperProteinCutoff", "500");
        await db.SetSettingAsync("ContaminantRatioCutoff", "0.5");
        await db.SetSettingAsync("ViewMode", "UMAP");
        await db.SetSettingAsync("ColorMode", "Plate");
        SqlitePools.Release(project);

        string log = Path.Combine(_folder, "perf.log");
        int proteinCutoff = 0, upperCutoff = 0;
        double contaminantCutoff = 0, slider = 0;
        string view = "";
        string[] filteredRuns = [], excludedByRatio = [], explorerRuns = [], matrixRuns = [];
        bool contaminantInFilteredData = true, contaminantInMatrix = false, matrixHasThePassHvp = false;

        PerfLog.Start(log);
        await Sta.RunAsync(async () =>
        {
            MainWindow window = ProjectWindow.Create();
            try
            {
                await LoadProject.OpenAsync(window, project);
                var explorer = ProjectWindow.Field<PeptideTicControl>(window, "PeptideTicTab");
                // A debounced filter pass left behind by a restore would be running or pending: the window's own idle wait
                // (the one every script action ends with) waits for pending debounces, passes and the drawing.
                await ProjectWindow.RunActionAsync(window, new ScriptAction { Do = "wait", Value = 0 });
                await explorer.WhenChartIdleAsync();

                DataFilterService filters = LoadProject.Filters(window);
                proteinCutoff = filters.ProteinCutoff;
                upperCutoff = filters.UpperProteinCutoff;
                contaminantCutoff = filters.ContaminantRatioCutoff;
                filteredRuns = filters.FilteredData.RawFileNames.ToArray();
                excludedByRatio = filters.ContaminantRatioExcludedRuns.ToArray();
                contaminantInFilteredData = filters.FilteredData.ProteinQuantMatrix.ContainsKey(LoadProject.Contaminant);
                explorerRuns = explorer.GetCurrentData().RawFileNames.ToArray();
                slider = ProjectWindow.Field<System.Windows.Controls.Slider>(explorer, "ContaminantCutoffSlider").Value;
                view = (ProjectWindow.Field<ComboBox>(explorer, "ViewModeComboBox").SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "";

                var matrix = ProjectWindow.Field<ProteinMatrixControl>(window, "ProteinMatrixTab");
                var matrixData = ProjectWindow.Field<ProteomicsData>(matrix, "_currentData");
                matrixRuns = matrixData.RawFileNames.ToArray();
                contaminantInMatrix = matrixData.ProteinQuantMatrix.ContainsKey(LoadProject.Contaminant);
                matrixHasThePassHvp = filters.HvpResults != null
                    && ReferenceEquals(ProjectWindow.Field<List<HvpResult>>(matrix, "_hvpResults"), filters.HvpResults);
            }
            finally
            {
                window.Close();
            }
        });
        PerfLog.Stop();

        string[] lines = File.ReadAllLines(log).Where(l => l.Length > 0 && !l.StartsWith('#')).ToArray();
        string[] stages = lines.Select(l => l.Split('\t')[1]).ToArray();
        string timeline = string.Join(Environment.NewLine, lines);

        // The saved cutoffs are the ones in force, and the slider shows the contaminant cutoff.
        Assert.Equal(5, proteinCutoff);
        Assert.Equal(500, upperCutoff);
        Assert.Equal(0.5, contaminantCutoff, 3);
        Assert.Equal(50, slider, 1);
        Assert.Equal("UMAP", view);

        // One filter pass, and one embedding for the one cohort it leaves.
        Assert.True(stages.Count(s => s == "open") == 1, timeline);
        Assert.True(stages.Count(s => s == "filter") == 1, $"Filter passes at open:{Environment.NewLine}{timeline}");
        Assert.True(stages.Count(s => s == "pca") == 1, $"PCA computes at open:{Environment.NewLine}{timeline}");
        Assert.True(stages.Count(s => s == "umap") == 1, $"UMAP computes at open:{Environment.NewLine}{timeline}");

        // That pass applied the contaminants and the restored cutoff: the contaminated runs are cut, the contaminant
        // protein is out of the analysis data, and the Explorer still holds every run to draw the cut ones grey.
        string[] expected = Enumerable.Range(0, LoadProject.Runs).Select(r => $"run{r:D2}")
            .Except(LoadProject.ContaminatedRuns).ToArray();
        Assert.Equal(expected.Order(), filteredRuns.Order());
        Assert.Equal(LoadProject.ContaminatedRuns.Order(), excludedByRatio.Order());
        Assert.False(contaminantInFilteredData, "The contaminant protein is still in the filtered data.");
        Assert.Equal(LoadProject.Runs, explorerRuns.Length);

        // The Protein Matrix: the pass's runs (none over the contaminant cutoff), the contaminant row kept, and the
        // pass's highly variable proteins, the list the Explorer's PCA uses.
        Assert.Equal(expected.Order(), matrixRuns.Order());
        Assert.True(contaminantInMatrix, "The Protein Matrix lost the contaminant row, where a contaminant is unmarked.");
        Assert.True(matrixHasThePassHvp, "The Protein Matrix shows another highly variable protein list than the filter pass's.");
    }

    [Fact]
    public async Task OpeningAProjectSavedWithAHiddenPopulationEmbedsOnlyItsCohort()
    {
        // The second plate is unticked in the legend with grey dots hidden, so the embedding is built from the first
        // plate's runs only. Restoring the view before that legend would embed every run first.
        string project = await LoadProject.CreateTwoPlateProjectAsync(_folder);
        var db = new ProjectDatabaseService(project);
        await db.SetSettingAsync("dimred.ShowPcaView", "True");
        await db.SetSettingAsync("ViewMode", "PCA");
        await db.SetSettingAsync("ColorMode", "Plate");
        await db.SetSettingAsync(PeptideTicControl.UntickedPlatesKey, Uri.EscapeDataString(LoadProject.SecondPlate));
        await db.SetSettingAsync("HideGreyDots", "True");
        SqlitePools.Release(project);

        string log = Path.Combine(_folder, "perf.log");
        string view = "";
        int cohort = 0;
        PerfLog.Start(log);
        await Sta.RunAsync(async () =>
        {
            MainWindow window = ProjectWindow.Create();
            try
            {
                await LoadProject.OpenAsync(window, project);
                var explorer = ProjectWindow.Field<PeptideTicControl>(window, "PeptideTicTab");
                await ProjectWindow.RunActionAsync(window, new ScriptAction { Do = "wait", Value = 0 });
                await explorer.WhenChartIdleAsync();
                view = (ProjectWindow.Field<ComboBox>(explorer, "ViewModeComboBox").SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "";
                cohort = ProjectWindow.Field<ScatterPlotControl>(explorer, "ScatterPlot").EmbeddingCohortSize;
            }
            finally
            {
                window.Close();
            }
        });
        PerfLog.Stop();

        string[] lines = File.ReadAllLines(log).Where(l => l.Length > 0 && !l.StartsWith('#')).ToArray();
        string timeline = string.Join(Environment.NewLine, lines);
        string[] pca = lines.Where(l => l.Split('\t')[1] == "pca").ToArray();

        Assert.Equal("PCA", view);
        Assert.True(lines.Count(l => l.Split('\t')[1] == "filter") == 1, $"Filter passes at open:{Environment.NewLine}{timeline}");
        Assert.True(pca.Length == 1, $"PCA computes at open:{Environment.NewLine}{timeline}");
        Assert.Equal(LoadProject.Runs / 2, cohort);
    }
}
