using System.Reflection;
using SCPBrowser.Models;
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

        Assert.Equal(["Explorer", "Protein Groups", "Protein Matrix", "Project Browser", "Export"], states.Select(s => s.View).ToArray());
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

    [Fact]
    public void FingerprintNamesContentAndColourHashIgnoresOrder()
    {
        var a = new SCPBrowser.Services.ProteomicsData { RawFileNames = ["r2", "r1"] };
        a.ProteinQuantMatrix["P1"] = new() { ["r1"] = 1 };
        var b = new SCPBrowser.Services.ProteomicsData { RawFileNames = ["r1", "r2"] };
        b.ProteinQuantMatrix["P1"] = new() { ["r2"] = 5 };
        var c = new SCPBrowser.Services.ProteomicsData { RawFileNames = ["r1", "r3"] };
        c.ProteinQuantMatrix["P1"] = new();

        Assert.Equal(ViewState.Fingerprint(a), ViewState.Fingerprint(b));
        Assert.NotEqual(ViewState.Fingerprint(a), ViewState.Fingerprint(c));
        Assert.StartsWith("runs=2 proteins=1 #", ViewState.Fingerprint(a));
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
