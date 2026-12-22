using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Parquet;

namespace SCPBrowser.Services
{
    /// <summary>
    /// The rows of a DIA-NN report: the columns read, the per-row q-value test, and the row groups decoded several at once
    /// and handed over in file order. The load, the protein filters' recording and the protein coverage all read a report
    /// through this, as every reader of an Orion result goes through <see cref="OrionResultReader.ReadCountedRows"/>, so none
    /// of them keeps a row the others leave out.
    /// </summary>
    internal static class DiannReportRows
    {
        /// <summary>The names of the columns to read; null for one that is not needed or that the report does not have.</summary>
        /// <param name="Q">Q.Value, the precursor q-value, and <paramref name="ProteinQ"/>, PG.Q.Value: set by <see cref="WithCuts"/>.</param>
        /// <param name="GroupQ">The column the protein filters take a group's q-value from (<see cref="ProteinGroupFilter.FindDiannQColumn"/>).</param>
        internal sealed record Columns(string Run, string ProteinGroup, string Peptide, string? Quantity = null, string? Genes = null,
            string? Q = null, string? ProteinQ = null, string? GroupQ = null)
        {
            /// <summary>
            /// With the q-value columns the cutoffs need, of those the report has (<paramref name="names"/>): a cutoff of 0
            /// tests nothing, and a report without the column is not cut by it.
            /// </summary>
            public Columns WithCuts(IReadOnlyCollection<string> names, double qThreshold, double proteinQThreshold) => this with
            {
                Q = qThreshold > 0 && names.Contains("Q.Value") ? "Q.Value" : null,
                ProteinQ = proteinQThreshold > 0 && names.Contains("PG.Q.Value") ? "PG.Q.Value" : null,
            };
        }

        /// <summary>One row group: its columns as typed arrays, converted once. A column not read is empty.</summary>
        internal sealed class RowGroup
        {
            public string?[] Runs { get; init; } = [];
            public string?[] Proteins { get; init; } = [];
            public string?[] Peptides { get; init; } = [];
            public string?[]? Genes { get; init; }
            public double[] Quantities { get; init; } = [];
            public bool[] QuantityParsed { get; init; } = [];
            public double[]? GroupQ { get; init; }
            internal bool[]? QPass { get; init; }
            internal bool[]? ProteinQPass { get; init; }

            /// <summary>
            /// Whether the row passes the q-value cutoffs. A row with no q-value, or one that cannot be read, fails: an
            /// identification with no confidence attached is not admitted as though it had passed.
            /// </summary>
            public bool Passes(int row) => (QPass == null || QPass[row]) && (ProteinQPass == null || ProteinQPass[row]);
        }

        /// <summary>
        /// The <paramref name="groupCount"/> row groups of the report, in file order. They are decoded ahead, as many at a time
        /// as there are processors, each through a reader of its own; a decoded group waits for its turn, so at most a window
        /// of them is held at once. Every decode, of this report and of every other read at the same time, also waits for a
        /// slot of the one shared limit (<see cref="ParquetReadLimit"/>), so many reports do not multiply the readers open.
        /// </summary>
        internal static async IAsyncEnumerable<RowGroup> ReadAsync(string filePath, int groupCount, Columns columns, double qThreshold,
            double proteinQThreshold, StringPool pool)
        {
            int window = Math.Max(2, Environment.ProcessorCount);
            var decoding = new Task<RowGroup>?[groupCount];
            int started = 0;
            void StartNext()
            {
                int index = started++;
                decoding[index] = Task.Run(() => ParquetReadLimit.RowGroupAsync(
                    () => DecodeAsync(filePath, index, columns, qThreshold, proteinQThreshold, pool)));
            }
            while (started < Math.Min(groupCount, window))
                StartNext();
            try
            {
                for (int i = 0; i < groupCount; i++)
                {
                    var decoded = await decoding[i]!;
                    decoding[i] = null;
                    if (started < groupCount)
                        StartNext();
                    yield return decoded;
                }
            }
            finally
            {
                // Groups still decoding when the reading stopped early: their failures are observed here.
                foreach (var pending in decoding)
                    pending?.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
            }
        }

