using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;

namespace SCPBrowser.Tests.Plot
{
    /// <summary>
    /// The legend is saved as the unticked values, each escaped: a value holding a comma survives a reopen, a value that
    /// arrives after the save opens ticked, and a project that holds only the older ticked lists is read with their
    /// meaning and saved again in the new form.
    /// </summary>
    public sealed class LegendPersistenceTests : IDisposable
    {
        private const string CommaType = "CD4-positive, alpha-beta T cell";
        private readonly string _folder = TestData.NewScratchFolder("legend-persist");

        public void Dispose()
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { Directory.Delete(_folder, recursive: true); } catch (IOException) { }
        }

        private ProjectDatabaseService NewProjectDb() => new(Path.Combine(_folder, $"project-{Guid.NewGuid():N}.db"));

        private static ProteomicsData Data(params (string Condition, int Count)[] groups)
        {
            var conditions = groups.SelectMany(g => Enumerable.Repeat(g.Condition, g.Count)).ToArray();
            var data = SyntheticProject.Create(conditions.Length, 30, seed: 101);
            for (int i = 0; i < conditions.Length; i++)
                data.BiologicalConditionPerFile[data.RawFileNames[i]] = conditions[i];
            return data;
        }

        private static Dictionary<string, CellTypePredictionResult> Predictions(ProteomicsData data)
        {
            var result = new Dictionary<string, CellTypePredictionResult>();
            for (int i = 0; i < data.RawFileNames.Count; i++)
            {
                string type = i % 2 == 0 ? CommaType : "B cell";
                result[data.RawFileNames[i]] = new CellTypePredictionResult
                {
                    TopCellType = type,
                    Confidence = 0.9,
                    Scores = new Dictionary<string, CellTypeScore> { [type] = new CellTypeScore() },
                };
            }
            return result;
        }

        private static readonly Dictionary<string, Color> TypeColours = new()
        {
            [CommaType] = Colors.SteelBlue,
            ["B cell"] = Colors.IndianRed,
        };

        private static async Task<PeptideTicControl> OpenAsync(ProjectDatabaseService db, ProteomicsData data)
        {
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
            await Sta.RunAsync(() => control.WhenChartIdleAsync());
            return control;
        }

        private static void Untick(PeptideTicControl control, string colourMode, string value)
        {
            var colour = (ComboBox)control.FindName("ColorModeComboBox");
            colour.SelectedItem = colour.Items.OfType<ComboBoxItem>().First(i => (string)i.Tag == colourMode);
            ((Panel)control.FindName("BioConditionCheckboxes")).Children.OfType<CheckBox>()
                .First(c => (string)c.Tag == value).IsChecked = false;
        }

        private static async Task SettleAsync(PeptideTicControl control)
        {
            await Task.Delay(400); // the saves are fire and forget
            Sta.WaitForIdle();
            await Sta.RunAsync(() => control.WhenChartIdleAsync());
        }

        [Fact]
        public async Task CommaInACellType_StaysTickedAfterReopen_AndALaterConditionOpensTicked()
        {
            var db = NewProjectDb();
            var first = await OpenAsync(db, Data(("A", 10), ("B", 10)));
            Sta.Run(() => Untick(first, "CellType", "B cell"));
            await SettleAsync(first);
            Sta.Run(() => Untick(first, "BioCondition", "B"));
            await SettleAsync(first);

            // Reopen after a third condition was imported.
            var reopened = await OpenAsync(db, Data(("A", 10), ("B", 10), ("C", 6)));
            await Sta.RunAsync(() => reopened.RestoreLegendStateAsync(db));
            await SettleAsync(reopened);

            var (types, conditions) = Sta.Run(() => (reopened.CheckedCellTypes.ToList(), reopened.CheckedBioConditions.ToList()));
            Assert.Contains(CommaType, types);
            Assert.DoesNotContain("B cell", types);
            Assert.Contains("A", conditions);
            Assert.DoesNotContain("B", conditions);
            Assert.Contains("C", conditions);
        }

        [Fact]
        public async Task OlderProjectWithTickedLists_IsReadWithTheirMeaning_AndSavedInTheNewForm()
        {
            var db = NewProjectDb();
            await db.SetSettingAsync("CheckedBioConditions", "A");
            await db.SetSettingAsync("CheckedCellTypes", "");

            var control = await OpenAsync(db, Data(("A", 10), ("B", 10)));
            await Sta.RunAsync(() => control.RestoreLegendStateAsync(db));
            await SettleAsync(control);

            var (types, conditions) = Sta.Run(() => (control.CheckedCellTypes.OrderBy(x => x).ToList(), control.CheckedBioConditions.ToList()));
            Assert.Equal(new[] { "B cell", CommaType }.OrderBy(x => x), types);
            Assert.Equal(new[] { "A" }, conditions);
            Assert.Equal("B", await db.GetSettingAsync(PeptideTicControl.UntickedBioConditionsKey));
            Assert.Equal("", await db.GetSettingAsync(PeptideTicControl.UntickedCellTypesKey));
        }

        [Fact]
        public void LegendValues_RoundTripThroughTheSettingText()
        {
            var values = new[] { CommaType, "50% blank, spiked", "plain", "a=b&c", " leading space" };
            string text = PeptideTicControl.SerializeLegendValues(values);
            Assert.DoesNotContain(", ", text);
            Assert.Equal(values.OrderBy(v => v, StringComparer.Ordinal), PeptideTicControl.ParseLegendValues(text).OrderBy(v => v, StringComparer.Ordinal));
            Assert.Empty(PeptideTicControl.ParseLegendValues(""));
            Assert.Empty(PeptideTicControl.ParseLegendValues(null!));
        }
    }
}
