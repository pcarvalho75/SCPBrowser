using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using SCPBrowser.Models;

namespace SCPBrowser.Services
{
    /// <summary>One proposed (or applied) link between an isolated cell and a DIA-NN raw file.</summary>
    public class CellLinkSuggestion
    {
        public int CellId { get; set; }
        public int DropNo { get; set; }
        public string? TargetWell { get; set; }
        public int? RawFileId { get; set; }
        public string? RawFileName { get; set; }
        /// <summary>How sure the matcher is; none for a match made by hand (<see cref="CellRunReconciliationService.ManualMethod"/>).</summary>
        public double? Confidence { get; set; }
        public string Method { get; set; } = "";
    }

    /// <summary>
    /// Reconciles isolated cells with DIA-NN raw files (the deferred linkage). The matchers are pure and static so
    /// they can be unit-tested headlessly; <see cref="ApplyLinksAsync"/> persists raw_file_id + link_method +
    /// link_confidence on isolated_cells (auditable, and fully overridable by the user from the UI).
    /// </summary>
    public class CellRunReconciliationService : DatabaseServiceBase
    {
        public CellRunReconciliationService(string projectDbPath) : base(projectDbPath)
        {
        }

        // ----------------------------------------------------------------- matchers (pure)

        /// <summary>The method of a cell left unassigned because the name does not single out one raw file for it.</summary>
        public const string AmbiguousMethod = "ambiguous";

        /// <summary>The method of a link the user chose by hand. It has no confidence: no matcher made it.</summary>
        public const string ManualMethod = "manual";

        /// <summary>
        /// Match by name. A raw file name is read once into the wells it names and the numbers it holds as drop ids:
        /// a well is a token of one or two row letters and a column number of one or two digits ("A1", "a01"), or a
        /// row-letters token followed by a number token ("A_1", "A-01"); a number is a drop id only when it is a
        /// whole token of its own that is no part of a well and no replicate number (a number right after a well, as
        /// the 1 of "sample_A10_1", or after a word such as "rep" or "inj"). Then, for each cell:
        /// a file that names another well than the cell's is never its candidate, whatever number it holds; a file
        /// that holds the cell's drop id is a candidate at 0.9; a file that names the cell's well, at 0.6.
        /// A file whose name carries evidence for more than one well or more than one cell (two wells, or the drop numbers
        /// of two cells) links nothing, whatever else matches: every cell it is a candidate of is ambiguous. Otherwise a cell is linked
        /// only when it has exactly one candidate and no other cell has that file as a candidate. Every other cell with
        /// candidates is marked <see cref="AmbiguousMethod"/> and left for the user, because a wrong link would put one
        /// cell's image and metadata on another cell's proteome. Cells with no candidate get a null suggestion.
        /// </summary>
        public static List<CellLinkSuggestion> SuggestByName(
            IReadOnlyList<IsolatedCell> cells, IReadOnlyList<RawFileRef> rawFiles, string? idTemplate = null)
        {
            var names = rawFiles.ToDictionary(rf => rf, rf => NameEvidence.Read(rf.RawFileName ?? ""));
            var cellDrops = cells.Select(c => c.DropNo).ToHashSet();

            var candidatesOfCell = new Dictionary<int, List<(RawFileRef rf, double conf)>>();
            foreach (var cell in cells)
            {
                bool hasWell = TryParseWell(NormalizeWell(cell.TargetWell), out var well);
                var list = new List<(RawFileRef rf, double conf)>();
                foreach (var rf in rawFiles)
                {
                    var name = names[rf];
                    bool namesCellWell = hasWell && name.Wells.Contains(well);
                    if (name.Wells.Count > 0 && !namesCellWell)
                        continue; // the file names another well: conflicting evidence, never a link
                    if (name.DropIds.Contains(cell.DropNo)) list.Add((rf, 0.9));
                    else if (namesCellWell) list.Add((rf, 0.6));
                }
                candidatesOfCell[cell.CellId] = list;
            }

            // How many cells each raw file is a candidate of, counting every claim.
            var claims = candidatesOfCell.Values.SelectMany(l => l.Select(c => c.rf.RawFileId))
                .GroupBy(id => id).ToDictionary(g => g.Key, g => g.Count());

            return cells.Select(cell =>
            {
                var list = candidatesOfCell[cell.CellId];
                if (list.Count == 0)
                    return Suggest(cell, null, 0, "name");
                if (list.Count > 1 || claims[list[0].rf.RawFileId] > 1 || names[list[0].rf].PointsAtMoreThanOne(cellDrops))
                    return Suggest(cell, null, 0, AmbiguousMethod);
                return Suggest(cell, list[0].rf, list[0].conf, "name");
            }).ToList();
        }

