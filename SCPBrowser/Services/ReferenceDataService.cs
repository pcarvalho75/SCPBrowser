using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;

namespace SCPBrowser.Services
{
    /// <summary>
    /// Service for managing reference data (GO annotations and transcriptomic data)
    /// within the project database. No longer creates separate databases - works with
    /// the unified project database created by ProjectDataService.
    /// </summary>
    public class ReferenceDataService
    {
        // ==================== PROTEOMICS REFERENCE (.pref) ====================

        /// <summary>
        /// Loads a proteomics reference from a .pref file and converts it to TranscriptomicDatabase format. Its numbers are
        /// written with a decimal point and its detections are fractions from 0 to 1; a file with any other text in a value
        /// (a decimal comma, "n/a") is refused with the first of them named, never read in part or by another rule. An
        /// empty value is a protein without one in that cell type. The file holds the number of cells of the whole
        /// reference only, so a cell type's own number is stored as not recorded (0).
        /// </summary>
        public async Task<TranscriptomicDatabase> LoadProteomicsReferenceAsync(string prefFilePath, IProgressReporter progress = null)
        {
            if (!File.Exists(prefFilePath))
                throw new FileNotFoundException("Proteomics reference file not found", prefFilePath);

            progress?.ReportMessage($"Loading proteomics reference from {Path.GetFileName(prefFilePath)}...");

            var database = new TranscriptomicDatabase();
            var metadata = new Dictionary<string, string>();
            // Rows are keyed with the shared gene-name comparer: two spellings of one gene are one row, and the row
            // read last is kept, as for an exact duplicate.
            var expressionMatrix = new Dictionary<string, Dictionary<string, double>>(GeneNameUtility.Comparer);
            var detectionMatrix = new Dictionary<string, Dictionary<string, double>>(GeneNameUtility.Comparer);
            var cellTypes = new List<string>();
            var missingDetectionExamples = new List<string>();
            int missingDetectionCount = 0;
            var unreadable = new List<string>();    // the first values that are not numbers of this format
            int unreadableCount = 0;

            string currentSection = null;

            var lines = await Task.Run(() => File.ReadAllLines(prefFilePath));

            // The values of one row by cell type; what is no number, or no fraction in the detection section, is noted.
            Dictionary<string, double> ReadRow(string[] columns, int lineNumber, bool fraction)
            {
                var row = new Dictionary<string, double>();
                for (int i = 1; i < columns.Length && i <= cellTypes.Count; i++)
                {
                    string text = columns[i].Trim();
                    if (text.Length == 0)
                        continue;
                    if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double value) && double.IsFinite(value)
                        && (!fraction || value is >= 0 and <= 1))
                        row[cellTypes[i - 1]] = value;
                    else if (++unreadableCount <= 5)
                        unreadable.Add($"line {lineNumber}, {columns[0]} in {cellTypes[i - 1]}: \"{text}\"");
                }
                return row;
            }

            for (int number = 1; number <= lines.Length; number++)
            {
                var line = lines[number - 1];
                if (string.IsNullOrWhiteSpace(line))
                    continue;

                // Parse metadata headers
                if (line.StartsWith("##"))
                {
                    if (line.StartsWith("##SECTION:"))
                    {
                        currentSection = line.Substring(10).Trim();
                        continue;
                    }

                    if (line.Contains(":"))
                    {
                        var parts = line.Substring(2).Split(new[] { ':' }, 2);
                        if (parts.Length == 2)
                        {
                            metadata[parts[0].Trim()] = parts[1].Trim();
                        }
                    }
                    continue;
                }

                // Parse data sections
                var columns = line.Split('\t');
                if (columns.Length < 2)
                    continue;

                // Header row; the later section repeats it
                if (columns[0] == "Protein")
                {
                    // Up to the first empty name: a spreadsheet pads its lines with empty columns.
                    var named = columns.Skip(1).Select(name => name.Trim()).TakeWhile(name => name.Length > 0);
                    if (cellTypes.Count == 0)
                        cellTypes.AddRange(named);
                    else if (currentSection is "EXPRESSION" or "DETECTION" && !named.SequenceEqual(cellTypes))
                        throw new InvalidDataException(
                            $"Proteomics reference '{Path.GetFileName(prefFilePath)}': the {currentSection} section (line {number}) lists " +
                            "other cell types, or in another order, than the first section, so nothing was imported.");
                    continue;
                }

                // Data rows
                var protein = columns[0];

                if (currentSection == "EXPRESSION")
                    expressionMatrix[protein] = ReadRow(columns, number, fraction: false);
                else if (currentSection == "DETECTION")
                    detectionMatrix[protein] = ReadRow(columns, number, fraction: true);
            }

