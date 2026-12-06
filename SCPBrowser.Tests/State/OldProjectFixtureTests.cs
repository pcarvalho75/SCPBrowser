using System.Globalization;
using Microsoft.Data.Sqlite;
using SCPBrowser.Services;
using SCPBrowser.Tests.Classification;
using SCPBrowser.Tests.Infrastructure;

namespace SCPBrowser.Tests.State;

/// <summary>
/// A small project written the way SCPBrowser 1.0.0.22 wrote one: its tables as that release left them in a project it
/// saved (the statements below are copied from such a file, scorer_method and exclusion_reason added by its own upgrade
/// step), and its rows put in with that release's own insert statements: the stored calls of its Quantitative classifier,
/// a reference built from the runs and stored as profiles alone (no scale), a hand exclusion with no reason, and the
/// Explorer's view and legend ticks. What the open of today reads from it is what the file holds, the open changes no
/// stored call, and a reference stored without a scale gives the Profile classifier's raw margins and no Unassigned.
/// The copies of real projects that release wrote are checked end to end by <see cref="OldProjectTests"/> (opt-in).
/// </summary>
public sealed class OldProjectFixtureTests : IDisposable
{
    // sqlite_master of a project SCPBrowser 1.0.0.22 saved, for the tables this fixture fills.
    private const string ReleaseSchema = @"
        CREATE TABLE project_info (
            project_id INTEGER PRIMARY KEY AUTOINCREMENT,
            project_name TEXT NOT NULL,
            created_date TEXT NOT NULL,
            last_modified TEXT NOT NULL,
            description TEXT
        );
        CREATE TABLE plates (
            plate_id INTEGER PRIMARY KEY AUTOINCREMENT,
            project_id INTEGER NOT NULL,
            plate_name TEXT NOT NULL,
            run_date TEXT,
            instrument_name TEXT,
            operator_name TEXT,
            description TEXT,
            FOREIGN KEY (project_id) REFERENCES project_info(project_id)
        );
        CREATE TABLE parquet_imports (
            import_id INTEGER PRIMARY KEY AUTOINCREMENT,
            plate_id INTEGER NOT NULL,
            file_name TEXT NOT NULL,
            file_hash TEXT NOT NULL,
            import_timestamp TEXT NOT NULL,
            row_count INTEGER NOT NULL,
            protein_count INTEGER NOT NULL,
            cell_count INTEGER NOT NULL,
            column_mapping TEXT NOT NULL,
            FOREIGN KEY (plate_id) REFERENCES plates(plate_id)
        );
        CREATE TABLE raw_files (
            raw_file_id INTEGER PRIMARY KEY AUTOINCREMENT,
            import_id INTEGER NOT NULL,
            plate_id INTEGER NOT NULL,
            raw_file_name TEXT NOT NULL,
            biological_condition TEXT,
            protein_count INTEGER,
            peptide_count INTEGER,
            total_ion_current REAL,
            FOREIGN KEY (import_id) REFERENCES parquet_imports(import_id),
            FOREIGN KEY (plate_id) REFERENCES plates(plate_id)
        );
        CREATE TABLE raw_file_cell_type_classifications (
            classification_id INTEGER PRIMARY KEY AUTOINCREMENT,
            raw_file_id INTEGER NOT NULL UNIQUE,
            predicted_cell_type TEXT NOT NULL,
            composite_score REAL NOT NULL,
            spearman_correlation REAL NOT NULL,
            specificity_score REAL NOT NULL,
            hypergeometric_pvalue REAL NOT NULL,
            confidence REAL NOT NULL DEFAULT 0.0,
            classified_at TEXT DEFAULT CURRENT_TIMESTAMP, scorer_method TEXT NOT NULL DEFAULT 'Standard',
            FOREIGN KEY (raw_file_id) REFERENCES raw_files(raw_file_id)
        );
        CREATE TABLE excluded_runs (
            raw_file_id INTEGER PRIMARY KEY,
            excluded_at TEXT DEFAULT CURRENT_TIMESTAMP, exclusion_reason TEXT,
            FOREIGN KEY (raw_file_id) REFERENCES raw_files(raw_file_id)
        );
        CREATE TABLE project_settings (
            setting_key TEXT PRIMARY KEY,
            setting_value TEXT NOT NULL,
            updated_at TEXT DEFAULT CURRENT_TIMESTAMP
        );
        CREATE TABLE cell_type_profiles (
            cell_type TEXT NOT NULL,
            gene_name TEXT NOT NULL,
            median_expression REAL NOT NULL,
            mean_expression REAL NOT NULL,
            percent_expressing REAL NOT NULL,
            PRIMARY KEY (cell_type, gene_name)
        ) WITHOUT ROWID;
        CREATE TABLE cell_type_metadata (
            cell_type TEXT PRIMARY KEY,
            cell_count INTEGER NOT NULL,
            genes_expressed INTEGER NOT NULL,
            age_range TEXT,
            batch_info TEXT
        );";

