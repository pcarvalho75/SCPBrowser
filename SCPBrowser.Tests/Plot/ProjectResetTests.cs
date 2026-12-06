using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using BioTessera.Core.Generation;
using SCPBrowser.Models;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;
using SCPBrowser.Tests.State;

namespace SCPBrowser.Tests.Plot
{
    /// <summary>
    /// When a project goes (another opens, or it is closed) the Explorer keeps nothing of it: no predictions, colour
    /// maps, lasso or module overlay, its three sliders back where a new project starts with no change still waiting to
    /// be applied, and no handle on the old project's database.
    /// </summary>
    public sealed class ProjectResetTests : IDisposable
    {
        private readonly string _folder = TestData.NewScratchFolder("explorer-reset");

        public void Dispose()
        {
            SqlitePools.ReleaseFolder(_folder);
            try { Directory.Delete(_folder, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }

        private async Task<ProjectDatabaseService> NewProjectAsync(string name)
        {
            string folder = Path.Combine(_folder, name);
            Directory.CreateDirectory(folder);
            var db = new ProjectDatabaseService(Path.Combine(folder, "project.db"));
            await db.CreateProjectAsync(name, "project for an Explorer reset test");
            return db;
        }

        private static Dictionary<string, CellTypePredictionResult> Predictions(ProteomicsData data) =>
            data.RawFileNames.Select((r, i) => (r, i)).ToDictionary(x => x.r, x => new CellTypePredictionResult
            {
                TopCellType = x.i % 2 == 0 ? "T1" : "T2",
                Confidence = 0.9,
                Scores = new Dictionary<string, CellTypeScore> { ["T1"] = new CellTypeScore(), ["T2"] = new CellTypeScore() },
            });

        private static readonly Dictionary<string, Color> TypeColours = new() { ["T1"] = Colors.SteelBlue, ["T2"] = Colors.IndianRed };

        [Fact]
        public async Task Reset_KeepsNothingOfTheOldProject_AndAppliesNothingLater()
        {
            var db = await NewProjectAsync("A");
            var data = SyntheticProject.Create(20, 10, seed: 231);
            for (int i = 0; i < data.RawFileNames.Count; i++)
                data.BiologicalConditionPerFile[data.RawFileNames[i]] = i < 10 ? "A" : "B";

            var control = Sta.Run(() =>
            {
                var c = new PeptideTicControl();
                c.Measure(new Size(1400, 900));
                c.Arrange(new Rect(0, 0, 1400, 900));
                c.UpdateLayout();
                c.EnableBioConditionClassification(true);
                c.SetDatabaseService(db);
                c.UpdateChart(data);
                c.SetCellTypePredictions(Predictions(data), new Dictionary<string, Color>(TypeColours));
                return c;
            });
            Eventually.Until(() => control.ProjectPath == db.DatabasePath, "the project's database to be taken");
            await Sta.RunAsync(() => control.WhenChartIdleAsync());
            string? thresholdBefore = await db.GetSettingAsync("ClassificationConfidenceThreshold");

            int appliedAfterReset = 0, cutoffsAfterReset = 0;
            var after = Sta.Run(() =>
            {
                var plot = (ScatterPlotControl)control.FindName("ScatterPlot");
                var first = plot.DataPoints.Take(3).ToList();
                plot.SelectByLasso(new List<Point>
                {
                    new(first.Min(p => p.XScreen) - 5, first.Min(p => p.YScreen) - 5), new(first.Max(p => p.XScreen) + 5, first.Min(p => p.YScreen) - 5),
                    new(first.Max(p => p.XScreen) + 5, first.Max(p => p.YScreen) + 5), new(first.Min(p => p.XScreen) - 5, first.Max(p => p.YScreen) + 5),
                });
                control.ShowBioTesseraModuleScores("M", data.RawFileNames.Select((r, i) => new ModuleScore("A", r, i / 20.0)).ToList());

                // A user is moving the sliders when the project goes: two changes are still waiting to be applied.
                var confidence = (Slider)control.FindName("ConfidenceThresholdSlider");
                var cutoff = (Slider)control.FindName("ContaminantCutoffSlider");
                var guided = (Slider)control.FindName("GuidedWeightSlider");
                confidence.Value = confidence.Value > 0.5 ? 0.2 : 0.8;
                cutoff.Value = 50;
                guided.Value = 0.8;

                control.ResetForNewProject();
                control.SelectionChangedForBioTessera += (_, _) => appliedAfterReset++;
                control.ContaminantRatioCutoffChanged += (_, _) => cutoffsAfterReset++;

                var state = control.DescribeState();
                // Where a new project starts: the slider of an Explorer just built.
                double startingConfidence = ((Slider)new PeptideTicControl().FindName("ConfidenceThresholdSlider")).Value;
                return (Predictions: control.GetCellTypePredictions()?.Count ?? 0, PredictionsFact: state.Facts["predictions"],
                    Project: state.Facts["project"], Path: control.ProjectPath, Lasso: plot.LassoRunNames,
                    ModuleLegend: ((FrameworkElement)control.FindName("ModuleScoreLegend")).Visibility, ModuleShare: plot.MaximumModuleShare,
                    Confidence: confidence.Value, StartingConfidence: startingConfidence, Cutoff: cutoff.Value, Guided: guided.Value);
            });

            // Past both quiet intervals (250 ms and 400 ms): the changes that were waiting are not applied.
            Thread.Sleep(700);
            Sta.WaitForIdle();

            Assert.Equal(0, after.Predictions);
            Assert.Equal("0", after.PredictionsFact);
            Assert.Equal("", after.Project);
            Assert.Null(after.Path);
            Assert.Null(after.Lasso);
            Assert.Equal(Visibility.Collapsed, after.ModuleLegend);
            Assert.Equal(0, after.ModuleShare);
            Assert.Equal(after.StartingConfidence, after.Confidence, 9);
            Assert.Equal(100, after.Cutoff, 9);
            Assert.Equal(DimensionReductionSettings.CreateDefaults().GuidedWeight, after.Guided, 9);
            Assert.Equal(0, Sta.Run(() => appliedAfterReset));
            Assert.Equal(0, Sta.Run(() => cutoffsAfterReset));
            // The old project's database got nothing from the slider that was waiting.
            Assert.Equal(thresholdBefore, await db.GetSettingAsync("ClassificationConfidenceThreshold"));
        }
        [Fact]
        public async Task SettingsOfTheProjectThatWent_ReadLate_DoNotOverwriteTheNextProjects()
        {
            var a = await NewProjectAsync("A");
            var b = await NewProjectAsync("B");
            await a.SetSettingAsync("ClassificationConfidenceThreshold", PersistedNumber.Write(0.9));
            await b.SetSettingAsync("ClassificationConfidenceThreshold", PersistedNumber.Write(0.2));
            var settingsA = DimensionReductionSettings.CreateDefaults();
            settingsA.GuidedWeight = 0.9;
            settingsA.UmapNeighbors = 7;
            var settingsB = DimensionReductionSettings.CreateDefaults();
            settingsB.GuidedWeight = 0.15;
            settingsB.UmapNeighbors = 23;
            var heldA = new TaskCompletionSource<DimensionReductionSettings>(TaskCreationOptions.RunContinuationsAsynchronously);

            var control = Sta.Run(() =>
            {
                var c = new PeptideTicControl();
                // A's settings read is held back; B's returns at once.
                typeof(PeptideTicControl).GetField("_loadEmbeddingSettings", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                    .SetValue(c, new Func<ProjectDatabaseService, Task<DimensionReductionSettings>>(db => ReferenceEquals(db, a) ? heldA.Task : Task.FromResult(settingsB)));
                c.SetDatabaseService(a);
                // The user opens B before A's settings arrive.
                c.ResetForNewProject();
                c.SetDatabaseService(b);
                return c;
            });
            Sta.WaitForIdle();
            // A's read finishes late.
            Sta.Run(() => heldA.SetResult(settingsA));
            Sta.WaitForIdle();

            var seen = Sta.Run(() => (
                Guided: ((Slider)control.FindName("GuidedWeightSlider")).Value,
                Neighbors: ((TextBox)control.FindName("UmapNeighborsTextBox")).Text,
                Confidence: ((Slider)control.FindName("ConfidenceThresholdSlider")).Value,
                Settings: typeof(PeptideTicControl).GetField("_dimRedSettings", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(control),
                Project: control.ProjectPath));

            Assert.Equal(0.15, seen.Guided, 9);
            Assert.Equal("23", seen.Neighbors);
            Assert.Equal(0.2, seen.Confidence, 9);
            Assert.Same(settingsB, seen.Settings);
            Assert.Equal(b.DatabasePath, seen.Project);
        }

        [Fact]
        public void Reset_LeavesNoStoredLabels_ThatAThresholdCouldShowAgain()
        {
            var data = SyntheticProject.Create(12, 5, seed: 233);
            int shownAfter = Sta.Run(() =>
            {
                var control = new PeptideTicControl();
                control.SetCellTypePredictions(Predictions(data), new Dictionary<string, Color>(TypeColours));
                control.ResetForNewProject();
                // Anything that derives the shown labels again from the stored ones (a threshold applied, the runs left
                // out changing) must find none from the old project.
                typeof(PeptideTicControl).GetMethod("ApplyConfidenceThreshold", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                    .Invoke(control, new object[] { 0.0 });
                return control.GetCellTypePredictions()?.Count ?? 0;
            });

            Assert.Equal(0, shownAfter);
        }
    }

    /// <summary>
    /// The Explorer's reset is the one the main window runs on a project switch and on Close Project: the next project
    /// finds an Explorer with none of the previous project's predictions or database.
    /// </summary>
    [Collection(TimingLogCollection.Name)] // serial with the other tests that create the main window
    public sealed class ExplorerProjectSwitchTests : IDisposable
    {
        private readonly string _folder = TestData.NewScratchFolder("explorer-switch");

        public void Dispose()
        {
            SqlitePools.ReleaseFolder(_folder);
            try { Directory.Delete(_folder, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }

        private async Task<string> EmptyProjectAsync(string name)
        {
            string folder = Path.Combine(_folder, name);
            Directory.CreateDirectory(folder);
            string path = Path.Combine(folder, "project.db");
            await new ProjectDatabaseService(path).CreateProjectAsync(name, "empty project for an Explorer switch test");
            return path;
        }

        /// <summary>
        /// Waits on the STA thread until the settings load of the handle LeaveTraces gave the Explorer has landed.
        /// SetDatabaseService is not awaited by its caller; a new handle first clears the cluster labels, and they are
        /// the last thing the load writes.
        /// </summary>
        private static Task SettingsLoadedAsync(PeptideTicControl explorer)
        {
            var labels = typeof(PeptideTicControl).GetField("_persistedClusterLabels", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
            return Eventually.UntilHereAsync(() => labels.GetValue(explorer) != null, "the Explorer's settings load to land");
        }

        /// <summary>What the previous project left in the Explorer: predictions and its database handle.</summary>
        private static void LeaveTraces(PeptideTicControl explorer, string projectPath)
        {
            var data = SyntheticProject.Create(6, 5, seed: 232);
            explorer.SetDatabaseService(new ProjectDatabaseService(projectPath));
            explorer.SetCellTypePredictions(data.RawFileNames.ToDictionary(r => r, _ => new CellTypePredictionResult { TopCellType = "T1", Confidence = 0.9 }),
                new Dictionary<string, Color> { ["T1"] = Colors.SteelBlue });
        }

        [Fact]
        public async Task OpeningAnotherProjectOrClosing_LeavesTheExplorerWithNothingOfTheLastOne()
        {
            string a = await EmptyProjectAsync("A"), b = await EmptyProjectAsync("B");
            List<string> views = new();
            (int Predictions, string? Path) afterSwitch = default, afterClose = default;

            await Sta.RunAsync(async () =>
            {
                MainWindow window = ProjectWindow.Create();
                try
                {
                    var explorer = ProjectWindow.Field<PeptideTicControl>(window, "PeptideTicTab");
                    views = window.ProjectResetViews.ToList();

                    await ProjectWindow.OpenAsync(window, a);
                    LeaveTraces(explorer, a);
                    await SettingsLoadedAsync(explorer);
                    await ProjectWindow.OpenAsync(window, b);
                    afterSwitch = (explorer.GetCellTypePredictions()?.Count ?? 0, explorer.ProjectPath);

                    LeaveTraces(explorer, b);
                    await SettingsLoadedAsync(explorer);
                    typeof(MainWindow).GetMethod("CloseProject", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                        .Invoke(window, null);
                    afterClose = (explorer.GetCellTypePredictions()?.Count ?? 0, explorer.ProjectPath);
                }
                finally
                {
                    window.Close();
                }
            });

            Assert.Contains("Explorer", views);
            Assert.Equal(0, afterSwitch.Predictions);
            Assert.NotEqual(a, afterSwitch.Path);
            Assert.Equal(0, afterClose.Predictions);
            Assert.Null(afterClose.Path);
        }

        /// <summary>
        /// The whole path on GroundTruth2 (two projects loaded, the first one classified): about 13 s, so it runs with
        /// SCPBROWSER_BENCHMARK=1; the test above keeps the same property guarded on empty projects.
        /// </summary>
        [BenchmarkFact]
        public async Task OpenAThenBWithoutAReference_TheExplorerDumpShowsNoPredictionsAndBsPath()
        {
            // A has a reference, so its cells are classified when it opens; B is the same data without one.
            string a = ProjectWindow.CopyGroundTruth2(Path.Combine(_folder, "A"));
            await ProjectWindow.WriteGroundTruth2ReferenceAsync(Path.Combine(_folder, "A"), a);
            string b = ProjectWindow.CopyGroundTruth2(Path.Combine(_folder, "B"));
            string predictionsInA = "", predictionsInB = "", projectInB = "";

            await Sta.RunAsync(async () =>
            {
                MainWindow window = ProjectWindow.Create();
                try
                {
                    var explorer = ProjectWindow.Field<PeptideTicControl>(window, "PeptideTicTab");
                    await ProjectWindow.OpenAsync(window, a);
                    await explorer.WhenChartIdleAsync();
                    predictionsInA = explorer.DescribeState().Facts["predictions"];

                    await ProjectWindow.OpenAsync(window, b);
                    await explorer.WhenChartIdleAsync();
                    var state = explorer.DescribeState();
                    predictionsInB = state.Facts["predictions"];
                    projectInB = state.Facts["project"];
                }
                finally
                {
                    window.Close();
                }
            });

            Assert.NotEqual("0", predictionsInA);
            Assert.Equal("0", predictionsInB);
            Assert.Equal(b, projectInB);
        }
    }
}
