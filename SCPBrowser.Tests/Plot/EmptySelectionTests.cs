using System.Windows;
using System.Windows.Controls;
using SCPBrowser.Controls;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;
using SCPBrowser.Tests.State;

namespace SCPBrowser.Tests.Plot
{
    /// <summary>
    /// When a redraw leaves no point where there were some, the plot says the selection is empty, in the same deferred
    /// way it says a selection with points, so the Explorer, and through it the export panel and BioTessera, keep no run
    /// that is no longer drawn; the points coming back bring the selection back. An empty selection, also one with runs
    /// shown and every legend class unticked, hands no run on: the Explorer names an empty set, never the null that
    /// means "nothing drawn yet", BioTessera's conversion gives no protein and no run, and the coverage view does not
    /// compute from all cells.
    /// </summary>
    public class EmptySelectionTests
    {
        private static readonly ScatterPlotOptions PeptideTic = new();

        private static (ScatterPlotControl Plot, List<List<string>> Told) NewPlot()
        {
            var told = new List<List<string>>();
            var plot = Sta.Run(() =>
            {
                var p = new ScatterPlotControl();
                p.Measure(new Size(800, 600));
                p.Arrange(new Rect(0, 0, 800, 600));
                p.UpdateLayout();
                p.SelectionChanged += (_, e) => told.Add(e.SelectedPoints.Select(d => d.RunName).ToList());
                return p;
            });
            return (plot, told);
        }

        [Fact]
        public void PointsGoFromSomeToNone_TheSelectionIsSaidToBeEmpty_AndComesBackWithThePoints()
        {
            var data = SyntheticProject.Create(12, 8, seed: 391);
            var (plot, told) = NewPlot();

            Sta.Run(() => plot.UpdatePlot(data, PeptideTic));
            Sta.WaitForIdle();
            int withPoints = told.Count;
            Assert.Equal(12, told.Last().Count);

            Sta.Run(() => plot.UpdatePlot(new ProteomicsData(), PeptideTic));
            Sta.WaitForIdle();
            Assert.Equal(withPoints + 1, told.Count);
            Assert.Empty(told.Last());

            // Another redraw without points tells nothing more: the selection said is already empty.
            Sta.Run(() => plot.UpdatePlot(new ProteomicsData(), PeptideTic));
            Sta.WaitForIdle();
            Assert.Equal(withPoints + 1, told.Count);

            Sta.Run(() => plot.UpdatePlot(data, PeptideTic));
            Sta.WaitForIdle();
            Assert.Equal(12, told.Last().Count);
        }

        [Fact]
        public void TwoRedrawsWithoutPointsBeforeTheFirstIsSaid_TheSelectionIsStillSaidToBeEmpty()
        {
            var data = SyntheticProject.Create(12, 8, seed: 392);
            var (plot, told) = NewPlot();
            Sta.Run(() => plot.UpdatePlot(data, PeptideTic));
            Sta.WaitForIdle();
            Assert.Equal(12, told.Last().Count);

            // The second redraw starts before the first one's deferred notice runs, which then stands down for it.
            Sta.Run(() =>
            {
                plot.UpdatePlot(new ProteomicsData(), PeptideTic);
                plot.UpdatePlot(null!, PeptideTic);
            });
            Sta.WaitForIdle();

            Assert.Empty(told.Last());
        }

        [Fact]
        public void ACompletedFirstPcaDrawWithoutPoints_TellsAnEmptySelection()
        {
            var data = SyntheticProject.Create(2, 8, seed: 395);
            var (plot, told) = NewPlot();

            Sta.Run(() => plot.UpdatePlot(data, new ScatterPlotOptions { UsePcaView = true }));
            Sta.WaitForIdle();

            Assert.Empty(Sta.Run(() => plot.DataPoints.ToArray()));
            Assert.Empty(Assert.Single(told));
        }