            if (unreadableCount > 0)
                throw new InvalidDataException(
                    $"Proteomics reference '{Path.GetFileName(prefFilePath)}' holds {unreadableCount:N0} value(s) that cannot be read: " +
                    $"{string.Join("; ", unreadable)}{(unreadableCount > unreadable.Count ? "; ..." : "")}. Expression values are " +
                    "numbers with a decimal point (12.53, not 12,53) and detections are fractions from 0 to 1. A spreadsheet that " +
                    "writes decimal commas changes such a file when it saves it. Nothing was imported and the existing reference is unchanged.");

            progress?.ReportMessage($"Building cell type profiles for {cellTypes.Count} cell types, {expressionMatrix.Count} proteins...");

            // Convert to CellTypeProfile format
            foreach (var cellType in cellTypes)
            {
                var profile = new CellTypeProfile
                {
                    CellType = cellType,
                    MedianExpression = new Dictionary<string, double>(GeneNameUtility.Comparer),
                    MeanExpression = new Dictionary<string, double>(GeneNameUtility.Comparer),
                    PercentExpressing = new Dictionary<string, double>(GeneNameUtility.Comparer)
                };

                foreach (var protein in expressionMatrix.Keys)
                {
                    if (expressionMatrix[protein].TryGetValue(cellType, out var expr))
                    {
                        profile.MedianExpression[protein] = expr;
                        profile.MeanExpression[protein] = expr; // Use median as mean for proteomics
                    }

                    if (detectionMatrix.TryGetValue(protein, out var detRow) &&
                        detRow.TryGetValue(cellType, out var detection))
                    {
                        profile.PercentExpressing[protein] = detection * 100; // Convert 0-1 to percentage
                    }
                }

                // An expressed protein with no matching DETECTION entry cannot be stored honestly:
                // percent_expressing is NOT NULL in the schema, and the classifier reads an ABSENT key as
                // "unknown, judge on specificity alone" (CellTypePredictor) while a stored 0.0 silently
                // disqualifies the protein as a marker. A detection fraction cannot be invented, so collect
                // the offenders and reject the file below - before the write path clears the reference.
                foreach (var protein in profile.MedianExpression.Keys)
                {
                    if (!profile.PercentExpressing.ContainsKey(protein))
                    {
                        if (missingDetectionExamples.Count < 5)
                            missingDetectionExamples.Add($"{protein} / {cellType}");
                        missingDetectionCount++;
                    }
                }

                database.CellTypeProfiles[cellType] = profile;

                database.CellTypeMetadata[cellType] = new CellTypeMetadata
                {
                    CellType = cellType,
                    CellCount = CellTypeMetadata.CellsNotRecorded,
                    GenesExpressed = profile.MedianExpression.Count
                };
            }

            if (missingDetectionCount > 0)
            {
                throw new InvalidDataException(
                    $"Proteomics reference '{Path.GetFileName(prefFilePath)}' is incomplete: {missingDetectionCount:N0} " +
                    "protein/cell-type pairs carry an EXPRESSION value but have no matching value under " +
                    $"##SECTION:DETECTION (e.g. {string.Join(", ", missingDetectionExamples)}). Detection fractions " +
                    "cannot be inferred from expression, so nothing was imported and the existing reference is unchanged.");
            }

            if (metadata.TryGetValue("TotalCellsRetained", out var totalCells)
                && int.TryParse(totalCells, NumberStyles.None, CultureInfo.InvariantCulture, out int total) && total > 0)
                database.RecordedTotalCells = total;

            database.IsMarkerPanel = metadata.TryGetValue("MarkerPanel", out var panel) && panel.Equals("TRUE", StringComparison.OrdinalIgnoreCase);

            // Detection was converted to a percentage above. The file does not say how its expression values are
            // scaled, so that scale is judged once here and stored with the reference.
            database.DetectionScale = DetectionScale.Percent;
            database.ExpressionScale = ReferenceScales.GuessExpression(database.CellTypeProfiles.Values);

            progress?.ReportProgress($"Loaded proteomics reference: {database.TotalCellTypes} cell types, {database.TotalGenes} proteins");

