using System.Globalization;
using System.Windows.Controls;
using Microsoft.Data.Sqlite;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;
using Xunit.Abstractions;

namespace SCPBrowser.Tests.State;

/// <summary>
/// A project saved by the last release opens as it was saved: before anything is classified again, the labels and
/// their counts, the confidences, the excluded runs and the saved Explorer view are what the stored file holds.
/// </summary>
[Collection(TimingLogCollection.Name)] // serial with the other tests that create the main window
public sealed class OldProjectTests(ITestOutputHelper output) : IDisposable
{
    private readonly string _folder = TestData.NewScratchFolder("oldproject");

    public void Dispose()
    {
        try { Directory.Delete(_folder, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    /// <summary>What the stored file holds, read from it directly.</summary>
    internal sealed record Stored(
        IReadOnlyDictionary<string, (string Label, double Confidence)> Labels,
        IReadOnlyList<string> Excluded,
        IReadOnlyDictionary<string, string?> Settings,
        string LabelRows,
        long ReferenceProfiles);

    internal static readonly string[] ViewKeys =
        ["ViewMode", "ColorMode", "CheckedCellTypes", "CheckedBioConditions", "HideGreyDots", "ClassificationConfidenceThreshold"];

    internal static Stored ReadStored(string db)
    {
        using var connection = new SqliteConnection($"Data Source={db};Mode=ReadOnly;Pooling=False");
        connection.Open();
        var labels = new Dictionary<string, (string, double)>(StringComparer.Ordinal);
        var rows = new System.Text.StringBuilder();
        using (var command = connection.CreateCommand())
        {
            command.CommandText = @"SELECT rf.raw_file_name, c.predicted_cell_type, c.confidence, c.composite_score, c.scorer_method, c.classified_at
                                    FROM raw_file_cell_type_classifications c JOIN raw_files rf ON rf.raw_file_id = c.raw_file_id
                                    ORDER BY rf.raw_file_name";
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                labels[reader.GetString(0)] = (reader.GetString(1), reader.GetDouble(2));
                rows.Append(string.Join('|', Enumerable.Range(0, 6).Select(i => reader.IsDBNull(i) ? "" : Convert.ToString(reader.GetValue(i), CultureInfo.InvariantCulture)))).Append('\n');
            }
        }
        var excluded = new List<string>();
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT rf.raw_file_name FROM excluded_runs er JOIN raw_files rf ON rf.raw_file_id = er.raw_file_id ORDER BY 1";
            using var reader = command.ExecuteReader();
            while (reader.Read())
                excluded.Add(reader.GetString(0));
        }
        var settings = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (string key in ViewKeys)
        {
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT setting_value FROM project_settings WHERE setting_key = @k";
            command.Parameters.AddWithValue("@k", key);
            settings[key] = command.ExecuteScalar() as string;
        }
        long profiles;
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT COUNT(*) FROM cell_type_profiles";
            profiles = (long)command.ExecuteScalar()!;
        }
        return new Stored(labels, excluded, settings, rows.ToString(), profiles);
    }

    private static List<string> Split(string? list) =>
        (list ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).OrderBy(x => x, StringComparer.Ordinal).ToList();