        [Fact]
        public void ACompletedFirstPeptideTicDrawWhereNoRunHasAFiniteTotalIntensity_TellsAnEmptySelection()
        {
            var data = SyntheticProject.Create(6, 8, seed: 396);
            foreach (string run in data.RawFileNames)
                data.TotalIonCurrentPerFile[run] = double.NaN;
            var (plot, told) = NewPlot();

            Sta.Run(() => plot.UpdatePlot(data, PeptideTic));
            Sta.WaitForIdle();

            Assert.Empty(Sta.Run(() => plot.DataPoints.ToArray()));
            Assert.Empty(Assert.Single(told));
        }

        [Fact]
        public void ADrawSkippedForWantOfSize_TellsNothing_SoTheSelectionStands()
        {
            var data = SyntheticProject.Create(12, 8, seed: 393);
            var (plot, told) = NewPlot();
            Sta.Run(() => plot.UpdatePlot(data, PeptideTic));
            Sta.WaitForIdle();
            int count = told.Count;
            Assert.Equal(12, told.Last().Count);

            // Laid out too small to draw (as in a tab not shown yet): nothing is drawn, so nothing is told.
            Sta.Run(() =>
            {
                plot.Measure(new Size(50, 50));
                plot.Arrange(new Rect(0, 0, 50, 50));
                plot.UpdateLayout();
                plot.UpdatePlot(data, PeptideTic);
            });
            Sta.WaitForIdle();

            Assert.Equal(count, told.Count);
        }

        /// <summary>An Explorer showing ten runs coloured by biological condition, A for six of them and B for four.</summary>
        private static (PeptideTicControl Explorer, ProteomicsData Data) ByCondition()
        {
            var data = SyntheticProject.Create(10, 10, seed: 394);
            for (int i = 0; i < data.RawFileNames.Count; i++)
                data.BiologicalConditionPerFile[data.RawFileNames[i]] = i < 6 ? "A" : "B";
            var explorer = Sta.Run(() =>
            {
                var c = new PeptideTicControl();
                c.Measure(new Size(1400, 900));
                c.Arrange(new Rect(0, 0, 1400, 900));
                c.UpdateLayout();
                c.UpdateChart(data);
                c.EnableBioConditionClassification(true);
                var colour = (ComboBox)c.FindName("ColorModeComboBox");
                colour.SelectedItem = colour.Items.OfType<ComboBoxItem>().First(i => (string)i.Tag == "BioCondition");
                return c;
            });
            Sta.RunAsync(() => explorer.WhenChartIdleAsync()).GetAwaiter().GetResult();
            Sta.WaitForIdle();
            return (explorer, data);
        }

        [Fact]
        public void EveryLegendClassUnticked_WithRunsShown_NoRunIsHandedOn()
        {
            var (explorer, data) = ByCondition();
            Assert.Equal(10, Sta.Run(() => explorer.GetSelectedRunNames()?.Count));

            Sta.Run(() =>
            {
                foreach (var box in ((Panel)explorer.FindName("BioConditionCheckboxes")).Children.OfType<CheckBox>())
                    box.IsChecked = false;
            });
            Sta.RunAsync(() => explorer.WhenChartIdleAsync()).GetAwaiter().GetResult();
            Sta.WaitForIdle();

            var (handedOn, shown) = Sta.Run(() => (explorer.GetSelectedRunNames(), explorer.DescribeState().RunsShown.Count));
            Assert.Equal(10, shown);
            // An explicitly empty selection: an empty set, not the null that means "nothing drawn yet, take all runs".
            Assert.NotNull(handedOn);
            Assert.Empty(handedOn);
            // What BioTessera builds from it: no protein, no run.
            Assert.Empty(ProteomicsDataConverter.Convert(data, handedOn));
            Assert.Empty(ProteomicsDataConverter.GetRunMetadata(data, new Dictionary<string, string>(), handedOn));
        }

