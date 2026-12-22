using System.Collections.Generic;
using System.Linq;

namespace SCPBrowser
{
    public class CellMetadata
    {
        public string CellID { get; set; }
        public string Age { get; set; }
        public string Sex { get; set; }
        public string Batch { get; set; }
        public string CellType { get; set; }
        public int? GenesDetected { get; set; }
        public long? TotalReads { get; set; }
        public long? MappedReads { get; set; }
        public double? MappingRate { get; set; }
    }

    /// <summary>How a reference stores expression: log2(value + 1), or linear values (counts, TPM, intensities).</summary>
    public enum ExpressionScale { Log2, Linear }

    /// <summary>How a reference stores the share of a class's cells that detect a gene: 0 to 1, or 0 to 100.</summary>
    public enum DetectionScale { Fraction, Percent }

    /// <summary>
    /// The scales of a reference's numbers. A producer that knows them records them and they are stored with the
    /// reference; the guess below is used only for a reference whose producer could not know (a .pref file's
    /// expression) and for references stored before scales were recorded, so they keep the scale they were always
    /// read with.
    /// </summary>
    public static class ReferenceScales
    {
        /// <summary>Log2 when no median exceeds 40 (log2 abundances essentially never do), else linear.</summary>
        public static ExpressionScale GuessExpression(IEnumerable<CellTypeProfile> profiles)
        {
            var medians = (profiles ?? Enumerable.Empty<CellTypeProfile>())
                .SelectMany(p => (p.MedianExpression ?? new Dictionary<string, double>()).Values).ToList();
            return medians.Count == 0 || medians.Max() <= 40.0 ? ExpressionScale.Log2 : ExpressionScale.Linear;
        }

        /// <summary>Percent when any detection share exceeds 1.5 (a fraction cannot exceed 1), else fraction.</summary>
        public static DetectionScale GuessDetection(IEnumerable<CellTypeProfile> profiles)
        {
            var shares = (profiles ?? Enumerable.Empty<CellTypeProfile>())
                .SelectMany(p => (p.PercentExpressing ?? new Dictionary<string, double>()).Values).ToList();
            return shares.Count > 0 && shares.Max() > 1.5 ? DetectionScale.Percent : DetectionScale.Fraction;
        }

        public static string ToText(ExpressionScale scale) => scale == ExpressionScale.Log2 ? "log2" : "linear";
        public static string ToText(DetectionScale scale) => scale == DetectionScale.Percent ? "percent" : "fraction";

        public static ExpressionScale? ParseExpression(string text) => text switch
        {
            "log2" => ExpressionScale.Log2,
            "linear" => ExpressionScale.Linear,
            _ => null
        };

        public static DetectionScale? ParseDetection(string text) => text switch
        {
            "percent" => DetectionScale.Percent,
            "fraction" => DetectionScale.Fraction,
            _ => null
        };
    }

    public class GeneExpressionRecord
    {
        public int GeneId { get; set; }
        public int CellId { get; set; }
        /// <summary>The value in the count table: a count, or any other non-negative number (decimals included).</summary>
        public double Count { get; set; }
    }

    /// <summary>
    /// Lookup table for genes - converts gene names to integer IDs. Names are compared with
    /// <see cref="GeneNameUtility.Comparer"/>, as in every reference profile, and keep the case they were first met in.
    /// </summary>
    public class GeneLookup
    {
        private Dictionary<string, int> _nameToId = new Dictionary<string, int>(GeneNameUtility.Comparer);
        private Dictionary<int, string> _idToName = new Dictionary<int, string>();
        private int _nextId = 1;

        public int GetOrAddGeneId(string geneName)
        {
            if (_nameToId.TryGetValue(geneName, out int id))
                return id;

            id = _nextId++;
            _nameToId[geneName] = id;
            _idToName[id] = geneName;
            return id;
        }

        public string GetGeneName(int geneId)
        {
            return _idToName.TryGetValue(geneId, out string name) ? name : null;
        }

        public int Count => _nameToId.Count;
    }

    /// <summary>
    /// Lookup table for the cells of the count table - converts cell IDs to integer IDs (0 for a name it does not hold)
    /// </summary>
    public class CellLookup
    {
        private Dictionary<string, int> _nameToId = new Dictionary<string, int>();
        private int _nextId = 1;

