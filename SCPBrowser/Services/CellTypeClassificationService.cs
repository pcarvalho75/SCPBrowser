using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using SCPBrowser.Models;

namespace SCPBrowser.Services
{
    /// <summary>
    /// Service for managing cell type classification persistence
    /// </summary>
    public class CellTypeClassificationService : DatabaseServiceBase
    {
        public CellTypeClassificationService(string projectDbPath) : base(projectDbPath)
        {
        }

        /// <summary>
        /// Per-class values of every stored call: one row per run and cell type the classifier scored, in the order it
        /// listed them (rank 0 is the call). A value the method does not compute (see <see cref="ComputedBy"/>), or that
        /// was not a number, is NULL.
        /// </summary>
        public const string ClassScoresTable = "raw_file_cell_type_scores";

        /// <summary>
        /// The Profile method's line for each key marker of every stored call, in the order of the pass: the marker's
        /// cell type, gene, direction and strength, its outcome, its percentiles, its share of the margin and its
        /// contribution to the decision. A percentile that does not apply is NULL.
        /// </summary>
        public const string MarkerTermsTable = "raw_file_marker_terms";

        /// <summary>The per-class values a classification method can compute.</summary>
        [Flags]
        public enum StoredValues
        {
            None = 0,
            Composite = 1,
            Spearman = 2,
            Specificity = 4,
            PValue = 8,
            Coverage = 16,
            MarkerAdjustment = 32,
            PriorAdjustment = 64,
            Channels = 128,
        }

        /// <summary>
        /// The values <paramref name="method"/> computes; the others are stored as NULL, "not computed". A placeholder a
        /// method leaves in a field it has no analogue for (QScore's specificity 0, enrichment p-value 1 and coverage 0)
        /// must not be stored, because the same numbers are measured results of the Standard method. A method not listed
        /// here stores its pooled score, its profile correlation and its channels only.
        /// </summary>
        public static StoredValues ComputedBy(string method) => method switch
        {
            "Standard" => StoredValues.Composite | StoredValues.Spearman | StoredValues.Specificity | StoredValues.PValue
                          | StoredValues.Coverage | StoredValues.MarkerAdjustment | StoredValues.PriorAdjustment,
            "Quantitative" => StoredValues.Composite | StoredValues.Spearman | StoredValues.MarkerAdjustment
                              | StoredValues.PriorAdjustment | StoredValues.Channels,
            ClassifierMethods.Profile => StoredValues.Composite | StoredValues.Spearman | StoredValues.MarkerAdjustment,
            MarkerClassificationService.MarkerScorerMethod => StoredValues.Composite,
            _ => StoredValues.Composite | StoredValues.Spearman | StoredValues.Channels,
        };

        /// <summary>
        /// Creates the per-class table and adds the columns of a complete stored call to the classifications table of a
        /// project made before they existed. Safe to run on every save.
        /// </summary>
        internal static async Task EnsureStoredResultSchemaAsync(SqliteConnection connection)
        {
            using (var create = connection.CreateCommand())
            {
                create.CommandText = $@"
                    CREATE TABLE IF NOT EXISTS {ClassScoresTable} (
                        raw_file_id INTEGER NOT NULL,
                        cell_type TEXT NOT NULL,
                        score_rank INTEGER NOT NULL,
                        composite_score REAL,
                        spearman_correlation REAL,
                        specificity_score REAL,
                        hypergeometric_pvalue REAL,
                        marker_coverage REAL,
                        key_marker_adjustment REAL,
                        prior_adjustment REAL,
                        signature_rank REAL,
                        auroc REAL,
                        detection_log_likelihood REAL,
                        minus_log10_pvalue REAL,
                        PRIMARY KEY (raw_file_id, cell_type),
                        FOREIGN KEY (raw_file_id) REFERENCES raw_files(raw_file_id) ON DELETE CASCADE
                    )";
                await create.ExecuteNonQueryAsync();
            }
            using (var create = connection.CreateCommand())
            {
                create.CommandText = $@"
                    CREATE TABLE IF NOT EXISTS {MarkerTermsTable} (
                        raw_file_id INTEGER NOT NULL,
                        term_rank INTEGER NOT NULL,
                        cell_type TEXT NOT NULL,
                        gene TEXT NOT NULL,
                        direction TEXT NOT NULL,
                        strength TEXT NOT NULL,
                        outcome TEXT NOT NULL,
                        cell_percentile REAL,
                        declared_class_percentile REAL,
                        other_class_percentile REAL,
                        margin_share REAL,
                        contribution REAL,
                        PRIMARY KEY (raw_file_id, term_rank),
                        FOREIGN KEY (raw_file_id) REFERENCES raw_files(raw_file_id) ON DELETE CASCADE
                    )";
                await create.ExecuteNonQueryAsync();
            }

            // The enrichment as -log10 of the p-value; the table was made without it before.
            if (!(await ColumnsAsync(connection, ClassScoresTable)).Contains("minus_log10_pvalue"))
            {
                using var alter = connection.CreateCommand();
                alter.CommandText = $"ALTER TABLE {ClassScoresTable} ADD COLUMN minus_log10_pvalue REAL";
                await alter.ExecuteNonQueryAsync();
            }

            var columns = await ColumnsAsync(connection, "raw_file_cell_type_classifications");
            foreach (var (name, type) in new[]
            {
                // NULL when the method does not compute the value, and on rows saved before the columns existed.
                ("marker_coverage", "REAL"),
                ("key_marker_adjustment", "REAL"),
                ("prior_adjustment", "REAL"),
                ("parameters", "TEXT"),
                ("decision_margin", "REAL"),
                ("margin_percentile", "REAL"),
                // What the call was made from (ClassificationInputs); NULL on rows saved before it was stored.
                ("input_fingerprint", "TEXT"),
                // The older columns that hold no NULL: which of them the call has no value for ("confidence,composite_score").
                ("missing_values", "TEXT"),
            })
            {
                if (columns.Contains(name)) continue;
                using var alter = connection.CreateCommand();
                alter.CommandText = $"ALTER TABLE raw_file_cell_type_classifications ADD COLUMN {name} {type}";
                await alter.ExecuteNonQueryAsync();
            }
        }