        /// <summary>What a raw file name says about the cell it holds: the wells it names and its drop ids.</summary>
        public sealed class NameEvidence
        {
            /// <summary>Words after which a number counts a repeat (a replicate or an injection), not a drop.</summary>
            private static readonly HashSet<string> RepeatWords = new(StringComparer.OrdinalIgnoreCase)
            {
                "rep", "replicate", "inj", "injection", "tech", "techrep",
            };

            public HashSet<(string Row, int Column)> Wells { get; } = new();
            public HashSet<int> DropIds { get; } = new();

            /// <summary>
            /// True when the name carries evidence for more than one well, or for more than one of the cells whose drop
            /// numbers are <paramref name="cellDrops"/> (a number no cell has, such as a date, is no evidence for a cell).
            /// </summary>
            public bool PointsAtMoreThanOne(IReadOnlySet<int> cellDrops) =>
                Wells.Count > 1 || DropIds.Count(cellDrops.Contains) > 1;

            /// <summary>
            /// The evidence of a run's name, read from its cleaned name (<see cref="RunIdentity.CleanName"/>): the folder
            /// and the acquisition file's extension a name may carry say nothing about the cell, so "x.raw", "x.d" and "x"
            /// give the same evidence whichever engine named the run.
            /// </summary>
            public static NameEvidence Read(string name)
            {
                var tokens = Tokenize(RunIdentity.CleanName(name)).ToList();
                var evidence = new NameEvidence();
                var notDrop = new bool[tokens.Count];
                for (int i = 0; i < tokens.Count; i++)
                {
                    int afterWell = -1;
                    if (TryParseWell(tokens[i], out var single))
                    {
                        evidence.Wells.Add(single);
                        afterWell = i + 1;
                    }
                    else if (i + 1 < tokens.Count && IsRow(tokens[i]) && TryParseColumn(tokens[i + 1], out int column))
                    {
                        evidence.Wells.Add((tokens[i].ToUpperInvariant(), column));
                        notDrop[i + 1] = true; // the number is the well's column
                        afterWell = i + 2;
                    }
                    else if (RepeatWords.Contains(tokens[i]) && i + 1 < tokens.Count)
                    {
                        notDrop[i + 1] = true; // the number counts a repeat
                    }
                    if (afterWell >= 0 && afterWell < tokens.Count)
                        notDrop[afterWell] = true; // a number right after a well is a replicate suffix
                }
                for (int i = 0; i < tokens.Count; i++)
                    if (!notDrop[i] && tokens[i].All(char.IsAsciiDigit)
                        && int.TryParse(tokens[i], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out int id))
                        evidence.DropIds.Add(id);
                return evidence;
            }
        }

        /// <summary>True for one or two row letters of a plate ("A", "AF").</summary>
        private static bool IsRow(string token) => token.Length is 1 or 2 && token.All(char.IsAsciiLetter);

        /// <summary>A plate column: one or two digits, 1 to 48.</summary>
        private static bool TryParseColumn(string token, out int column)
        {
            column = 0;
            return token.Length is 1 or 2 && token.All(char.IsAsciiDigit)
                && int.TryParse(token, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out column)
                && column is >= 1 and <= 48;
        }

        /// <summary>Reads one token as a well, "A1" or "a01" as ("A", 1); false for anything else ("plate2", "A549").</summary>
        private static bool TryParseWell(string token, out (string Row, int Column) well)
        {
            well = default;
            int split = 0;
            while (split < token.Length && char.IsAsciiLetter(token[split])) split++;
            if (!IsRow(token[..split]) || !TryParseColumn(token[split..], out int column))
                return false;
            well = (token[..split].ToUpperInvariant(), column);
            return true;
        }

        /// <summary>
        /// Match by order: the i-th cell (by drop number) maps to the i-th raw file (by natural name order).
        /// Low confidence by construction - it assumes acquisition preserved isolation order.
        /// </summary>
        public static List<CellLinkSuggestion> SuggestByOrdinal(
            IReadOnlyList<IsolatedCell> cells, IReadOnlyList<RawFileRef> rawFiles)
        {
            var sortedCells = cells.OrderBy(c => c.DropNo).ToList();
            var sortedRaw = rawFiles.OrderBy(r => r.RawFileName ?? "", NaturalComparer.Instance).ToList();
            var result = new List<CellLinkSuggestion>(sortedCells.Count);
            for (int i = 0; i < sortedCells.Count; i++)
            {
                var rf = i < sortedRaw.Count ? sortedRaw[i] : null;
                result.Add(Suggest(sortedCells[i], rf, rf != null ? 0.5 : 0, "ordinal"));
            }
            return result;
        }

        private static CellLinkSuggestion Suggest(IsolatedCell cell, RawFileRef? rf, double conf, string method)
            => new CellLinkSuggestion
            {
                CellId = cell.CellId,
                DropNo = cell.DropNo,
                TargetWell = cell.TargetWell,
                RawFileId = rf?.RawFileId,
                RawFileName = rf?.RawFileName,
                Confidence = conf,
                Method = method
            };

