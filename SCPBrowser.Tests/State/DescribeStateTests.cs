using System.Reflection;
using SCPBrowser.Models;
using SCPBrowser.Services;
using SCPBrowser.Tests.Classification;
using SCPBrowser.Tests.Infrastructure;
using Xunit.Abstractions;

namespace SCPBrowser.Tests.State;

/// <summary>Every view can say what it shows, so that views can be compared after a user action.</summary>
[Collection(TimingLogCollection.Name)] // serial with the other tests that open the main window
public sealed class DescribeStateTests(ITestOutputHelper output) : IDisposable
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
    private readonly string _folder = TestData.NewScratchFolder("describe");

    public void Dispose()
    {
        try { Directory.Delete(_folder, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    [DataFact]
    public async Task EachViewDescribesTheGroundTruth2RunsItShows()
    {
        string project = ProjectWindow.CopyGroundTruth2(_folder);
        IReadOnlyList<ViewState> states = [];
        string firstJson = "", secondJson = "";

        await Sta.RunAsync(async () =>
        {
            MainWindow window = ProjectWindow.Create();
            try
            {
                await ProjectWindow.OpenAsync(window, project);

                // The Explorer works out its selection when it draws, so look at it as a user would before the export
                // panel (which takes that selection) is opened.
                var explorerView = ProjectWindow.Field<PeptideTicControl>(window, "PeptideTicTab");
                ((System.Windows.Controls.TabItem)explorerView.Parent).IsSelected = true;
                await window.Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
                await explorerView.WhenChartIdleAsync();

                // The two snapshot views are filled when the user opens them.
                var browser = ProjectWindow.Field<ProjectBrowser2>(window, "ProjectBrowserDialog");
                await browser.ShowWithDatabaseAsync(project);
                bool exportReady = await (Task<bool>)typeof(MainWindow).GetMethod("InitializeExportPanelAsync", Private)!.Invoke(window, null)!;
                Assert.True(exportReady);
                ProjectWindow.Field<ExportPLPControl>(window, "ExportPLPControl").Show();

                states = window.DescribeViews();
                firstJson = System.Text.Json.JsonSerializer.Serialize(states);
                secondJson = System.Text.Json.JsonSerializer.Serialize(window.DescribeViews());
            }
            finally
            {
                window.Close();
            }
        });

        foreach (ViewState s in states)
            output.WriteLine($"{s.View,-16} data={s.HasData} shown={s.RunCount} excluded={s.ExcludedCount} selected={s.SelectionSize} " +
                             $"plates={s.PlateOfRun.Count} version=[{s.DataVersion}] colours=[{s.ColourMapHash}]");

        Assert.Equal(["Explorer", "Protein Groups", "Protein Matrix", "Project Browser", "Export", "Cohort"], states.Select(s => s.View).ToArray());
        Assert.All(states, s => Assert.True(s.HasData, $"{s.View} holds no data"));
        Assert.All(states, s => Assert.NotEmpty(s.DataVersion));

        // GroundTruth2: 113 runs, all above the saved cutoff of 800 protein groups; the project saves five of its seven
        // conditions as ticked in the Explorer legend (the 90 benchmark cells), and the export takes the Explorer's selection.
        var data = GroundTruth2.Data;
        int allRuns = data.RawFileNames.Count;
        var ticked = new HashSet<string>(GroundTruth2.Classes, StringComparer.OrdinalIgnoreCase);
        List<string> tickedRuns = data.RawFileNames
            .Where(r => data.BiologicalConditionPerFile.TryGetValue(r, out string? c) && c != null && ticked.Contains(c))
            .OrderBy(r => r, StringComparer.Ordinal).ToList();
        Assert.Equal(113, allRuns);
        Assert.Equal(90, tickedRuns.Count);

        ViewState explorer = states[0], groups = states[1], matrix = states[2], browserState = states[3], export = states[4];
        Assert.Equal(allRuns, explorer.RunCount);
        Assert.Equal(tickedRuns, explorer.RunsSelected);
        Assert.Equal(allRuns, groups.RunCount);
        Assert.Equal(allRuns, matrix.RunCount);
        Assert.Equal(allRuns, browserState.RunCount);
        Assert.Equal(tickedRuns, export.RunsShown);

        // Views that show plates put every run on the same plate.
        Assert.Equal(allRuns, explorer.PlateOfRun.Count);
        Assert.Equal(explorer.PlateOfRun, groups.PlateOfRun);
        Assert.Equal(explorer.PlateOfRun, browserState.PlateOfRun);

        // Describing changes nothing: a second description of the same views is equal.
        Assert.Equal(firstJson, secondJson);
    }

    /// <summary>
    /// The Explorer reports what is on screen: grey points (outside the ticked conditions) as left out, only the visible
    /// points as shown when Hide Grey Dots is on, and no point when the embedding cannot be computed.
    /// </summary>
    [DataFact]
    public async Task ExplorerReportsTheDrawnPointsNotTheDataItHolds()
    {
        string project = ProjectWindow.CopyGroundTruth2(_folder);
        var data = GroundTruth2.Data;
        var ticked = new HashSet<string>(GroundTruth2.Classes, StringComparer.OrdinalIgnoreCase);
        var grey = data.RawFileNames.Where(r => !ticked.Contains(data.BiologicalConditionPerFile.GetValueOrDefault(r) ?? "")).ToHashSet();
        // A cutoff that leaves ten runs: UMAP needs 15 cells, so it draws no point.
        int cutoff = data.ProteinCountPerFile.Values.OrderByDescending(v => v).ElementAt(9);

        ViewState plain = null!, hidingGrey = null!, failedUmap = null!;
        await Sta.RunAsync(async () =>
        {
            MainWindow window = ProjectWindow.Create();
            try
            {
                await ProjectWindow.RunActionAsync(window, new ScriptAction { Do = "open", Project = project });
                await ProjectWindow.RunActionAsync(window, new ScriptAction { Do = "showTab", Tab = "Explorer" });
                var explorer = ProjectWindow.Field<PeptideTicControl>(window, "PeptideTicTab");
                plain = explorer.DescribeState();

                var hideGrey = ProjectWindow.Field<System.Windows.Controls.CheckBox>(explorer, "HideGreyDotsCheckBox");
                hideGrey.IsChecked = true;
                await ProjectWindow.RunActionAsync(window, new ScriptAction { Do = "wait", Value = 0 });
                hidingGrey = explorer.DescribeState();
                hideGrey.IsChecked = false;

                await ProjectWindow.RunActionAsync(window, new ScriptAction { Do = "setProteinCutoff", Value = cutoff });
                await ProjectWindow.RunActionAsync(window, new ScriptAction { Do = "setView", Mode = "UMAP" });
                failedUmap = explorer.DescribeState();
            }
            finally
            {
                window.Close();
            }
        });

        Assert.Equal(data.RawFileNames.Count, plain.RunCount);
        Assert.Equal(grey.OrderBy(r => r, StringComparer.Ordinal), plain.RunsExcluded);
        Assert.Equal(data.RawFileNames.Count - grey.Count, plain.SelectionSize);

        Assert.Equal(data.RawFileNames.Count - grey.Count, hidingGrey.RunCount);
        Assert.Empty(hidingGrey.RunsExcluded);
        Assert.Equal(data.RawFileNames.Count, hidingGrey.RunSets["held"].Count);

        Assert.Equal("UMAP", failedUmap.Facts["viewMode"]);
        Assert.Equal(10, failedUmap.RunSets["held"].Count);
        Assert.Empty(failedUmap.RunsShown);
    }

    [Fact]
    public void FingerprintChangesWithAnyValueAndColourHashIgnoresOrder()
    {
        static SCPBrowser.Services.ProteomicsData Data(string[] runs, params (string Protein, string Run, double Value)[] values)
        {
            var data = new SCPBrowser.Services.ProteomicsData { RawFileNames = runs.ToList() };
            foreach (var (protein, run, value) in values)
            {
                if (!data.ProteinQuantMatrix.TryGetValue(protein, out var row))
                    data.ProteinQuantMatrix[protein] = row = new();
                row[run] = value;
            }
            return data;
        }

        var a = Data(["r2", "r1"], ("P1", "r1", 1), ("P2", "r2", 3));
        var sameInOtherOrder = Data(["r1", "r2"], ("P2", "r2", 3), ("P1", "r1", 1));
        var measuredInOtherRun = Data(["r1", "r2"], ("P1", "r2", 1), ("P2", "r2", 3));
        var otherValue = Data(["r1", "r2"], ("P1", "r1", 1.0000001), ("P2", "r2", 3));
        var otherRuns = Data(["r1", "r3"], ("P1", "r1", 1), ("P2", "r3", 3));

        Assert.Equal(ViewState.Fingerprint(a), ViewState.Fingerprint(sameInOtherOrder));
        Assert.NotEqual(ViewState.Fingerprint(a), ViewState.Fingerprint(measuredInOtherRun));
        Assert.NotEqual(ViewState.Fingerprint(a), ViewState.Fingerprint(otherValue));
        Assert.NotEqual(ViewState.Fingerprint(a), ViewState.Fingerprint(otherRuns));
        Assert.StartsWith("runs=2 proteins=2 values=2 #", ViewState.Fingerprint(a));
        Assert.Equal("", ViewState.Fingerprint(null));

        var red = System.Windows.Media.Color.FromRgb(255, 0, 0);
        var blue = System.Windows.Media.Color.FromRgb(0, 0, 255);
        string forward = ViewState.ColourHash(new Dictionary<string, System.Windows.Media.Color> { ["x"] = red, ["y"] = blue });
        string backward = ViewState.ColourHash(new Dictionary<string, System.Windows.Media.Color> { ["y"] = blue, ["x"] = red });
        string swapped = ViewState.ColourHash(new Dictionary<string, System.Windows.Media.Color> { ["x"] = blue, ["y"] = red });
        Assert.Equal(forward, backward);
        Assert.NotEqual(forward, swapped);
        Assert.Equal("", ViewState.ColourHash((IEnumerable<KeyValuePair<string, System.Windows.Media.Color>>?)null));

        Assert.Equal(["a", "b"], ViewState.Sorted(["b", "a", "b", "", null!]));
    }
}