        /// <summary>The column names of a table (none when there is no such table).</summary>
        private static async Task<HashSet<string>> ColumnsAsync(SqliteConnection connection, string table)
        {
            var columns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            using var info = connection.CreateCommand();
            info.CommandText = $"PRAGMA table_info({table})";
            using var reader = await info.ExecuteReaderAsync();
            while (await reader.ReadAsync()) columns.Add(reader.GetString(1));
            return columns;
        }

        private static object DbValue(double value) => double.IsNaN(value) ? DBNull.Value : value;

        /// <summary>The value when the method computes it and it is a number; NULL otherwise.</summary>
        private static object DbValue(StoredValues computed, StoredValues which, double value) =>
            (computed & which) == which ? DbValue(value) : DBNull.Value;

        /// <summary>
        /// Saves cell type classifications to the database: per run the call with its method, its marker coverage, its
        /// marker and prior adjustments and the parameters of the pass, and per run and cell type every value the
        /// classifier computed (<see cref="ClassScoresTable"/>).
        /// </summary>
        /// <param name="parameters">What the pass was run with (reference classes, the method's settings, key markers,
        /// priors, exclusions), stored on every row; null when unknown.</param>
        public Task SaveCellTypeClassificationsAsync(Dictionary<string, CellTypePredictionResult> predictions,
            string scorerMethod = "Standard", string parameters = null, bool onlyNew = false) =>
            WriteCellTypeClassificationsAsync(predictions, scorerMethod, parameters, replace: false, keptRuns: null, onlyNew);

        /// <summary>
        /// Replaces the stored classifications with <paramref name="predictions"/> in one transaction: every stored
        /// classification (call, per-class values and marker terms) is deleted except those of <paramref name="keptRuns"/>,
        /// after a copy of them went to the project's earlier calls when the new ones differ (<see cref="EarlierCallsService"/>),
        /// then the new ones are saved as <see cref="SaveCellTypeClassificationsAsync"/> saves them. If any step fails,
        /// nothing is changed: the previous classifications stay as they were.
        /// </summary>
        /// <param name="keptRuns">Runs whose stored classification stays (null or empty: none).</param>
        public Task ReplaceCellTypeClassificationsAsync(Dictionary<string, CellTypePredictionResult> predictions,
            string scorerMethod, string parameters, IReadOnlyCollection<string> keptRuns = null) =>
            WriteCellTypeClassificationsAsync(predictions, scorerMethod, parameters, replace: true, keptRuns);

