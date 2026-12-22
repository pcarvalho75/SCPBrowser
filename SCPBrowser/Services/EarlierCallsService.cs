using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;

namespace SCPBrowser.Services
{
    /// <summary>One set of cell-type calls a later classification replaced, as the project keeps it.</summary>
    /// <param name="KeptAt">When it was replaced (UTC).</param>
    /// <param name="Method">The method of its calls, as stored.</param>
    /// <param name="Calls">The number of cells it covers.</param>
    /// <param name="ClassifiedAt">When its calls were made (the latest of them, UTC); null when not known.</param>
    /// <param name="Changed">The number of its cells whose call is another one in the project now, or that have none now.</param>
    public sealed record EarlierCallSet(long Id, DateTime KeptAt, string Method, int Calls, DateTime? ClassifiedAt, int Changed)
    {
        public string KeptOn => KeptAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
        public string MadeOn => ClassifiedAt?.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) ?? "not recorded";
        public string MethodName => string.Equals(Method, MarkerClassificationService.MarkerScorerMethod, StringComparison.OrdinalIgnoreCase)
            ? "Marker classes" : ClassifierMethods.DisplayName(Method);
        public string Difference => $"{Changed.ToString(CultureInfo.InvariantCulture)} of {Calls.ToString(CultureInfo.InvariantCulture)}";
    }

    /// <summary>
    /// The cell-type calls a new classification replaced, kept in the project file so that the user can compare them with
    /// the present ones or go back to them. A set is a complete copy of the stored rows (each call, its per-class values and
    /// its marker terms) under the run names, made in the transaction that replaces them: either both happen or neither.
    /// Nothing is ever dropped from here but by the user (<see cref="DeleteAsync"/>).
    /// </summary>
    public sealed class EarlierCallsService : DatabaseServiceBase
    {
        public EarlierCallsService(string projectDbPath) : base(projectDbPath) { }

        private const string Sets = "earlier_cell_type_call_sets";
        private const string Calls = "raw_file_cell_type_classifications";

        /// <summary>Each table of stored classification values and the table that keeps its earlier rows.</summary>
        private static readonly (string Source, string Kept)[] Tables =
        {
            (Calls, "earlier_cell_type_calls"),
            (CellTypeClassificationService.ClassScoresTable, "earlier_cell_type_class_scores"),
            (CellTypeClassificationService.MarkerTermsTable, "earlier_cell_type_marker_terms"),
        };

        private const string KeptCalls = "earlier_cell_type_calls";

        /// <summary>
        /// Copies the stored calls about to be deleted, on the connection's transaction. Nothing is copied when there are
        /// none, or when <paramref name="replacement"/> makes every one of them again (the same class, confidence and method):
        /// then nothing is lost.
        /// </summary>
        /// <param name="staying">Raw file ids whose stored call is not deleted.</param>
        /// <param name="replacement">The calls that take their place, by run name; null when they are only deleted.</param>
        /// <param name="replacementMethod">The method of those calls.</param>
        /// <param name="replacementParameters">The parameters about to be stored on those calls.</param>
        internal static async Task KeepAsync(SqliteConnection connection, IReadOnlyCollection<long> staying,
            IReadOnlyDictionary<string, CellTypePredictionResult> replacement, string replacementMethod, string replacementParameters = null)
        {
            var sourceColumns = await ColumnsAsync(connection, Calls);
            if (sourceColumns.Count == 0) return;
            string ReadColumn(string name) => sourceColumns.ContainsKey(name) ? "c." + name : "NULL";
            var retained = staying.ToHashSet();

            int count = 0;
            bool lost = replacement == null;
            string method = null, classifiedAt = null;
            using (var rows = connection.CreateCommand())
            {
                rows.CommandText = $@"SELECT rf.raw_file_name, c.predicted_cell_type, c.confidence, {ReadColumn("scorer_method")}, {ReadColumn("classified_at")},
                                             c.raw_file_id, {ReadColumn("input_fingerprint")}, {ReadColumn("parameters")}
                                      FROM {Calls} c JOIN raw_files rf ON rf.raw_file_id = c.raw_file_id";
                using var reader = await rows.ExecuteReaderAsync();
                while (await reader.ReadAsync())
                {
                    count++;
                    string rowMethod = reader.IsDBNull(3) ? "Standard" : reader.GetString(3);
                    method ??= rowMethod;
                    string at = reader.IsDBNull(4) ? null : reader.GetString(4);
                    if (string.CompareOrdinal(at, classifiedAt) > 0) classifiedAt = at;
                    if (retained.Contains(reader.GetInt64(5))) continue;
                    lost = lost || !replacement.TryGetValue(reader.GetString(0), out var now)
                           || !string.Equals(now.TopCellType ?? "", reader.GetString(1), StringComparison.Ordinal)
                           || (double.IsNaN(now.Confidence) ? 0.0 : now.Confidence) != reader.GetDouble(2)
                           || !string.Equals(now.InputFingerprint, reader.IsDBNull(6) ? null : reader.GetString(6), StringComparison.Ordinal)
                           || !string.Equals(replacementParameters, reader.IsDBNull(7) ? null : reader.GetString(7), StringComparison.Ordinal)
                           || !string.Equals(rowMethod, replacementMethod, StringComparison.OrdinalIgnoreCase);
                }
            }
            if (count == 0 || !lost) return;

            await ExecuteAsync(connection, $@"CREATE TABLE IF NOT EXISTS {Sets} (
                set_id INTEGER PRIMARY KEY AUTOINCREMENT, kept_at TEXT NOT NULL, method TEXT, classified_at TEXT)");
            long set;
            using (var insert = connection.CreateCommand())
            {
                insert.CommandText = $"INSERT INTO {Sets} (kept_at, method, classified_at) VALUES (@at, @method, @classified); SELECT last_insert_rowid();";
                insert.Parameters.AddWithValue("@at", DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture));
                insert.Parameters.AddWithValue("@method", (object)method ?? DBNull.Value);
                insert.Parameters.AddWithValue("@classified", (object)classifiedAt ?? DBNull.Value);
                set = Convert.ToInt64(await insert.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
            }
            foreach (var (source, kept) in Tables)
            {
                // The columns of the file at hand: an older one has fewer, and a later program may add some.
                var columns = await ColumnsAsync(connection, source);
                if (columns.Count == 0) continue;
                await ExecuteAsync(connection, $"CREATE TABLE IF NOT EXISTS {kept} (set_id INTEGER NOT NULL, run_name TEXT NOT NULL)");
                var has = await ColumnsAsync(connection, kept);
                foreach (var (name, type) in columns.Where(c => !has.ContainsKey(c.Key)))
                    await ExecuteAsync(connection, $"ALTER TABLE {kept} ADD COLUMN {name} {type}");
                string list = string.Join(", ", columns.Keys);
                await ExecuteAsync(connection, $@"INSERT INTO {kept} (set_id, run_name, {list})
                    SELECT {set.ToString(CultureInfo.InvariantCulture)}, rf.raw_file_name, {string.Join(", ", columns.Keys.Select(c => "c." + c))}
                    FROM {source} c JOIN raw_files rf ON rf.raw_file_id = c.raw_file_id");
            }
        }

        /// <summary>The kept sets, the latest first; none in a project no call of which was ever replaced.</summary>
        public async Task<List<EarlierCallSet>> ListAsync()
        {
            return await WithConnectionAsync(async connection =>
            {
                var sets = new List<EarlierCallSet>();
                if ((await ColumnsAsync(connection, Sets)).Count == 0) return sets;
                using var command = connection.CreateCommand();
                command.CommandText = $@"
                    SELECT s.set_id, s.kept_at, s.method, s.classified_at, COUNT(k.run_name),
                           SUM(CASE WHEN now.call IS NULL OR now.call <> k.predicted_cell_type THEN 1 ELSE 0 END)
                    FROM {Sets} s JOIN {KeptCalls} k ON k.set_id = s.set_id
                    LEFT JOIN (SELECT rf.raw_file_name AS run, MIN(c.predicted_cell_type) AS call
                               FROM {Calls} c JOIN raw_files rf ON rf.raw_file_id = c.raw_file_id GROUP BY rf.raw_file_name) now ON now.run = k.run_name
                    GROUP BY s.set_id ORDER BY s.set_id DESC";
                using var reader = await command.ExecuteReaderAsync();
                while (await reader.ReadAsync())
                    sets.Add(new EarlierCallSet(reader.GetInt64(0), Time(reader.GetString(1)) ?? default, reader.IsDBNull(2) ? "Standard" : reader.GetString(2),
                        reader.GetInt32(4), Time(reader.IsDBNull(3) ? null : reader.GetString(3)), reader.GetInt32(5)));
                return sets;
            });
        }

        /// <summary>
        /// Puts a kept set back as the project's calls, for the runs the project still has, and takes it out of the kept
        /// ones; the calls it replaces are kept in its place. A profile method's set also makes that method the project's.
        /// </summary>
        public async Task RestoreAsync(long set)
        {
            string id = set.ToString(CultureInfo.InvariantCulture);
            await WithConnectionAsync(async connection =>
            {
                await CellTypeClassificationService.EnsureStoredResultSchemaAsync(connection);
                using var transaction = connection.BeginTransaction();
                if ((await ColumnsAsync(connection, Sets)).Count == 0)
                    throw new InvalidOperationException("This earlier set is no longer in the project.");
                string method;
                using (var read = connection.CreateCommand())
                {
                    read.CommandText = $"SELECT COALESCE(method, 'Standard') FROM {Sets} WHERE set_id = {id}";
                    method = await read.ExecuteScalarAsync() as string
                        ?? throw new InvalidOperationException("This earlier set is no longer in the project.");
                }
                await KeepAsync(connection, Array.Empty<long>(), null, null);
                foreach (var (source, _) in Tables)
                    await ExecuteAsync(connection, $"DELETE FROM {source}");
                foreach (var (source, kept) in Tables)
                {
                    var has = await ColumnsAsync(connection, kept);
                    // The ids are those the runs have now; the row's own id is given anew.
                    var columns = (await ColumnsAsync(connection, source)).Keys
                        .Where(c => has.ContainsKey(c) && c != "raw_file_id" && c != "classification_id").ToList();
                    if (columns.Count == 0) continue;
                    await ExecuteAsync(connection, $@"INSERT OR IGNORE INTO {source} (raw_file_id, {string.Join(", ", columns)})
                        SELECT rf.raw_file_id, {string.Join(", ", columns.Select(c => "k." + c))}
                        FROM {kept} k JOIN raw_files rf ON rf.raw_file_name = k.run_name WHERE k.set_id = {id}");
                    await ExecuteAsync(connection, $"DELETE FROM {kept} WHERE set_id = {id}");
                }
                await ExecuteAsync(connection, $"DELETE FROM {Sets} WHERE set_id = {id}");
                if (ClassifierMethods.Normalize(method, null) is string known)
                {
                    using var setting = connection.CreateCommand();
                    setting.CommandText = """
                        INSERT INTO project_settings (setting_key, setting_value, updated_at) VALUES (@key, @value, @timestamp)
                        ON CONFLICT(setting_key) DO UPDATE SET setting_value = excluded.setting_value, updated_at = excluded.updated_at
                        """;
                    setting.Parameters.AddWithValue("@key", ProjectClassificationMethod.Setting);
                    setting.Parameters.AddWithValue("@value", known);
                    setting.Parameters.AddWithValue("@timestamp", DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture));
                    await setting.ExecuteNonQueryAsync();
                }
                transaction.Commit();
            });
        }

        /// <summary>Deletes one kept set for good.</summary>
        public async Task DeleteAsync(long set)
        {
            await WithConnectionAsync(async connection =>
            {
                using var transaction = connection.BeginTransaction();
                foreach (string table in Tables.Select(t => t.Kept).Append(Sets))
                    if ((await ColumnsAsync(connection, table)).Count > 0)
                        await ExecuteAsync(connection, $"DELETE FROM {table} WHERE set_id = {set.ToString(CultureInfo.InvariantCulture)}");
                transaction.Commit();
            });
        }

        /// <summary>
        /// Writes a kept set beside the present calls, one line per run in name order: both calls, both confidences and
        /// whether the class changed (tab-separated, invariant numbers).
        /// </summary>
        public async Task ExportComparisonAsync(long set, string path)
        {
            var lines = await WithConnectionAsync(async connection =>
            {
                var rows = new List<string>();
                using var command = connection.CreateCommand();
                command.CommandText = $@"
                    SELECT k.run_name, rf.biological_condition, k.predicted_cell_type, k.confidence, k.scorer_method, k.classified_at,
                           c.predicted_cell_type, c.confidence, c.scorer_method, c.classified_at
                    FROM {KeptCalls} k LEFT JOIN raw_files rf ON rf.raw_file_name = k.run_name
                    LEFT JOIN {Calls} c ON c.raw_file_id = rf.raw_file_id
                    WHERE k.set_id = {set.ToString(CultureInfo.InvariantCulture)} ORDER BY k.run_name";
                using var reader = await command.ExecuteReaderAsync();
                string Text(int i) => reader.IsDBNull(i) ? "" : reader.GetValue(i) is double d ? d.ToString("R", CultureInfo.InvariantCulture)
                    : reader.GetValue(i).ToString().Replace('\t', ' ').Replace('\n', ' ').Replace('\r', ' ');
                while (await reader.ReadAsync())
                    rows.Add(string.Join("\t", Enumerable.Range(0, 10).Select(Text)) + "\t" + (Text(2) == Text(6) ? "no" : "yes"));
                return rows;
            });
            await File.WriteAllTextAsync(path, "Run\tCondition\tEarlierCall\tEarlierConfidence\tEarlierMethod\tEarlierMadeAt\t" +
                "PresentCall\tPresentConfidence\tPresentMethod\tPresentMadeAt\tChanged" + Environment.NewLine +
                string.Concat(lines.Select(l => l + Environment.NewLine)), new UTF8Encoding(false));
        }

        private static DateTime? Time(string text) =>
            DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var time) ? time : null;

        private static async Task ExecuteAsync(SqliteConnection connection, string sql)
        {
            using var command = connection.CreateCommand();
            command.CommandText = sql;
            await command.ExecuteNonQueryAsync();
        }

        /// <summary>The columns of a table with their types, in order; none when there is no such table.</summary>
        private static async Task<Dictionary<string, string>> ColumnsAsync(SqliteConnection connection, string table)
        {
            var columns = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            using var info = connection.CreateCommand();
            info.CommandText = $"PRAGMA table_info({table})";
            using var reader = await info.ExecuteReaderAsync();
            while (await reader.ReadAsync()) columns[reader.GetString(1)] = reader.GetString(2);
            return columns;
        }
    }
}
