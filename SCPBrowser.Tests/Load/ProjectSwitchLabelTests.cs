using System.Reflection;
using SCPBrowser.Services;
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
                Assert.True(await LoadProject.UntilAsync(() => held), "A's colour read was never reached.");

                // B opens while A's labels wait; then A's read comes back.
                await LoadProject.OpenAsync(window, b);
                release.SetResult(null);
                await reclassify;
                await ProjectWindow.Field<PeptideTicControl>(window, "PeptideTicTab").WhenChartIdleAsync();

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
    /// <summary>
    /// A's reclassification from the reference browser is held inside its pass, after the pass took its number and
    /// before it checks whether it was overtaken (the manager's store gate is taken by the test); B is opened, and its
    /// reference load overtakes the pass; then the pass goes on. A's reclassification ends without a message, and B's
    /// labels are B's. Each step waits for the state it needs, never for a time.
    /// </summary>
    [Fact]
    public async Task AReclassifyOvertakenWhileItsPassRunsShowsNoErrorInTheProjectOpenedMeanwhile()
    {
        string a = await LoadProject.CreateTwoPlateProjectAsync(Directory.CreateDirectory(Path.Combine(_folder, "a")).FullName);
        string b = await LoadProject.CreateTwoPlateProjectAsync(Directory.CreateDirectory(Path.Combine(_folder, "b")).FullName,
            referenceClasses: ["P", "Q"]);

        string[] problems = [];
        Dictionary<string, string> sessionLabels = [];
        bool passHeld = false, overtaken = false;
        await Sta.RunAsync(async () =>
        {
            MainWindow window = ProjectWindow.Create();
            SemaphoreSlim? storeGate = null;
            try
            {
                await LoadProject.OpenAsync(window, a);
                int before = AppMessageBox.RecordedMessages.Count;
                var main = ProjectWindow.Field<MainControl>(window, "MainControlTab");
                var manager = ProjectWindow.Field<CellTypeClassificationManager>(main, "_cellTypeClassificationManager");
                FieldInfo version = typeof(CellTypeClassificationManager).GetField("_passVersion", Private)!;
                long Version() => (long)version.GetValue(manager)!;
                storeGate = (SemaphoreSlim)typeof(CellTypeClassificationManager).GetField("_storeGate", Private)!.GetValue(manager)!;
                await storeGate.WaitAsync();
                long start = Version();

                // The reference browser's Reclassify for A, keeping A's own method: its pass takes the next number and,
                // its runs classified, waits at the store gate the test holds.
                var reclassify = (Task)typeof(MainWindow).GetMethod("ReclassifyFromBrowserAsync", Private)!
                    .Invoke(window, [new ReclassifyRequestedEventArgs { ClassificationMethod = null }])!;
                passHeld = await LoadProject.UntilAsync(() => Version() == start + 1);
                Assert.True(passHeld, "A's pass never took its number.");

                // B opens; its reference load overtakes A's pass, which still cannot have stored anything.
                var openB = LoadProject.OpenAsync(window, b);
                overtaken = await LoadProject.UntilAsync(() => Version() > start + 1);
                Assert.True(overtaken, "Opening B did not overtake A's pass.");
                storeGate.Release();
                storeGate = null;
                await openB;
                await reclassify;

                problems = AppMessageBox.RecordedMessages.Skip(before).Where(m => m.IsProblem)
                    .Select(m => $"{m.Caption}: {m.Text}").ToArray();
                sessionLabels = LabelsOf(ProjectWindow.Field<ProjectSession>(window, "_session").Predictions);
            }
            finally
            {
                storeGate?.Release();
                window.Close();
            }
        });

        Assert.True(passHeld && overtaken, "The pass was not held and overtaken, so the test proved nothing.");
        Assert.Empty(problems);
        Assert.NotEmpty(sessionLabels);
        Assert.All(sessionLabels.Values, label => Assert.Contains(label, new[] { "P", "Q" }));
    }
}