        private async Task WriteCellTypeClassificationsAsync(Dictionary<string, CellTypePredictionResult> predictions,
            string scorerMethod, string parameters, bool replace, IReadOnlyCollection<string> keptRuns, bool onlyNew = false)
        {
            await WithConnectionAsync(async connection =>
            {
                await EnsureStoredResultSchemaAsync(connection);
                var computed = ComputedBy(scorerMethod ?? "Standard");
                using (var transaction = connection.BeginTransaction())
                {
                    try
                    {
                        // Every registered id of each run name: an older project can hold more than one for a name (its
                        // uniqueness index could not be built), and each of them is kept, or written, as the name is.
                        var idsOfRun = new Dictionary<string, List<int>>();
                        var keptNames = replace && keptRuns is { Count: > 0 }
                            ? new HashSet<string>(keptRuns, StringComparer.Ordinal)
                            : null;
                        var keptIds = new List<long>();
                        using (var command = connection.CreateCommand())
                        {
                            command.CommandText = "SELECT raw_file_id, raw_file_name FROM raw_files";
                            using (var reader = await command.ExecuteReaderAsync())
                            {
                                while (await reader.ReadAsync())
                                {
                                    int id = reader.GetInt32(0);
                                    string run = reader.GetString(1);
                                    if (!idsOfRun.TryGetValue(run, out var ids))
                                        idsOfRun[run] = ids = new List<int>();
                                    ids.Add(id);
                                    // Older projects can contain more than one ID for a retained run name.
                                    if (keptNames?.Contains(run) == true)
                                        keptIds.Add(id);
                                }
                            }
                        }

                        if (replace)
                        {
                            await EarlierCallsService.KeepAsync(connection, keptIds, predictions, scorerMethod ?? "Standard", parameters);
                            using var delete = connection.CreateCommand();
                            delete.Transaction = transaction;
                            delete.CommandText = DeleteStatement(keptIds);
                            await delete.ExecuteNonQueryAsync();
                        }

                        int savedCount = 0;
                        using (var insertCmd = connection.CreateCommand())
                        {
                            string insertMode = onlyNew ? "IGNORE" : "REPLACE";
                            insertCmd.CommandText = $@"
                                INSERT OR {insertMode} INTO raw_file_cell_type_classifications
                                (raw_file_id, predicted_cell_type, composite_score, spearman_correlation, specificity_score, hypergeometric_pvalue, confidence, scorer_method, classified_at,
                                 marker_coverage, key_marker_adjustment, prior_adjustment, parameters, decision_margin, margin_percentile, input_fingerprint, missing_values)
                                VALUES (@rawFileId, @cellType, @compositeScore, @spearman, @specificity, @pvalue, @confidence, @scorerMethod, @timestamp,
                                 @coverage, @markerAdjustment, @priorAdjustment, @parameters, @decisionMargin, @marginPercentile, @inputFingerprint, @missing)";

                            using var clearScores = connection.CreateCommand();
                            clearScores.CommandText = $"DELETE FROM {ClassScoresTable} WHERE raw_file_id = @rawFileId";
                            var clearId = clearScores.Parameters.Add("@rawFileId", SqliteType.Integer);

                            using var insertScore = connection.CreateCommand();
                            insertScore.CommandText = $@"
                                INSERT INTO {ClassScoresTable}
                                (raw_file_id, cell_type, score_rank, composite_score, spearman_correlation, specificity_score, hypergeometric_pvalue,
                                 marker_coverage, key_marker_adjustment, prior_adjustment, signature_rank, auroc, detection_log_likelihood, minus_log10_pvalue)
                                VALUES (@rawFileId, @cellType, @rank, @composite, @spearman, @specificity, @pvalue,
                                 @coverage, @markerAdjustment, @priorAdjustment, @signatureRank, @auroc, @detection, @minusLog10P)";
                            var scoreParameters = new[] { "@rawFileId", "@cellType", "@rank", "@composite", "@spearman", "@specificity", "@pvalue",
                                                          "@coverage", "@markerAdjustment", "@priorAdjustment", "@signatureRank", "@auroc", "@detection", "@minusLog10P" }
                                .ToDictionary(n => n, n => insertScore.Parameters.Add(n, SqliteType.Real));
                            scoreParameters["@rawFileId"].SqliteType = SqliteType.Integer;
                            scoreParameters["@cellType"].SqliteType = SqliteType.Text;
                            scoreParameters["@rank"].SqliteType = SqliteType.Integer;

                            using var clearTerms = connection.CreateCommand();
                            clearTerms.CommandText = $"DELETE FROM {MarkerTermsTable} WHERE raw_file_id = @rawFileId";
                            var clearTermsId = clearTerms.Parameters.Add("@rawFileId", SqliteType.Integer);
                            using var insertTerm = connection.CreateCommand();
                            insertTerm.CommandText = $@"
                                INSERT INTO {MarkerTermsTable}
                                (raw_file_id, term_rank, cell_type, gene, direction, strength, outcome,
                                 cell_percentile, declared_class_percentile, other_class_percentile, margin_share, contribution)
                                VALUES (@rawFileId, @rank, @cellType, @gene, @direction, @strength, @outcome,
                                 @cellPercentile, @declaredPercentile, @otherPercentile, @share, @contribution)";

                            // The call of a run name goes to each of its registered ids (a name the project does not hold is skipped).
                            var calls = predictions.SelectMany(kv => idsOfRun.TryGetValue(kv.Key, out var ids)
                                ? ids.Select(id => (Prediction: kv.Value, RawFileId: id))
                                : Enumerable.Empty<(CellTypePredictionResult Prediction, int RawFileId)>());
                            foreach (var (prediction, rawFileId) in calls)
                            {

                                // A run with nothing to score has no call. It is stored empty (the column holds no NULL) and
                                // read back as no call, as the session shows it; never as Undetermined, a label under the
                                // confidence threshold that the view alone gives.
                                string cellType = prediction.TopCellType ?? "";
                                double compositeScore = 0.0, spearman = 0.0, specificity = 0.0, pvalue = 1.0;

                                // These columns hold no NULL: a missing value is stored as its neutral one and named in missing_values.
                                var missing = new List<string>();
                                double Known(string column, double value, double neutral)
                                {
                                    if (!double.IsNaN(value)) return value;
                                    missing.Add(column);
                                    return neutral;
                                }
                                double confidence = Known("confidence", prediction.Confidence, 0.0);
                                if (prediction.TopScore != null)
                                {
                                    compositeScore = Known("composite_score", prediction.TopScore.CompositeScore, 0.0);
                                    spearman = Known("spearman_correlation", prediction.TopScore.SpearmanCorrelation, 0.0);
                                    specificity = Known("specificity_score", prediction.TopScore.SpecificityScore, 0.0);
                                    pvalue = Known("hypergeometric_pvalue", prediction.TopScore.HypergeometricPValue, 1.0);
                                }

                                insertCmd.Parameters.Clear();
                                insertCmd.Parameters.AddWithValue("@rawFileId", rawFileId);
                                insertCmd.Parameters.AddWithValue("@cellType", cellType);
                                insertCmd.Parameters.AddWithValue("@compositeScore", compositeScore);
                                insertCmd.Parameters.AddWithValue("@spearman", spearman);
                                insertCmd.Parameters.AddWithValue("@specificity", specificity);
                                insertCmd.Parameters.AddWithValue("@pvalue", pvalue);
                                insertCmd.Parameters.AddWithValue("@confidence", confidence);
                                insertCmd.Parameters.AddWithValue("@missing", missing.Count == 0 ? DBNull.Value : string.Join(",", missing));
                                insertCmd.Parameters.AddWithValue("@scorerMethod", scorerMethod ?? "Standard");
                                insertCmd.Parameters.AddWithValue("@timestamp", DateTime.UtcNow.ToString("o"));
                                insertCmd.Parameters.AddWithValue("@coverage", DbValue(computed, StoredValues.Coverage, prediction.TopScore?.MarkerCoverage ?? double.NaN));
                                insertCmd.Parameters.AddWithValue("@markerAdjustment", DbValue(computed, StoredValues.MarkerAdjustment, prediction.TopScore?.KeyMarkerAdjustment ?? double.NaN));
                                insertCmd.Parameters.AddWithValue("@priorAdjustment", DbValue(computed, StoredValues.PriorAdjustment, prediction.TopScore?.PriorAdjustment ?? double.NaN));
                                insertCmd.Parameters.AddWithValue("@parameters", (object)parameters ?? DBNull.Value);
                                // The Profile method's raw decision margin; NULL for every other method (NaN).
                                insertCmd.Parameters.AddWithValue("@decisionMargin", DbValue(prediction.DecisionMargin));
                                // Its percentile on the reference's own scale; NULL without one.
                                insertCmd.Parameters.AddWithValue("@marginPercentile", DbValue(prediction.MarginPercentile));
                                insertCmd.Parameters.AddWithValue("@inputFingerprint", (object)prediction.InputFingerprint ?? DBNull.Value);

                                if (await insertCmd.ExecuteNonQueryAsync() == 0) continue;
                                savedCount++;

                                clearId.Value = rawFileId;
                                await clearScores.ExecuteNonQueryAsync();
                                int rank = 0;
                                foreach (var (scoredType, score) in prediction.Scores ?? new Dictionary<string, CellTypeScore>())
                                {
                                    if (scoredType == null || score == null) continue;
                                    double Channel(int i) => score.Channels != null && score.Channels.Length > i ? score.Channels[i] : double.NaN;
                                    object Value(StoredValues which, double value) => DbValue(computed, which, value);
                                    scoreParameters["@rawFileId"].Value = rawFileId;
                                    scoreParameters["@cellType"].Value = scoredType;
                                    scoreParameters["@rank"].Value = rank++;
                                    scoreParameters["@composite"].Value = Value(StoredValues.Composite, score.CompositeScore);
                                    scoreParameters["@spearman"].Value = Value(StoredValues.Spearman, score.SpearmanCorrelation);
                                    scoreParameters["@specificity"].Value = Value(StoredValues.Specificity, score.SpecificityScore);
                                    scoreParameters["@pvalue"].Value = Value(StoredValues.PValue, score.HypergeometricPValue);
                                    scoreParameters["@minusLog10P"].Value = Value(StoredValues.PValue, score.MinusLog10PValue);
                                    scoreParameters["@coverage"].Value = Value(StoredValues.Coverage, score.MarkerCoverage);
                                    scoreParameters["@markerAdjustment"].Value = Value(StoredValues.MarkerAdjustment, score.KeyMarkerAdjustment);
                                    scoreParameters["@priorAdjustment"].Value = Value(StoredValues.PriorAdjustment, score.PriorAdjustment);
                                    scoreParameters["@signatureRank"].Value = Value(StoredValues.Channels, Channel(1));
                                    scoreParameters["@auroc"].Value = Value(StoredValues.Channels, Channel(2));
                                    scoreParameters["@detection"].Value = Value(StoredValues.Channels, Channel(3));
                                    await insertScore.ExecuteNonQueryAsync();
                                }

                                clearTermsId.Value = rawFileId;
                                await clearTerms.ExecuteNonQueryAsync();
                                int termRank = 0;
                                foreach (var term in prediction.MarkerTerms ?? Array.Empty<MarkerTerm>())
                                {
                                    if (term?.Marker == null) continue;
                                    insertTerm.Parameters.Clear();
                                    insertTerm.Parameters.AddWithValue("@rawFileId", rawFileId);
                                    insertTerm.Parameters.AddWithValue("@rank", termRank++);
                                    insertTerm.Parameters.AddWithValue("@cellType", term.Marker.Class);
                                    insertTerm.Parameters.AddWithValue("@gene", term.Marker.Gene);
                                    insertTerm.Parameters.AddWithValue("@direction", term.Marker.Direction.ToString());
                                    insertTerm.Parameters.AddWithValue("@strength", term.Marker.Strength.ToString());
                                    insertTerm.Parameters.AddWithValue("@outcome", term.Outcome.ToString());
                                    insertTerm.Parameters.AddWithValue("@cellPercentile", DbValue(term.CellPercentile));
                                    insertTerm.Parameters.AddWithValue("@declaredPercentile", DbValue(term.DeclaredClassPercentile));
                                    insertTerm.Parameters.AddWithValue("@otherPercentile", DbValue(term.OtherClassPercentile));
                                    insertTerm.Parameters.AddWithValue("@share", DbValue(term.MarginShare));
                                    insertTerm.Parameters.AddWithValue("@contribution", DbValue(term.Contribution));
                                    await insertTerm.ExecuteNonQueryAsync();
                                }
                            }
                        }


                        transaction.Commit();
                    }
                    catch (Exception ex)
                    {
                        transaction.Rollback();
                        throw new Exception($"Failed to save cell type classifications: {ex.Message}", ex);
                    }
                }
            });
        }