    /// <summary>
    /// Copies of the projects SCPBrowser 1.0.0.22 wrote (release-1.0.0.22-projects in the data folder, made through that
    /// release's own services: "profile" holds a reference built from the runs of five of GroundTruth2's classes,
    /// stored without a scale, and the labels its classifier stored (Quantitative); "markers" holds marker classes and
    /// the marker classifier's labels; each has a hand exclusion, the Explorer view and the legend ticks saved), opened
    /// through the hidden window the scripted runs use. On the stored reference the Profile classifier of today then
    /// gives raw margins and no Unassigned.
    /// </summary>
    [BenchmarkFact]
    [Trait(TestCategory.Name, TestCategory.Slow)]
    public async Task AProjectOfTheLastReleaseOpensAsItWasSaved()
    {
        foreach (string name in new[] { "profile", "markers" })
        {
            string folder = Path.Combine(_folder, name);
            Directory.CreateDirectory(Path.Combine(folder, "imports"));
            string db = Path.Combine(folder, "project.db");
            File.Copy(TestData.RequireFile("release-1.0.0.22-projects", name, "project.db"), db);
            File.Copy(TestData.RequireFile("release-1.0.0.22-projects", name, "imports", "diann_result.xlsx"), Path.Combine(folder, "imports", "diann_result.xlsx"));
            var stored = ReadStored(db);

            Dictionary<string, CellTypePredictionResult>? labels = null;
            ProteomicsData? loaded = null;
            IReadOnlyList<string> excluded = [];
            string viewMode = "", colourMode = "";
            List<string> tickedTypes = [], tickedConditions = [];
            bool hideGrey = false;
            double threshold = double.NaN;
            await Sta.RunAsync(async () =>
            {
                MainWindow window = ProjectWindow.Create();
                try
                {
                    await ProjectWindow.RunActionAsync(window, new ScriptAction { Do = "open", Project = db });
                    await ProjectWindow.RunActionAsync(window, new ScriptAction { Do = "showTab", Tab = "Explorer" });
                    var session = ProjectWindow.Field<ProjectSession>(window, "_session");
                    labels = session.Predictions;
                    loaded = session.Filters.OriginalData;
                    excluded = session.Filters.StoredExclusions.Keys.OrderBy(r => r, StringComparer.Ordinal).ToList();
                    var explorer = ProjectWindow.Field<PeptideTicControl>(window, "PeptideTicTab");
                    var facts = window.DescribeViews().Single(v => v.View == "Explorer").Facts;
                    viewMode = facts["viewMode"];
                    colourMode = facts["colourMode"];
                    tickedTypes = explorer.CheckedCellTypes.OrderBy(x => x, StringComparer.Ordinal).ToList();
                    tickedConditions = explorer.CheckedBioConditions.OrderBy(x => x, StringComparer.Ordinal).ToList();
                    hideGrey = ProjectWindow.Field<CheckBox>(explorer, "HideGreyDotsCheckBox").IsChecked == true;
                    threshold = ProjectWindow.Field<Slider>(explorer, "ConfidenceThresholdSlider").Value;
                }
                finally
                {
                    window.Close();
                }
            });
            SqlitePools.Release(db);
            var after = ReadStored(db);

            output.WriteLine($"{name}: {stored.Labels.Count} stored labels, {labels?.Count ?? 0} held; excluded {string.Join(",", excluded)}; " +
                             $"view {viewMode}/{colourMode}; ticked {string.Join(",", tickedTypes)}; hide {hideGrey}; threshold {threshold}");
            Assert.Equal(stored.LabelRows, after.LabelRows);   // nothing was classified again or rewritten by the open
            Assert.NotNull(labels);
            Assert.Equal(stored.Labels.Keys.OrderBy(k => k, StringComparer.Ordinal), labels!.Keys.OrderBy(k => k, StringComparer.Ordinal));
            foreach (var (run, (label, confidence)) in stored.Labels)
            {
                Assert.True(label == labels[run].TopCellType, $"{name} {run}: label {labels[run].TopCellType}, stored {label}");
                Assert.True(confidence == labels[run].Confidence, $"{name} {run}: confidence {labels[run].Confidence:R}, stored {confidence:R}");
            }
            Assert.Equal(stored.Labels.Values.GroupBy(v => v.Label).ToDictionary(g => g.Key, g => g.Count()),
                labels.Values.GroupBy(v => v.TopCellType).ToDictionary(g => g.Key, g => g.Count()));
            Assert.Equal(stored.Excluded, excluded);
            Assert.Equal(stored.Settings["ViewMode"], viewMode);
            Assert.Equal(stored.Settings["ColorMode"], colourMode);
            Assert.Equal(Split(stored.Settings["CheckedCellTypes"]), tickedTypes);
            Assert.Equal(Split(stored.Settings["CheckedBioConditions"]), tickedConditions);
            Assert.Equal(bool.Parse(stored.Settings["HideGreyDots"]!), hideGrey);
            Assert.Equal(double.Parse(stored.Settings["ClassificationConfidenceThreshold"]!, CultureInfo.InvariantCulture), threshold);

            // The release stored its reference as profiles alone: the Profile classifier of today gives raw margins on
            // it and calls no cell Unassigned.
            if (stored.ReferenceProfiles == 0)
                continue;
            var manager = new CellTypeClassificationManager();
            await manager.LoadDatabaseAsync(db);
            manager.SetClassificationMethod(ClassifierMethods.Profile);
            SqlitePools.Release(db);
            Assert.NotNull(loaded);
            var results = manager.PredictCellTypesForAllRuns(loaded!);
            output.WriteLine($"{name}: Profile on the stored reference, {results.Count} cells, " +
                             string.Join(", ", results.Values.GroupBy(r => r.TopCellType).OrderBy(g => g.Key, StringComparer.Ordinal).Select(g => $"{g.Key} {g.Count()}")));
            Assert.Equal(ClassifierMethods.Profile, manager.ClassificationMethod);
            Assert.Equal(loaded!.RawFileNames.Count, results.Count);
            Assert.All(results, kv =>
            {
                var (run, result) = kv;
                Assert.NotEqual(CellTypePredictionResult.Unassigned, result.TopCellType);
                Assert.True(BitConverter.DoubleToInt64Bits(result.DecisionMargin) == BitConverter.DoubleToInt64Bits(result.Confidence),
                    $"{name} {run}: confidence {result.Confidence:R}, margin {result.DecisionMargin:R}");
                Assert.True(double.IsNaN(result.MarginPercentile), $"{name} {run}: a percentile {result.MarginPercentile} without a scale");
            });
            Assert.Equal(stored.LabelRows, ReadStored(db).LabelRows);   // classifying here stores nothing
        }
    }
}
