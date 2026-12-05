using System;
using System.Collections.Generic;
using System.Linq;
using MathNet.Numerics.Statistics;

namespace SCPBrowser.Services
{
    /// <summary>
    /// The profile classifier: a cell is compared with each class profile of the reference by the Spearman correlation
    /// of its abundances against the profile's medians, over the genes the cell detects that the profile holds with a
    /// median above zero, and the class with the highest correlation is the call. Every class's value is returned, best
    /// first.
    /// <para>
    /// Ties are decided without regard to the order of any dictionary: equal correlations go to the first class name in
    /// ordinal order. A class that cannot be scored (fewer than <see cref="MinSharedGenes"/> genes shared with the cell,
    /// or values with no spread) has no correlation, is listed after every scored class, and never wins; a cell for
    /// which no class can be scored gets no call.
    /// </para>
    /// <para>
    /// Only ranks enter the value, so the scale of the reference (linear or log2) does not matter, and a gene name
    /// matches whatever its case. The value is the one the QScore classifier computes as its first channel: the same
    /// genes, in the order of the cell's abundances, ranked by the same routine (QScore ranks a linear reference after
    /// taking log2(value + 1), which keeps the order). On the same reference and the same cell the two give the same
    /// number, and the call is the one the evaluation harness reports for that channel alone,
    /// except that the harness lets a class it could not score (counted as 0) beat classes whose correlation is below 0.
    /// </para>
    /// The classifier holds no state that changes after construction, so one instance may score cells on several threads.
    /// </summary>
    public sealed class ProfileClassifier
    {
        /// <summary>The fewest genes a cell and a class profile must share for the class to be scored.</summary>
        public const int MinSharedGenes = 3;

        private readonly List<string> _classes;
        private readonly Dictionary<string, Dictionary<string, double>> _profiles = new(StringComparer.OrdinalIgnoreCase);

        /// <param name="reference">A reference with at least two class profiles.</param>
        public ProfileClassifier(TranscriptomicDatabase reference)
        {
            if (reference?.CellTypeProfiles == null || reference.CellTypeProfiles.Count < 2)
                throw new ArgumentException("Need at least two cell-type profiles.", nameof(reference));

            _classes = reference.CellTypeProfiles.Keys.OrderBy(c => c, StringComparer.Ordinal).ToList();
            foreach (string cls in _classes)
            {
                // A median of zero or below (linear) or log2(intensity + 1) of zero (log2) is not a detection.
                var column = GeneNameUtility.ToReferenceColumn(reference.CellTypeProfiles[cls].MedianExpression);
                var profile = new Dictionary<string, double>(column.Count, GeneNameUtility.Comparer);
                foreach (var (gene, median) in column)
                    if (median > 0) profile[gene] = median;
                _profiles[cls] = profile;
            }
        }

        /// <summary>The classes of the reference, in ordinal order of their names.</summary>
        public IReadOnlyList<string> Classes => _classes;

        /// <summary>
        /// One class profile as the classifier uses it: gene to median, only genes with a median above zero, gene names
        /// matched without regard to case. Null for a class the reference does not hold.
        /// </summary>
        public IReadOnlyDictionary<string, double> ProfileOf(string cls) =>
            cls != null && _profiles.TryGetValue(cls, out var profile) ? profile : null;

        /// <summary>
        /// Scores one cell (gene to abundance, as the shared extraction gives it) against every class that is not
        /// excluded. Excluded class names match without regard to case.
        /// </summary>
        public ProfileResult Score(Dictionary<string, double> abundances, IEnumerable<string> excludedClasses = null)
        {
            var cell = GeneNameUtility.ToCellAbundances(abundances) ?? new Dictionary<string, double>(GeneNameUtility.Comparer);
            var excluded = excludedClasses == null
                ? null
                : new HashSet<string>(excludedClasses.Where(c => c != null), StringComparer.OrdinalIgnoreCase);

            var values = new List<ClassCorrelation>(_classes.Count);
            foreach (string cls in _classes)
            {
                if (excluded != null && excluded.Contains(cls)) continue;
                double r = Correlate(cell, _profiles[cls], out int shared);
                values.Add(new ClassCorrelation(cls, r, shared));
            }

            values.Sort(BestFirst);
            return new ProfileResult(values, cell.Count);
        }

        /// <summary>
        /// The Spearman correlation of a cell against one class profile over the genes the cell holds that the profile
        /// holds with a value above zero, taken in the order of the cell's abundances; ties within either side share
        /// their average rank. NaN when fewer than <see cref="MinSharedGenes"/> genes are shared or either side has no
        /// spread. <paramref name="shared"/> is the number of genes the two have in common.
        /// </summary>
        public static double Correlate(Dictionary<string, double> cell, IReadOnlyDictionary<string, double> profile, out int shared)
        {
            var cellValues = new List<double>();
            var profileValues = new List<double>();
            foreach (var (gene, abundance) in cell)
            {
                if (!profile.TryGetValue(gene, out double median) || !(median > 0)) continue;
                cellValues.Add(abundance);
                profileValues.Add(median);
            }

            shared = cellValues.Count;
            if (shared < MinSharedGenes) return double.NaN;
            return Correlation.Spearman(cellValues.ToArray(), profileValues.ToArray());
        }

        /// <summary>Scored classes first, by correlation from highest to lowest, then by class name in ordinal order.</summary>
        private static int BestFirst(ClassCorrelation a, ClassCorrelation b)
        {
            if (a.IsScored != b.IsScored) return a.IsScored ? -1 : 1;
            if (a.IsScored)
            {
                int byValue = b.Correlation.CompareTo(a.Correlation);
                if (byValue != 0) return byValue;
            }
            return string.CompareOrdinal(a.Class, b.Class);
        }
    }

    /// <summary>One class's value for one cell: its Spearman correlation and the number of genes it shares with the cell.</summary>
    public readonly record struct ClassCorrelation(string Class, double Correlation, int SharedGenes)
    {
        /// <summary>False when the class could not be scored; <see cref="Correlation"/> is then NaN.</summary>
        public bool IsScored => !double.IsNaN(Correlation);
    }

    /// <summary>The profile classifier's result for one cell.</summary>
    public sealed class ProfileResult
    {
        internal ProfileResult(IReadOnlyList<ClassCorrelation> classes, int detectedGenes)
        {
            Classes = classes;
            DetectedGenes = detectedGenes;
        }

        /// <summary>Every candidate class, best first (see <see cref="ProfileClassifier"/> for the order).</summary>
        public IReadOnlyList<ClassCorrelation> Classes { get; }

        /// <summary>Genes the cell detects.</summary>
        public int DetectedGenes { get; }

        /// <summary>The call: the best scored class, or null when no class could be scored.</summary>
        public string TopClass => Classes.Count > 0 && Classes[0].IsScored ? Classes[0].Class : null;

        /// <summary>The correlation of the call, or NaN when there is none.</summary>
        public double TopCorrelation => TopClass != null ? Classes[0].Correlation : double.NaN;

        /// <summary>The correlation of one class, or NaN when it was not scored or is not a candidate.</summary>
        public double CorrelationOf(string cls)
        {
            foreach (var c in Classes)
                if (string.Equals(c.Class, cls, StringComparison.OrdinalIgnoreCase)) return c.Correlation;
            return double.NaN;
        }
    }
}
