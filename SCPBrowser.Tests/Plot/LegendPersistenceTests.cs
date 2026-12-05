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
            Sta.WaitForIdle();
            await Sta.RunAsync(() => control.WhenChartIdleAsync());
        }

        /// <summary>
        /// Waits until <paramref name="key"/> holds exactly <paramref name="unticked"/>: the legend saves are not
        /// awaited by the control, so a test waits for what they write.
        /// </summary>
        private static Task SavedAsync(ProjectDatabaseService db, string key, params string[] unticked) =>
            Eventually.UntilAsync(async () =>
                PeptideTicControl.ParseLegendValues(await db.GetSettingAsync(key)).ToHashSet().SetEquals(unticked),
                $"{key} to hold {string.Join(" + ", unticked)}");

        [Fact]
        public async Task CommaInACellType_StaysTickedAfterReopen_AndALaterConditionOpensTicked()
        {
            var db = NewProjectDb();
            var first = await OpenAsync(db, Data(("A", 10), ("B", 10)));
            Sta.Run(() => Untick(first, "CellType", "B cell"));
            await SettleAsync(first);
            await SavedAsync(db, PeptideTicControl.UntickedCellTypesKey, "B cell");
            Sta.Run(() => Untick(first, "BioCondition", "B"));
            await SettleAsync(first);
            await SavedAsync(db, PeptideTicControl.UntickedBioConditionsKey, "B");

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
            await SavedAsync(db, PeptideTicControl.UntickedBioConditionsKey, "B");

            var (types, conditions) = Sta.Run(() => (control.CheckedCellTypes.OrderBy(x => x).ToList(), control.CheckedBioConditions.ToList()));
            Assert.Equal(new[] { "B cell", CommaType }.OrderBy(x => x), types);
            Assert.Equal(new[] { "A" }, conditions);
            Assert.Equal("B", await db.GetSettingAsync(PeptideTicControl.UntickedBioConditionsKey));
            // Only what was converted is written: the empty cell-type list (all ticked) stays as it was.
            Assert.Null(await db.GetSettingAsync(PeptideTicControl.UntickedCellTypesKey));
            Assert.Equal("", await db.GetSettingAsync("CheckedCellTypes"));
        }

        [Fact]
        public async Task Migration_LeavesHideGreyDotsAsSaved()
        {
            var db = NewProjectDb();
            await db.SetSettingAsync("CheckedBioConditions", "A");
            await db.SetSettingAsync("HideGreyDots", "True");

            var control = await OpenAsync(db, Data(("A", 10), ("B", 10)));
            await Sta.RunAsync(() => control.RestoreLegendStateAsync(db));
            await SettleAsync(control);
            await SavedAsync(db, PeptideTicControl.UntickedBioConditionsKey, "B");

            Assert.Equal("B", await db.GetSettingAsync(PeptideTicControl.UntickedBioConditionsKey));
            Assert.Equal("True", await db.GetSettingAsync("HideGreyDots"));
        }

        [Fact]
        public async Task ACategoryWaitingForItsValues_KeepsItsOldListUntilItCanBeConverted()
        {
            var db = NewProjectDb();
            await db.SetSettingAsync("CheckedBioConditions", "A");
            await db.SetSettingAsync("CheckedCellTypes", "B cell");

            // First open: no classification yet, so the cell types have no values; the conditions convert.
            var first = Sta.Run(() =>
            {
                var c = new PeptideTicControl();
                c.Measure(new Size(1400, 900));
                c.Arrange(new Rect(0, 0, 1400, 900));
                c.UpdateLayout();
                c.EnableBioConditionClassification(true);
                c.SetDatabaseService(db);
                c.UpdateChart(Data(("A", 10), ("B", 10)));
                return c;
            });
            await Sta.RunAsync(() => first.WhenChartIdleAsync());
            await Sta.RunAsync(() => first.RestoreLegendStateAsync(db));
            await SettleAsync(first);
            await SavedAsync(db, PeptideTicControl.UntickedBioConditionsKey, "B");
            // A later save, from any legend action, must not write over the waiting list either.
            Sta.Run(() => Untick(first, "BioCondition", "A"));
            await SettleAsync(first);
            await SavedAsync(db, PeptideTicControl.UntickedBioConditionsKey, "A", "B");

            Assert.Null(await db.GetSettingAsync(PeptideTicControl.UntickedCellTypesKey));
            Assert.Equal("B cell", await db.GetSettingAsync("CheckedCellTypes"));

            // Second open, classified: exactly "B cell" is ticked, as the old list said.
            var second = await OpenAsync(db, Data(("A", 10), ("B", 10)));
            await Sta.RunAsync(() => second.RestoreLegendStateAsync(db));
            await SettleAsync(second);
            var types = Sta.Run(() => second.CheckedCellTypes.ToList());
            Assert.Equal(new[] { "B cell" }, types);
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

        [Fact]
        public async Task AnotherProject_DoesNotInheritAListWaitingForItsValues()
        {
            var olderProject = NewProjectDb();
            await olderProject.SetSettingAsync("CheckedCellTypes", "B cell");
            var newProject = NewProjectDb();

            // The older project's cell-type list waits: no classification there yet.
            var control = Sta.Run(() =>
            {
                var c = new PeptideTicControl();
                c.Measure(new Size(1400, 900));
                c.Arrange(new Rect(0, 0, 1400, 900));
                c.UpdateLayout();
                c.SetDatabaseService(olderProject);
                c.UpdateChart(Data(("A", 10), ("B", 10)));
                return c;
            });
            await Sta.RunAsync(() => control.RestoreLegendStateAsync(olderProject));
            await SettleAsync(control);

            // Another project opens; it has no legend settings and it is classified.
            Sta.Run(() => control.ResetForNewProject());
            await Sta.RunAsync(() => control.RestoreLegendStateAsync(newProject));
            Sta.Run(() =>
            {
                var data = Data(("A", 10), ("B", 10));
                control.SetDatabaseService(newProject);
                control.UpdateChart(data);
                control.SetCellTypePredictions(Predictions(data), new Dictionary<string, Color>(TypeColours));
            });
            await SettleAsync(control);

            var types = Sta.Run(() => control.CheckedCellTypes.OrderBy(t => t).ToList());
            Assert.Equal(new[] { "B cell", CommaType }.OrderBy(t => t), types);
        }
    }
}
