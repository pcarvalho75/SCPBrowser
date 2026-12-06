using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using SCPBrowser.Controls;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;
using SCPBrowser.Tests.Views;

namespace SCPBrowser.Tests.Plot.Views
{
    /// <summary>
    /// A coverage drawn for the cells selected when Load was pressed says so once the selection is another: the note
    /// above the drawing names how many cells it was computed from and how many are selected now, the saved PNG's caption
    /// and Copy say it too, and all of it goes away when the selection is the drawn one again. Following the project
    /// session, the view learns of the change from the session, when it is shown.
    /// </summary>
    public class CoverageResultAgeTests
    {
        private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
        private const string Sequence = "MKTAYIAKQRQISFVKSHFSRQLEERLGLIEVQAPILSRVGDGTQDNLSGAEKAVQVKVKALPDAQFEVVHSLAKWKRQTLGQHDFSAGEGLYTHMKALRPDEDRLSPLHSVYVDQWDWER";

        private static async Task<(string Fasta, string Report, ProteomicsData Data)> FixtureAsync()
        {
            string folder = TestData.NewScratchFolder("coverageage");
            string fasta = Path.Combine(folder, "proteins.fasta");
            await File.WriteAllTextAsync(fasta, $">sp|P11111|PROTA_HUMAN Protein A OS=Homo sapiens GN=PROTA\n{Sequence}\n");
            string report = Path.Combine(folder, "report.parquet");
            var rows = new List<ReportRow>();
            foreach (string run in new[] { "r1", "r2", "r3" })
            {
                rows.Add(new(run, "P11111", Sequence[..60], 1000));
                rows.Add(new(run, "P11111", Sequence[60..], 2000));
            }
            await SyntheticReport.WriteAsync(report, rows);
            var data = await new ParquetDataService().LoadParquetFileAsync(report, SyntheticReport.Mapping);
            return (fasta, report, data);
        }

        /// <summary>A coverage control laid out 600 wide, with protein A loaded for the cells <paramref name="selected"/> names. Call on the STA thread.</summary>
        private static async Task<ProteinCoverageControl> LoadedAsync(string fasta, string report, ProteomicsData data, HashSet<string> selected)
        {
            var control = new ProteinCoverageControl { FeatureSource = _ => Task.FromResult<List<ProteinFeature>>(null!) };
            control.Measure(new Size(600, 2000));
            control.Arrange(new Rect(0, 0, 600, 2000));
            control.UpdateLayout();
            control.Initialize(fasta, new List<string> { report }, data, null, () => new HashSet<string>(selected));
            var combo = (ComboBox)control.FindName("ProteinComboBox");
            combo.SelectedItem = combo.Items.Cast<ComboBoxItem>().Single(i => (string)i.Tag == "P11111");
            var result = typeof(ProteinCoverageControl).GetField("_currentResult", Private)!;
            typeof(ProteinCoverageControl).GetMethod("LoadCoverage", Private)!.Invoke(control, null);
            for (int i = 0; i < 200 && result.GetValue(control) == null; i++)
                await Task.Delay(25);
            Assert.NotNull(result.GetValue(control));
            return control;
        }

        private static (Visibility Shown, string Text) Note(ProteinCoverageControl control)
        {
            var note = (TextBlock)control.FindName("StaleText");
            return (note.Visibility, note.Text);
        }

        [Fact]
        public async Task CoverageOfTheEarlierSelection_SaysItIsOutOfDate_UntilThatSelectionIsBack()
        {
            var (fasta, report, data) = await FixtureAsync();
            var selected = new HashSet<string> { "r1", "r2", "r3" };

            var (drawn, afterChange, captionChanged, copyChanged, afterBack, captionBack) = await Sta.RunAsync(async () =>
            {
                var control = await LoadedAsync(fasta, report, data, selected);
                var whenDrawn = Note(control);

                // One cell leaves the selection: the drawing is of three cells, two are selected now.
                selected.Remove("r3");
                control.RefreshForSelection();
                var changed = Note(control);
                string caption = control.ExportCaption(), copy = control.CopyText();

                selected.Add("r3");
                control.RefreshForSelection();
                return (whenDrawn, changed, caption, copy, Note(control), control.ExportCaption());
            });

            Assert.Equal(Visibility.Collapsed, drawn.Shown);
            Assert.Equal(Visibility.Visible, afterChange.Shown);
            Assert.Contains("out of date", afterChange.Text);
            Assert.Contains("3 cells", afterChange.Text);
            Assert.Contains("2 cells", afterChange.Text);
            // The saved PNG and Copy say which cells the coverage is of.
            Assert.Contains("out of date: computed from 3 cells, and the selection now gives 2 cells", captionChanged);
            Assert.Contains("out of date: computed from 3 cells", copyChanged);
            Assert.Equal(Visibility.Collapsed, afterBack.Shown);
            Assert.DoesNotContain("out of date", captionBack);
        }

        [Fact]
        public async Task FollowingTheSession_ASelectionChange_ReachesTheShownView()
        {
            var (fasta, report, data) = await FixtureAsync();
            var selected = new HashSet<string> { "r1", "r2", "r3" };
            var session = new ProjectSession(Path.Combine(TestData.NewScratchFolder("coverageagesession"), "project.db"));

            var (before, after) = await Sta.RunAsync(async () =>
            {
                var control = await LoadedAsync(fasta, report, data, selected);
                // In a window laid out but not drawn, as in a scripted run: the view counts as shown.
                var window = new Window { Content = control, Width = 700, Height = 900, ShowActivated = false };
                try
                {
                    control.FollowSession(session);
                    await Task.Yield();
                    var noted = Note(control);

                    selected.Remove("r3");
                    session.NotifyChanged(SessionChange.Selection);
                    // The view syncs on its dispatcher, behind the work in hand.
                    await Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.ContextIdle);
                    return (noted, Note(control));
                }
                finally
                {
                    window.Close();
                }
            });

            Assert.Equal(Visibility.Collapsed, before.Shown);
            Assert.Equal(Visibility.Visible, after.Shown);
            Assert.Contains("2 cells", after.Text);
        }
    }
}