        // Row group index, decoded through a reader of its own, so several are decoded at once. The fields are found by name in
        // this reader's schema; text values go through the shared, thread-safe pool.
        private static async Task<RowGroup> DecodeAsync(string filePath, int index, Columns columns, double qThreshold,
            double proteinQThreshold, StringPool pool)
        {
            using Stream stream = File.OpenRead(filePath);
            await using var reader = await ParquetReader.CreateAsync(stream);
            var fields = reader.Schema.GetDataFields();
            using var group = reader.OpenRowGroupReader(index);
            async Task<Array?> Read(string? name) =>
                name == null ? null : await ParquetColumnReader.ReadAsync(group, fields.First(f => f.Name.Equals(name, StringComparison.Ordinal)), pool);

            var runs = await Read(columns.Run);
            var proteins = await Read(columns.ProteinGroup);
            var peptides = await Read(columns.Peptide);
            var quantity = await Read(columns.Quantity);
            var genes = await Read(columns.Genes);
            var q = await Read(columns.Q);
            var proteinQ = await Read(columns.ProteinQ);
            var groupQ = await Read(columns.GroupQ);

            double[] quantities = [];
            bool[] parsed = [];
            if (quantity != null)
                ToQuantities(quantity, out quantities, out parsed);
            return new RowGroup
            {
                Runs = AsStrings(runs!),
                Proteins = AsStrings(proteins!),
                Peptides = AsStrings(peptides!),
                Genes = genes != null ? AsStrings(genes) : null,
                Quantities = quantities,
                QuantityParsed = parsed,
                QPass = q != null ? PassFlags(q, qThreshold) : null,
                ProteinQPass = proteinQ != null ? PassFlags(proteinQ, proteinQThreshold) : null,
                GroupQ = groupQ != null ? Numbers(groupQ) : null,
            };
        }

        /// <summary>A string column as string[]; any other element type goes through ToString() as before.</summary>
        private static string?[] AsStrings(Array column)
        {
            if (column is string[] s) return s;
            var result = new string?[column.Length];
            for (int i = 0; i < result.Length; i++) result[i] = column.GetValue(i)?.ToString();
            return result;
        }

        /// <summary>
        /// The quantity column as doubles, with the exact semantics of the original per-row
        /// <c>value != null &amp;&amp; double.TryParse(value.ToString(), out v)</c>: a float becomes the double nearest its
        /// shortest current-culture decimal form (NOT the widened float), which is kept so every intensity, sum and
        /// downstream number stays bit-identical. Formatting and parsing go through a stack buffer, so nothing is
        /// allocated per row.
        /// </summary>
        private static void ToQuantities(Array column, out double[] values, out bool[] parsed)
        {
            int n = column.Length;
            values = new double[n];
            parsed = new bool[n];
            var culture = CultureInfo.CurrentCulture;
            const NumberStyles styles =
                NumberStyles.Float | NumberStyles.AllowThousands;
            Span<char> buf = stackalloc char[64];

            switch (column)
            {
                case float[] f:
                    for (int i = 0; i < n; i++)
                        parsed[i] = f[i].TryFormat(buf, out int len, default, culture)
                                    && double.TryParse(buf.Slice(0, len), styles, culture, out values[i]);
                    return;
                case double[] d:
                    for (int i = 0; i < n; i++)
                        parsed[i] = d[i].TryFormat(buf, out int len, default, culture)
                                    && double.TryParse(buf.Slice(0, len), styles, culture, out values[i]);
                    return;
                default:
                    // Any other column type; a quantity stored as text is read invariantly (MachineText).
                    for (int i = 0; i < n; i++)
                        parsed[i] = MachineText.TryParseQuantity(column.GetValue(i), out values[i]);
                    return;
            }
        }

        /// <summary>
        /// <see cref="PassesThreshold"/> for a whole column; floats are widened exactly as Convert.ToDouble does. A null or
        /// NaN value fails.
        /// </summary>
        private static bool[] PassFlags(Array column, double threshold)
        {
            var pass = new bool[column.Length];
            if (column is float[] f)
            {
                for (int i = 0; i < f.Length; i++)
                {
                    double q = f[i];
                    pass[i] = threshold <= 0 || (!double.IsNaN(q) && q <= threshold);
                }
                return pass;
            }
            for (int i = 0; i < pass.Length; i++) pass[i] = PassesThreshold(column.GetValue(i), threshold);
            return pass;
        }

        /// <summary>
        /// True when the value is present, numeric and at or below the threshold. A missing or unparsable q-value
        /// FAILS: an identification carrying no confidence must not be admitted as though it had passed.
        /// </summary>
        private static bool PassesThreshold(object? value, double threshold)
        {
            if (threshold <= 0) return true;
            if (value == null) return false;
            try
            {
                double q = Convert.ToDouble(value, CultureInfo.InvariantCulture);
                return !double.IsNaN(q) && q <= threshold;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// A numeric column as doubles: floats widened exactly (as the per-row cuts compare them), text read invariantly,
        /// and a null or unreadable value NaN.
        /// </summary>
        private static double[] Numbers(Array column)
        {
            var values = new double[column.Length];
            switch (column)
            {
                case float[] f:
                    for (int i = 0; i < f.Length; i++) values[i] = f[i];
                    break;
                case double[] d:
                    d.CopyTo(values, 0);
                    break;
                default:
                    for (int i = 0; i < values.Length; i++)
                    {
                        object? value = column.GetValue(i);
                        try
                        {
                            values[i] = value == null ? double.NaN : Convert.ToDouble(value, CultureInfo.InvariantCulture);
                        }
                        catch (Exception ex) when (ex is FormatException or InvalidCastException or OverflowException)
                        {
                            values[i] = double.NaN;
                        }
                    }
                    break;
            }
            return values;
        }
    }
}
