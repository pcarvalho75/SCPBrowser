using System.Reflection;
using System.Windows.Controls;
using SCPBrowser.Tests.Infrastructure;
using SCPBrowser.Tests.State;

namespace SCPBrowser.Tests.Load;

/// <summary>
/// The project's cell-type labels have one holder: what the Explorer colours by is what the export panel exports, for
/// the marker classifier as for the profile classifier, and a project classified by marker classes alone shows its
/// stored labels when it opens.
/// </summary>
[Collection(TimingLogCollection.Name)] // serial with the other tests that open the main window
public sealed class PredictionHolderTests : IDisposable
{
    private readonly string _folder = TestData.NewScratchFolder("predictions");

    public void Dispose()
    {
        try { Directory.Delete(_folder, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

    private static Dictionary<string, string> LabelsOf(Dictionary<string, CellTypePredictionResult>? predictions) =>
        predictions?.ToDictionary(p => p.Key, p => p.Value.TopCellType ?? "") ?? [];

    /// <summary>Gives the export panel the data and labels it exports, as opening it does, and returns its labels.</summary>
    private static async Task<Dictionary<string, string>> ExportPanelLabelsAsync(MainWindow window)
    {
        MethodInfo initialize = typeof(MainWindow).GetMethod("InitializeExportPanelAsync", Private)!;
        Assert.True(await (Task<bool>)initialize.Invoke(window, null)!, "The export panel found no data.");
        var panel = ProjectWindow.Field<ExportPLPControl>(window, "ExportPLPControl");
        var predictions = panel.GetType().GetField("_cellTypePredictions", Private)!.GetValue(panel)
            as Dictionary<string, CellTypePredictionResult>;
        return LabelsOf(predictions);
    }

    [Fact]
    public async Task AfterAMarkerClassificationTheExportPanelExportsTheLabelsTheExplorerShows()
    {
        string project = await LoadProject.CreateTwoPlateProjectAsync(_folder, withReference: false);

        Dictionary<string, string> stored = [], explorer = [], exported = [];
        string exportFact = "";
        await Sta.RunAsync(async () =>
        {
            MainWindow window = ProjectWindow.Create();
            try
            {
                await LoadProject.OpenAsync(window, project);
                var plot = ProjectWindow.Field<PeptideTicControl>(window, "PeptideTicTab");

                // The reference browser stores the marker labels, then raises the event the window handles.
                stored = await LoadProject.StoreMarkerLabelsAsync(project);
                MethodInfo classified = typeof(MainWindow).GetMethod("ProjectBrowserDialog_MarkerCellsClassified", Private)!;
                classified.Invoke(window, [window, EventArgs.Empty]);
                var limit = System.Diagnostics.Stopwatch.StartNew();
                while ((plot.GetCellTypePredictions()?.Count ?? 0) == 0 && limit.Elapsed < TimeSpan.FromSeconds(10))
                    await Task.Delay(20);

                explorer = LabelsOf(plot.GetCellTypePredictions());
                exported = await ExportPanelLabelsAsync(window);
                exportFact = window.DescribeViews().Single(v => v.View == "Export").Facts["predictions"];
            }
            finally
            {
                window.Close();
            }
        });

        Assert.Equal(stored.OrderBy(kv => kv.Key), explorer.OrderBy(kv => kv.Key));
        Assert.Equal(explorer.OrderBy(kv => kv.Key), exported.OrderBy(kv => kv.Key));
        Assert.Equal(LoadProject.Runs.ToString(), exportFact);
    }

    [Fact]
    public async Task AProjectClassifiedByMarkerClassesAloneOpensWithItsStoredLabels()
    {
        string project = await LoadProject.CreateTwoPlateProjectAsync(_folder, withReference: false);
        Dictionary<string, string> stored = await LoadProject.StoreMarkerLabelsAsync(project);

        Dictionary<string, string> explorer = [], exported = [];
        string colour = "";
        await Sta.RunAsync(async () =>
        {
            MainWindow window = ProjectWindow.Create();
            try
            {
                await LoadProject.OpenAsync(window, project);
                var plot = ProjectWindow.Field<PeptideTicControl>(window, "PeptideTicTab");
                explorer = LabelsOf(plot.GetCellTypePredictions());
                colour = (ProjectWindow.Field<ComboBox>(plot, "ColorModeComboBox").SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "";
                exported = await ExportPanelLabelsAsync(window);
            }
            finally
            {
                window.Close();
            }
        });

        Assert.Equal(stored.OrderBy(kv => kv.Key), explorer.OrderBy(kv => kv.Key));
        Assert.Equal("CellType", colour);
        Assert.Equal(explorer.OrderBy(kv => kv.Key), exported.OrderBy(kv => kv.Key));
    }
}
