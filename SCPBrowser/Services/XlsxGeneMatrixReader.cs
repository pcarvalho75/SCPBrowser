using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Xml.Linq;

namespace SCPBrowser.Services
{
    /// <summary>
    /// Raw, self-contained result of reading a gene × sample .xlsx matrix (e.g. a DIA-NN gene/pg matrix exported to
    /// Excel). Column 0 holds gene/row labels; columns 1..N are samples. Only detected (numeric, &gt; 0) cells are kept
    /// — blank cells mean "not detected", matching the parquet loader's detect-only semantics.
    /// </summary>
    public sealed class GeneMatrix
    {
        /// <summary>Header text of column 0 ("Genes" of a gene matrix, "Protein.Group" of a protein-group matrix).</summary>
        public string RowLabelHeader { get; set; } = string.Empty;

        /// <summary>Whether each row is a protein group, as in DIA-NN's pg_matrix, and not a gene.</summary>
        public bool RowsAreProteinGroups => string.Equals(RowLabelHeader?.Trim(), "Protein.Group", StringComparison.OrdinalIgnoreCase);

        /// <summary>The gene names a protein-group matrix gives in its Genes column, per data row (null where it gives none).</summary>
        public List<string?> GeneNames { get; } = new();

        /// <summary>The name of the sheet read, the name of the first visible one, and how many visible sheets the workbook has.</summary>
        public string Sheet { get; set; } = string.Empty;
        public string FirstTab { get; set; } = string.Empty;
        public int Tabs { get; set; }

        /// <summary>0-based sample columns whose cells hold text and nothing that is or looks like a number: descriptions, not samples.</summary>
        public HashSet<int> TextColumns { get; } = new();

        /// <summary>Sample column headers (columns 1..N), typically full raw-file paths.</summary>
        public List<string> SampleHeaders { get; } = new();

        /// <summary>Row label (gene symbol) per data row, aligned with <see cref="Rows"/>.</summary>
        public List<string> Genes { get; } = new();

        /// <summary>Per data row: 0-based sample-column index → intensity. Sparse: only detected (&gt; 0) values.</summary>
        public List<Dictionary<int, double>> Rows { get; } = new();

        /// <summary>
        /// The text cells that hold no single number, so no intensity was read from them, by 0-based sample-column index:
        /// how many, and the first (gene and text). A blank cell and a word for "no value" (NA, #N/A) are not among them.
        /// Read by the first rules, only the numbers with a decimal comma that those left out.
        /// </summary>
        public Dictionary<int, (int Count, string Gene, string Text)> Unread { get; } = new();

        internal void AddUnread(int sample, string gene, string text) =>
            Unread[sample] = Unread.TryGetValue(sample, out var first) ? (first.Count + 1, first.Gene, first.Text) : (1, gene, text);
    }

    /// <summary>
    /// Minimal, dependency-free reader for the .xlsx (Office Open XML) gene-matrix format. An .xlsx is a zip of XML;
    /// this parses <c>xl/sharedStrings.xml</c> + the first worksheet with the BCL only (System.IO.Compression +
    /// System.Xml.Linq) — no ClosedXML/EPPlus — matching the codebase's hand-rolled tabular parsers. Suitable for the
    /// single-cell proteomics matrix scale (thousands of genes × hundreds of samples).
    /// </summary>
    public static class XlsxGeneMatrixReader
    {
        private static readonly XNamespace Ns = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";

        /// <summary>Words a matrix writes for a value it does not have; such a cell is as blank as an empty one.</summary>
        private static readonly HashSet<string> NoValue = new(StringComparer.OrdinalIgnoreCase)
        {
            "NA", "N/A", "#N/A", "NaN", "null", "none", "-",
        };

        // One or two kinds of separators in groups of three digits: 1,234 and 1.234 are a thousand or one and a bit.
        private static bool MayBeThousands(string text, char separator)
        {
            string digits = text.TrimStart('-', '+');
            int at = digits.IndexOf(separator);
            return at is >= 1 and <= 3 && digits.Length == at + 4 && digits.Where((_, i) => i != at).All(char.IsAsciiDigit)
                && digits.AsSpan(0, at).TrimStart('0').Length > 0;
        }

        private static bool TryInvariant(string text, out double value) =>
            double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value) && double.IsFinite(value);

