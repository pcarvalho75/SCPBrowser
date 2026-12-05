using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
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

        /// <summary>Reads the settings stored in the project. A project that never stored one gets its default.</summary>
        public static async Task<ClassificationSettings> LoadAsync(string projectDbPath)
        {
            var database = new ProjectDatabaseService(projectDbPath);
            var markers = await database.LoadAllKeyMarkersAsync();
            var priors = await database.LoadAllPriorWeightsAsync();
            string excluded = await database.GetSettingAsync(ExcludedCellTypesSetting, null);
            string apply = await database.GetSettingAsync(ApplyKeyMarkersSetting, null);
            return new ClassificationSettings
            {
                KeyMarkers = markers ?? new Dictionary<string, HashSet<string>>(),
                PriorWeights = priors ?? new Dictionary<string, double>(),
                ExcludedCellTypes = ReadNames(excluded),
                ApplyKeyMarkers = !string.Equals(apply, "false", StringComparison.OrdinalIgnoreCase),
            };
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
            catch (JsonException) { /* unreadable: no exclusion rather than a failed classification */ }
            return names;
        }
    }
}