        public int GetOrAddCellId(string cellName)
        {
            if (_nameToId.TryGetValue(cellName, out int id))
                return id;

            id = _nextId++;
            _nameToId[cellName] = id;
            return id;
        }

        public int GetCellId(string cellName)
        {
            return _nameToId.TryGetValue(cellName, out int id) ? id : 0;
        }

        /// <summary>The cell names, in the order of the count table.</summary>
        public IEnumerable<string> Names => _nameToId.Keys;

        public int Count => _nameToId.Count;
    }

    /// <summary>
    /// Result from parsing transcriptomic data - NOW INCLUDES CELL TYPE PROFILES
    /// </summary>
    public class ParsedTranscriptomicData
    {
        // NEW: Cell type profiles (aggregated data)
        public List<CellTypeProfile> CellTypeProfiles { get; set; }

        // NEW: Metadata about each cell type
        public List<CellTypeMetadata> CellTypeMetadata { get; set; }

        /// <summary>
        /// Values of the count table that could not be imported: not a number in the invariant culture (decimal point,
        /// no thousands separator), not finite, or negative. Empty fields are not counted (they mean "not measured").
        /// </summary>
        public int SkippedValues { get; set; }

        /// <summary>The first few skipped values with their row, gene and cell, for the message shown to the user.</summary>
        public List<string> SkippedValueExamples { get; set; } = new List<string>();

        /// <summary>
        /// What else of a count table and its metadata was left out or joined, one plain sentence or two each, for the
        /// message shown to the user: cells not found, types without a value, short rows, repeated genes and cells.
        /// </summary>
        public List<string> Notes { get; } = new List<string>();

        /// <summary>Scale of the expression values, when the producer knows it; null means "guess when stored".</summary>
        public ExpressionScale? ExpressionScale { get; set; }

        /// <summary>Scale of the detection shares, when the producer knows it; null means "guess when stored".</summary>
        public DetectionScale? DetectionScale { get; set; }

        /// <summary>The cells of the whole reference, for a file that does not say how many each type has; otherwise null.</summary>
        public int? TotalCells { get; set; }

        /// <summary>True when the profiles hold chosen marker genes only (see <see cref="Services.MarkerPanel"/>).</summary>
        public bool IsMarkerPanel { get; set; }

        /// <summary>
        /// The runs the profiles were built from, with the class of each (run to class), when they were built from
        /// runs; null for a reference given as profiles (a count table or a reference file).
        /// </summary>
        public Dictionary<string, string> SourceRuns { get; set; }

        /// <summary>
        /// The reference's own scale for the profile classifier, made when the reference was built from runs and from the
        /// same values as its profiles: each reference cell scored against the reference without it. Null when there is
        /// no such scale (a reference given as profiles).
        /// </summary>
        public List<Services.HeldOutCell> HeldOutCells { get; set; }

        // Keep these for backwards compatibility during transition
        public List<GeneExpressionRecord> ExpressionRecords { get; set; }
        public List<CellMetadata> Metadata { get; set; }
        public GeneLookup GeneLookup { get; set; }
        public CellLookup CellLookup { get; set; }

        public ParsedTranscriptomicData()
        {
            CellTypeProfiles = new List<CellTypeProfile>();
            CellTypeMetadata = new List<CellTypeMetadata>();
            ExpressionRecords = new List<GeneExpressionRecord>();
            Metadata = new List<CellMetadata>();
            GeneLookup = new GeneLookup();
            CellLookup = new CellLookup();
        }
    }

    /// <summary>
    /// NEW VERSION: Stores aggregated cell type profiles instead of individual cells
    /// This is MUCH faster to load and use for predictions
    /// </summary>
    public class TranscriptomicDatabase
    {
        /// <summary>
        /// Cell type profiles: cell type name -> aggregated gene expression profile
        /// This replaces the old GeneExpression dictionary
        /// </summary>
        public Dictionary<string, CellTypeProfile> CellTypeProfiles { get; set; }

        /// <summary>
        /// Metadata about each cell type (count, age range, etc.)
        /// This replaces the old CellMetadata and CellTypeIndex
        /// </summary>
        public Dictionary<string, CellTypeMetadata> CellTypeMetadata { get; set; }

        /// <summary>
        /// True for a reference of chosen marker genes only, as its file says (stored with the reference). Its cells are
        /// judged by the share of the panel they detect (see <see cref="Services.MarkerPanel"/>).
        /// </summary>
        public bool IsMarkerPanel { get; set; }