        /// <summary>
        /// Reads the matrix by <paramref name="reading"/>, the current rules when null. A number a cell holds as a number is
        /// taken as it is. A number held as text (a .tsv or .csv saved again from Excel) may have a decimal point or a decimal
        /// comma. With both separators, or several commas, it is not guessed: it is counted in
        /// <see cref="GeneMatrix.Unread"/>. "1,234" could be a thousand or one and a bit; it is the latter only in a matrix
        /// that also holds a decimal comma no one could take for thousands ("1,5"), and there "1.234" is the one not guessed.
        /// </summary>
        public static GeneMatrix Read(string path, GeneMatrixReading? reading = null)
        {
            reading ??= GeneMatrixReading.Current;
            if (!File.Exists(path))
                throw new FileNotFoundException("Excel gene matrix not found", path);

            using var zip = ZipFile.OpenRead(path);

            var shared = ReadSharedStrings(zip);

            var tabs = Tabs(zip);
            var firstTab = tabs.FirstOrDefault(tab => tab.Visible) ?? tabs.FirstOrDefault();
            var wsEntry = (reading.FirstVisibleTab ? firstTab?.Part : null)
                ?? zip.GetEntry("xl/worksheets/sheet1.xml")
                ?? zip.Entries.FirstOrDefault(e =>
                        e.FullName.StartsWith("xl/worksheets/sheet", StringComparison.OrdinalIgnoreCase) &&
                        e.FullName.EndsWith(".xml", StringComparison.OrdinalIgnoreCase));
            if (wsEntry == null)
                throw new InvalidDataException("Workbook has no worksheet.");

            var matrix = new GeneMatrix
            {
                Sheet = tabs.FirstOrDefault(tab => tab.Part == wsEntry)?.Name ?? "",
                FirstTab = firstTab?.Name ?? "",
                Tabs = tabs.Count(tab => tab.Visible),
            };
            using var ws = wsEntry.Open();
            var sheetData = XDocument.Load(ws).Root?.Element(Ns + "sheetData");
            if (sheetData == null)
                throw new InvalidDataException("Worksheet has no sheetData.");

            bool headerParsed = false;
            bool decimalCommaSeen = false;
            int genesColumn = -1;                    // the Genes column of a protein-group matrix
            var withNumbers = new HashSet<int>();    // sample columns with a cell that is a number, or looks like one
            // Text cells of the 1,234 and 1.234 shapes, judged once the whole matrix has been read.
            var undecided = new List<(int Row, int Sample, string Text, double AsDecimal, bool Comma)>();
            foreach (var rowEl in sheetData.Elements(Ns + "row"))
            {
                // Gather this row's cells by column index (sparse-safe).
                var cells = new Dictionary<int, (string text, bool isNumeric, double num)>();
                int maxCol = -1;
                int prevCol = -1;
                foreach (var c in rowEl.Elements(Ns + "c"))
                {
                    // The OOXML `r` (cell reference) is optional; when omitted, cells are positional. Fall back to
                    // previous-column + 1 so a writer that omits `r` doesn't collapse every cell onto column 0.
                    string cref = (string)c.Attribute("r");
                    int col = !string.IsNullOrEmpty(cref) ? ColumnIndex(cref) : prevCol + 1;
                    prevCol = col;
                    string t = (string)c.Attribute("t");
                    var vEl = c.Element(Ns + "v");

                    string text = null;
                    bool isNum = false;
                    double num = 0;

                    if (t == "s") // shared string
                    {
                        if (vEl != null && int.TryParse(vEl.Value, out int idx) && idx >= 0 && idx < shared.Count)
                            text = shared[idx];
                    }
                    else if (t == "inlineStr")
                    {
                        var isEl = c.Element(Ns + "is");
                        text = isEl == null ? null : string.Concat(isEl.Descendants(Ns + "t").Select(x => x.Value));
                    }
                    else if (t == "str") // formula string result
                    {
                        text = vEl?.Value;
                    }
                    else // numeric (t == null or "n")
                    {
                        text = vEl?.Value;   // an error cell keeps its text (#N/A)
                        isNum = text != null && double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out num);
                    }

                    cells[col] = (text, isNum, num);
                    if (col > maxCol) maxCol = col;
                }

                if (!headerParsed)
                {
                    // Header row: column 0 = row label header, columns 1..maxCol = sample headers.
                    matrix.RowLabelHeader = cells.TryGetValue(0, out var h0) ? h0.text : null;
                    for (int col = 1; col <= maxCol; col++)
                        matrix.SampleHeaders.Add(cells.TryGetValue(col, out var hc) ? (hc.text ?? "") : "");
                    if (matrix.RowsAreProteinGroups)
                        genesColumn = 1 + matrix.SampleHeaders.FindIndex(h => string.Equals(h.Trim(), "Genes", StringComparison.OrdinalIgnoreCase));
                    headerParsed = true;
                }
                else
                {
                    // Data row: column 0 = gene label, columns 1..N = intensities.
                    string gene = cells.TryGetValue(0, out var g0) ? g0.text : null;
                    if (string.IsNullOrEmpty(gene))
                        continue; // skip rows without a gene label (e.g. trailing blanks)

                    var values = new Dictionary<int, double>();
                    for (int col = 1; col <= matrix.SampleHeaders.Count; col++)
                    {
                        if (!cells.TryGetValue(col, out var cell))
                            continue;
                        int sample = col - 1; // 0-based sample index; blank / non-positive = not detected
                        double value = cell.num;
                        if (cell.isNumeric)
                            withNumbers.Add(sample);
                        else
                        {
                            string text = cell.text?.Trim() ?? "";
                            if (text.Length == 0 || NoValue.Contains(text) || XlsxGeneMatrixParser.IsAnnotation(matrix.SampleHeaders[sample]))
                                continue;
                            if (text.Any(char.IsAsciiDigit) && text.All(ch => char.IsAsciiDigit(ch) || " .,+-eE".Contains(ch)))
                                withNumbers.Add(sample);
                            else
                                matrix.TextColumns.Add(sample);
                            if (TryInvariant(text, out value))
                            {
                                if (reading.TextNumbersWithEitherSeparator && MayBeThousands(text, '.'))
                                    undecided.Add((matrix.Rows.Count, sample, text, value, Comma: false));
                            }
                            else if (!text.Contains('.') && text.Count(ch => ch == ',') == 1 && TryInvariant(text.Replace(',', '.'), out value))
                            {
                                if (!reading.TextNumbersWithEitherSeparator)
                                {
                                    matrix.AddUnread(sample, gene, text);   // left out then; what a new import would read
                                    continue;
                                }
                                if (MayBeThousands(text, ','))
                                {
                                    undecided.Add((matrix.Rows.Count, sample, text, value, Comma: true));
                                    continue;
                                }
                                decimalCommaSeen = true;
                            }
                            else
                            {
                                if (reading.TextNumbersWithEitherSeparator)
                                    matrix.AddUnread(sample, gene, text);
                                continue;
                            }
                        }
                        if (value > 0)
                            values[sample] = value;
                    }

                    matrix.Genes.Add(gene);
                    matrix.GeneNames.Add(genesColumn > 0 && cells.TryGetValue(genesColumn, out var names) && !string.IsNullOrWhiteSpace(names.text)
                        ? names.text.Trim() : null);
                    matrix.Rows.Add(values);
                }
            }
            matrix.TextColumns.ExceptWith(withNumbers);

