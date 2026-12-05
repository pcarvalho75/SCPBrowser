using System.Reflection;
using SCPBrowser.Tests.Infrastructure;
using SCPBrowser.Tests.State;

namespace SCPBrowser.Tests.Load;

/// <summary>
/// Labels computed for one project are never written into a project opened while they were on their way: the window
/// checks, after each wait, that the project the work started for is still the open one.
/// </summary>
[Collection(TimingLogCollection.Name)] // serial with the other tests that open the main window
public sealed class ProjectSwitchLabelTests : IDisposable
{
    private readonly string _folder = TestData.NewScratchFolder("switchlabels");
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

    public void Dispose()
    {
        try { Directory.Delete(_folder, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private sealed class NoProgress : IProgressReporter
    {
        public void ReportMessage(string message) { }
        public void ReportProgress(string progressDetail) { }
    }

    private static Dictionary<string, string> LabelsOf(Dictionary<string, CellTypePredictionResult>? predictions) =>
        predictions?.ToDictionary(p => p.Key, p => p.Value.TopCellType ?? "") ?? [];

    [Fact]
    public async Task ProjectALabelsHeldInTheirColourReadAreNotWrittenIntoProjectBOpenedMeanwhile()
    {
        string a = await LoadProject.CreateTwoPlateProjectAsync(Directory.CreateDirectory(Path.Combine(_folder, "a")).FullName);
        string b = await LoadProject.CreateTwoPlateProjectAsync(Directory.CreateDirectory(Path.Combine(_folder, "b")).FullName,
            referenceClasses: ["P", "Q"]);

        Dictionary<string, string> sessionLabels = [], explorerLabels = [];
        string? sessionProject = null;
        bool held = false;

        await Sta.RunAsync(async () =>
        {
            MainWindow window = ProjectWindow.Create();
            try
            {
                await LoadProject.OpenAsync(window, a);

                // A's colour read waits until the test lets it go; B's goes through.
                var release = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
                FieldInfo read = typeof(MainWindow).GetField("_readSavedCellTypeColours", Private)!;
                var original = (Func<ProjectSession, Task<string?>>)read.GetValue(window)!;
                read.SetValue(window, (Func<ProjectSession, Task<string?>>)(session =>
                {
                    if (!string.Equals(session.ProjectPath, a, StringComparison.OrdinalIgnoreCase))
                        return original(session);
                    held = true;
                    return release.Task;
                }));

                // Reclassify A, as the reference browser's button does, until its colour read is held.
                var reclassify = (Task<Dictionary<string, CellTypePredictionResult>?>)typeof(MainWindow)
                    .GetMethod("ReclassifyAllRunsAsync", Private)!
                    .Invoke(window, ["Quantitative", null, null, null, new NoProgress()])!;
                var limit = System.Diagnostics.Stopwatch.StartNew();
                while (!held && limit.Elapsed < TimeSpan.FromSeconds(10))
                    await Task.Delay(20);

                // B opens while A's labels wait; then A's read comes back.
                await LoadProject.OpenAsync(window, b);
                release.SetResult(null);
                await reclassify;
                await Task.Delay(100);

                var session = ProjectWindow.Field<ProjectSession>(window, "_session");
                sessionProject = session.ProjectPath;
                sessionLabels = LabelsOf(session.Predictions);
                explorerLabels = LabelsOf(ProjectWindow.Field<PeptideTicControl>(window, "PeptideTicTab").GetCellTypePredictions());
            }
            finally
            {
                window.Close();
            }
        });

        Assert.True(held, "A's colour read was never reached, so the test proved nothing.");
        Assert.Equal(b, sessionProject);
        Assert.NotEmpty(sessionLabels);
        Assert.All(sessionLabels.Values, label => Assert.Contains(label, new[] { "P", "Q" }));
        Assert.Equal(sessionLabels, explorerLabels);
    }
}
