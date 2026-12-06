using System.Windows;
using System.Windows.Controls;
using SCPBrowser.Controls;
using SCPBrowser.Models;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;
using SCPBrowser.Tests.State;

namespace SCPBrowser.Tests.Plot.Views
{
    /// <summary>
    /// The views that hold a copy of the project's data keep up with it: the export panel, open while a new protein cutoff
    /// is saved, shows the runs of the new cutoff; closed, it is not rebuilt until it is opened again; and the Project
    /// Browser, open while a run is excluded by hand, lists that run as excluded in its Conditions tab. Whole GroundTruth2
    /// runs in the window, so opt-in (SCPBROWSER_BENCHMARK=1); ExportPanelSyncTests and CoverageResultAgeTests guard the
    /// same contract on synthetic data in every run.
    /// </summary>
    [Collection(TimingLogCollection.Name)] // serial with the other tests that create the main window
    public sealed class SnapshotViewsTests : IDisposable
    {
        private readonly string _folder = TestData.NewScratchFolder("snapshotviews");

        public void Dispose()
        {
            try { Directory.Delete(_folder, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }

        private static Task DoAsync(MainWindow window, string verb, double? value = null, string? run = null) =>
            ProjectWindow.RunActionAsync(window, new ScriptAction { Do = verb, Value = value, Run = run });

        private static ViewState View(MainWindow window, string name) => window.DescribeViews().Single(v => v.View == name);

        /// <summary>What the export panel shows: the runs its summary counts, and the runs of the data it holds.</summary>
        private static (string Count, IReadOnlyList<string> Runs, IReadOnlyList<string> Data) Export(MainWindow window)
        {
            var panel = ProjectWindow.Field<ExportPLPControl>(window, "ExportPLPControl");
            var state = View(window, "Export");
            return (((TextBlock)panel.FindName("TotalRunsText")).Text, state.RunsShown, state.RunSets.TryGetValue("data", out var d) ? d : []);
        }

        private static List<string> FilteredRuns(MainWindow window) =>
            ProjectWindow.Field<DataFilterService>(window, "_dataFilterService").FilteredData.RawFileNames.OrderBy(r => r, StringComparer.Ordinal).ToList();

        [BenchmarkFact]
        [Trait(TestCategory.Name, TestCategory.Slow)]
        public async Task ExportPanelOpen_WhenANewCutoffIsSaved_ShowsTheRunsOfTheNewCutoff()
        {
            string project = ProjectWindow.CopyGroundTruth2(_folder);
            (string Count, IReadOnlyList<string> Runs, IReadOnlyList<string> Data) before = default, after = default;
            List<string> filteredBefore = null!, filteredAfter = null!;

            await Sta.RunAsync(async () =>
            {
                MainWindow window = ProjectWindow.Create();
                try
                {
                    await ProjectWindow.RunActionAsync(window, new ScriptAction { Do = "open", Project = project });
                    await DoAsync(window, "openExportPanel");
                    before = Export(window);
                    filteredBefore = FilteredRuns(window);

                    await DoAsync(window, "setProteinCutoff", 1500);
                    after = Export(window);
                    filteredAfter = FilteredRuns(window);
                }
                finally
                {
                    window.Close();
                }
            });

            Assert.Equal(filteredBefore, before.Data);
            Assert.True(filteredAfter.Count < filteredBefore.Count, $"the cutoff of 1500 removes runs ({filteredBefore.Count} before, {filteredAfter.Count} after)");
            // The panel holds the data of the new cutoff, and its summary counts the runs it would export from it.
            Assert.Equal(filteredAfter, after.Data);
            Assert.All(after.Runs, run => Assert.Contains(run, filteredAfter));
            Assert.Equal(after.Runs.Count.ToString(System.Globalization.CultureInfo.CurrentCulture), after.Count);
            Assert.NotEqual(before.Count, after.Count);
        }

        [BenchmarkFact]
        [Trait(TestCategory.Name, TestCategory.Slow)]
        public async Task ExportPanelClosed_IsNotRebuilt_UntilItIsOpenedAgain()
        {
            string project = ProjectWindow.CopyGroundTruth2(_folder);
            IReadOnlyList<string> whileClosed = null!, reopened = null!, filteredBefore = null!, filteredAfter = null!;

            await Sta.RunAsync(async () =>
            {
                MainWindow window = ProjectWindow.Create();
                try
                {
                    await ProjectWindow.RunActionAsync(window, new ScriptAction { Do = "open", Project = project });
                    await DoAsync(window, "openExportPanel");
                    filteredBefore = FilteredRuns(window);
                    ProjectWindow.Field<ExportPLPControl>(window, "ExportPLPControl").Visibility = Visibility.Collapsed;

                    await DoAsync(window, "setProteinCutoff", 1500);
                    whileClosed = Export(window).Data;
                    filteredAfter = FilteredRuns(window);

                    await DoAsync(window, "openExportPanel");
                    reopened = Export(window).Data;
                }
                finally
                {
                    window.Close();
                }
            });

            Assert.Equal(filteredBefore, whileClosed);
            Assert.Equal(filteredAfter, reopened);
        }

        [BenchmarkFact]
        [Trait(TestCategory.Name, TestCategory.Slow)]
        public async Task ProjectBrowserOpen_WhenARunIsExcludedByHand_ListsItAsExcluded()
        {
            const string run = "20230929_yzc_A549_4.raw.dia";
            string project = ProjectWindow.CopyGroundTruth2(_folder);
            IReadOnlyList<string> before = null!, after = null!;

            await Sta.RunAsync(async () =>
            {
                MainWindow window = ProjectWindow.Create();
                try
                {
                    await ProjectWindow.RunActionAsync(window, new ScriptAction { Do = "open", Project = project });
                    await DoAsync(window, "openProjectBrowser");
                    before = View(window, "Project Browser").RunSets["excludedByHand"];

                    await DoAsync(window, "excludeRun", run: run);
                    after = View(window, "Project Browser").RunSets["excludedByHand"];
                }
                finally
                {
                    window.Close();
                }
            });

            Assert.DoesNotContain(run, before);
            Assert.Contains(run, after);
        }

        /// <summary>
        /// A negative control marked in the Conditions tab and not applied yet stays marked when a run is excluded by hand
        /// with the browser open (the tab reads its runs again), and Apply then acts on the runs as they are now: the run
        /// excluded by hand, a blank of that condition, does not estimate the background.
        /// </summary>
        [BenchmarkFact]
        [Trait(TestCategory.Name, TestCategory.Slow)]
        public async Task NegativeControlDraft_SurvivesARunExcludedByHand_AndApplyActsOnTheRunsAsTheyAreNow()
        {
            const string run = "20230929_yzc_A549_4.raw.dia";
            string project = ProjectWindow.CopyGroundTruth2(_folder);
            string condition = null!;
            bool pendingBefore = false, pendingAfter = false, markedAfter = false, applied = false;
            IReadOnlyList<string> excludedSeen = null!;
            BackgroundRemovalResult? removal = null;

            await Sta.RunAsync(async () =>
            {
                MainWindow window = ProjectWindow.Create();
                try
                {
                    await ProjectWindow.RunActionAsync(window, new ScriptAction { Do = "open", Project = project });
                    condition = ProjectWindow.Field<DataFilterService>(window, "_dataFilterService").OriginalData.BiologicalConditionPerFile[run];
                    await DoAsync(window, "openProjectBrowser");
                    var browser = ProjectWindow.Field<ProjectBrowser2>(window, "ProjectBrowserDialog");
                    var conditions = ProjectWindow.Field<ConditionsBrowserControl>(browser, "ConditionsBrowser");
                    var list = (ListBox)conditions.FindName("ConditionsListBox");
                    object ItemOf(string name) => list.Items.Cast<object>().Single(i => (string)i.GetType().GetProperty("Name")!.GetValue(i)! == name);

                    // Mark the run's condition as a negative control, without applying it.
                    list.SelectedItem = ItemOf(condition);
                    ((CheckBox)conditions.FindName("NegativeControlCheckBox")).IsChecked = true;
                    pendingBefore = conditions.HasPendingNegativeControlChanges;

                    await DoAsync(window, "excludeRun", run: run);
                    pendingAfter = conditions.HasPendingNegativeControlChanges;
                    markedAfter = (bool)ItemOf(condition).GetType().GetProperty("IsNegativeControl")!.GetValue(ItemOf(condition))!;
                    excludedSeen = View(window, "Project Browser").RunSets["excludedByHand"];

                    applied = await conditions.ApplyNegativeControlsAsync();
                    await DoAsync(window, "wait", 0);   // the window rebuilds the analyses with the negative controls
                    removal = ProjectWindow.Field<MainControl>(window, "MainControlTab").BackgroundRemoval;
                }
                finally
                {
                    window.Close();
                }
            });

            Assert.True(pendingBefore, "the mark is a change not applied yet");
            Assert.True(pendingAfter, "the change not applied survives the browser reading its runs again");
            Assert.True(markedAfter, $"{condition} is still marked as a negative control");
            Assert.Contains(run, excludedSeen);
            Assert.True(applied);
            Assert.NotNull(removal);
            var plan = removal!.Plan;
            Assert.Contains(condition, plan.Settings.Conditions);
            Assert.Contains(run, plan.ManuallyExcludedBlanks);
            Assert.DoesNotContain(run, plan.SelectedBlanks);
            Assert.NotEmpty(plan.SelectedBlanks);
        }
    }
}