        /// <summary>Scale of the expression values (stored with the reference); null when unknown.</summary>
        public ExpressionScale? ExpressionScale { get; set; }

        /// <summary>Scale of the detection shares (stored with the reference); null when unknown.</summary>
        public DetectionScale? DetectionScale { get; set; }

        /// <summary>
        /// The runs the profiles were built from, with the class of each (stored with the reference), when they were
        /// built from runs; null for a reference given as profiles or stored before the runs were recorded.
        /// </summary>
        public Dictionary<string, string> SourceRuns { get; set; }

        /// <summary>
        /// The reference's own scale for the profile classifier, kept with it since it was built (see
        /// <see cref="ParsedTranscriptomicData.HeldOutCells"/>); null for a reference without one.
        /// </summary>
        public List<Services.HeldOutCell> HeldOutCells { get; set; }

        /// <summary>The expression scale: the stored one, or the guess for a reference that carries none.</summary>
        public ExpressionScale ResolvedExpressionScale =>
            ExpressionScale ?? ReferenceScales.GuessExpression(CellTypeProfiles?.Values);

        /// <summary>The detection scale: the stored one, or the guess for a reference that carries none.</summary>
        public DetectionScale ResolvedDetectionScale =>
            DetectionScale ?? ReferenceScales.GuessDetection(CellTypeProfiles?.Values);

        public TranscriptomicDatabase()
        {
            CellTypeProfiles = new Dictionary<string, CellTypeProfile>();
            CellTypeMetadata = new Dictionary<string, CellTypeMetadata>();
        }

        /// <summary>
        /// A reference held in memory, built from parsed profiles with the producer's scales. Class names are compared
        /// without regard to case and the first profile (and metadata) of a name is kept.
        /// </summary>
        public static TranscriptomicDatabase FromParsed(ParsedTranscriptomicData parsed) => new TranscriptomicDatabase
        {
            CellTypeProfiles = (parsed?.CellTypeProfiles ?? new List<CellTypeProfile>())
                .GroupBy(p => p.CellType, System.StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First(), System.StringComparer.OrdinalIgnoreCase),
            CellTypeMetadata = (parsed?.CellTypeMetadata ?? new List<CellTypeMetadata>())
                .GroupBy(m => m.CellType, System.StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First(), System.StringComparer.OrdinalIgnoreCase),
            IsMarkerPanel = parsed?.IsMarkerPanel == true,
            ExpressionScale = parsed?.ExpressionScale,
            DetectionScale = parsed?.DetectionScale,
            SourceRuns = parsed?.SourceRuns == null ? null : new Dictionary<string, string>(parsed.SourceRuns, System.StringComparer.Ordinal),
            HeldOutCells = parsed?.HeldOutCells == null ? null : new List<Services.HeldOutCell>(parsed.HeldOutCells)
        };

        /// <summary>
        /// Total number of unique genes across all cell type profiles
        /// </summary>
        public int TotalGenes
        {
            get
            {
                var allGenes = new HashSet<string>(GeneNameUtility.Comparer);
                foreach (var profile in CellTypeProfiles.Values)
                {
                    foreach (var gene in profile.MedianExpression.Keys)
                    {
                        allGenes.Add(gene);
                    }
                }
                return allGenes.Count;
            }
        }

        /// <summary>The cells of the whole reference as its file gives them, when it does not say how many each type has.</summary>
        public int? RecordedTotalCells { get; set; }

        /// <summary>
        /// Total number of cells represented across all cell types; 0 when the reference does not say.
        /// </summary>
        public int TotalCells => RecordedTotalCells ?? CellTypeMetadata.Values.Sum(m => m.CellCount);

        /// <summary><see cref="TotalCells"/> for a screen: "1,234", or "not recorded".</summary>
        public string TotalCellsText => TotalCells == 0 ? "not recorded" : TotalCells.ToString("N0");

        /// <summary><see cref="TotalCells"/> in words: "1,234 cells", or "cells not recorded".</summary>
        public string CellsText => TotalCells == 0 ? "cells not recorded" : $"{TotalCells:N0} cells";

        /// <summary>
        /// Total number of distinct cell types
        /// </summary>
        public int TotalCellTypes => CellTypeProfiles.Count;
    }
}