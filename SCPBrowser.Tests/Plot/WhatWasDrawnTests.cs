using System.Globalization;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using BioTessera.Core.Generation;
using SCPBrowser.Controls;
using SCPBrowser.Models;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;

namespace SCPBrowser.Tests.Plot
{
    /// <summary>
    /// The Explorer says what it drew, not what its settings ask for: the proteins of the embedding are those of the
    /// settings in force, the header names a correction or a guidance only when it was made, a colour legend is on the scale
    /// of the points, and a saved figure carries the legend of its own colours with numbers written as its axes are.
    /// </summary>
    [Collection(UmapCollection.Name)]
    public class WhatWasDrawnTests
    {
        private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

        private static ProteomicsData Data(int cells, int proteins = 40, Func<int, double>? ratio = null)
        {
            var data = SyntheticProject.Create(cells, proteins, seed: 501);
            for (int i = 0; i < cells; i++)
            {
                data.BiologicalConditionPerFile[data.RawFileNames[i]] = i < cells / 2 ? "A" : "B";
                data.TargetProteinRatioPerFile[data.RawFileNames[i]] = ratio?.Invoke(i) ?? 0.01;
            }
            return data;
        }

        private static async Task<PeptideTicControl> ExplorerAsync(ProteomicsData data, Action<PeptideTicControl>? before = null)
        {
            var control = Sta.Run(() =>
            {
                var c = new PeptideTicControl();
                c.Measure(new Size(1400, 900));
                c.Arrange(new Rect(0, 0, 1400, 900));
                c.UpdateLayout();
                c.EnableBioConditionClassification(true);
                before?.Invoke(c);
                c.UpdateChart(data);
                return c;
            });
            await IdleAsync(control);
            return control;
        }

        private static async Task IdleAsync(PeptideTicControl control)
        {
            await Sta.RunAsync(() => control.WhenChartIdleAsync());
            Sta.WaitForIdle();
        }

        private static async Task PickAsync(PeptideTicControl control, string combo, string tag)
        {
            Sta.Run(() =>
            {
                var box = (ComboBox)control.FindName(combo);
                box.SelectedItem = box.Items.OfType<ComboBoxItem>().First(i => (string)i.Tag == tag);
            });
            await IdleAsync(control);
        }

        private static void Click(PeptideTicControl control, string handler) =>
            typeof(PeptideTicControl).GetMethod(handler, Private)!.Invoke(control, [control, new RoutedEventArgs()]);

        private static string Header(PeptideTicControl control) => Sta.Run(() => ((TextBlock)control.FindName("PlotGroupBoxHeader")).Text);

        private static string Warning(PeptideTicControl control) => Sta.Run(() =>
        {
            var text = (TextBlock)control.FindName("BatchCorrectionWarningText");
            return text.Visibility == Visibility.Visible ? text.Text : "";
        });

        private static DimensionReductionSettings InForce(PeptideTicControl control) =>
            (DimensionReductionSettings)typeof(PeptideTicControl).GetField("_dimRedSettings", Private)!.GetValue(control)!;

        // ---- the settings card acts only on Apply ----

