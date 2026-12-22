using System.Collections.Generic;
using System.Text.Json;

namespace SCPBrowser.Services
{
    /// <summary>
    /// The rules an Excel gene matrix is read by. An import records its own (<see cref="GeneMatrixImport.ColumnMapping"/>) and
    /// its file is read by them at every open, so that no view disagrees with the quantities the import stored; a rule that
    /// was added later applies to an earlier import once its file is imported again.
    /// </summary>
    /// <param name="SumsRepeatedRows">The rows of a gene that has more than one are added together; false: the last row's value is kept.</param>
    /// <param name="TextNumbersWithEitherSeparator">
    /// A number stored as text may have a decimal comma; false: only a decimal point, and any other text counts as not detected.
    /// </param>
    public sealed record GeneMatrixReading(bool SumsRepeatedRows, bool TextNumbersWithEitherSeparator)
    {
        /// <summary>The rules of a new import.</summary>
        public static GeneMatrixReading Current { get; } = new(SumsRepeatedRows: true, TextNumbersWithEitherSeparator: true);

        /// <summary>The rules an import with this recorded column mapping read its file by; the first ones when it records none.</summary>
        public static GeneMatrixReading FromRecord(string? columnMapping)
        {
            bool summed = false;
            int reading = 1;
            if (!string.IsNullOrWhiteSpace(columnMapping))
                try
                {
                    using var json = JsonDocument.Parse(columnMapping);
                    if (json.RootElement.ValueKind == JsonValueKind.Object)
                    {
                        summed = json.RootElement.TryGetProperty("repeatedGenes", out var rule)
                            && rule.ValueKind == JsonValueKind.String && rule.GetString() == "summed";
                        if (json.RootElement.TryGetProperty("reading", out var number) && number.ValueKind == JsonValueKind.Number)
                            number.TryGetInt32(out reading);
                    }
                }
                catch (JsonException) { }
            return new GeneMatrixReading(summed, TextNumbersWithEitherSeparator: reading >= 2);
        }
    }

    /// <summary>The text cells of one sample that were not read: how many, and the first one's gene and text.</summary>
    public sealed record UnreadCells(string Sample, int Count, string Gene, string Text);

    /// <summary>What the user has to know about how an Excel matrix was read.</summary>
    public sealed class GeneMatrixNotes
    {
        /// <summary>The genes that have more than one row with values, once each, in the order they first repeat.</summary>
        public List<string> RepeatedGenes { get; } = new();

        /// <summary>The samples with text cells that hold no single number, in the matrix's order.</summary>
        public List<UnreadCells> Unread { get; } = new();
    }
}