        /// <summary>
        /// Loads the stored classifications: per run the call, its confidence and method, and every cell type the
        /// classifier scored with all its values, in the classifier's order (the call first), so the runner-up and the
        /// margin are there after a reopen as they were when the cells were classified. A project saved before the
        /// per-class values were stored gives the call alone, as it was saved; nothing is written to the file here.
        /// </summary>
        public async Task<Dictionary<string, CellTypePredictionResult>> LoadCellTypeClassificationsAsync()
        {
            return await WithConnectionAsync(async connection =>
            {
                var columns = await ColumnsAsync(connection, "raw_file_cell_type_classifications");
                bool hasCallValues = columns.Contains("marker_coverage") && columns.Contains("key_marker_adjustment") && columns.Contains("prior_adjustment");
                bool hasDecisionMargin = columns.Contains("decision_margin");
                bool hasMarginPercentile = columns.Contains("margin_percentile");
                bool hasInputFingerprint = columns.Contains("input_fingerprint");
                bool hasParameters = columns.Contains("parameters");
                bool hasMissingValues = columns.Contains("missing_values");
                bool hasTime = columns.Contains("classified_at");
                var scoreColumns = await ColumnsAsync(connection, ClassScoresTable);
                bool hasClassScores = scoreColumns.Count > 0;
                // The passes of a project share a few parameter texts, so each is read once.
                var calculations = new Dictionary<string, int>(StringComparer.Ordinal);
                int CalculationOf(string? parameters)
                {
                    if (!calculations.TryGetValue(parameters ?? "", out int version))
                        calculations[parameters ?? ""] = version = ClassificationParameters.CalculationOf(parameters);
                    return version;
                }

                // A duplicate run name would make a bare ToDictionary throw, and this runs during project load - one
                // duplicate row aborted the whole load with an opaque exception. Duplicates should not exist (the
                // schema now has a uniqueness index where it can), but the load must not be the thing that dies if
                // they do: keep the first row per run and carry on.
                var predictions = new Dictionary<string, CellTypePredictionResult>();
                var runOfId = new Dictionary<long, string>();
                using (var command = connection.CreateCommand())
                {
                    command.CommandText = $@"
                        SELECT rf.raw_file_name, c.predicted_cell_type,
                            c.composite_score, c.spearman_correlation,
                            c.specificity_score, c.hypergeometric_pvalue,
                            c.confidence, c.scorer_method, c.raw_file_id
                            {(hasCallValues ? ", c.marker_coverage, c.key_marker_adjustment, c.prior_adjustment" : ", NULL, NULL, NULL")}
                            {(hasDecisionMargin ? ", c.decision_margin" : ", NULL")}
                            {(hasMarginPercentile ? ", c.margin_percentile" : ", NULL")}
                            {(hasInputFingerprint ? ", c.input_fingerprint" : ", NULL")}
                            {(hasParameters ? ", c.parameters" : ", NULL")}
                            {(hasMissingValues ? ", c.missing_values" : ", NULL")}
                            {(hasTime ? ", c.classified_at" : ", NULL")}
                        FROM raw_file_cell_type_classifications c
                        JOIN raw_files rf ON c.raw_file_id = rf.raw_file_id";
                    using var reader = await command.ExecuteReaderAsync();
                    while (await reader.ReadAsync())
                    {
                        string run = reader.GetString(0);
                        if (predictions.ContainsKey(run)) continue;
                        string? cellType = reader.GetString(1);
                        if (cellType.Length == 0) cellType = null;   // a run stored without a call
                        string[] missing = reader.IsDBNull(16) ? [] : reader.GetString(16).Split(',');
                        double Stored(int i, string column) => missing.Contains(column) ? double.NaN : reader.GetDouble(i);
                        var topScore = new CellTypeScore
                        {
                            CompositeScore = Stored(2, "composite_score"),
                            SpearmanCorrelation = Stored(3, "spearman_correlation"),
                            SpecificityScore = Stored(4, "specificity_score"),
                            HypergeometricPValue = Stored(5, "hypergeometric_pvalue"),
                        };
                        if (hasCallValues)
                        {
                            // NULL: the method does not compute the value.
                            topScore.MarkerCoverage = reader.IsDBNull(9) ? double.NaN : reader.GetDouble(9);
                            topScore.KeyMarkerAdjustment = reader.IsDBNull(10) ? double.NaN : reader.GetDouble(10);
                            topScore.PriorAdjustment = reader.IsDBNull(11) ? double.NaN : reader.GetDouble(11);
                        }
                        predictions[run] = new CellTypePredictionResult
                        {
                            TopCellType = cellType,
                            TopScore = cellType == null ? null : topScore,
                            Confidence = Stored(6, "confidence"),
                            ScorerMethod = reader.IsDBNull(7) ? "Standard" : reader.GetString(7),
                            DecisionMargin = reader.IsDBNull(12) ? double.NaN : reader.GetDouble(12),
                            MarginPercentile = reader.IsDBNull(13) ? double.NaN : reader.GetDouble(13),
                            InputFingerprint = reader.IsDBNull(14) ? null : reader.GetString(14),
                            CalculationVersion = CalculationOf(reader.IsDBNull(15) ? null : reader.GetString(15)),
                            Parameters = reader.IsDBNull(15) ? null : reader.GetString(15),
                            ClassifiedAt = !reader.IsDBNull(17) && DateTime.TryParse(reader.GetString(17), System.Globalization.CultureInfo.InvariantCulture,
                                System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal, out var made) ? made : null,
                            Scores = cellType == null ? new Dictionary<string, CellTypeScore>() : new Dictionary<string, CellTypeScore> { { cellType, topScore } }
                        };
                        runOfId[reader.GetInt64(8)] = run;
                    }
                }
                if (!hasClassScores || predictions.Count == 0) return predictions;

                var classScores = new Dictionary<long, Dictionary<string, CellTypeScore>>();
                using (var command = connection.CreateCommand())
                {
                    command.CommandText = $@"
                        SELECT raw_file_id, cell_type, composite_score, spearman_correlation, specificity_score, hypergeometric_pvalue,
                               marker_coverage, key_marker_adjustment, prior_adjustment, signature_rank, auroc, detection_log_likelihood,
                               {(scoreColumns.Contains("minus_log10_pvalue") ? "minus_log10_pvalue" : "NULL")}
                        FROM {ClassScoresTable}
                        ORDER BY raw_file_id, score_rank";
                    using var reader = await command.ExecuteReaderAsync();
                    while (await reader.ReadAsync())
                    {
                        long id = reader.GetInt64(0);
                        if (!runOfId.TryGetValue(id, out string run)) continue;   // no call for this run
                        if (!classScores.TryGetValue(id, out var scores)) classScores[id] = scores = new Dictionary<string, CellTypeScore>();
                        double Value(int i) => reader.IsDBNull(i) ? double.NaN : reader.GetDouble(i);
                        var score = new CellTypeScore
                        {
                            CompositeScore = Value(2),
                            SpearmanCorrelation = Value(3),
                            SpecificityScore = Value(4),
                            HypergeometricPValue = Value(5),
                            MinusLog10PValue = Value(12),
                            MarkerCoverage = Value(6),
                            KeyMarkerAdjustment = Value(7),
                            PriorAdjustment = Value(8),
                        };
                        // QScore stores its four channels: the profile correlation (also its SpearmanCorrelation) and three more.
                        if (string.Equals(predictions[run].ScorerMethod, "Quantitative", StringComparison.OrdinalIgnoreCase))
                            score.Channels = new[] { score.SpearmanCorrelation, Value(9), Value(10), Value(11) };
                        scores.TryAdd(reader.GetString(1), score);
                    }
                }

                foreach (var (id, scores) in classScores)
                {
                    var result = predictions[runOfId[id]];
                    if (result.TopCellType == null)
                    {
                        result.Scores = scores;   // no call: the classes are kept as listed, none of them called
                        continue;
                    }
                    // Only a complete set replaces the call alone: it must hold the stored call, or for an Unassigned cell
                    // the class it resembles most (listed first).
                    if (!scores.TryGetValue(result.TopCellType, out var top))
                    {
                        if (!string.Equals(result.TopCellType, CellTypePredictionResult.Unassigned, StringComparison.OrdinalIgnoreCase)
                            || scores.Count == 0)
                            continue;
                        top = scores.Values.First();
                    }
                    result.Scores = scores;
                    result.TopScore = top;
                }

                // The Profile method's per-marker lines, when the project has them.
                bool hasMarkerTerms;
                using (var exists = connection.CreateCommand())
                {
                    exists.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = @name";
                    exists.Parameters.AddWithValue("@name", MarkerTermsTable);
                    hasMarkerTerms = Convert.ToInt64(await exists.ExecuteScalarAsync()) > 0;
                }
                if (!hasMarkerTerms) return predictions;
                var terms = new Dictionary<long, List<MarkerTerm>>();
                using (var command = connection.CreateCommand())
                {
                    command.CommandText = $@"
                        SELECT raw_file_id, cell_type, gene, direction, strength, outcome,
                               cell_percentile, declared_class_percentile, other_class_percentile, margin_share, contribution
                        FROM {MarkerTermsTable}
                        ORDER BY raw_file_id, term_rank";
                    using var reader = await command.ExecuteReaderAsync();
                    while (await reader.ReadAsync())
                    {
                        long id = reader.GetInt64(0);
                        if (!runOfId.ContainsKey(id)) continue;
                        double Value(int i) => reader.IsDBNull(i) ? double.NaN : reader.GetDouble(i);
                        var marker = new MarkerDeclaration(reader.GetString(2), reader.GetString(1),
                            Enum.TryParse(reader.GetString(3), out MarkerDirection direction) ? direction : MarkerDirection.High,
                            Enum.TryParse(reader.GetString(4), out MarkerStrength strength) ? strength : MarkerStrength.Normal);
                        var outcome = Enum.TryParse(reader.GetString(5), out MarkerOutcome o) && Enum.IsDefined(o) ? o : MarkerOutcome.Unknown;
                        if (!terms.TryGetValue(id, out var list)) terms[id] = list = new List<MarkerTerm>();
                        list.Add(new MarkerTerm(marker, outcome, Value(6), Value(7), Value(8), Value(9), Value(10)));
                    }
                }
                foreach (var (id, list) in terms)
                    predictions[runOfId[id]].MarkerTerms = list;
                return predictions;
            });
        }