        [Fact]
        public async Task TheProteinCountAndResetWaitForApply()
        {
            var data = Data(30, proteins: 200);
            var control = await ExplorerAsync(data, c => c.SetHvpResults(data.ProteinQuantMatrix.Keys.Select((protein, i) => new HvpResult
            {
                ProteinId = protein, IsScored = true, VarianceStandardized = 200 - i, IsHighlyVariable = true, Rank = i + 1,
            }).ToList()));
            Sta.Run(() =>
            {
                ((CheckBox)control.FindName("UseHvpCheckBox")).IsChecked = true;
                ((TextBox)control.FindName("HvpCountTextBox")).Text = "60";
                Click(control, "DimRedApplyButton_Click");
            });
            await PickAsync(control, "ViewModeComboBox", "PCA");
            Assert.Contains("60 proteins in embedding", Header(control));

            // The + button, a typed number left in its box, then the card closed without Apply and something else redrawn.
            Sta.Run(() => Click(control, "HvpCountUp_Click"));
            Assert.Equal("110", Sta.Run(() => ((TextBox)control.FindName("HvpCountTextBox")).Text));
            await PickAsync(control, "ColorModeComboBox", "TargetRatio");
            Assert.Contains("60 proteins in embedding", Header(control));
            Sta.Run(() =>
            {
                ((TextBox)control.FindName("HvpCountTextBox")).Text = "9999";
                Click(control, "HvpCountTextBox_LostFocus");
            });
            Assert.Equal("5000", Sta.Run(() => ((TextBox)control.FindName("HvpCountTextBox")).Text));

            Sta.Run(() => ((CheckBox)control.FindName("BatchCorrectionCheckBox")).IsChecked = true);
            await IdleAsync(control);
            Sta.Run(() => Click(control, "DimRedResetButton_Click"));
            await PickAsync(control, "ColorModeComboBox", "BioCondition");

            var (settings, batchBox) = Sta.Run(() => (InForce(control), ((CheckBox)control.FindName("BatchCorrectionCheckBox")).IsChecked));
            Assert.Contains("60 proteins in embedding", Header(control));
            Assert.Equal((60, true, true, true), (settings.HvpCount, settings.UseHvpFilter, settings.ApplyBatchCorrection, batchBox));

            // Apply takes what the card shows.
            Sta.Run(() =>
            {
                ((CheckBox)control.FindName("UseHvpCheckBox")).IsChecked = true;
                ((CheckBox)control.FindName("ShowPcaViewCheckBox")).IsChecked = true;   // Reset had unticked it, and Apply takes that too
                ((TextBox)control.FindName("HvpCountTextBox")).Text = "80";
                Click(control, "DimRedApplyButton_Click");
            });
            await IdleAsync(control);
            Assert.Contains("80 proteins in embedding", Header(control));
        }

        // ---- corrections named only when made ----

        [Theory]
        [InlineData(1, false)]
        [InlineData(1, true)]
        [InlineData(2, false)]
        [InlineData(2, true)]
        public async Task TheHeaderNamesABatchCorrectionOnlyWhenPlatesWereCorrected(int plates, bool onMeasured)
        {
            var data = Data(20);
            var control = await ExplorerAsync(data, c => c.SetPlateMapping(data.RawFileNames.Select((run, i) => (run, i)).ToDictionary(x => x.run, x => 1 + x.i % plates),
                new Dictionary<int, string> { [1] = "Plate 1", [2] = "Plate 2" }));
            Sta.Run(() =>
            {
                ((CheckBox)control.FindName("ObservedCombatCheckBox")).IsChecked = onMeasured;
                Click(control, "DimRedApplyButton_Click");
                ((CheckBox)control.FindName("BatchCorrectionCheckBox")).IsChecked = true;
            });
            await PickAsync(control, "ViewModeComboBox", "PCA");

            if (plates == 1)
            {
                Assert.DoesNotContain("batch correction", Header(control));
                Assert.Contains("on one plate, so there was nothing to correct", Warning(control));
            }
            else
            {
                Assert.Contains(onMeasured ? "batch correction on measured values" : "batch correction after filling", Header(control));
                Assert.DoesNotContain("nothing to correct", Warning(control));
            }
        }

        [Theory]
        [InlineData(0)]
        [InlineData(1)]
        [InlineData(2)]
        public async Task TheHeaderSaysGuidedOnlyWhenTheLayoutWas(int cellTypes)
        {
            var data = Data(30);
            var control = await ExplorerAsync(data);
            Sta.Run(() =>
            {
                if (cellTypes > 0)
                    control.SetCellTypePredictions(data.RawFileNames.Select((run, i) => (run, i)).ToDictionary(x => x.run, x => new CellTypePredictionResult
                    {
                        TopCellType = "T" + x.i % cellTypes, Confidence = 1.0, Scores = new Dictionary<string, CellTypeScore>(),
                    }), new Dictionary<string, Color> { ["T0"] = Colors.Teal, ["T1"] = Colors.Orange });
                ((CheckBox)control.FindName("GuidedEmbeddingCheckBox")).IsChecked = true;
                Click(control, "DimRedApplyButton_Click");
            });
            await PickAsync(control, "ViewModeComboBox", "UMAP");

            Assert.Equal(cellTypes == 2, Header(control).Contains("[guided]"));
            Assert.Equal(cellTypes < 2, Warning(control).Contains("the layout was not guided"));
            Assert.True(Sta.Run(() => ((CheckBox)control.FindName("GuidedEmbeddingCheckBox")).IsEnabled), "guidance cannot be turned off");
        }

