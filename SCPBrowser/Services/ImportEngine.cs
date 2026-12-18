using System.IO;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace SCPBrowser.Services
{
    /// <summary>
    /// The search engines whose results a project imports, by the name an import's record stores (parquet_imports.engine).
    /// </summary>
    public static class SearchEngines
    {
        /// <summary>Orion, whose results are .orn files.</summary>
        public const string Orion = "Orion";

        /// <summary>DIA-NN, whose results are report.parquet files. Every import recorded before the engine was is DIA-NN's.</summary>
        public const string DiaNn = "DIA-NN";

        /// <summary>
        /// The name a Save dialog suggests for an export of a project whose imports <paramref name="searchEngines"/>
        /// describes (<see cref="ParquetDataService.DescribeSearchEnginesAsync"/>): "_Orion" before the extension when an
        /// import is Orion's ("protein_matrix_Orion.csv"); the name as it is for a DIA-NN project, or when none is known.
        /// The file's contents do not change.
        /// </summary>
        public static string SuggestedFileName(string fileName, string? searchEngines)
        {
            bool orion = (searchEngines ?? "").Split(';').Select(engine => engine.Trim().Split(' ')[0]).Contains(Orion, StringComparer.Ordinal);
            return orion ? Path.GetFileNameWithoutExtension(fileName) + "_" + Orion + Path.GetExtension(fileName) : fileName;
        }

        /// <summary>
        /// The search engines of the project at <paramref name="projectDbPath"/> for the name or the header of an export
        /// (<see cref="ParquetDataService.DescribeSearchEnginesAsync"/>), or empty when there is no project file or its records
        /// cannot be read: naming the engine never stops an export.
        /// </summary>
        public static async Task<string> DescribeForExportAsync(string? projectDbPath)
        {
            if (string.IsNullOrEmpty(projectDbPath) || !File.Exists(projectDbPath))
                return string.Empty;   // never creates a database where none is
            try
            {
                return await new ParquetDataService(projectDbPath).DescribeSearchEnginesAsync();
            }
            catch (Exception ex) when (ex is SqliteException or IOException or InvalidOperationException)
            {
                return string.Empty;
            }
        }
    }

    /// <summary>
    /// The options an import's file was read with, kept as JSON in its record (parquet_imports.import_options) so that a
    /// reopen reads the file the same way: the protein rule, the Parallax choice and the q settings. A null value was not
    /// recorded. Records compare by value, so a reopen can tell whether an option changed.
    /// </summary>
    public sealed record ImportOptions
    {
        /// <summary>The protein rule: the engine's own per-run protein-group quantity fills the protein matrix.</summary>
        public const string ProteinGroupQuantity = "protein_group_quantity";

        /// <summary>The protein rule: the sum of a group's precursor quantities in a run fills the protein matrix.</summary>
        public const string PrecursorSum = "precursor_sum";

        /// <summary>Which value fills the protein matrix: <see cref="ProteinGroupQuantity"/> or <see cref="PrecursorSum"/>.</summary>
        public string? ProteinQuantity { get; init; }

        /// <summary>Whether the identifications Parallax added to a run were left out.</summary>
        public bool ExcludeParallaxAdded { get; init; }

        /// <summary>SCPBrowser's precursor q-value setting.</summary>
        public double? PrecursorQ { get; init; }

        /// <summary>SCPBrowser's protein-group q-value setting.</summary>
        public double? ProteinQ { get; init; }

        /// <summary>The search's own identification q limit, as the file states it.</summary>
        public double? SearchQLimit { get; init; }

        private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

        /// <summary>The JSON the record stores, with snake_case names, for example {"protein_quantity":"protein_group_quantity",...}.</summary>
        public string ToJson() => JsonSerializer.Serialize(this, Json);

        /// <summary>The options a record stores, or null when it stores none. Text that is not these options' JSON throws <see cref="JsonException"/>.</summary>
        public static ImportOptions? FromJson(string? json) =>
            string.IsNullOrWhiteSpace(json) ? null : JsonSerializer.Deserialize<ImportOptions>(json, Json);
    }
}