    // The release's insert statements (its classification service, run exclusion, settings and reference writer).
    private const string ReleaseInsertCall = @"
        INSERT OR REPLACE INTO raw_file_cell_type_classifications
        (raw_file_id, predicted_cell_type, composite_score, spearman_correlation, specificity_score, hypergeometric_pvalue, confidence, scorer_method, classified_at)
        VALUES (@rawFileId, @cellType, @compositeScore, @spearman, @specificity, @pvalue, @confidence, @scorerMethod, @timestamp)";

    private const string ReleaseExcludeRun = @"
        INSERT INTO excluded_runs (raw_file_id, excluded_at, exclusion_reason)
        VALUES (@rawFileId, @excludedAt, @reason)
        ON CONFLICT(raw_file_id) DO UPDATE SET
            exclusion_reason = COALESCE(excluded.exclusion_reason, excluded_runs.exclusion_reason)";

    private const string ReleaseSetSetting = @"
        INSERT INTO project_settings (setting_key, setting_value, updated_at)
        VALUES (@key, @value, @timestamp)
        ON CONFLICT(setting_key) DO UPDATE SET
            setting_value = @value,
            updated_at = @timestamp";

    private const string ReleaseInsertProfile = @"
        INSERT OR REPLACE INTO cell_type_profiles
        (cell_type, gene_name, median_expression, mean_expression, percent_expressing)
        VALUES (@cellType, @gene, @median, @mean, @percent)";

    private const string ReleaseInsertMetadata = @"
        INSERT OR REPLACE INTO cell_type_metadata
        (cell_type, cell_count, genes_expressed, age_range, batch_info)
        VALUES (@cellType, @cellCount, @genes, @ageRange, @batchInfo)";

    private const string ExcludedRun = "C1_cell03";

    private static readonly (string Key, string Value)[] SavedView =
    [
        ("ViewMode", "UMAP"),
        ("ColorMode", "CellType"),
        ("CheckedCellTypes", "C0,C2"),
        ("CheckedBioConditions", "C0,C1,C2"),
        ("CheckedPlates", "Plate 1"),
        ("HideGreyDots", "True"),
        ("ClassificationConfidenceThreshold", "0.3"),
    ];

    private readonly string _folder = TestData.NewScratchFolder("oldfixture");