        // ---- legends on the scale of the points ----

        private static List<string> GradientLabels(PeptideTicControl control) => Sta.Run(() =>
            ((Canvas)control.FindName("GradientCanvas")).Children.OfType<TextBlock>().Select(t => t.Text).ToList());

        private static List<string> TextsIn(DependencyObject root) => LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>()
            .SelectMany(child => (child is TextBlock t ? new[] { t.Text } : []).Concat(TextsIn(child))).ToList();

        [Theory]
        [InlineData("PeptideTic", false, "40.0%")]
        [InlineData("UMAP", false, "1.0%")]     // the run over the cutoff is not in the embedding
        [InlineData("PeptideTic", true, "5.0%")] // all below 1%: the scale goes to 5%
        [InlineData("UMAP", true, "5.0%")]
        public async Task TheContaminantLegendIsOnTheScaleOfThePoints(string view, bool clean, string top)
        {
            var saved = Sta.Run(() => CultureInfo.CurrentCulture);
            Sta.Run(() => CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("en-US"));
            try
            {
                var data = Data(20, ratio: i => clean ? 0.008 * i / 19 : i == 0 ? 0.4 : 0.01 * i / 19);
                var control = await ExplorerAsync(data, c =>
                {
                    if (!clean)
                    {
                        c.SetContaminantRatioExcludedRuns(["run00"]);
                        c.RestoreContaminantCutoff(0.3);
                    }
                });
                await PickAsync(control, "ViewModeComboBox", view);
                await PickAsync(control, "ColorModeComboBox", "TargetRatio");

                Assert.Equal(top, GradientLabels(control)[0]);
                double maximum = double.Parse(top.TrimEnd('%'), CultureInfo.InvariantCulture) / 100;
                var (dot, exported) = Sta.Run(() =>
                {
                    var plot = (ScatterPlotControl)control.FindName("ScatterPlot");
                    var figure = plot.BuildExportFigure()!;
                    Renders.Save(figure, $"export_contaminant_{view}_{(clean ? "clean" : "cutoff")}", figure.ActualWidth, figure.ActualHeight);
                    return (plot.DataPoints.Single(p => p.RunName == "run19"), TextsIn(figure));
                });
                Assert.Equal(ColorMapper.GetViridisColor(dot.ContaminantRatio / maximum), dot.BaseColor);
                Assert.Contains("Contaminant ratio", exported);
                Assert.Contains((maximum * 100).ToString("F2", CultureInfo.InvariantCulture) + "%", exported);
                Assert.Contains("0.00%", exported);
            }
            finally { Sta.Run(() => CultureInfo.CurrentCulture = saved); }
        }

