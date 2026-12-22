using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using SCPBrowser.Controls;

namespace SCPBrowser.Services
{
    /// <summary>
    /// What a classification of a project is run with besides the reference: the key markers, the prior weights, the
    /// excluded cell types and whether the key markers are applied.
    /// </summary>
    public sealed class ClassificationSettings
    {
        public Dictionary<string, HashSet<string>> KeyMarkers { get; init; } = new();
        public Dictionary<string, double> PriorWeights { get; init; } = new();
        public HashSet<string> ExcludedCellTypes { get; init; } = new();

        /// <summary>Whether the key markers adjust the scores; true unless the user turned it off.</summary>
        public bool ApplyKeyMarkers { get; init; } = true;

        /// <summary>The key markers a classification passes to the classifier: none when they are not applied.</summary>
        public Dictionary<string, HashSet<string>> MarkersToApply => ApplyKeyMarkers ? KeyMarkers : null;

        /// <summary>
        /// The strength and direction the user set for key markers, by cell type and gene. A key marker not listed is
        /// Normal and expected high.
        /// </summary>
        public Dictionary<string, Dictionary<string, MarkerDeclaration>> MarkerOptions { get; init; } = new();

        /// <summary>The strength and direction of one key marker: what the user set, or Normal and expected high.</summary>
        public MarkerDeclaration Declaration(string cellType, string gene) =>
            MarkerOptions.TryGetValue(cellType, out var genes) && genes.TryGetValue(gene, out var set)
                ? set : new MarkerDeclaration(gene, cellType);

        /// <summary>Every key marker with its strength and direction, by cell type and gene name.</summary>
        public IReadOnlyList<MarkerDeclaration> Declarations() =>
            KeyMarkers.OrderBy(kv => kv.Key, StringComparer.Ordinal)
                      .SelectMany(kv => kv.Value.OrderBy(g => g, StringComparer.Ordinal).Select(g => Declaration(kv.Key, g)))
                      .ToList();
    }

    /// <summary>
    /// The classification settings of a project, kept in the project file so that every classification of the project
    /// uses them, whether or not the reference browser has been opened in this session: the key markers and prior
    /// weights in their tables, the excluded cell types and the apply-markers flag in the project settings.
    /// </summary>
    public static class ClassificationSettingsStore
    {
        /// <summary>Project setting holding the excluded cell types, a JSON array of names.</summary>
        public const string ExcludedCellTypesSetting = "classification_excluded_cell_types";

        /// <summary>Project setting holding "true" or "false": whether the key markers are applied.</summary>
        public const string ApplyKeyMarkersSetting = "classification_apply_key_markers";

        /// <summary>
        /// Project setting holding "True" while a change of the contaminants or of the negative controls has not been
        /// followed by a classification: the stored calls were made before it.
        /// </summary>
        public const string ReclassifyPendingSetting = "negctrl.ReclassifyPending";

        /// <summary>Table of the strength ("Off", "Normal", "Strong") and direction ("High", "Low") set for key markers.</summary>
        public const string MarkerOptionsTable = "cell_type_key_marker_options";

        /// <summary>
        /// Reads the settings stored in the project. A project that never stored one gets its default; a list of excluded
        /// cell types that cannot be read throws <see cref="UnreadableSettingException"/>, unless
        /// <paramref name="onUnreadable"/> takes it: then none is excluded, and the caller tells the user.
        /// </summary>
        public static async Task<ClassificationSettings> LoadAsync(string projectDbPath, Action<UnreadableSettingException> onUnreadable = null)
        {
            var database = new ProjectDatabaseService(projectDbPath);
            var markers = await database.LoadAllKeyMarkersAsync();
            var priors = await database.LoadAllPriorWeightsAsync();
            string excluded = await database.GetSettingAsync(ExcludedCellTypesSetting, null);
            string apply = await database.GetSettingAsync(ApplyKeyMarkersSetting, null);
            HashSet<string> excludedTypes;
            try { excludedTypes = ReadNames(excluded); }
            catch (UnreadableSettingException ex) when (onUnreadable != null)
            {
                onUnreadable(ex);
                excludedTypes = new HashSet<string>();
            }
            return new ClassificationSettings
            {
                KeyMarkers = markers ?? new Dictionary<string, HashSet<string>>(),
                PriorWeights = priors ?? new Dictionary<string, double>(),
                ExcludedCellTypes = excludedTypes,
                ApplyKeyMarkers = !string.Equals(apply, "false", StringComparison.OrdinalIgnoreCase),
                MarkerOptions = await LoadMarkerOptionsAsync(projectDbPath),
            };
        }