        /// <summary>
        /// Deletes every stored classification of the project, with its per-class values
        /// </summary>
        public async Task DeleteAllCellTypeClassificationsAsync()
        {
            await WithConnectionAsync(async connection =>
            {
                await EnsureStoredResultSchemaAsync(connection);
                using var transaction = connection.BeginTransaction();
                await EarlierCallsService.KeepAsync(connection, Array.Empty<long>(), null, null);
                using (var command = connection.CreateCommand())
                {
                    command.Transaction = transaction;
                    command.CommandText = DeleteStatement(Array.Empty<long>());
                    await command.ExecuteNonQueryAsync();
                }
                transaction.Commit();
            });
        }

        /// <summary>
        /// The statement that deletes every stored classification (call, per-class values, marker terms) but those of
        /// the runs <paramref name="keptIds"/> (raw file ids).
        /// </summary>
        private static string DeleteStatement(IReadOnlyCollection<long> keptIds)
        {
            // Integer ids only, so they are written into the statement as they are.
            string notKept = keptIds.Count == 0
                ? ""
                : $" WHERE raw_file_id NOT IN ({string.Join(",", keptIds.Select(id => id.ToString(System.Globalization.CultureInfo.InvariantCulture)))})";
            return $"DELETE FROM {ClassScoresTable}{notKept}; DELETE FROM {MarkerTermsTable}{notKept}; " +
                   $"DELETE FROM raw_file_cell_type_classifications{notKept};";
        }