        [Fact]
        public async Task AFigurePaintedByAModuleCarriesTheModulesLegend()
        {
            var data = Data(20);
            var control = await ExplorerAsync(data);
            await PickAsync(control, "ViewModeComboBox", "UMAP");
            var (texts, colours, dots) = Sta.Run(() =>
            {
                control.ShowBioTesseraModuleScores("mitochondrion", data.RawFileNames.Skip(1).Select((run, i) => new ModuleScore("A", run, (i + 1) / 40.0)).ToList());
                var plot = (ScatterPlotControl)control.FindName("ScatterPlot");
                var info = ((Func<PlotExportInfo>)plot.ExportInfoProvider)();
                var figure = plot.BuildExportFigure()!;
                Renders.Save(figure, "export_module", figure.ActualWidth, figure.ActualHeight);
                return (TextsIn(figure), info.Legend.Select(l => l.Colour).ToHashSet(), plot.DataPoints.Select(p => p.FillColor).Distinct().ToList());
            });

            Assert.Contains("Module share of measured signal for mitochondrion", texts);
            Assert.Contains("47.50%", texts);   // the largest share, 19/40
            Assert.Contains("0.00%", texts);
            Assert.Contains("No score", texts);
            Assert.DoesNotContain("Biological Conditions", texts);
            Assert.DoesNotContain("A", texts);
            Assert.All(dots, colour => Assert.Contains(colour, colours));

            // Without the module, and in another view, the legend is that of the colour mode.
            await PickAsync(control, "ViewModeComboBox", "PCA");
            Assert.Contains("Biological Conditions", Sta.Run(() => TextsIn(((ScatterPlotControl)control.FindName("ScatterPlot")).BuildExportFigure()!)));
        }

        [Fact]
        public async Task TheHeaderOfASavedFigureIsWrittenAsItsAxesAre()
        {
            var saved = Sta.Run(() => CultureInfo.CurrentCulture);
            Sta.Run(() => CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("pt-BR"));
            try
            {
                var data = Data(30);
                for (int i = 0; i < 30; i++) data.ProteinCountPerFile[data.RawFileNames[i]] = 20 + i;
                var control = await ExplorerAsync(data);
                await PickAsync(control, "ViewModeComboBox", "UMAP");
                string screen = Header(control);
                string exported = Sta.Run(() => TextsIn(((ScatterPlotControl)control.FindName("ScatterPlot")).BuildExportFigure()!).First(t => t.StartsWith("UMAP", StringComparison.Ordinal)));

                Assert.Matches(@"depth.* \d,\d\d", screen);
                Assert.Matches(@"depth.* \d\.\d\d", exported);
                Assert.DoesNotMatch(@"\d,\d\d($|\D)", exported);
                Assert.Equal(screen, Header(control));   // the screen keeps its own
            }
            finally { Sta.Run(() => CultureInfo.CurrentCulture = saved); }
        }

        // ---- the contaminant cutoff ----

        [Fact]
        public void TheCutoffStepsByWholePercent_StartsAsOff_AndAStoredOneIsShownAsItIs()
        {
            var (start, snaps, tick, stored) = Sta.Run(() =>
            {
                var saved = CultureInfo.CurrentCulture;
                CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
                try
                {
                    var control = new PeptideTicControl();
                    var slider = (Slider)control.FindName("ContaminantCutoffSlider");
                    var label = (TextBlock)control.FindName("ContaminantCutoffValueLabel");
                    string first = label.Text;
                    control.RestoreContaminantCutoff(0.296);
                    return (first, slider.IsSnapToTickEnabled, slider.TickFrequency, label.Text);
                }
                finally { CultureInfo.CurrentCulture = saved; }
            });

            Assert.Equal(("Off", true, 1.0, "29.6%"), (start, snaps, tick, stored));
        }

        // ---- axes below 1 ----

        [Fact]
        public void ALogAxisOfValuesBelowOneRises()
        {
            var data = Data(4);
            for (int i = 0; i < 4; i++)
                data.TotalIonCurrentPerFile[data.RawFileNames[i]] = 0.1 * (i + 1);
            var (min, max) = Sta.Run(() =>
            {
                var plot = new ScatterPlotControl();
                plot.Measure(new Size(800, 600));
                plot.Arrange(new Rect(0, 0, 800, 600));
                plot.UpdateLayout();
                plot.UpdatePlot(data, new ScatterPlotOptions { UseLogLog = true });
                var renderer = (PlotRenderer)typeof(ScatterPlotControl).GetField("_plotRenderer", Private)!.GetValue(plot)!;
                return (renderer.MinY, renderer.MaxY);
            });
            Assert.True(min < max, $"the axis runs from {min} to {max}");
        }
    }
}