            return database;
        }

        /// <summary>
        /// Writes a proteomics reference to the project database
        /// </summary>
        public async Task WriteProteomicsReferenceAsync(
            string databasePath,
            string prefFilePath,
            bool clearExistingData = true,
            IProgressReporter progress = null)
        {
            // Load from .pref file
            var database = await LoadProteomicsReferenceAsync(prefFilePath, progress);

            // Convert to ParsedTranscriptomicData format
            var parsedData = new ParsedTranscriptomicData
            {
                CellTypeProfiles = database.CellTypeProfiles.Values.ToList(),
                CellTypeMetadata = database.CellTypeMetadata.Values.ToList(),
                ExpressionScale = database.ExpressionScale,
                DetectionScale = database.DetectionScale,
                TotalCells = database.RecordedTotalCells,
                IsMarkerPanel = database.IsMarkerPanel,
            };

            // Write to database using existing method
            await WriteTranscriptomicDataAsync(databasePath, parsedData, clearExistingData, progress);
        }

        // ==================== TRANSCRIPTOMIC DATA (CELL TYPE PROFILES) ====================

        /// <summary>
        /// Clears all transcriptomic data (cell type profiles and metadata) from the database
        /// </summary>
        public async Task ClearTranscriptomicDataAsync(string databasePath)
        {
            if (!File.Exists(databasePath))
                return;

            var connectionString = DatabaseServiceBase.ConnectionStringFor(databasePath);

            using (var connection = new SqliteConnection(connectionString))
            {
                await connection.OpenAsync();

                using (var command = connection.CreateCommand())
                {
                    command.CommandText = @"
                        DELETE FROM cell_type_profiles;
                        DELETE FROM cell_type_metadata;
                    " + ReferenceInfoTable + "DELETE FROM reference_info;" + HeldOutTable + "DELETE FROM reference_held_out;";
                    await command.ExecuteNonQueryAsync();
                }


            }
        }

        /// <summary>
        /// Key and value facts about the stored reference (the scales of its numbers). Created on first use, so a
        /// project or reference file made before it existed is read as having no stored scales.
        /// </summary>
        /// <summary>
        /// Deletes the stored cell-type labels (the calls, their class scores and their marker terms), on the connection's
        /// transaction. A table the file does not have is skipped.
        /// </summary>
        private static async Task DeleteStoredClassificationsAsync(SqliteConnection connection)
        {
            foreach (string table in new[]
            {
                CellTypeClassificationService.ClassScoresTable,
                CellTypeClassificationService.MarkerTermsTable,
                "raw_file_cell_type_classifications",
            })
            {
                using var exists = connection.CreateCommand();
                exists.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = @name";
                exists.Parameters.AddWithValue("@name", table);
                if (Convert.ToInt64(await exists.ExecuteScalarAsync()) == 0)
                    continue;
                using var delete = connection.CreateCommand();
                delete.CommandText = $"DELETE FROM {table}";
                await delete.ExecuteNonQueryAsync();
            }
        }

        private const string ReferenceInfoTable =
            "CREATE TABLE IF NOT EXISTS reference_info (key TEXT PRIMARY KEY, value TEXT NOT NULL);";

        /// <summary>
        /// Stores the scales of the reference being written: the producer's when it knows them, otherwise the guess.
        /// Runs inside the caller's transaction, so the scales commit together with the profiles.
        /// </summary>
        private static async Task WriteReferenceScalesAsync(SqliteConnection connection, ParsedTranscriptomicData parsedData)
        {
            var expression = parsedData.ExpressionScale ?? ReferenceScales.GuessExpression(parsedData.CellTypeProfiles);
            var detection = parsedData.DetectionScale ?? ReferenceScales.GuessDetection(parsedData.CellTypeProfiles);

            using var command = connection.CreateCommand();
            command.CommandText = ReferenceInfoTable + @"
                INSERT OR REPLACE INTO reference_info (key, value) VALUES ('expression_scale', @expression);
                INSERT OR REPLACE INTO reference_info (key, value) VALUES ('detection_scale', @detection);";
            command.Parameters.AddWithValue("@expression", ReferenceScales.ToText(expression));
            command.Parameters.AddWithValue("@detection", ReferenceScales.ToText(detection));
            await command.ExecuteNonQueryAsync();

            using var panel = connection.CreateCommand();
            panel.CommandText = parsedData.IsMarkerPanel
                ? "INSERT OR REPLACE INTO reference_info (key, value) VALUES ('marker_panel', '1')"
                : "DELETE FROM reference_info WHERE key = 'marker_panel'";
            await panel.ExecuteNonQueryAsync();

            // The cells of the whole reference, for one that does not say how many each type has.
            using var total = connection.CreateCommand();
            if (parsedData.TotalCells is int cells)
            {
                total.CommandText = "INSERT OR REPLACE INTO reference_info (key, value) VALUES ('total_cells', @cells)";
                total.Parameters.AddWithValue("@cells", PersistedNumber.Write(cells));
            }
            else
                total.CommandText = "DELETE FROM reference_info WHERE key = 'total_cells'";
            await total.ExecuteNonQueryAsync();

            // The runs a reference was built from, so its own scale can be computed from them; a reference given as
            // profiles records none, and must not keep the runs of the reference it replaces.
            using var runs = connection.CreateCommand();
            if (parsedData.SourceRuns is { Count: > 0 } sourceRuns)
            {
                runs.CommandText = "INSERT OR REPLACE INTO reference_info (key, value) VALUES ('source_runs', @runs)";
                runs.Parameters.AddWithValue("@runs", System.Text.Json.JsonSerializer.Serialize(
                    new SortedDictionary<string, string>(sourceRuns, StringComparer.Ordinal)));
            }
            else
                runs.CommandText = "DELETE FROM reference_info WHERE key = 'source_runs'";
            await runs.ExecuteNonQueryAsync();
        }

        private const string HeldOutTable = @"
            CREATE TABLE IF NOT EXISTS reference_held_out (
                run TEXT NOT NULL, cell_type TEXT NOT NULL, margin REAL, own_correlation REAL, call TEXT);";

        /// <summary>Stores the reference's held-out cells in place of any before (none for a reference without a scale).</summary>
        private static async Task WriteHeldOutCellsAsync(SqliteConnection connection, List<HeldOutCell> cells)
        {
            using (var clear = connection.CreateCommand())
            {
                clear.CommandText = HeldOutTable + "DELETE FROM reference_held_out;";
                await clear.ExecuteNonQueryAsync();
            }
            if (cells == null || cells.Count == 0) return;

            using var insert = connection.CreateCommand();
            insert.CommandText = "INSERT INTO reference_held_out (run, cell_type, margin, own_correlation, call) VALUES (@run, @class, @margin, @own, @call)";
            var run = insert.Parameters.Add("@run", SqliteType.Text);
            var cls = insert.Parameters.Add("@class", SqliteType.Text);
            var margin = insert.Parameters.Add("@margin", SqliteType.Real);
            var own = insert.Parameters.Add("@own", SqliteType.Real);
            var call = insert.Parameters.Add("@call", SqliteType.Text);
            foreach (var cell in cells)
            {
                run.Value = cell.Run;
                cls.Value = cell.Class;
                margin.Value = double.IsNaN(cell.Margin) ? DBNull.Value : cell.Margin;
                own.Value = double.IsNaN(cell.OwnCorrelation) ? DBNull.Value : cell.OwnCorrelation;
                call.Value = (object)cell.Call ?? DBNull.Value;
                await insert.ExecuteNonQueryAsync();
            }
        }

        /// <summary>The kept held-out cells, in the order stored; null when the reference has none.</summary>
        private static async Task<List<HeldOutCell>> ReadHeldOutCellsAsync(SqliteConnection connection)
        {
            using (var exists = connection.CreateCommand())
            {
                exists.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'reference_held_out'";
                if (Convert.ToInt64(await exists.ExecuteScalarAsync()) == 0) return null;
            }
            var cells = new List<HeldOutCell>();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT run, cell_type, margin, own_correlation, call FROM reference_held_out ORDER BY rowid";
            using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync())
                cells.Add(new HeldOutCell(reader.GetString(0), reader.GetString(1),
                    reader.IsDBNull(2) ? double.NaN : reader.GetDouble(2), reader.IsDBNull(3) ? double.NaN : reader.GetDouble(3),
                    reader.IsDBNull(4) ? null : reader.GetString(4)));
            return cells.Count == 0 ? null : cells;
        }

        /// <summary>The recorded run-to-class map; null when it cannot be read, so the reference counts as given as profiles.</summary>
        private static Dictionary<string, string> ReadSourceRuns(string json)
        {
            try
            {
                var runs = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(json);
                return runs == null || runs.Count == 0 ? null : new Dictionary<string, string>(runs, StringComparer.Ordinal);
            }
            catch (System.Text.Json.JsonException) { return null; }
        }

        /// <summary>Reads the stored scales into <paramref name="database"/>; a reference without them gets the guess.</summary>
        private static async Task ReadReferenceScalesAsync(SqliteConnection connection, TranscriptomicDatabase database)
        {
            string expression = null, detection = null;

            using (var exists = connection.CreateCommand())
            {
                exists.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'reference_info'";
                if (Convert.ToInt64(await exists.ExecuteScalarAsync()) > 0)
                {
                    using var command = connection.CreateCommand();
                    command.CommandText = "SELECT key, value FROM reference_info WHERE key IN ('expression_scale', 'detection_scale', 'source_runs', 'total_cells', 'marker_panel')";
                    using var reader = await command.ExecuteReaderAsync();
                    while (await reader.ReadAsync())
                    {
                        string key = reader.GetString(0);
                        if (key == "expression_scale") expression = reader.GetString(1);
                        else if (key == "detection_scale") detection = reader.GetString(1);
                        else if (key == "marker_panel") database.IsMarkerPanel = reader.GetString(1) == "1";
                        else if (key == "total_cells") database.RecordedTotalCells = PersistedNumber.TryRead(reader.GetString(1), out int cells) ? cells : null;
                        else database.SourceRuns = ReadSourceRuns(reader.GetString(1));
                    }
                }
            }

            database.ExpressionScale = ReferenceScales.ParseExpression(expression)
                ?? ReferenceScales.GuessExpression(database.CellTypeProfiles.Values);
            database.DetectionScale = ReferenceScales.ParseDetection(detection)
                ?? ReferenceScales.GuessDetection(database.CellTypeProfiles.Values);
        }

 
        /// <summary>
        /// Writes cell type profiles to the database
        /// </summary>
        public async Task WriteTranscriptomicDataAsync(
            string databasePath,
            ParsedTranscriptomicData parsedData,
            bool clearExistingData = true,
            IProgressReporter progress = null)
        {
            // A replacement with no cell type, or with types that hold no gene, would leave the project with no reference:
            // refused before anything is cleared.
            if (clearExistingData && (parsedData?.CellTypeProfiles == null || parsedData.CellTypeProfiles.All(p => p.MedianExpression.Count == 0)))
                throw new InvalidDataException(
                    "The reference holds no cell type profile, so nothing was imported: the project's reference and its " +
                    "cell-type labels are unchanged.");

            var connectionString = DatabaseServiceBase.ConnectionStringFor(databasePath);

            using (var connection = new SqliteConnection(connectionString))
            {
                await connection.OpenAsync();

                // Tables are created by ProjectDataService, no need to ensure here

                // Memory-sizing pragmas only. This is the LIVE project database - it also holds every parquet
                // import, classification and cellenONE blob - so synchronous=OFF / journal_mode=MEMORY would
                // stake the whole project on nothing killing the process during the import. The single
                // transaction below is where the bulk-insert speed actually comes from.
                progress?.ReportMessage("Optimizing database for bulk insert...");
                using (var command = connection.CreateCommand())
                {
                    command.CommandText = @"
                        PRAGMA temp_store = MEMORY;
                        PRAGMA cache_size = -64000;
                    ";
                    await command.ExecuteNonQueryAsync();
                }

                // Clear and rewrite inside ONE transaction: if any part of the write fails, the project must
                // not be left with the previous reference deleted and no replacement in its place.
                using (var transaction = connection.BeginTransaction())
                {
                    // Clear existing data if requested
                    if (clearExistingData)
                    {
                        progress?.ReportMessage("Clearing existing transcriptomic data...");
                        using (var command = connection.CreateCommand())
                        {
                            command.CommandText = @"
                                DELETE FROM cell_type_profiles;
                                DELETE FROM cell_type_metadata;
                            " + ReferenceInfoTable + "DELETE FROM reference_info;";
                            await command.ExecuteNonQueryAsync();
                        }
                        // Every stored cell-type label was made with the reference being replaced. They go in this same
                        // transaction: the project never holds the new reference beside labels of the old one, and a
                        // failure anywhere keeps the old reference with its own labels.
                        await DeleteStoredClassificationsAsync(connection);
                        progress?.ReportProgress("Database cleared");
                    }

                    // Write cell type profiles
                    await WriteCellTypeProfilesAsync(connection, parsedData.CellTypeProfiles, progress);

                    // Write cell type metadata
                    await WriteCellTypeMetadataAsync(connection, parsedData.CellTypeMetadata, progress);

                    // Record the scales of the numbers, so no scorer has to guess them from the largest value
                    await WriteReferenceScalesAsync(connection, parsedData);

                    // The reference's own scale replaces the one of the reference before; a reference without one has none.
                    await WriteHeldOutCellsAsync(connection, parsedData.HeldOutCells);

                    await transaction.CommitAsync();
                }

                // No VACUUM: it would rewrite the whole project file (cell images included, often hundreds of
                // megabytes) to reclaim the pages of the previous reference, which SQLite reuses anyway.
                progress?.ReportProgress("Database write complete");
            }
        }

        private async Task WriteCellTypeProfilesAsync(
            SqliteConnection connection,
            List<CellTypeProfile> profiles,
            IProgressReporter progress = null)
        {
            const int batchSize = 1000;
            int totalRecords = profiles.Sum(p => p.MedianExpression.Count);

            progress?.ReportMessage($"Writing {profiles.Count} cell type profiles ({totalRecords:N0} gene-celltype pairs)...");

            int recordsWritten = 0;

            foreach (var profile in profiles)
            {
                var genes = profile.MedianExpression.Keys.ToList();

                for (int i = 0; i < genes.Count; i += batchSize)
                {
                    var batch = genes.Skip(i).Take(batchSize).ToList();

                    // The caller owns the transaction, so a failure part-way through rolls the whole
                    // reference back rather than committing a half-written one.
                    using (var command = connection.CreateCommand())
                    {
                        var valuesClauses = new List<string>();
                        var parameters = new List<SqliteParameter>();

                        for (int j = 0; j < batch.Count; j++)
                        {
                            var gene = batch[j];
                            var paramPrefix = $"@p{j}_";

                            if (!profile.PercentExpressing.TryGetValue(gene, out var percentExpressing))
                            {
                                // percent_expressing is NOT NULL and no stored value can mean "unknown" - the
                                // classifier reads an absent key that way, but a substituted 0.0 would silently
                                // disqualify the gene as a marker. Abort and let the transaction roll back.
                                throw new InvalidDataException(
                                    $"Cell type '{profile.CellType}' has an expression value for '{gene}' but no " +
                                    "percent-expressing value; the reference was not written.");
                            }

                            valuesClauses.Add($"({paramPrefix}cell_type, {paramPrefix}gene_name, {paramPrefix}median, {paramPrefix}mean, {paramPrefix}percent)");

                            parameters.Add(new SqliteParameter($"{paramPrefix}cell_type", profile.CellType));
                            parameters.Add(new SqliteParameter($"{paramPrefix}gene_name", gene));
                            parameters.Add(new SqliteParameter($"{paramPrefix}median", profile.MedianExpression[gene]));
                            parameters.Add(new SqliteParameter($"{paramPrefix}mean", profile.MeanExpression[gene]));
                            parameters.Add(new SqliteParameter($"{paramPrefix}percent", percentExpressing));
                        }

                        command.CommandText = $@"
                            INSERT OR REPLACE INTO cell_type_profiles
                            (cell_type, gene_name, median_expression, mean_expression, percent_expressing)
                            VALUES {string.Join(", ", valuesClauses)}
                        ";

                        command.Parameters.AddRange(parameters.ToArray());
                        await command.ExecuteNonQueryAsync();
                    }

                    recordsWritten += batch.Count;

                    if (recordsWritten % 10000 == 0 || recordsWritten == totalRecords || i + batchSize >= genes.Count)
                    {
                        progress?.ReportProgress($"  {profile.CellType}: {recordsWritten} / {totalRecords} total genes written");
                    }
                }
            }

            progress?.ReportProgress($"Cell type profiles complete: {recordsWritten:N0} total records");
        }

        private async Task WriteCellTypeMetadataAsync(
            SqliteConnection connection,
            List<CellTypeMetadata> metadataList,
            IProgressReporter progress = null)
        {
            progress?.ReportMessage($"Writing metadata for {metadataList.Count} cell types...");

            // The caller owns the transaction - metadata and profiles commit together or not at all.
            using (var command = connection.CreateCommand())
            {
                var valuesClauses = new List<string>();
                var parameters = new List<SqliteParameter>();

                for (int i = 0; i < metadataList.Count; i++)
                {
                    var metadata = metadataList[i];
                    var paramPrefix = $"@m{i}_";

                    valuesClauses.Add($"({paramPrefix}cell_type, {paramPrefix}cell_count, {paramPrefix}genes_expressed, {paramPrefix}age_range, {paramPrefix}batch_info)");

                    parameters.Add(new SqliteParameter($"{paramPrefix}cell_type", metadata.CellType));
                    parameters.Add(new SqliteParameter($"{paramPrefix}cell_count", metadata.CellCount));
                    parameters.Add(new SqliteParameter($"{paramPrefix}genes_expressed", metadata.GenesExpressed));
                    parameters.Add(new SqliteParameter($"{paramPrefix}age_range",
                        string.IsNullOrEmpty(metadata.AgeRange) ? DBNull.Value : metadata.AgeRange));
                    parameters.Add(new SqliteParameter($"{paramPrefix}batch_info",
                        string.IsNullOrEmpty(metadata.BatchInfo) ? DBNull.Value : metadata.BatchInfo));
                }

                command.CommandText = $@"
                    INSERT OR REPLACE INTO cell_type_metadata
                    (cell_type, cell_count, genes_expressed, age_range, batch_info)
                    VALUES {string.Join(", ", valuesClauses)}
                ";

                command.Parameters.AddRange(parameters.ToArray());
                await command.ExecuteNonQueryAsync();
            }

            progress?.ReportProgress("Cell type metadata complete");
        }


        /// <summary>
        /// Loads cell type profiles from the database
        /// </summary>
        public async Task<TranscriptomicDatabase> LoadTranscriptomicDataAsync(string databasePath, IProgressReporter progress = null)
        {
            if (!File.Exists(databasePath))
                throw new FileNotFoundException("Database not found", databasePath);

            var database = new TranscriptomicDatabase();
            var connectionString = DatabaseServiceBase.ConnectionStringFor(databasePath, SqliteOpenMode.ReadOnly);

            using (var connection = new SqliteConnection(connectionString))
            {
                await connection.OpenAsync();

                // One read transaction for every part: profiles, metadata, scales and held-out cells come from one
                // snapshot, so a reference another window writes meanwhile is read whole or not at all. The commands
                // below are created after it begins and are enlisted in it.
                using var snapshot = connection.BeginTransaction(deferred: true);

                // Load cell type metadata first
                progress?.ReportMessage("Loading cell type metadata...");
                using (var command = connection.CreateCommand())
                {
                    command.CommandText = @"
                SELECT cell_type, cell_count, genes_expressed, age_range, batch_info
                FROM cell_type_metadata
            ";

                    using (var reader = await command.ExecuteReaderAsync())
                    {
                        while (await reader.ReadAsync())
                        {
                            var cellType = reader.GetString(0);
                            var metadata = new CellTypeMetadata
                            {
                                CellType = cellType,
                                CellCount = reader.GetInt32(1),
                                GenesExpressed = reader.GetInt32(2),
                                AgeRange = reader.IsDBNull(3) ? null : reader.GetString(3),
                                BatchInfo = reader.IsDBNull(4) ? null : reader.GetString(4)
                            };

                            database.CellTypeMetadata[cellType] = metadata;
                        }
                    }
                }

                progress?.ReportMessage($"Loading cell type profiles for {database.CellTypeMetadata.Count} cell types...");

                // Load cell type profiles
                using (var command = connection.CreateCommand())
                {
                    command.CommandText = @"
                SELECT cell_type, gene_name, median_expression, mean_expression, percent_expressing
                FROM cell_type_profiles
                ORDER BY cell_type, gene_name
            ";

                    using (var reader = await command.ExecuteReaderAsync())
                    {
                        string currentCellType = null;
                        CellTypeProfile currentProfile = null;
                        int recordCount = 0;

                        while (await reader.ReadAsync())
                        {
                            var cellType = reader.GetString(0);
                            var geneName = reader.GetString(1);
                            var medianExpression = reader.GetDouble(2);
                            var meanExpression = reader.GetDouble(3);
                            var percentExpressing = reader.GetDouble(4);

                            // Start a new profile if cell type changed
                            if (cellType != currentCellType)
                            {
                                if (currentProfile != null)
                                {
                                    database.CellTypeProfiles[currentCellType] = currentProfile;
                                }

                                currentCellType = cellType;
                                // Gene names are compared with the shared comparer; two spellings of one gene
                                // become one entry and the row read last is kept, as for an exact duplicate.
                                currentProfile = new CellTypeProfile
                                {
                                    CellType = cellType,
                                    MedianExpression = new Dictionary<string, double>(GeneNameUtility.Comparer),
                                    MeanExpression = new Dictionary<string, double>(GeneNameUtility.Comparer),
                                    PercentExpressing = new Dictionary<string, double>(GeneNameUtility.Comparer),
                                    CellCount = database.CellTypeMetadata.ContainsKey(cellType)
                                        ? database.CellTypeMetadata[cellType].CellCount
                                        : 0
                                };

                                if (recordCount % 5000 == 0 && recordCount > 0)
                                {
                                    progress?.ReportProgress($"Loaded {recordCount:N0} gene expression records...");
                                }
                            }

                            // Add gene expression data to current profile
                            currentProfile.MedianExpression[geneName] = medianExpression;
                            currentProfile.MeanExpression[geneName] = meanExpression;
                            currentProfile.PercentExpressing[geneName] = percentExpressing;

                            recordCount++;
                        }

                        // Don't forget to save the last profile
                        if (currentProfile != null)
                        {
                            database.CellTypeProfiles[currentCellType] = currentProfile;
                        }

                        progress?.ReportProgress($"Loaded {recordCount:N0} total gene expression records");
                    }
                }

                progress?.ReportMessage("Loading the reference's scales...");
                await ReadReferenceScalesAsync(connection, database);
                database.HeldOutCells = await ReadHeldOutCellsAsync(connection);

                progress?.ReportMessage($"Database loaded: {database.TotalCellTypes} cell types, {database.CellsText}, {database.TotalGenes:N0} features");
            }

                        // Return null if no reference profiles have been imported yet (normal initial state)
                        if (database.CellTypeProfiles == null || database.CellTypeProfiles.Count == 0)
                            return null;

                        return database;
                    }

                    // ==================== PROTEOMIC REFERENCE FROM PARQUET ====================

                    /// <summary>
                    /// Builds the profiles as <see cref="BuildProteomicReference(ProteomicsData, Dictionary{string, string})"/>
                    /// does and, from the same values, the reference's own scale for the profile classifier (each
                    /// reference cell scored against the reference built without it), to be kept with the reference. A
                    /// reference of fewer than two classes gets no scale.
                    /// </summary>
                    public ParsedTranscriptomicData BuildProteomicReferenceWithScale(
                        ProteomicsData proteomicsData,
                        Dictionary<string, string> runCellTypeMap)
                    {
                        var parsed = BuildProteomicReference(proteomicsData, runCellTypeMap);
                        if (runCellTypeMap.Values.Distinct(StringComparer.OrdinalIgnoreCase).Count() >= 2)
                            parsed.HeldOutCells = ReferenceScale.FromRuns(proteomicsData, runCellTypeMap, MarkerEvidenceOptions.Default).Cells.ToList();
                        return parsed;
                    }

                    /// <summary>
                    /// Builds CellTypeProfiles from a loaded parquet dataset and a run→cellType label map.
                    /// Uses Log2(intensity + 1) normalization, consistent with the PCA pipeline.
                    /// Gene names are extracted by stripping _HUMAN/_MOUSE suffixes from ProteinToGeneMap.
                    /// </summary>
                    public ParsedTranscriptomicData BuildProteomicReference(
                        ProteomicsData proteomicsData,
                        Dictionary<string, string> runCellTypeMap)
                    {
                        // Step 1: For each run, its gene intensities, built in one pass with the same rules as the
                        // classifiers (a value above zero counts; names that differ only in case are one gene and the
                        // larger value is kept, as for two protein groups of the same gene).
                        return BuildProteomicReference(
                            CellTypeClassificationManager.ExtractGeneAbundances(proteomicsData, runCellTypeMap.Keys),
                            runCellTypeMap);
                    }

                    /// <summary>
                    /// Builds the profiles from per-run gene intensities already extracted (as
                    /// CellTypeClassificationManager.ExtractGeneAbundances gives them) for every run of the map, so one
                    /// extraction can serve many references. Profiles hold log2(intensity + 1).
                    /// </summary>
                    public ParsedTranscriptomicData BuildProteomicReference(
                        IReadOnlyDictionary<string, Dictionary<string, double>> runIntensities,
                        Dictionary<string, string> runCellTypeMap)
                    {
                        var runGeneAbundances = runCellTypeMap.Keys.ToDictionary(run => run, run => runIntensities[run]);

                        // Step 2: Collect all gene names across all runs
                        var allGenes = runGeneAbundances.Values
                            .SelectMany(d => d.Keys)
                            .Distinct(GeneNameUtility.Comparer)
                            .ToList();

                        // Step 3: Group runs by cell type
                        var cellTypeGroups = runCellTypeMap
                            .GroupBy(kv => kv.Value, StringComparer.OrdinalIgnoreCase)
                            .ToDictionary(g => g.Key, g => g.Select(kv => kv.Key).ToList());

                        // Step 4: Build profiles
                        var profiles = new List<CellTypeProfile>();
                        var metadata = new List<CellTypeMetadata>();

                        foreach (var kvp in cellTypeGroups.OrderBy(g => g.Key))
                        {
                            string cellType = kvp.Key;
                            var runs = kvp.Value;

                            var medianDict = new Dictionary<string, double>(GeneNameUtility.Comparer);
                            var meanDict = new Dictionary<string, double>(GeneNameUtility.Comparer);
                            var pctDict = new Dictionary<string, double>(GeneNameUtility.Comparer);

                            foreach (var gene in allGenes)
                            {
                                var detectedValues = new List<double>();
                                int totalRuns = runs.Count;

                                foreach (var run in runs)
                                {
                                    if (runGeneAbundances[run].TryGetValue(gene, out double intensity))
                                        detectedValues.Add(Math.Log2(intensity + 1));
                                }

                                // Skip genes not detected in any run of this cell type
                                // (matches TSV parser behavior — only store expressed genes)
                                if (detectedValues.Count == 0)
                                    continue;

                                double percentExpressing = (detectedValues.Count / (double)totalRuns) * 100.0;
                                pctDict[gene] = percentExpressing;

                                detectedValues.Sort();
                                double median = detectedValues.Count % 2 == 0
                                    ? (detectedValues[detectedValues.Count / 2 - 1] + detectedValues[detectedValues.Count / 2]) / 2.0
                                    : detectedValues[detectedValues.Count / 2];
                                double mean = detectedValues.Average();

                                medianDict[gene] = median;
                                meanDict[gene] = mean;
                            }

                            profiles.Add(new CellTypeProfile
                            {
                                CellType = cellType,
                                CellCount = runs.Count,
                                MedianExpression = medianDict,
                                MeanExpression = meanDict,
                                PercentExpressing = pctDict
                            });

                            metadata.Add(new CellTypeMetadata
                            {
                                CellType = cellType,
                                CellCount = runs.Count,
                                GenesExpressed = medianDict.Count,
                                BatchInfo = "parquet",
                                AgeRange = "",
                                PriorWeight = 1.0
                            });
                        }

                        return new ParsedTranscriptomicData
                        {
                            CellTypeProfiles = profiles,
                            CellTypeMetadata = metadata,
                            // Built here from log2(intensity + 1), with detection as a 0 to 100 percentage.
                            ExpressionScale = ExpressionScale.Log2,
                            DetectionScale = DetectionScale.Percent,
                            SourceRuns = new Dictionary<string, string>(runCellTypeMap, StringComparer.Ordinal)
                        };
                    }



                }
            }