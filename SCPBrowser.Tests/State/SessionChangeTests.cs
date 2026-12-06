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
    /// An Explorer of 30 synthetic cells, coloured by condition, forwarding to a session: a resize redraws the points
    /// and reports the selection again, and the selection version stays; unticking a population changes the selected
    /// runs, and it advances once; changing the colouring and hiding grey dots advance the view version once each.
    /// </summary>
    [Fact]
    public async Task OnlyAChangeOfTheSelectedRunsAdvancesTheSelectionVersion()
    {
        var session = new ProjectSession(Path.Combine(_folder, "project.db"));
        var data = SCPBrowser.Tests.Plot.SyntheticProject.Create(30, 40, seed: 31);
        for (int i = 0; i < data.RawFileNames.Count; i++)
            data.BiologicalConditionPerFile[data.RawFileNames[i]] = i < 15 ? "A" : "B";
        PeptideTicControl explorer = null!;
        (long Data, long Predictions, long Selection, long View) start = default, resized = default, unticked = default, coloured = default, hidden = default;
        int selectionReports = 0;

        await Sta.RunAsync(async () =>
        {
            explorer = new PeptideTicControl();
            explorer.Measure(new System.Windows.Size(1400, 900));
            explorer.Arrange(new System.Windows.Rect(0, 0, 1400, 900));
            explorer.UpdateLayout();
            explorer.EnableBioConditionClassification(true);
            explorer.SelectionChangedForBioTessera += (_, _) => selectionReports++;
            _ = new ExplorerChangeForwarder(explorer, () => session);
            explorer.UpdateChart(data);
            var colourMode = (System.Windows.Controls.ComboBox)explorer.FindName("ColorModeComboBox");
            colourMode.SelectedItem = colourMode.Items.OfType<System.Windows.Controls.ComboBoxItem>().First(i => (string)i.Tag == "BioCondition");
            await explorer.WhenChartIdleAsync();
            // Settle: one redraw at another size, so the Explorer has reported its selection once before the baseline.
            explorer.Measure(new System.Windows.Size(1300, 850));
            explorer.Arrange(new System.Windows.Rect(0, 0, 1300, 850));
            explorer.UpdateLayout();
            await explorer.WhenChartIdleAsync();
            await System.Windows.Threading.Dispatcher.CurrentDispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            Assert.True(selectionReports > 0, "the Explorer never reported its selection");
            start = Versions(session);
            int reportsBefore = selectionReports;

            explorer.Measure(new System.Windows.Size(1000, 700));
            explorer.Arrange(new System.Windows.Rect(0, 0, 1000, 700));
            explorer.UpdateLayout();
            // A resize redraws after its debounce timer; wait until the redraw has reported the selection (at most five
            // minutes, which only a hang reaches).
            var waited = System.Diagnostics.Stopwatch.StartNew();
            while (selectionReports == reportsBefore && waited.Elapsed < TimeSpan.FromMinutes(5))
                await Task.Delay(50);
            await explorer.WhenChartIdleAsync();
            await System.Windows.Threading.Dispatcher.CurrentDispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            resized = Versions(session);
            Assert.True(selectionReports > reportsBefore, "the resize did not report the selection again, so it proves nothing");

            var legend = (System.Windows.Controls.Panel)explorer.FindName("BioConditionCheckboxes");
            legend.Children.OfType<System.Windows.Controls.CheckBox>().First(c => (string)c.Tag == "A").IsChecked = false;
            await explorer.WhenChartIdleAsync();
            unticked = Versions(session);

            colourMode.SelectedItem = colourMode.Items.OfType<System.Windows.Controls.ComboBoxItem>().First(i => (string)i.Tag == "TargetRatio");
            await explorer.WhenChartIdleAsync();
            coloured = Versions(session);
            ((System.Windows.Controls.CheckBox)explorer.FindName("HideGreyDotsCheckBox")).IsChecked = true;
            await explorer.WhenChartIdleAsync();
            hidden = Versions(session);
        });

        Assert.Equal(start, resized);
        Assert.Equal(resized with { Selection = resized.Selection + 1 }, unticked);
        Assert.Equal(unticked.View + 1, coloured.View);
        Assert.Equal(coloured.View + 1, hidden.View);
    }

    /// <summary>
    /// The window forwards the Explorer's changes to the open session: changing the colouring or hiding grey dots is a
    /// View change, unticking a run in Selected Points is a Selection change and exactly one filter pass. Opens
    /// GroundTruth2 in the real window, so opt-in; the contract itself is guarded by the synthetic test above.
    /// </summary>
    [BenchmarkFact]
    [Trait(TestCategory.Name, TestCategory.Slow)]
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