        /// <summary>Stores the strength and direction of one key marker.</summary>
        public static async Task SaveMarkerOptionAsync(string projectDbPath, MarkerDeclaration marker)
        {
            using var connection = new SqliteConnection(DatabaseServiceBase.ConnectionStringFor(projectDbPath));
            await connection.OpenAsync();
            await EnsureMarkerOptionsTableAsync(connection);
            using var command = connection.CreateCommand();
            command.CommandText = $@"INSERT OR REPLACE INTO {MarkerOptionsTable} (cell_type, gene_name, strength, direction)
                                     VALUES (@cellType, @gene, @strength, @direction)";
            command.Parameters.AddWithValue("@cellType", marker.Class);
            command.Parameters.AddWithValue("@gene", marker.Gene);
            command.Parameters.AddWithValue("@strength", marker.Strength.ToString());
            command.Parameters.AddWithValue("@direction", marker.Direction.ToString());
            await command.ExecuteNonQueryAsync();
        }

        private static async Task EnsureMarkerOptionsTableAsync(SqliteConnection connection)
        {
            using var command = connection.CreateCommand();
            command.CommandText = $@"CREATE TABLE IF NOT EXISTS {MarkerOptionsTable} (
                                         cell_type TEXT NOT NULL,
                                         gene_name TEXT NOT NULL COLLATE NOCASE,
                                         strength TEXT NOT NULL,
                                         direction TEXT NOT NULL,
                                         PRIMARY KEY (cell_type, gene_name))";
            await command.ExecuteNonQueryAsync();
        }

        /// <summary>The stored options; a project without the table, or a value that cannot be read, gives Normal and High.</summary>
        private static async Task<Dictionary<string, Dictionary<string, MarkerDeclaration>>> LoadMarkerOptionsAsync(string projectDbPath)
        {
            var options = new Dictionary<string, Dictionary<string, MarkerDeclaration>>();
            using var connection = new SqliteConnection(DatabaseServiceBase.ConnectionStringFor(projectDbPath));
            await connection.OpenAsync();
            using (var exists = connection.CreateCommand())
            {
                exists.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = @name";
                exists.Parameters.AddWithValue("@name", MarkerOptionsTable);
                if (Convert.ToInt64(await exists.ExecuteScalarAsync()) == 0) return options;
            }
            using var command = connection.CreateCommand();
            command.CommandText = $"SELECT cell_type, gene_name, strength, direction FROM {MarkerOptionsTable}";
            using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                string cellType = reader.GetString(0), gene = reader.GetString(1);
                var strength = Enum.TryParse(reader.GetString(2), out MarkerStrength s) ? s : MarkerStrength.Normal;
                var direction = Enum.TryParse(reader.GetString(3), out MarkerDirection d) ? d : MarkerDirection.High;
                if (!options.TryGetValue(cellType, out var genes))
                    options[cellType] = genes = new Dictionary<string, MarkerDeclaration>(GeneNameUtility.Comparer);
                genes[gene] = new MarkerDeclaration(gene, cellType, direction, strength);
            }
            return options;
        }

        /// <summary>
        /// The settings a classification of the project uses now: those the reference browser shows when it holds this
        /// project (they include an edit whose save may still be on its way), otherwise those stored in the project.
        /// </summary>
        public static async Task<ClassificationSettings> CurrentAsync(string projectDbPath, OmicBrowserControl browser)
        {
            if (browser != null && browser.Holds(projectDbPath))
                return browser.CurrentSettings();
            return string.IsNullOrEmpty(projectDbPath) ? new ClassificationSettings() : await LoadAsync(projectDbPath);
        }

        public static Task SaveExcludedCellTypesAsync(string projectDbPath, IEnumerable<string> excluded) =>
            new ProjectDatabaseService(projectDbPath).SetSettingAsync(ExcludedCellTypesSetting,
                JsonSerializer.Serialize((excluded ?? Enumerable.Empty<string>()).Where(n => n != null).Distinct()
                                                                                  .OrderBy(n => n, StringComparer.Ordinal)));

        public static Task SaveApplyKeyMarkersAsync(string projectDbPath, bool apply) =>
            new ProjectDatabaseService(projectDbPath).SetSettingAsync(ApplyKeyMarkersSetting, apply ? "true" : "false");

        private static HashSet<string> ReadNames(string json)
        {
            var names = new HashSet<string>();
            if (string.IsNullOrWhiteSpace(json)) return names;
            try
            {
                foreach (string name in JsonSerializer.Deserialize<string[]>(json) ?? Array.Empty<string>())
                    if (name != null) names.Add(name);
            }
            catch (JsonException ex)
            {
                throw new UnreadableSettingException("The list of cell types left out of the classification, stored in this project,", ex);
            }
            return names;
        }
    }
}
