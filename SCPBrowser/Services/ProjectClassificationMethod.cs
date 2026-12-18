using System;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;

namespace SCPBrowser.Services
{
    /// <summary>
    /// The classification method a project uses, resolved one way for every reader: the classifier, the reference
    /// browser's selector, the classifier benchmark, the confidence map and a reclassify that names no method.
    /// The project's classification_method setting wins. Without it, a project keeps the method its stored
    /// classifications were made with (rows older than the method column read Standard, the method that made them, and
    /// rows whose method is blank were made by QScore, the default before Profile). A project
    /// with no classifications, or with marker assignments only (which no profile method made), uses Profile, the
    /// method a new project is also given in its setting when it is created.
    /// </summary>
    public static class ProjectClassificationMethod
    {
        /// <summary>The project setting that holds the method.</summary>
        public const string Setting = "classification_method";

        /// <summary>The method of a project with no setting and no classifications, and the one a new project is given.</summary>
        public const string Default = ClassifierMethods.Profile;

        /// <summary>The method of stored classifications whose method is blank: QScore, the default before Profile.</summary>
        public const string UnnamedStoredMethod = ClassifierMethods.QScore;

        /// <summary>The project's method: its setting, else <see cref="FromStoredAsync"/>.</summary>
        public static async Task<string> ResolveAsync(string projectPath)
        {
            string? setting = await new ProjectDatabaseService(projectPath).GetSettingAsync(Setting, null!);
            return !string.IsNullOrEmpty(setting) ? setting : await FromStoredAsync(projectPath);
        }

        /// <summary>
        /// The project's method when it has no setting: the method its stored classifications name, QScore for rows
        /// whose method is blank, and <see cref="Default"/> for a project with no classifications or with marker assignments
        /// only. Throws when the project cannot be read, so that a caller can keep what it has.
        /// </summary>
        public static async Task<string> FromStoredAsync(string projectPath)
        {
            var (any, stored) = await StoredScorerMethodAsync(projectPath);
            if (!any)
                return Default;
            string method = StoredRowMethod(stored)!;
            // Marker assignments come from MarkerClassificationService's gene panels and carry none of the metrics a
            // profile method computes: adopting their tag would serve them as classifier output.
            if (string.Equals(method, MarkerClassificationService.MarkerScorerMethod, StringComparison.OrdinalIgnoreCase))
                return Default;
            return method;
        }

        /// <summary>
        /// The method a stored classification row names, read as every reader reads it: a blank name is QScore (the
        /// default before Profile), a known name in any case or with surrounding spaces is that method, and any other
        /// text (the marker tag) is kept without its surrounding spaces. Null for null (no rows). The classifier's check that stored rows were
        /// made by the active method compares this, so a project is never classified again at open for how its method
        /// was spelled.
        /// </summary>
        public static string? StoredRowMethod(string? stored) =>
            stored == null ? null
            : string.IsNullOrWhiteSpace(stored) ? UnnamedStoredMethod
            : ClassifierMethods.Normalize(stored, stored.Trim());

        /// <summary>Whether the project holds classifications, and the method the first of them names.</summary>
        private static async Task<(bool Any, string? Method)> StoredScorerMethodAsync(string projectPath)
        {
            await using var connection = new SqliteConnection(DatabaseServiceBase.ConnectionStringFor(projectPath));
            await connection.OpenAsync();
            await using (var table = connection.CreateCommand())
            {
                table.CommandText = "SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = 'raw_file_cell_type_classifications'";
                if (await table.ExecuteScalarAsync() == null)
                    return (false, null);
            }
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT scorer_method FROM raw_file_cell_type_classifications LIMIT 1";
            await using var reader = await command.ExecuteReaderAsync();
            if (!await reader.ReadAsync())
                return (false, null);
            return (true, reader.IsDBNull(0) ? null : reader.GetString(0));
        }
    }
}