        [Fact]
        public void BeforeTheExplorerHasDrawn_NoSelectionIsNamed()
        {
            Assert.Null(Sta.Run(() => new PeptideTicControl().GetSelectedRunNames()));
        }

        [Fact]
        public async Task CoverageWithNoCellSelected_IsNotComputedFromAllCells_AndSaysWhy()
        {
            const string sequence = "MKTAYIAKQRQISFVKSHFSRQLEERLGLIEVQAPILSRVGDGTQDNLSGAEKAVQVKVKALPDAQFEVVHSLAKWKRQTLGQHDFSAGEGLYTHMKALRPDEDRLSPLHSVYVDQWDWER";
            string folder = TestData.NewScratchFolder("emptycoverage");
            string fasta = Path.Combine(folder, "proteins.fasta");
            await File.WriteAllTextAsync(fasta, $">sp|P11111|PROTA_HUMAN Protein A OS=Homo sapiens GN=PROTA\n{sequence}\n");
            string report = Path.Combine(folder, "report.parquet");
            var rows = new[] { "r1", "r2" }.SelectMany(run => new[]
            {
                new SCPBrowser.Tests.Views.ReportRow(run, "P11111", sequence[..60], 1000),
                new SCPBrowser.Tests.Views.ReportRow(run, "P11111", sequence[60..], 2000),
            }).ToList();
            await SCPBrowser.Tests.Views.SyntheticReport.WriteAsync(report, rows);
            var data = await new ParquetDataService().LoadParquetFileAsync(report, SCPBrowser.Tests.Views.SyntheticReport.Mapping);

            var (result, info) = await Sta.RunAsync(async () =>
            {
                var control = new ProteinCoverageControl { FeatureSource = _ => Task.FromResult<List<ProteinFeature>>(null!) };
                control.Measure(new Size(600, 2000));
                control.Arrange(new Rect(0, 0, 600, 2000));
                control.UpdateLayout();
                // The Explorer selects nothing: every legend class is unticked.
                control.Initialize(fasta, new List<string> { report }, data, null, () => new HashSet<string>());
                var combo = (ComboBox)control.FindName("ProteinComboBox");
                combo.SelectedItem = combo.Items.Cast<ComboBoxItem>().Single(i => (string)i.Tag == "P11111");
                var current = typeof(ProteinCoverageControl).GetField("_currentResult", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
                typeof(ProteinCoverageControl).GetMethod("LoadCoverage", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.Invoke(control, null);
                // A computation would have finished well within this.
                for (int i = 0; i < 40 && current.GetValue(control) == null; i++)
                    await Task.Delay(25);
                return (current.GetValue(control), ((TextBlock)control.FindName("ProteinInfoText")).Text);
            });

            Assert.Null(result);
            Assert.Contains("No cell is selected", info);
            try { Directory.Delete(folder, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    /// <summary>
    /// The same in the window, on GroundTruth2, whose runs all come from one plate: untick it and the Explorer selects
    /// nothing, BioTessera and the export are handed no run; tick it again and the selection is what it was. With the
    /// runs shown and every condition unticked in the legend, the export panel exports no run.
    /// </summary>
    [Collection(TimingLogCollection.Name)] // serial with the other tests that create the main window
    public sealed class EmptySelectionWindowTests : IDisposable
    {
        private const string Plate = "diann_result";
        private readonly string _folder = TestData.NewScratchFolder("emptyselection");

        public void Dispose()
        {
            try { Directory.Delete(_folder, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }

        private static Task DoAsync(MainWindow window, string verb) =>
            ProjectWindow.RunActionAsync(window, new ScriptAction { Do = verb, Plate = Plate });

        /// <summary>The Explorer's selected and shown run counts, from its state dump.</summary>
        private static (int Selected, int Shown) Counts(MainWindow window)
        {
            var state = window.DescribeViews().Single(v => v.View == "Explorer");
            return (state.RunsSelected.Count, state.RunsShown.Count);
        }

        private static IReadOnlyList<string> Exported(MainWindow window) => window.DescribeViews().Single(v => v.View == "Export").RunsShown;

        /// <summary>
        /// Opens GroundTruth2 on the Explorer (Peptide vs TIC, coloured by condition, as the project opens; the tab is
        /// chosen before the open so that the open draws it), then runs <paramref name="then"/>. Returns the Explorer's
        /// counts after the open.
        /// </summary>
        private async Task<(int Selected, int Shown)> OpenAsync(Func<MainWindow, Task> then)
        {
            string project = ProjectWindow.CopyGroundTruth2(_folder);
            (int, int) opened = default;
            await Sta.RunAsync(async () =>
            {
                MainWindow window = ProjectWindow.Create();
                try
                {
                    ProjectWindow.Field<TabControl>(window, "MainTabControl").Items.OfType<TabItem>()
                        .Single(t => (string)t.Header == "Explorer").IsSelected = true;
                    await ProjectWindow.RunActionAsync(window, new ScriptAction { Do = "open", Project = project });
                    opened = Counts(window);
                    await then(window);
                }
                finally
                {
                    window.Close();
                }
            });
            return opened;
        }

        [BenchmarkFact]
        [Trait(TestCategory.Name, TestCategory.Slow)]
        public async Task UntickTheOnlyPlate_NothingIsSelected_AndNoRunIsHandedOn()
        {
            (int Selected, int Shown) unticked = default;
            HashSet<string>? handedOn = null;
            IReadOnlyList<string> exported = null!;

            var opened = await OpenAsync(async window =>
            {
                await DoAsync(window, "untickPlate");
                unticked = Counts(window);
                // What BioTessera and the export are handed as the Explorer's selection.
                handedOn = ProjectWindow.Field<PeptideTicControl>(window, "PeptideTicTab").GetSelectedRunNames();
                await DoAsync(window, "openExportPanel");
                exported = Exported(window);
            });

            Assert.True(opened.Selected > 0, "runs are selected before the untick");
            Assert.Equal((0, 0), unticked);
            Assert.NotNull(handedOn);
            Assert.Empty(handedOn);
            Assert.Empty(exported);
        }

        [BenchmarkFact]
        [Trait(TestCategory.Name, TestCategory.Slow)]
        public async Task TickThePlateAgain_TheSelectionIsBack()
        {
            (int Selected, int Shown) ticked = default;

            var opened = await OpenAsync(async window =>
            {
                await DoAsync(window, "untickPlate");
                await DoAsync(window, "tickPlate");
                ticked = Counts(window);
            });

            Assert.True(opened.Selected > 0, "runs are selected before the untick");
            Assert.Equal(opened, ticked);
        }

        [BenchmarkFact]
        [Trait(TestCategory.Name, TestCategory.Slow)]
        public async Task EveryConditionUnticked_WithRunsShown_TheExportPanelExportsNoRun()
        {
            (int Selected, int Shown) unticked = default;
            IReadOnlyList<string> exported = null!;

            var opened = await OpenAsync(async window =>
            {
                var explorer = ProjectWindow.Field<PeptideTicControl>(window, "PeptideTicTab");
                foreach (var box in ((Panel)explorer.FindName("BioConditionCheckboxes")).Children.OfType<CheckBox>())
                    box.IsChecked = false;
                await ProjectWindow.RunActionAsync(window, new ScriptAction { Do = "wait", Value = 0 });
                unticked = Counts(window);
                await ProjectWindow.RunActionAsync(window, new ScriptAction { Do = "openExportPanel" });
                exported = Exported(window);
            });

            Assert.True(opened.Selected > 0, "runs are selected after the open");
            Assert.Equal(0, unticked.Selected);
            Assert.Equal(opened.Shown, unticked.Shown);
            Assert.Empty(exported);
        }
    }
}
