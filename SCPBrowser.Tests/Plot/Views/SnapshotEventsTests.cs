using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using SCPBrowser.Controls;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;
using SCPBrowser.Tests.State;
using SCPBrowser.Tests.Views;

namespace SCPBrowser.Tests.Plot.Views
{
    /// <summary>
    /// The snapshot views against the events that can make them stale: the labels shown changing with the same runs
    /// selected, the project changing while an export waits for its file name, a rebuild finding no data, a project
    /// switch with a coverage drawn or still being computed, and the Project Browser's loads overlapping a switch or an
    /// Apply.
    /// </summary>
    public sealed class SnapshotEventsTests : IDisposable
    {
        private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
        private readonly string _folder = TestData.NewScratchFolder("snapshotevents");
        private readonly bool _unattended = AppMessageBox.Unattended;

        public SnapshotEventsTests()
        {
            AppMessageBox.Unattended = true;   // a message of the program is recorded, never shown
        }

        public void Dispose()
        {
            AppMessageBox.Unattended = _unattended;
            try { Directory.Delete(_folder, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }

        // ------------------------------------------------------------------------------------------------ export panel

        /// <summary>Ten runs in two conditions, each with a cell type label; the labels come from <paramref name="labels"/> when read.</summary>
        private static ExportPanelContent Content(ProteomicsData data, Func<string> label) => new(
            data, new HashSet<string>(),
            data.RawFileNames.ToDictionary(r => r, r => new CellTypePredictionResult { TopCellType = label(), Confidence = 0.9 }),
            null!, null!, new(), null!, null!, null!, null!, null!, null!, null);

        private static ProteomicsData TenRuns(int seed)
        {
            var data = SyntheticProject.Create(10, 6, seed: seed);
            for (int i = 0; i < data.RawFileNames.Count; i++)
                data.BiologicalConditionPerFile[data.RawFileNames[i]] = i < 5 ? "A" : "B";
            return data;
        }

        /// <summary>An export panel in a window laid out but not drawn, where it counts as shown once opened.</summary>
        private static (ExportPLPControl Panel, Window Window) ShownPanel() => Sta.Run(() =>
        {
            var panel = new ExportPLPControl();
            var window = new Window { Content = panel, Width = 900, Height = 700, ShowActivated = false };
            return (panel, window);
        });

        private static Dictionary<string, CellTypePredictionResult> Labels(ExportPLPControl panel) => Sta.Run(() =>
            (Dictionary<string, CellTypePredictionResult>)typeof(ExportPLPControl).GetField("_cellTypePredictions", Private)!.GetValue(panel)!);

        [Fact]
        public void ConfidenceThresholdApplied_TheExplorerSaysItsShownLabelsChanged()
        {
            int told = Sta.Run(() =>
            {
                var explorer = new PeptideTicControl();
                int count = 0;
                explorer.ConfidenceLabelsChanged += (_, _) => count++;
                explorer.SetCellTypePredictions(new Dictionary<string, CellTypePredictionResult>
                {
                    ["run00"] = new() { TopCellType = "T1", Confidence = 0.6, Scores = new() { ["T1"] = new CellTypeScore() } },
                }, new Dictionary<string, Color> { ["T1"] = Colors.SteelBlue });
                count = 0;
                // What a slider move applies, without saving the threshold (one setting for the whole test process).
                typeof(PeptideTicControl).GetMethod("ApplyConfidenceThreshold", Private)!.Invoke(explorer, [0.95]);
                return count;
            });

            Assert.Equal(1, told);
        }

        [Fact]
        public async Task OpenPanel_WhenTheShownLabelsChangeWithTheSameRunsSelected_TakesTheNewLabels()
        {
            var data = TenRuns(501);
            string label = "T1";
            var session = new ProjectSession(Path.Combine(_folder, "labels.db"));
            var (panel, window) = ShownPanel();
            try
            {
                Sta.Run(() => panel.FollowSession(session, () => Task.FromResult(Content(data, () => label))));
                Assert.True(await Sta.RunAsync(() => panel.OpenAsync()));
                Assert.All(Labels(panel).Values, p => Assert.Equal("T1", p.TopCellType));

                // A higher confidence threshold: every cell is shown Undetermined; the runs selected are the same.
                label = ConfidenceThresholdView.Undetermined;
                Sta.Run(() => session.NotifyChanged(SessionChange.View));
                Sta.WaitForIdle();
                await Sta.RunAsync(() => panel.WhenUpToDateAsync());

                Assert.All(Labels(panel).Values, p => Assert.Equal(ConfidenceThresholdView.Undetermined, p.TopCellType));
            }
            finally
            {
                Sta.Run(() => window.Close());
            }
        }

        [Fact]
        public async Task Export_WhenTheProjectChangesWhileTheFileIsChosen_WritesNothingAndSaysWhy()
        {
            var first = TenRuns(502);
            var second = TenRuns(503);
            ProteomicsData current = first;
            var session = new ProjectSession(Path.Combine(_folder, "export.db"));
            var (panel, window) = ShownPanel();
            string plp = Path.Combine(_folder, "out.plp"), report = Path.Combine(_folder, "out.html");
            try
            {
                Sta.Run(() => panel.FollowSession(session, () => Task.FromResult(Content(current, () => "T1"))));
                Assert.True(await Sta.RunAsync(() => panel.OpenAsync()));
                AppMessageBox.ClearRecorded();

                async Task<bool> ExportWhileChanging(Func<ExportPLPControl, Func<Task<string>>, Task<bool>> export, string path)
                {
                    var chosen = new TaskCompletionSource<string>();
                    bool asked = false;
                    var running = Sta.Run(() => export(panel, () => { asked = true; return chosen.Task; }));
                    Eventually.Until(() => asked, "the export to ask for its file");
                    // A cutoff saved meanwhile: other data, a session change.
                    current = ReferenceEquals(current, first) ? second : first;
                    Sta.Run(() => session.NotifyChanged(SessionChange.Data));
                    Sta.WaitForIdle();
                    chosen.SetResult(path);
                    return await Sta.RunAsync(() => running);
                }

                bool wrotePlp = await ExportWhileChanging((p, choose) => p.ExportPlpAsync(choose), plp);
                bool wroteReport = await ExportWhileChanging((p, choose) => p.ExportReportAsync(choose), report);

                Assert.False(wrotePlp);
                Assert.False(File.Exists(plp));
                Assert.False(File.Exists(Path.ChangeExtension(plp, ".settings.txt")));
                Assert.False(wroteReport);
                Assert.False(File.Exists(report));
                Assert.Equal(2, AppMessageBox.RecordedMessages.Count(m => m.Text.Contains("The project changed while preparing the export")));
            }
            finally
            {
                Sta.Run(() => window.Close());
            }
        }

        [Fact]
        public async Task Export_WithNoChangeMeanwhile_WritesThePlpAndItsSettingsFile()
        {
            var session = new ProjectSession(Path.Combine(_folder, "export2.db"));
            var data = TenRuns(504);
            var (panel, window) = ShownPanel();
            string plp = Path.Combine(_folder, "kept.plp");
            try
            {
                Sta.Run(() => panel.FollowSession(session, () => Task.FromResult(Content(data, () => "T1"))));
                Assert.True(await Sta.RunAsync(() => panel.OpenAsync()));

                Assert.True(await Sta.RunAsync(() => panel.ExportPlpAsync(() => Task.FromResult(plp))));
                Assert.True(new FileInfo(plp).Length > 0);
                Assert.True(File.Exists(Path.ChangeExtension(plp, ".settings.txt")));
            }
            finally
            {
                Sta.Run(() => window.Close());
            }
        }

        [Fact]
        public async Task ARebuildThatFindsNoData_LeavesNoSummaryOfTheEarlierBuild()
        {
            var session = new ProjectSession(Path.Combine(_folder, "nodata.db"));
            ProteomicsData? current = TenRuns(505);
            var (panel, window) = ShownPanel();
            try
            {
                Sta.Run(() => panel.FollowSession(session, () => Task.FromResult(current == null ? null! : Content(current, () => "T1"))));
                Assert.True(await Sta.RunAsync(() => panel.OpenAsync()));
                Assert.NotEqual("0", Sta.Run(() => ((TextBlock)panel.FindName("TotalRunsText")).Text));

                current = null;
                Sta.Run(() => session.NotifyChanged(SessionChange.Data));
                Sta.WaitForIdle();

                Assert.False(await Sta.RunAsync(() => panel.WhenUpToDateAsync()));
                var (hasData, runs, canExport) = Sta.Run(() => (panel.DescribeState().HasData,
                    ((TextBlock)panel.FindName("TotalRunsText")).Text, ((Button)panel.FindName("ExportButton")).IsEnabled));
                Assert.False(hasData);
                Assert.Equal("0", runs);
                Assert.False(canExport);
            }
            finally
            {
                Sta.Run(() => window.Close());
            }
        }

        // ------------------------------------------------------------------------------------------------ coverage

        private const string Sequence = "MKTAYIAKQRQISFVKSHFSRQLEERLGLIEVQAPILSRVGDGTQDNLSGAEKAVQVKVKALPDAQFEVVHSLAKWKRQTLGQHDFSAGEGLYTHMKALRPDEDRLSPLHSVYVDQWDWER";

        private async Task<(string Fasta, string Report, ProteomicsData Data)> CoverageFixtureAsync()
        {
            string fasta = Path.Combine(_folder, "proteins.fasta");
            await File.WriteAllTextAsync(fasta, $">sp|P11111|PROTA_HUMAN Protein A OS=Homo sapiens GN=PROTA\n{Sequence}\n");
            string report = Path.Combine(_folder, "report.parquet");
            var rows = new[] { "r1", "r2", "r3" }.SelectMany(run => new[]
            {
                new ReportRow(run, "P11111", Sequence[..60], 1000),
                new ReportRow(run, "P11111", Sequence[60..], 2000),
            }).ToList();
            await SyntheticReport.WriteAsync(report, rows);
            var data = await new ParquetDataService().LoadParquetFileAsync(report, SyntheticReport.Mapping);
            return (fasta, report, data);
        }

        /// <summary>An Explorer showing <paramref name="data"/> whose coverage view has protein A chosen, ready to Load. Call on the STA thread.</summary>
        private static (PeptideTicControl Explorer, ProteinCoverageControl Coverage) ExplorerWithCoverage(string fasta, string report, ProteomicsData data)
        {
            var explorer = new PeptideTicControl();
            explorer.Measure(new Size(1400, 900));
            explorer.Arrange(new Rect(0, 0, 1400, 900));
            explorer.UpdateLayout();
            explorer.UpdateChart(data);
            explorer.InitializeProteinCoverage(fasta, new List<string> { report }, null!);
            var coverage = (ProteinCoverageControl)explorer.FindName("ProteinCoveragePanel");
            coverage.FeatureSource = _ => Task.FromResult<List<ProteinFeature>>(null!);
            var combo = (ComboBox)coverage.FindName("ProteinComboBox");
            combo.SelectedItem = combo.Items.Cast<ComboBoxItem>().Single(i => (string)i.Tag == "P11111");
            return (explorer, coverage);
        }

        private static void Load(ProteinCoverageControl coverage) =>
            typeof(ProteinCoverageControl).GetMethod("LoadCoverage", Private)!.Invoke(coverage, null);

        private static object? Drawn(ProteinCoverageControl coverage) =>
            typeof(ProteinCoverageControl).GetField("_currentResult", Private)!.GetValue(coverage);

        [Fact]
        public async Task CoverageOfTheProjectThatWent_CannotBeCopiedOrSaved()
        {
            var (fasta, report, data) = await CoverageFixtureAsync();

            var (copy, caption) = await Sta.RunAsync(async () =>
            {
                var (explorer, coverage) = ExplorerWithCoverage(fasta, report, data);
                Load(coverage);
                for (int i = 0; i < 200 && Drawn(coverage) == null; i++)
                    await Task.Delay(25);
                Assert.NotNull(coverage.CopyText());

                // Another project opens; it has no FASTA, so nothing initialises the coverage view again.
                explorer.ResetForNewProject();
                return (coverage.CopyText(), coverage.ExportCaption());
            });

            Assert.Null(copy);
            Assert.Null(caption);
        }

        [Fact]
        public async Task ACoverageComputationThatEndsAfterTheSwitch_IsNotPublished()
        {
            var (fasta, report, data) = await CoverageFixtureAsync();
            var computed = new TaskCompletionSource<ProteinCoverageResult>();
            var real = new ProteinCoverageService();

            var (explorer, coverage) = Sta.Run(() =>
            {
                var pair = ExplorerWithCoverage(fasta, report, data);
                // The computation is held until the test lets it end.
                typeof(ProteinCoverageControl).GetField("_computeCoverage", Private)!.SetValue(pair.Coverage,
                    new Func<string, List<string>, string, string, HashSet<string>, Task<ProteinCoverageResult>>((_, _, _, _, _) => computed.Task));
                Load(pair.Coverage);
                return pair;
            });
            var result = await real.ComputeCoverageAsync(fasta, new List<string> { report }, "P11111", "P11111", null!);
            Assert.NotNull(result);

            Sta.Run(() => explorer.ResetForNewProject());
            computed.SetResult(result);
            Sta.WaitForIdle();

            Assert.Null(Sta.Run(() => Drawn(coverage)));
            Assert.Null(Sta.Run(() => coverage.CopyText()));
        }

        // ------------------------------------------------------------------------------------------------ Project Browser

        private async Task<string> EmptyProjectAsync(string name)
        {
            string folder = Path.Combine(_folder, name);
            Directory.CreateDirectory(folder);
            string path = Path.Combine(folder, "project.db");
            await new ProjectDatabaseService(path).CreateProjectAsync(name, "empty project for a Project Browser test");
            return path;
        }

        /// <summary>Holds the first <paramref name="step"/> of a load of <paramref name="project"/> until released; records every step.</summary>
        private sealed class StepGate
        {
            private readonly string _step, _project;
            private bool _held;
            public readonly TaskCompletionSource Release = new();
            public readonly List<string> Steps = new();
            public bool Holding;
            public bool Armed = true;

            public StepGate(string step, string project) { _step = step; _project = project; }

            public Task Before(string step, string project)
            {
                Steps.Add(step);
                if (!Armed || _held || step != _step || !string.Equals(project, _project, StringComparison.OrdinalIgnoreCase))
                    return Task.CompletedTask;
                _held = true;
                Holding = true;
                return Release.Task;
            }
        }

        private static void Gate(ProjectBrowser2 browser, StepGate gate) =>
            typeof(ProjectBrowser2).GetField("_beforeLoadStep", Private)!.SetValue(browser, new Func<string, string, Task>(gate.Before));

        [DataFact]
        public async Task AReadOfTheProjectThatWent_HeldAcrossOpeningTheNext_NeverReachesItsTabs()
        {
            string a = ProjectWindow.CopyGroundTruth2(Path.Combine(_folder, "A"));
            string b = await EmptyProjectAsync("B");
            var gate = new StepGate("plate data", a);
            var browser = Sta.Run(() => new ProjectBrowser2 { Visibility = Visibility.Collapsed });   // closed, as the window declares it
            Sta.Run(() => Gate(browser, gate));

            var openA = Sta.Run(() => browser.ShowWithDatabaseAsync(a));
            Eventually.Until(() => gate.Holding, "A's load to reach its Plate Data step");
            Assert.Equal(Visibility.Collapsed, Sta.Run(() => browser.Visibility));   // not shown before its load is done

            Sta.Run(() => browser.ResetForProjectSwitch());
            var openB = Sta.Run(() => browser.ShowWithDatabaseAsync(b));
            gate.Release.SetResult();
            await Sta.RunAsync(() => openA);
            await Sta.RunAsync(() => openB);

            var (shown, conditions, visible) = Sta.Run(() =>
            {
                var state = browser.DescribeState();
                return (state.RunsShown, state.RunSets.TryGetValue("conditionsTab", out var c) ? c : (IReadOnlyList<string>)[], browser.Visibility);
            });
            Assert.Empty(shown);        // B has no run; A's runs never reached the Plate Data tab
            Assert.Empty(conditions);
            Assert.Equal(Visibility.Visible, visible);
        }

        [DataFact]
        public async Task AReadAskedBeforeAnApply_HeldAcrossIt_IsNotTheLastToReachTheTabs()
        {
            string a = ProjectWindow.CopyGroundTruth2(Path.Combine(_folder, "A2"));
            var session = new ProjectSession(a);
            var gate = new StepGate("conditions", a) { Armed = false };
            var (browser, window) = Sta.Run(() =>
            {
                var b = new ProjectBrowser2();
                return (b, new Window { Content = b, Width = 1200, Height = 900, ShowActivated = false });
            });
            try
            {
                Sta.Run(() => Gate(browser, gate));
                await Sta.RunAsync(() => browser.ShowWithDatabaseAsync(a));
                Sta.Run(() => browser.FollowSession(session));
                Sta.WaitForIdle();
                gate.Steps.Clear();
                gate.Armed = true;

                // A data change starts a read of the runs; it is held at its Conditions step.
                Sta.Run(() => session.NotifyChanged(SessionChange.Data));
                Eventually.Until(() => gate.Holding, "the read after the data change to reach its Conditions step");

                // Apply: the window reloads both tabs with the applied settings.
                var applied = Sta.Run(() => browser.RefreshConditionsAsync());
                Sta.WaitForIdle();
                Assert.False(applied.IsCompleted);   // it waits for the read asked before it

                gate.Release.SetResult();
                await Sta.RunAsync(() => applied);

                Assert.Equal(["plate data", "conditions", "conditions after apply", "plate data after apply"], gate.Steps);
            }
            finally
            {
                Sta.Run(() => window.Close());
            }
        }
    }
}
