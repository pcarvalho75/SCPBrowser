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
    /// <param name="Version">1 for the first rules, 2 for the ones below that say so.</param>
    public sealed record GeneMatrixReading(bool SumsRepeatedRows, int Version)
    {
        /// <summary>The rules of a new import.</summary>
        public static GeneMatrixReading Current { get; } = new(SumsRepeatedRows: true, Version: 2);

        /// <summary>
        /// A number stored as text may have a decimal comma (2); before, only a decimal point, and any other text counted as
        /// not detected.
        /// </summary>
        public bool TextNumbersWithEitherSeparator => Version >= 2;

        /// <summary>The sheet read is the workbook's first visible tab (2); before, the part named sheet1.xml, whichever tab that is.</summary>
        public bool FirstVisibleTab => Version >= 2;

        /// <summary>
        /// A sample column with no detected gene is a run, as an empty well is in a search result (2); before, it was left out.
        /// </summary>
        public bool KeepsEmptySamples => Version >= 2;

        /// <summary>
        /// The rows of a protein-group matrix keep their protein groups and take their genes from its Genes column (2);
        /// before, the name of a group was taken for a gene.
        /// </summary>
        public bool KnowsProteinGroups => Version >= 2;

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
            return new GeneMatrixReading(summed, reading);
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

        /// <summary>The name of the sheet that was read; empty when the workbook does not name it.</summary>
        public string Sheet { get; set; } = string.Empty;

        /// <summary>The name of the workbook's first visible sheet, and how many visible sheets it has.</summary>
        public string FirstTab { get; set; } = string.Empty;
        public int Tabs { get; set; }

        /// <summary>The columns left out because their cells hold text and no number, by their headers.</summary>
        public List<string> TextColumns { get; } = new();

        /// <summary>The samples without a detected gene.</summary>
        public List<string> EmptySamples { get; } = new();

        /// <summary>Whether the rows are protein groups.</summary>
        public bool ProteinGroups { get; set; }
    }
}