    public void Dispose()
    {
        try { Directory.Delete(_folder, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private static ProteomicsData Data() => TestProjects.ClassData(classes: 3, cellsPerClass: 8, genes: 120, seed: 31);

    private static Dictionary<string, string> Classes(ProteomicsData data) =>
        data.RawFileNames.ToDictionary(run => run, run => data.BiologicalConditionPerFile[run], StringComparer.Ordinal);

    /// <summary>
    /// The call the release stored for run number <paramref name="i"/>: a label and values with every bit used, the
    /// composite score unlike the confidence so that a reader taking one column for the other is seen.
    /// </summary>
    private static (string Label, double Composite, double Spearman, double Confidence) StoredCall(int i, string condition)
    {
        // Every fifth run is called the class after its own, so the stored labels are not the conditions.
        string label = i % 5 == 4 ? $"C{(condition[1] - '0' + 1) % 3}" : condition;
        double confidence = 0.3 + Math.Sqrt(i + 2) / 10.0;
        return (label, 0.25 + Math.Sqrt(i + 3) / 9.0, Math.Cos(i + 0.5), confidence);
    }

    /// <summary>Writes the project as the release did and returns its path.</summary>
    private string WriteReleaseProject(ProteomicsData data)
    {
        string path = Path.Combine(_folder, "project.db");
        using var connection = new SqliteConnection($"Data Source={path};Pooling=False");
        connection.Open();
        using var tx = connection.BeginTransaction();
        SqliteCommand Command(string sql)
        {
            var command = connection.CreateCommand();
            command.Transaction = tx;
            command.CommandText = sql;
            return command;
        }

        using (var schema = Command(ReleaseSchema))
            schema.ExecuteNonQuery();
        using (var rows = Command(@"
            INSERT INTO project_info (project_name, created_date, last_modified, description)
                VALUES ('Old project', '2026-07-15T15:22:11.2845511-07:00', '2026-07-15T15:22:11.2847315-07:00', '');
            INSERT INTO plates (project_id, plate_name, run_date, instrument_name, operator_name, description)
                VALUES (1, 'Plate 1', '', '', '', 'Excel gene-matrix import');
            INSERT INTO parquet_imports (plate_id, file_name, file_hash, import_timestamp, row_count, protein_count, cell_count, column_mapping)
                VALUES (1, 'plate1.xlsx', '', '2026-07-15T15:23:24.3082548-07:00', 120, 120, 24, '{}');"))
            rows.ExecuteNonQuery();

        using (var run = Command(@"INSERT INTO raw_files (import_id, plate_id, raw_file_name, biological_condition, protein_count, peptide_count, total_ion_current)
                                   VALUES (1, 1, @run, @condition, @proteins, @proteins, @tic)"))
        using (var call = Command(ReleaseInsertCall))
        {
            for (int i = 0; i < data.RawFileNames.Count; i++)
            {
                string name = data.RawFileNames[i];
                string condition = data.BiologicalConditionPerFile[name];
                run.Parameters.Clear();
                run.Parameters.AddWithValue("@run", name);
                run.Parameters.AddWithValue("@condition", condition);
                run.Parameters.AddWithValue("@proteins", 100 + i);
                run.Parameters.AddWithValue("@tic", 1.0e7 + i * 12345.678);
                run.ExecuteNonQuery();

                var (label, composite, spearman, confidence) = StoredCall(i, condition);
                call.Parameters.Clear();
                call.Parameters.AddWithValue("@rawFileId", i + 1);
                call.Parameters.AddWithValue("@cellType", label);
                call.Parameters.AddWithValue("@compositeScore", composite);
                call.Parameters.AddWithValue("@spearman", spearman);
                call.Parameters.AddWithValue("@specificity", 0.0);
                call.Parameters.AddWithValue("@pvalue", 1.0);
                call.Parameters.AddWithValue("@confidence", confidence);
                call.Parameters.AddWithValue("@scorerMethod", "Quantitative");
                call.Parameters.AddWithValue("@timestamp", new DateTime(2026, 12, 6, 1, 16, 9, DateTimeKind.Utc).AddMilliseconds(i).ToString("o"));
                call.ExecuteNonQuery();
            }
        }

        using (var exclude = Command(ReleaseExcludeRun))
        {
            exclude.Parameters.AddWithValue("@rawFileId", data.RawFileNames.IndexOf(ExcludedRun) + 1);
            exclude.Parameters.AddWithValue("@excludedAt", "2026-12-05T17:16:09.6808220-08:00");
            exclude.Parameters.AddWithValue("@reason", DBNull.Value);   // a hand exclusion of the release recorded no reason
            exclude.ExecuteNonQuery();
        }

        using (var setting = Command(ReleaseSetSetting))
            foreach (var (key, value) in SavedView)
            {
                setting.Parameters.Clear();
                setting.Parameters.AddWithValue("@key", key);
                setting.Parameters.AddWithValue("@value", value);
                setting.Parameters.AddWithValue("@timestamp", "2026-12-05T17:16:09.7084887-08:00");
                setting.ExecuteNonQuery();
            }

        // The reference: profiles built from the runs and their classes, stored with no scale (the release kept none).
        var reference = new ReferenceDataService().BuildProteomicReference(data, Classes(data));
        using (var profile = Command(ReleaseInsertProfile))
            foreach (var p in reference.CellTypeProfiles)
                foreach (var (gene, median) in p.MedianExpression)
                {
                    profile.Parameters.Clear();
                    profile.Parameters.AddWithValue("@cellType", p.CellType);
                    profile.Parameters.AddWithValue("@gene", gene);
                    profile.Parameters.AddWithValue("@median", median);
                    profile.Parameters.AddWithValue("@mean", p.MeanExpression[gene]);
                    profile.Parameters.AddWithValue("@percent", p.PercentExpressing[gene]);
                    profile.ExecuteNonQuery();
                }
        using (var metadata = Command(ReleaseInsertMetadata))
            foreach (var m in reference.CellTypeMetadata)
            {
                metadata.Parameters.Clear();
                metadata.Parameters.AddWithValue("@cellType", m.CellType);
                metadata.Parameters.AddWithValue("@cellCount", m.CellCount);
                metadata.Parameters.AddWithValue("@genes", m.GenesExpressed);
                metadata.Parameters.AddWithValue("@ageRange", (object?)m.AgeRange ?? DBNull.Value);
                metadata.Parameters.AddWithValue("@batchInfo", (object?)m.BatchInfo ?? DBNull.Value);
                metadata.ExecuteNonQuery();
            }
        tx.Commit();
        return path;
    }

    /// <summary>Every stored call row, every column, as text: the open must leave it as it was.</summary>
    private static string CallRows(string path)
    {
        using var connection = new SqliteConnection($"Data Source={path};Mode=ReadOnly;Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = @"SELECT rf.raw_file_name, c.predicted_cell_type, c.composite_score, c.spearman_correlation,
                                       c.specificity_score, c.hypergeometric_pvalue, c.confidence, c.scorer_method, c.classified_at
                                FROM raw_file_cell_type_classifications c JOIN raw_files rf ON rf.raw_file_id = c.raw_file_id
                                ORDER BY rf.raw_file_name";
        using var reader = command.ExecuteReader();
        var rows = new System.Text.StringBuilder();
        while (reader.Read())
            rows.Append(string.Join('|', Enumerable.Range(0, 9).Select(i => reader.GetValue(i) switch
            {
                double d => d.ToString("R", CultureInfo.InvariantCulture),
                var v => Convert.ToString(v, CultureInfo.InvariantCulture),
            }))).Append('\n');
        return rows.ToString();
    }

    private static void SameBits(double expected, double actual, string what) =>
        Assert.True(BitConverter.DoubleToInt64Bits(expected) == BitConverter.DoubleToInt64Bits(actual),
            $"{what} {actual.ToString("R", CultureInfo.InvariantCulture)}, expected {expected.ToString("R", CultureInfo.InvariantCulture)}");

    [Fact]
    public async Task WhatTheOpenReadsIsWhatTheReleaseStored()
    {
        var data = Data();
        string path = WriteReleaseProject(data);
        string rowsBefore = CallRows(path);
        var database = new ProjectDatabaseService(path);

        // The schema steps the open runs on an existing project, then what it reads.
        await database.EnsureCellTypeClassificationsTableExistsAsync();
        await database.EnsureExcludedRunsTableExistsAsync();
        var info = await database.GetProjectInfoAsync();
        var calls = await new CellTypeClassificationService(path).LoadCellTypeClassificationsAsync();
        var filters = new DataFilterService();
        await filters.LoadStoredExclusionsAsync(database);
        var settings = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var (key, _) in SavedView)
            settings[key] = await database.GetSettingAsync(key);
        SqlitePools.Release(path);

        Assert.Equal("Old project", info.ProjectName);

        // Labels, their counts, the confidences and the method, bit for bit; nothing the release did not store.
        Assert.Equal(data.RawFileNames.OrderBy(r => r, StringComparer.Ordinal), calls.Keys.OrderBy(r => r, StringComparer.Ordinal));
        var expectedCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        for (int i = 0; i < data.RawFileNames.Count; i++)
        {
            string run = data.RawFileNames[i];
            var (label, composite, spearman, confidence) = StoredCall(i, data.BiologicalConditionPerFile[run]);
            expectedCounts[label] = expectedCounts.GetValueOrDefault(label) + 1;
            var call = calls[run];
            Assert.Equal(label, call.TopCellType);
            SameBits(confidence, call.Confidence, $"{run}: confidence");
            SameBits(composite, call.TopScore.CompositeScore, $"{run}: composite score");
            SameBits(spearman, call.TopScore.SpearmanCorrelation, $"{run}: correlation");
            Assert.Equal("Quantitative", call.ScorerMethod);
            Assert.True(double.IsNaN(call.DecisionMargin), $"{run}: a margin {call.DecisionMargin} the release never stored");
            Assert.True(double.IsNaN(call.MarginPercentile), $"{run}: a percentile {call.MarginPercentile} the release never stored");
            Assert.Equal([label], call.Scores.Keys);
        }
        Assert.Equal(expectedCounts.OrderBy(kv => kv.Key), calls.Values.GroupBy(c => c.TopCellType).ToDictionary(g => g.Key, g => g.Count()).OrderBy(kv => kv.Key));
        Assert.Contains(calls, kv => kv.Value.TopCellType != data.BiologicalConditionPerFile[kv.Key]);   // labels, not conditions

        // The hand exclusion, with the empty reason a release exclusion reads as.
        Assert.Equal([ExcludedRun], filters.ExcludedRuns);
        Assert.Equal(string.Empty, filters.StoredExclusions[ExcludedRun]);

        // The saved view and legend ticks, as the release wrote them.
        foreach (var (key, value) in SavedView)
            Assert.Equal(value, settings[key]);

        // The open classified nothing again and rewrote no stored call.
        Assert.Equal(rowsBefore, CallRows(path));
    }

    [Fact]
    public async Task AReferenceStoredWithoutAScaleGivesRawMarginsAndNoUnassigned()
    {
        var data = Data();
        string path = WriteReleaseProject(data);

        var manager = new CellTypeClassificationManager();
        await manager.LoadDatabaseAsync(path);
        manager.SetClassificationMethod(ClassifierMethods.Profile);
        var reference = await new ReferenceDataService().LoadTranscriptomicDataAsync(path);
        SqlitePools.Release(path);

        Assert.Equal(ClassifierMethods.Profile, manager.ClassificationMethod);
        Assert.NotNull(reference);
        Assert.Equal(["C0", "C1", "C2"], reference!.CellTypeProfiles.Keys.OrderBy(k => k, StringComparer.Ordinal));
        Assert.Null(reference.HeldOutCells);
        Assert.Null(manager.ReferenceScaleOf(reference));

        var results = manager.PredictCellTypesForAllRuns(data);

        Assert.Equal(data.RawFileNames.Count, results.Count);
        Assert.All(results, kv =>
        {
            var (run, result) = kv;
            Assert.Equal(ClassifierMethods.Profile, result.ScorerMethod);
            Assert.NotEqual(CellTypePredictionResult.Unassigned, result.TopCellType);
            Assert.False(double.IsNaN(result.DecisionMargin), $"{run}: no margin");
            // The confidence is the raw decision margin, not a percentile on a scale the reference does not have.
            SameBits(result.DecisionMargin, result.Confidence, $"{run}: confidence against the raw margin");
            Assert.True(double.IsNaN(result.MarginPercentile), $"{run}: a percentile {result.MarginPercentile} without a scale");
        });
        // The classes it calls are the reference's own (a sanity check that the reference was read and used).
        Assert.True(results.Count(kv => kv.Value.TopCellType == data.BiologicalConditionPerFile[kv.Key]) >= data.RawFileNames.Count / 2,
            "most cells of this separable data are called their own class");
    }
}
