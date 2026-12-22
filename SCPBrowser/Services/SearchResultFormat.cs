using System.IO;
using OrionMS.OrnReading;
using Parquet;

namespace SCPBrowser.Services
{
    /// <summary>
    /// What a file picked for import is: an Orion result, a DIA-NN report, or neither, with the reason. Orion's package
    /// decides whether a file is an Orion result (it opens only the result format it reads); a Parquet file with DIA-NN's
    /// Run, Protein.Group and Precursor.Quantity columns is a DIA-NN report.
    /// </summary>
    public sealed class SearchResultFormat
    {
        /// <summary>The extension of Orion's result files.</summary>
        public const string OrionExtension = ".orn";

        /// <summary>The columns that make a Parquet file a DIA-NN report: the run, the protein group and the precursor quantity.</summary>
        public static readonly IReadOnlyList<string> DiannColumns = ColumnsOf(ColumnMapping.CreateDiannDefault());

        private static IReadOnlyList<string> ColumnsOf(ColumnMapping diann) =>
            [diann.RawFileColumn, diann.ProteinGroupColumn, diann.TotalIonCurrentColumn];

        private SearchResultFormat(string path, string? engine, string? refusal)
        {
            Path = path;
            Engine = engine;
            Refusal = refusal;
        }

        /// <summary>The file.</summary>
        public string Path { get; }

        /// <summary>The engine whose result the file is (<see cref="SearchEngines.Orion"/> or <see cref="SearchEngines.DiaNn"/>), or null when it is neither.</summary>
        public string? Engine { get; }

        /// <summary>Why the file cannot be imported, naming it and what was found; null when it is a result of either engine.</summary>
        public string? Refusal { get; }

        public bool IsOrion => Engine == SearchEngines.Orion;

        public bool IsDiaNn => Engine == SearchEngines.DiaNn;

        /// <summary>
        /// Reads what <paramref name="path"/> is. An .orn file the package refuses is refused with the package's own message
        /// after the path; any other file that is neither engine's result is refused with what it is (not a Parquet file, a
        /// Parquet file that cannot be read, or one without DIA-NN's columns). A file that cannot be read at all (missing, locked) throws, as reading
        /// it would.
        /// </summary>
        public static SearchResultFormat Detect(string path)
        {
            string orionRefusal;
            try
            {
                using var orion = OrnFile.Open(path);
                return new SearchResultFormat(path, SearchEngines.Orion, null);
            }
            catch (Exception ex) when (ex is not (IOException or UnauthorizedAccessException or OperationCanceledException))
            {
                orionRefusal = ex.Message;
            }

            var columns = ParquetColumns(path, out string? damage);
            if (columns != null && DiannColumns.All(columns.Contains))
                return new SearchResultFormat(path, SearchEngines.DiaNn, null);

            string refusal;
            if (string.Equals(System.IO.Path.GetExtension(path), OrionExtension, StringComparison.OrdinalIgnoreCase))
                refusal = $"{path}: {orionRefusal}";
            else if (damage != null)
                refusal = $"{path} is a Parquet file that cannot be read, so it may be damaged or only part of it may have been copied. " +
                          $"Copy it again, or write it again with the search engine. The reader says: {damage}";
            else if (columns == null)
                refusal = $"{path} is neither an Orion result nor a DIA-NN report: it is not a Parquet file.";
            else
            {
                var missing = DiannColumns.Where(c => !columns.Contains(c)).ToList();
                const int Shown = 8;
                string found = columns.Count == 0 ? "no columns"
                    : string.Join(", ", columns.Take(Shown)) + (columns.Count > Shown ? $" and {columns.Count - Shown} more" : "");
                refusal = $"{path} is neither an Orion result nor a DIA-NN report: it is a Parquet file without DIA-NN's " +
                          $"{string.Join(", ", missing)} (its columns: {found}).";
            }
            return new SearchResultFormat(path, null, refusal);
        }

        /// <summary>
        /// A path that does not exist yet beside <paramref name="path"/>, for a copy staged or set aside while an import is
        /// written: the suffix (".importing", ".replaced") follows the name ("report.parquet.importing", then
        /// "report.parquet.importing2"), except for an Orion result, where it goes before the extension
        /// ("cells.importing.orn"), because Orion's package opens only names that end in .orn.
        /// </summary>
        public static string FreeSiblingPath(string path, string suffix)
        {
            bool orion = string.Equals(System.IO.Path.GetExtension(path), OrionExtension, StringComparison.OrdinalIgnoreCase);
            string Candidate(string mark) => orion ? System.IO.Path.ChangeExtension(path, null) + mark + OrionExtension : path + mark;
            string candidate = Candidate(suffix);
            for (int i = 2; File.Exists(candidate); i++)
                candidate = Candidate($"{suffix}{i}");
            return candidate;
        }

        /// <summary>
        /// The column names of a Parquet file, in file order; null when the file is not a Parquet file (it does not begin with
        /// the format's mark, PAR1), or, with the reader's message in <paramref name="damage"/>, when it is one that cannot be
        /// read.
        /// </summary>
        private static List<string>? ParquetColumns(string path, out string? damage)
        {
            damage = null;
            using var stream = File.OpenRead(path);   // a file that cannot be opened throws here, not as "not Parquet"
            Span<byte> mark = stackalloc byte[4];
            if (stream.ReadAtLeast(mark, mark.Length, throwOnEndOfStream: false) < mark.Length || !mark.SequenceEqual("PAR1"u8))
                return null;
            stream.Position = 0;
            try
            {
                // Parquet.Net reads asynchronously; on the thread pool, so no caller's context is waited on.
                return Task.Run(async () =>
                {
                    await using var reader = await ParquetReader.CreateAsync(stream);
                    return reader.Schema.GetDataFields().Select(f => f.Name).ToList();
                }).GetAwaiter().GetResult();
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                damage = ex.Message;
                return null;
            }
        }
    }
}