        // ----------------------------------------------------------------- persistence

        /// <summary>
        /// Applies links in one transaction. Suggestions with a null RawFileId are skipped.
        /// When <paramref name="clearRunIdFirst"/> is given, that run's existing links are wiped inside the SAME
        /// transaction, so a failure part-way can never leave the run stripped of the links it started with -
        /// clearing and re-linking commit together or not at all.
        /// </summary>
        public async Task<int> ApplyLinksAsync(IEnumerable<CellLinkSuggestion> links, int? clearRunIdFirst = null)
        {
            return await WithConnectionAsync(async conn =>
            {
                using var tx = conn.BeginTransaction();
                int n = 0;
                try
                {
                    if (clearRunIdFirst != null)
                    {
                        using var clearCmd = conn.CreateCommand();
                        clearCmd.Transaction = tx;
                        clearCmd.CommandText = ClearLinksSql;
                        clearCmd.Parameters.AddWithValue("@r", clearRunIdFirst.Value);
                        await clearCmd.ExecuteNonQueryAsync();
                    }

                    foreach (var link in links)
                    {
                        if (link.RawFileId == null) continue;
                        using var cmd = conn.CreateCommand();
                        cmd.Transaction = tx;
                        cmd.CommandText = @"
                            UPDATE isolated_cells
                            SET raw_file_id = @rf, link_method = @m, link_confidence = @c
                            WHERE cell_id = @cell";
                        cmd.Parameters.AddWithValue("@rf", link.RawFileId);
                        cmd.Parameters.AddWithValue("@m", (object?)link.Method ?? DBNull.Value);
                        cmd.Parameters.AddWithValue("@c", (object?)link.Confidence ?? DBNull.Value);
                        cmd.Parameters.AddWithValue("@cell", link.CellId);
                        n += await cmd.ExecuteNonQueryAsync();
                    }
                    await tx.CommitAsync();
                    return n;
                }
                catch
                {
                    try { await tx.RollbackAsync(); } catch { }
                    throw;
                }
            });
        }

        private const string ClearLinksSql =
            "UPDATE isolated_cells SET raw_file_id = NULL, link_method = NULL, link_confidence = NULL WHERE cellenone_run_id = @r";

        /// <summary>Clears all links for a run (sets raw_file_id/link_method/link_confidence to NULL).</summary>
        public Task ClearLinksAsync(int cellenOneRunId)
        {
            return ExecuteNonQueryAsync(
                ClearLinksSql,
                cmd => cmd.Parameters.AddWithValue("@r", cellenOneRunId));
        }

        /// <summary>How many cells in a run currently carry a raw-file link. Used to state what a clear would destroy.</summary>
        public Task<int> CountLinkedCellsAsync(int cellenOneRunId)
        {
            return ExecuteScalarAsync<int>(
                "SELECT COUNT(*) FROM isolated_cells WHERE cellenone_run_id = @r AND raw_file_id IS NOT NULL",
                cmd => cmd.Parameters.AddWithValue("@r", cellenOneRunId));
        }

        // ----------------------------------------------------------------- helpers

        private static IEnumerable<string> Tokenize(string s)
            => Regex.Split(s, "[^A-Za-z0-9]+").Where(t => t.Length > 0);

        /// <summary>"A-1" / "A_1" / "A 1" -> "A1" for substring matching.</summary>
        private static string NormalizeWell(string? well)
            => string.IsNullOrEmpty(well) ? "" : Regex.Replace(well, "[^A-Za-z0-9]", "");

        /// <summary>Natural (numeric-aware) string comparer so File10 sorts after File2.</summary>
        private sealed class NaturalComparer : IComparer<string>
        {
            public static readonly NaturalComparer Instance = new();
            private static readonly Regex Chunk = new(@"\d+|\D+", RegexOptions.Compiled);

            public int Compare(string? a, string? b)
            {
                if (a == null) return b == null ? 0 : -1;
                if (b == null) return 1;
                var ax = Chunk.Matches(a);
                var bx = Chunk.Matches(b);
                int n = Math.Min(ax.Count, bx.Count);
                for (int i = 0; i < n; i++)
                {
                    string sa = ax[i].Value, sb = bx[i].Value;
                    int cmp;
                    if (char.IsDigit(sa[0]) && char.IsDigit(sb[0]))
                    {
                        // Compare as numbers (trim leading zeros via BigInteger-free length+lexical fallback).
                        sa = sa.TrimStart('0'); sb = sb.TrimStart('0');
                        cmp = sa.Length != sb.Length ? sa.Length - sb.Length : string.CompareOrdinal(sa, sb);
                    }
                    else
                    {
                        cmp = string.Compare(sa, sb, StringComparison.OrdinalIgnoreCase);
                    }
                    if (cmp != 0) return cmp;
                }
                return ax.Count - bx.Count;
            }
        }
    }
}