        /// <summary>
        /// The protein groups the project marks as contaminants (Apply Contaminants), which no classifier reads: the
        /// profile classifier and the marker panels take their input from the same list. Empty when the project has none,
        /// or has no contaminant table yet; nothing is written to the file.
        /// </summary>
        public async Task<HashSet<string>> GetAppliedContaminantsAsync()
        {
            var contaminants = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var tables = await QueryAsync(
                "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'protein_contaminants'",
                reader => reader.GetInt64(0));
            if (tables.FirstOrDefault() == 0) return contaminants;
            foreach (var group in await QueryAsync("SELECT protein_group FROM protein_contaminants", reader => reader.GetString(0)))
                contaminants.Add(group);
            return contaminants;
        }

        /// <summary>
        /// The method each stored classification row names, one pair per row (run name, method as written; null for a
        /// NULL column). An older project can hold two rows for one name (two registered ids): both are listed.
        /// </summary>
        public async Task<List<KeyValuePair<string, string>>> GetStoredRunMethodsAsync()
        {
            var rows = await QueryAsync(
                @"SELECT rf.raw_file_name, c.scorer_method FROM raw_file_cell_type_classifications c
                  JOIN raw_files rf ON rf.raw_file_id = c.raw_file_id",
                reader => new KeyValuePair<string, string>(reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetString(1)));
            return rows.ToList();
        }

        /// <summary>
        /// The classifier method that produced the stored rows ("Standard"/"Quantitative"), or null if none exist.
        /// Legacy rows predate the column and read back as "Standard" via the column default.
        /// </summary>
        public async Task<string> GetStoredScorerMethodAsync()
        {
            var rows = await QueryAsync(
                "SELECT scorer_method FROM raw_file_cell_type_classifications LIMIT 1",
                reader => reader.IsDBNull(0) ? null : reader.GetString(0));
            return rows.FirstOrDefault();
        }
    }
}
