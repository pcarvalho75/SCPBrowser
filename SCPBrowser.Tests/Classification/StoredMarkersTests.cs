using System.Globalization;
using System.Reflection;
using SCPBrowser.Controls;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;
using SCPBrowser.Tests.Load;
using SCPBrowser.Tests.State;

namespace SCPBrowser.Tests.Classification;

/// <summary>
/// A project classifies with the key markers it stores in every session, also when the reference browser, which used to
/// be the only holder of the markers in memory, is never opened.
/// </summary>
[Collection(TimingLogCollection.Name)] // serial with the other tests that open the main window
public sealed class StoredMarkersTests : IDisposable
{
    private readonly string _folder = TestData.NewScratchFolder("storedmarkers");

    public void Dispose()
    {
        try { Directory.Delete(_folder, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private static Dictionary<string, Dictionary<string, string>> ReadTsv(string path)
    {
        string[] lines = File.ReadAllLines(path);
        string[] header = lines[0].Split('\t');
        return lines.Skip(1).Select(l => l.Split('\t'))
            .ToDictionary(cells => cells[0], cells => header.Zip(cells).ToDictionary(p => p.First, p => p.Second));
    }

    [Fact]
    public async Task AProjectOpenedInANewSessionClassifiesWithItsStoredKeyMarkersWithoutTheReferenceBrowser()
    {
        // A key marker for class A stored by an earlier session.
        string project = await LoadProject.CreateTwoPlateProjectAsync(_folder);
        await new ProjectDatabaseService(project).SaveKeyMarkersAsync("A", [TestProjects.Gene(0)]);
        await new CellTypeClassificationService(project).DeleteAllCellTypeClassificationsAsync();   // not classified yet
        string export = Path.Combine(_folder, "diagnostics.tsv");
        bool browserHoldsTheProject = true;

        await Sta.RunAsync(async () =>
        {
            MainWindow window = ProjectWindow.Create();
            try
            {
                await ProjectWindow.OpenAsync(window, project);
                // The classification that runs after a load or an import, with the reference browser never opened.
                var autoRun = typeof(MainWindow).GetMethod("AutoRunCellTypeClassificationAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
                await (Task)autoRun.Invoke(window, [true, false, false])!;

                var main = ProjectWindow.Field<MainControl>(window, "MainControlTab");
                await main.ExportClassificationDiagnosticsAsync(export, main.GetCellTypePredictions(), main.LoadedData!);
                var browser = ProjectWindow.Field<OmicBrowserControl>(ProjectWindow.Field<ProjectBrowser2>(window, "ProjectBrowserDialog"), "OmicBrowser");
                browserHoldsTheProject = browser.Holds(project);
            }
            finally
            {
                window.Close();
            }
        });

        Assert.False(browserHoldsTheProject);
        var rows = ReadTsv(export);
        var calledA = rows.Values.Where(r => r["PredictedCellType"] == "A").ToList();
        Assert.NotEmpty(calledA);
        Assert.All(calledA, r => Assert.NotEqual(0.0, double.Parse(r["KeyMarkerAdjustment"], CultureInfo.InvariantCulture)));
    }
}
