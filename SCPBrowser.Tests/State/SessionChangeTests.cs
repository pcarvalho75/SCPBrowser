using System.Reflection;
using SCPBrowser.Services;
using SCPBrowser.Tests.Classification;
using SCPBrowser.Tests.Infrastructure;

namespace SCPBrowser.Tests.State;

/// <summary>
/// The session counts its changes: one version per kind (data, predictions, selection, view) and one Changed event per
/// change, raised outside the filter lock.
/// </summary>
[Collection(TimingLogCollection.Name)] // serial with the other tests that create the main window
public sealed class SessionChangeTests : IDisposable
{
    private const string Run = "20230929_yzc_A549_4.raw.dia";
    private readonly string _folder = TestData.NewScratchFolder("sessionchange");

    public void Dispose()
    {
        try { Directory.Delete(_folder, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private static (long Data, long Predictions, long Selection, long View) Versions(ProjectSession s) =>
        (s.DataVersion, s.PredictionsVersion, s.SelectionVersion, s.ViewVersion);

    /// <summary>
    /// One filter pass raises exactly one event, of kind Data, and bumps the data version by one and no other; the filter
    /// lock is free while the event runs. A second pass does the same again.
    /// </summary>
    [DataFact]
    public async Task OneFilterPassRaisesOneEventAndBumpsTheDataVersionByOne()
    {
        var session = new ProjectSession(ProjectWindow.CopyGroundTruth2(_folder));
        session.Filters.SetOriginalData(GroundTruth2.Data);
        session.Filters.SelectedPlateIds = [1];
        var filterLock = (SemaphoreSlim)typeof(DataFilterService).GetField("_filterLock", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(session.Filters)!;
        var events = new List<(SessionChangedEventArgs Args, bool LockFree)>();
        session.Changed += (_, e) => events.Add((e, filterLock.CurrentCount == 1));

        var before = Versions(session);
        await session.Filters.ApplyFiltersAsync(session.Parquet);
        var afterOne = Versions(session);
        await session.Filters.ApplyFiltersAsync(session.Parquet);

        Assert.Equal(before with { Data = before.Data + 1 }, afterOne);
        Assert.Equal(afterOne with { Data = afterOne.Data + 1 }, Versions(session));
        Assert.Equal(2, events.Count);
        Assert.All(events, e => Assert.Equal(SessionChange.Data, e.Args.Kinds));
        Assert.All(events, e => Assert.True(e.LockFree, "Changed was raised while the filter lock was held."));
        Assert.Equal([before.Data + 1, before.Data + 2], events.Select(e => e.Args.DataVersion));
    }

    /// <summary>
    /// Replacing or clearing the predictions is one Predictions change; setting the same object again is none. One call
    /// with several kinds bumps each of them once and raises one event; no kind raises nothing.
    /// </summary>
    [Fact]
    public void EachChangeBumpsItsKindsOnceAndRaisesOneEvent()
    {
        var session = new ProjectSession(Path.Combine(_folder, "project.db"));
        var events = new List<SessionChangedEventArgs>();
        session.Changed += (_, e) => events.Add(e);
        var labels = new Dictionary<string, CellTypePredictionResult> { [Run] = new() { TopCellType = "A549" } };

        session.Predictions = labels;
        session.Predictions = labels;
        session.Predictions = null;
        session.NotifyChanged(SessionChange.Selection | SessionChange.View);
        session.NotifyChanged(SessionChange.None);

        Assert.Equal([SessionChange.Predictions, SessionChange.Predictions, SessionChange.Selection | SessionChange.View],
            events.Select(e => e.Kinds));
        Assert.Equal((0L, 2L, 1L, 1L), Versions(session));
        Assert.Equal((0L, 2L, 1L, 1L), (events[^1].DataVersion, events[^1].PredictionsVersion, events[^1].SelectionVersion, events[^1].ViewVersion));
    }

    /// <summary>
    /// The window forwards the Explorer's changes to the open session: changing the colouring or hiding grey dots is a
    /// View change, unticking a run in Selected Points is a Selection change and exactly one filter pass.
    /// </summary>
    [DataFact]
    public async Task ExplorerChangesReachTheOpenSession()
    {
        string project = ProjectWindow.CopyGroundTruth2(_folder);
        (long Data, long Predictions, long Selection, long View) start = default, coloured = default, hidden = default, unticked = default;

        await Sta.RunAsync(async () =>
        {
            MainWindow window = ProjectWindow.Create();
            try
            {
                await ProjectWindow.RunActionAsync(window, new ScriptAction { Do = "open", Project = project });
                await ProjectWindow.RunActionAsync(window, new ScriptAction { Do = "showTab", Tab = "Explorer" });
                await ProjectWindow.RunActionAsync(window, new ScriptAction { Do = "setView", Mode = "PeptideTic" });
                var session = ProjectWindow.Field<ProjectSession>(window, "_session");
                var explorer = ProjectWindow.Field<PeptideTicControl>(window, "PeptideTicTab");
                start = Versions(session);

                var colourMode = ProjectWindow.Field<System.Windows.Controls.ComboBox>(explorer, "ColorModeComboBox");
                var hideGrey = ProjectWindow.Field<System.Windows.Controls.CheckBox>(explorer, "HideGreyDotsCheckBox");
                string colour = (colourMode.SelectedItem as System.Windows.Controls.ComboBoxItem)?.Tag?.ToString() == "Plate" ? "BioCondition" : "Plate";
                await ProjectWindow.RunActionAsync(window, new ScriptAction { Do = "setColour", Mode = colour });
                coloured = Versions(session);
                hideGrey.IsChecked = hideGrey.IsChecked != true;
                await ProjectWindow.RunActionAsync(window, new ScriptAction { Do = "wait", Value = 0 });
                hidden = Versions(session);
                await ProjectWindow.RunActionAsync(window, new ScriptAction { Do = "excludeRun", Run = Run, From = "explorer" });
                unticked = Versions(session);
            }
            finally
            {
                window.Close();
            }
        });

        Assert.True(coloured.View > start.View, $"colouring: {start} -> {coloured}");
        Assert.True(hidden.View > coloured.View, $"grey dots: {coloured} -> {hidden}");
        Assert.True(unticked.Selection > hidden.Selection, $"untick: {hidden} -> {unticked}");
        Assert.Equal(hidden.Data + 1, unticked.Data);
    }
}