            foreach (var (row, sample, text, asDecimal, comma) in undecided)
            {
                if (comma == decimalCommaSeen)
                {
                    if (asDecimal > 0)
                        matrix.Rows[row][sample] = asDecimal;
                    continue;
                }
                matrix.Rows[row].Remove(sample);
                matrix.AddUnread(sample, matrix.Genes[row], text);
            }

            return matrix;
        }

        private sealed record Tab(string Name, bool Visible, ZipArchiveEntry Part);

        /// <summary>
        /// The workbook's worksheets in the order of its tabs, each with its name, whether it is visible, and its part:
        /// xl/workbook.xml lists the tabs, and its relationships say which file each one is (the files' numbers follow the
        /// tabs only in a workbook no one reordered). Empty for a workbook without that list.
        /// </summary>
        private static List<Tab> Tabs(ZipArchive zip)
        {
            var tabs = new List<Tab>();
            XElement? Root(string part)
            {
                using var stream = zip.GetEntry(part)?.Open();
                return stream == null ? null : XDocument.Load(stream).Root;
            }
            var workbook = Root("xl/workbook.xml");
            var relationships = Root("xl/_rels/workbook.xml.rels");
            if (workbook == null || relationships == null)
                return tabs;
            var parts = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var relationship in relationships.Elements())
                if ((string?)relationship.Attribute("Id") is { } id && (string?)relationship.Attribute("Target") is { } target
                    && ((string?)relationship.Attribute("Type"))?.EndsWith("/worksheet", StringComparison.Ordinal) == true)
                    parts[id] = target.StartsWith('/') ? target[1..] : "xl/" + target;
            foreach (var sheet in workbook.Descendants().Where(element => element.Name.LocalName == "sheet"))
            {
                string? id = sheet.Attributes().FirstOrDefault(a => a.Name.LocalName == "id" && a.Name.NamespaceName.Length > 0)?.Value;
                if (id != null && parts.TryGetValue(id, out string? part) && zip.GetEntry(part) is { } entry)
                    tabs.Add(new Tab((string?)sheet.Attribute("name") ?? "", (string?)sheet.Attribute("state") is null or "visible", entry));
            }
            return tabs;
        }

        private static List<string> ReadSharedStrings(ZipArchive zip)
        {
            var shared = new List<string>();
            var entry = zip.GetEntry("xl/sharedStrings.xml");
            if (entry == null) return shared;

            using var s = entry.Open();
            var root = XDocument.Load(s).Root;
            if (root == null) return shared;

            foreach (var si in root.Elements(Ns + "si"))
                shared.Add(string.Concat(si.Descendants(Ns + "t").Select(t => t.Value))); // concat rich-text runs
            return shared;
        }

        /// <summary>Converts an A1-style cell reference to a 0-based column index (e.g. "AB12" → 27).</summary>
        private static int ColumnIndex(string cellRef)
        {
            if (string.IsNullOrEmpty(cellRef)) return 0;
            int idx = 0;
            foreach (char ch in cellRef)
            {
                if (ch >= 'A' && ch <= 'Z') idx = idx * 26 + (ch - 'A' + 1);
                else if (ch >= 'a' && ch <= 'z') idx = idx * 26 + (ch - 'a' + 1);
                else break; // reached the row digits
            }
            return idx - 1;
        }
    }
}
