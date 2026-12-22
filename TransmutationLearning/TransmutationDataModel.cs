using System;
using System.Collections.Generic;
using System.Linq;

namespace TransmutationLearning
{
    /// <summary>
    /// Represents a single cell's classification result from SingleR-style output
    /// </summary>
    public class CellClassification
    {
        public string Run { get; set; }
        public Dictionary<string, double> Scores { get; set; } = new Dictionary<string, double>();
        public string Labels { get; set; }
        public double DeltaNext { get; set; }
        public string PrunedLabels { get; set; }

        // Computed properties
        public double MaxScore => Scores.Count > 0 ? Scores.Values.Max() : 0;
        public bool IsPruned => PrunedLabels == "NA" || string.IsNullOrEmpty(PrunedLabels);

        // Ranking data for Distillation
        public List<(string CellType, double Score)> RankedScores { get; private set; } = new List<(string, double)>();
        public string SecondLabel { get; private set; }
        public double SecondScore { get; private set; }
        public int RankOfAssignedLabel { get; private set; }

        /// <summary>
        /// Computes full ranking from Scores dictionary. Call after Scores are populated.
        /// </summary>
        public void ComputeRankings()
        {
            if (Scores == null || Scores.Count == 0)
                return;

            // Sort by score descending
            RankedScores = Scores
                .OrderByDescending(kvp => kvp.Value)
                .Select(kvp => (kvp.Key, kvp.Value))
                .ToList();

            // Second label info
            if (RankedScores.Count >= 2)
            {
                SecondLabel = RankedScores[1].CellType;
                SecondScore = RankedScores[1].Score;
            }
            else
            {
                SecondLabel = null;
                SecondScore = 0;
            }

            // Find where the assigned label ranks (1-based)
            RankOfAssignedLabel = 0;
            for (int i = 0; i < RankedScores.Count; i++)
            {
                if (RankedScores[i].CellType == Labels)
                {
                    RankOfAssignedLabel = i + 1;
                    break;
                }
            }
        }
    }

    /// <summary>
    /// Holds the complete dataset after loading and joining
    /// </summary>
    public class TransmutationDataset
    {
        /// <summary>The names of the two files the data came from, as an export states them.</summary>
        public string DataFile { get; init; } = "";
        public string ClassificationFile { get; init; } = "";

        // Raw data
        public List<CellClassification> Classifications { get; set; } = new List<CellClassification>();
        public Dictionary<string, Dictionary<string, double>> ProteinMatrix { get; set; } = new Dictionary<string, Dictionary<string, double>>();

        // Metadata
        public List<string> AllProteins { get; set; } = new List<string>();
        public List<string> AllRuns { get; set; } = new List<string>();
        public List<string> CellTypes { get; set; } = new List<string>();

        // Summary statistics
        public int TotalProteins => AllProteins.Count;
        public int TotalRuns => AllRuns.Count;
        public int TotalMatchedRuns => Classifications.Count(c => AllRuns.Contains(c.Run));
        public int UnmatchedClassifications => Classifications.Count(c => !AllRuns.Contains(c.Run));

        // Delta statistics
        public double MinDelta => Classifications.Count > 0 ? Classifications.Min(c => c.DeltaNext) : 0;
        public double MaxDelta => Classifications.Count > 0 ? Classifications.Max(c => c.DeltaNext) : 0;
        public double MedianDelta => GetMedian(Classifications.Select(c => c.DeltaNext).ToList());

        private double GetMedian(List<double> values)
        {
            if (values.Count == 0) return 0;
            var sorted = values.OrderBy(v => v).ToList();
            int mid = sorted.Count / 2;
            return sorted.Count % 2 == 0
                ? (sorted[mid - 1] + sorted[mid]) / 2.0
                : sorted[mid];
        }

        /// <summary>
        /// Splits the classified cells three ways: retained (a valid label and at least the threshold), filtered out (a
        /// valid label, a lower delta) and invalid label (excluded whatever the delta).
        /// </summary>
        public FilteredDataset Filter(double threshold, IEnumerable<string> validLabels)
        {
            var filtered = new FilteredDataset { DeltaThreshold = threshold, ValidLabelSet = new HashSet<string>(validLabels) };
            foreach (var cell in Classifications)
            {
                if (!filtered.ValidLabelSet.Contains(cell.Labels))
                    filtered.InvalidLabelCells.Add(cell);
                else if (cell.DeltaNext >= threshold)
                    filtered.RetainedCells.Add(cell);
                else
                    filtered.FilteredOutCells.Add(cell);
            }

            foreach (var group in filtered.RetainedCells.Concat(filtered.FilteredOutCells).GroupBy(c => c.Labels).OrderBy(g => g.Key))
            {
                var deltas = group.Select(c => c.DeltaNext).ToList();
                filtered.CellTypeStats.Add(new CellTypeStatistics
                {
                    CellType = group.Key,
                    TotalCount = deltas.Count,
                    RetainedCount = deltas.Count(d => d >= threshold),
                    MedianDelta = StatisticsHelper.Median(deltas),
                    MinDelta = deltas.Min(),
                    MaxDelta = deltas.Max()
                });
            }
            return filtered;
        }

        /// <summary>
        /// Get cell type distribution
        /// </summary>
        public Dictionary<string, int> GetCellTypeCounts()
        {
            return Classifications
                .GroupBy(c => c.Labels)
                .ToDictionary(g => g.Key, g => g.Count());
        }

        /// <summary>
        /// Get delta values for histogram
        /// </summary>
        public List<double> GetDeltaValues()
        {
            return Classifications.Select(c => c.DeltaNext).ToList();
        }
    }

    /// <summary>
    /// Statistics for a single cell type
    /// </summary>
    public class CellTypeStatistics
    {
        public string CellType { get; set; }
        public int TotalCount { get; set; }
        public int RetainedCount { get; set; }
        public double MedianDelta { get; set; }
        public double MinDelta { get; set; }
        public double MaxDelta { get; set; }
        public double RetentionPercent => TotalCount > 0 ? (RetainedCount * 100.0 / TotalCount) : 0;
    }

    /// <summary>
    /// Result of confidence filtering with valid label set support
    /// </summary>
    public class FilteredDataset
    {
        public double DeltaThreshold { get; set; }
        public HashSet<string> ValidLabelSet { get; set; } = new HashSet<string>();

        // Three buckets
        public List<CellClassification> RetainedCells { get; set; } = new List<CellClassification>();
        public List<CellClassification> FilteredOutCells { get; set; } = new List<CellClassification>();  // Valid label, low delta
        public List<CellClassification> InvalidLabelCells { get; set; } = new List<CellClassification>(); // Invalid label (excluded regardless of delta)

        public List<CellTypeStatistics> CellTypeStats { get; set; } = new List<CellTypeStatistics>();

        // Counts
        public int TotalRetained => RetainedCells.Count;
        public int TotalFiltered => FilteredOutCells.Count;
        public int TotalInvalid => InvalidLabelCells.Count;
        public int TotalValidLabeled => TotalRetained + TotalFiltered;

        // Percentages
        public double RetentionPercent => TotalValidLabeled > 0
            ? (TotalRetained * 100.0 / TotalValidLabeled) : 0;
        public double InvalidPercent => (TotalValidLabeled + TotalInvalid) > 0
            ? (TotalInvalid * 100.0 / (TotalValidLabeled + TotalInvalid)) : 0;

        // Invalid label diagnostics
        public Dictionary<string, int> InvalidLabelDistribution => InvalidLabelCells
            .GroupBy(c => c.Labels)
            .ToDictionary(g => g.Key, g => g.Count());

        public Dictionary<string, double> InvalidLabelMedianDelta => InvalidLabelCells
            .GroupBy(c => c.Labels)
            .ToDictionary(g => g.Key, g => StatisticsHelper.Median(g.Select(c => c.DeltaNext)));
    }

    /// <summary>One protein over a list of cells: its values (NaN where it was not detected) and the cells in order of value.</summary>
    public sealed class RankedValues
    {
        public double[] Values { get; }
        public int[] Order { get; }

        public RankedValues(IEnumerable<double> values)
        {
            Values = values.ToArray();
            Order = Enumerable.Range(0, Values.Length).Where(i => !double.IsNaN(Values[i])).OrderBy(i => Values[i]).ToArray();
        }
    }

    /// <summary>
    /// Statistical helper methods
    /// </summary>
    public static class StatisticsHelper
    {
        /// <summary>
        /// Otsu's method for automatic threshold selection
        /// Finds threshold that minimizes intra-class variance
        /// </summary>
        public static double ComputeOtsuThreshold(List<double> values, int numBins = 100)
        {
            if (values == null || values.Count < 2)
                return 0;

            double min = values.Min();
            double max = values.Max();

            if (max - min < 1e-10)
                return min;

            // Create histogram
            double binWidth = (max - min) / numBins;
            int[] histogram = new int[numBins];

            foreach (var v in values)
            {
                int bin = Math.Min((int)((v - min) / binWidth), numBins - 1);
                histogram[bin]++;
            }

            int total = values.Count;
            double sum = 0;
            for (int i = 0; i < numBins; i++)
                sum += i * histogram[i];

            double sumB = 0;
            int wB = 0;
            double maxVariance = 0;
            int bestThreshold = 0;

            for (int t = 0; t < numBins; t++)
            {
                wB += histogram[t];
                if (wB == 0) continue;

                int wF = total - wB;
                if (wF == 0) break;

                sumB += t * histogram[t];
                double mB = sumB / wB;
                double mF = (sum - sumB) / wF;
                double variance = wB * wF * (mB - mF) * (mB - mF);

                if (variance > maxVariance)
                {
                    maxVariance = variance;
                    bestThreshold = t;
                }
            }

            return min + (bestThreshold + 0.5) * binWidth;
        }

        /// <summary>
        /// Compute histogram bins for visualization
        /// </summary>
        public static (double[] binEdges, int[] counts) ComputeHistogram(List<double> values, int numBins = 30)
        {
            if (values == null || values.Count == 0)
                return (new double[0], new int[0]);

            double min = values.Min();
            double max = values.Max();

            // Add small padding to include max value
            double range = max - min;
            if (range < 1e-10)
            {
                return (new double[] { min, min + 0.1 }, new int[] { values.Count });
            }

            double binWidth = range / numBins;
            double[] binEdges = new double[numBins + 1];
            int[] counts = new int[numBins];

            for (int i = 0; i <= numBins; i++)
                binEdges[i] = min + i * binWidth;

            foreach (var v in values)
            {
                int bin = Math.Min((int)((v - min) / binWidth), numBins - 1);
                counts[bin]++;
            }

            return (binEdges, counts);
        }

        /// <summary>
        /// Get median of a list
        /// </summary>
        public static double Median(IEnumerable<double> values)
        {
            var sorted = values.OrderBy(v => v).ToList();
            if (sorted.Count == 0) return 0;
            int mid = sorted.Count / 2;
            return sorted.Count % 2 == 0
                ? (sorted[mid - 1] + sorted[mid]) / 2.0
                : sorted[mid];
        }

        /// <summary>
        /// Kruskal-Wallis H test - non-parametric test for differences between groups
        /// </summary>
        /// <param name="groups">List of groups, each containing values</param>
        /// <returns>H statistic and p-value</returns>
        public static (double H, double pValue) KruskalWallisTest(List<List<double>> groups)
        {
            if (groups == null || groups.Count < 2)
                return (0, 1);

            // Remove empty groups
            groups = groups.Where(g => g != null && g.Count > 0).ToList();
            if (groups.Count < 2)
                return (0, 1);

            // Combine all values with group index
            var allValues = new List<(double value, int groupIndex)>();
            for (int i = 0; i < groups.Count; i++)
            {
                foreach (var v in groups[i])
                {
                    allValues.Add((v, i));
                }
            }

            int N = allValues.Count;
            if (N < 3)
                return (0, 1);

            // Rank all values (handle ties with average rank)
            var ranked = allValues
                .Select((item, idx) => new { item.value, item.groupIndex, originalIndex = idx })
                .OrderBy(x => x.value)
                .ToList();

            double[] ranks = new double[N];
            int i2 = 0;
            while (i2 < N)
            {
                int j = i2;
                // Find all ties
                while (j < N - 1 && Math.Abs(ranked[j + 1].value - ranked[i2].value) < 1e-10)
                    j++;

                // Average rank for ties
                double avgRank = (i2 + j) / 2.0 + 1; // +1 because ranks are 1-based
                for (int k = i2; k <= j; k++)
                    ranks[ranked[k].originalIndex] = avgRank;

                i2 = j + 1;
            }

            // Calculate sum of ranks for each group
            double[] rankSums = new double[groups.Count];
            int[] groupSizes = new int[groups.Count];

            for (int i = 0; i < N; i++)
            {
                int groupIdx = allValues[i].groupIndex;
                rankSums[groupIdx] += ranks[i];
                groupSizes[groupIdx]++;
            }

            // Calculate H statistic
            double H = 0;
            for (int i = 0; i < groups.Count; i++)
            {
                if (groupSizes[i] > 0)
                {
                    H += (rankSums[i] * rankSums[i]) / groupSizes[i];
                }
            }
            H = (12.0 / (N * (N + 1))) * H - 3 * (N + 1);

            // Degrees of freedom
            int df = groups.Count - 1;

            // P-value from chi-squared distribution (approximation)
            double pValue = ChiSquaredPValue(H, df);

            return (H, pValue);
        }

        /// <summary>
        /// Approximate p-value from chi-squared distribution
        /// Uses the incomplete gamma function approximation
        /// </summary>
        public static double ChiSquaredPValue(double x, int df)
        {
            if (x <= 0 || df <= 0)
                return 1.0;

            // Use regularized incomplete gamma function: P(a,x) = γ(a,x)/Γ(a)
            // For chi-squared: p-value = 1 - P(df/2, x/2)
            double a = df / 2.0;
            double z = x / 2.0;

            return 1.0 - RegularizedGammaP(a, z);
        }

        /// <summary>
        /// Regularized lower incomplete gamma function P(a,x)
        /// Uses series expansion for small x, continued fraction for large x
        /// </summary>
        private static double RegularizedGammaP(double a, double x)
        {
            if (x < 0 || a <= 0)
                return 0;

            if (x < a + 1)
            {
                // Series expansion
                return GammaSeriesP(a, x);
            }
            else
            {
                // Continued fraction
                return 1.0 - GammaContinuedFractionQ(a, x);
            }
        }

        private static double GammaSeriesP(double a, double x)
        {
            double sum = 1.0 / a;
            double term = sum;
            for (int n = 1; n < 100; n++)
            {
                term *= x / (a + n);
                sum += term;
                if (Math.Abs(term) < Math.Abs(sum) * 1e-10)
                    break;
            }
            return sum * Math.Exp(-x + a * Math.Log(x) - LogGamma(a));
        }

        private static double GammaContinuedFractionQ(double a, double x)
        {
            double b = x + 1 - a;
            double c = 1.0 / 1e-30;
            double d = 1.0 / b;
            double h = d;

            for (int i = 1; i < 100; i++)
            {
                double an = -i * (i - a);
                b += 2;
                d = an * d + b;
                if (Math.Abs(d) < 1e-30) d = 1e-30;
                c = b + an / c;
                if (Math.Abs(c) < 1e-30) c = 1e-30;
                d = 1.0 / d;
                double del = d * c;
                h *= del;
                if (Math.Abs(del - 1.0) < 1e-10)
                    break;
            }

            return Math.Exp(-x + a * Math.Log(x) - LogGamma(a)) * h;
        }

        /// <summary>
        /// Log of gamma function using Lanczos approximation
        /// </summary>
        private static double LogGamma(double x)
        {
            double[] coef = { 76.18009172947146, -86.50532032941677,
                             24.01409824083091, -1.231739572450155,
                             0.1208650973866179e-2, -0.5395239384953e-5 };

            double y = x;
            double tmp = x + 5.5;
            tmp -= (x + 0.5) * Math.Log(tmp);
            double ser = 1.000000000190015;
            for (int j = 0; j < 6; j++)
                ser += coef[j] / ++y;
            return -tmp + Math.Log(2.5066282746310005 * ser / x);
        }

        /// <summary>
        /// Benjamini-Hochberg FDR correction.
        /// Computes q-values (FDR-adjusted p-values) for a list of p-values.
        /// </summary>
        /// <param name="pValues">List of raw p-values</param>
        /// <returns>List of q-values in the same order as input</returns>
        public static List<double> BenjaminiHochberg(List<double> pValues)
        {
            int n = pValues.Count;
            if (n == 0) return new List<double>();

            // Create indexed list and sort by p-value
            var indexed = pValues
                .Select((p, i) => (pValue: p, index: i))
                .OrderBy(x => x.pValue)
                .ToList();

            // Compute q-values
            var qValues = new double[n];
            double minQ = 1.0;

            // Work backwards to enforce monotonicity
            for (int i = n - 1; i >= 0; i--)
            {
                int rank = i + 1;
                double q = indexed[i].pValue * n / rank;
                q = Math.Min(q, 1.0);
                q = Math.Min(q, minQ);  // Enforce monotonicity
                minQ = q;
                qValues[indexed[i].index] = q;
            }

            return qValues.ToList();
        }

        /// <summary>
        /// Spearman correlation of two proteins over the cells where both have a value; tied values share their mean rank.
        /// 0 with fewer than <paramref name="minShared"/> such cells, or when either side does not vary.
        /// </summary>
        public static double Spearman(RankedValues x, RankedValues y, int minShared)
        {
            int cells = x.Values.Length;
            if (_ranksX == null || _ranksX.Length < cells)
                (_ranksX, _ranksY, _ties) = (new double[cells], new double[cells], new int[cells]);
            var (ranksX, ranksY) = (_ranksX, _ranksY);

            int n = RankWhereShared(x, y, ranksX, _ties);
            if (n < minShared)
                return 0;
            RankWhereShared(y, x, ranksY, _ties);

            double mean = (n + 1) / 2.0, products = 0, squaresX = 0, squaresY = 0;
            foreach (int cell in x.Order)
            {
                if (double.IsNaN(y.Values[cell]))
                    continue;
                double dx = ranksX[cell] - mean, dy = ranksY[cell] - mean;
                products += dx * dy;
                squaresX += dx * dx;
                squaresY += dy * dy;
            }
            return squaresX == 0 || squaresY == 0 ? 0 : products / Math.Sqrt(squaresX * squaresY);
        }

        // Room to work in, one set per thread: the filter compares hundreds of thousands of pairs.
        [ThreadStatic] private static double[] _ranksX, _ranksY;
        [ThreadStatic] private static int[] _ties;

        /// <summary>
        /// Writes the ranks (from 1) of <paramref name="of"/> among the cells where <paramref name="other"/> has a value too,
        /// and returns how many cells these are.
        /// </summary>
        private static int RankWhereShared(RankedValues of, RankedValues other, double[] ranks, int[] ties)
        {
            int shared = 0, tied = 0;
            foreach (int cell in of.Order)
            {
                if (double.IsNaN(other.Values[cell]))
                    continue;
                if (tied > 0 && of.Values[ties[0]] != of.Values[cell])
                    Close();
                ties[tied++] = cell;
                shared++;
            }
            Close();
            return shared;

            void Close()
            {
                double rank = shared - (tied - 1) / 2.0;
                for (int i = 0; i < tied; i++)
                    ranks[ties[i]] = rank;
                tied = 0;
            }
        }

        public static double SpearmanCorrelation(double[] x, double[] y)
        {
            if (x.Length != y.Length || x.Length == 0)
                return 0;

            // Get pairwise complete observations
            var pairs = new List<(double xVal, double yVal)>();
            for (int i = 0; i < x.Length; i++)
            {
                if (!double.IsNaN(x[i]) && !double.IsNaN(y[i]))
                    pairs.Add((x[i], y[i]));
            }

            // Need at least 3 pairs for meaningful correlation
            if (pairs.Count < 3)
                return 0;

            // Compute ranks for x values
            var xRanks = ComputeRanks(pairs.Select(p => p.xVal).ToArray());
            var yRanks = ComputeRanks(pairs.Select(p => p.yVal).ToArray());

            // Pearson correlation on ranks = Spearman correlation
            return PearsonCorrelation(xRanks, yRanks);
        }

        /// <summary>
        /// Compute ranks with average rank for ties
        /// </summary>
        private static double[] ComputeRanks(double[] values)
        {
            int n = values.Length;
            var indexed = values
                .Select((v, i) => (value: v, index: i))
                .OrderBy(x => x.value)
                .ToList();

            var ranks = new double[n];
            int i = 0;
            while (i < n)
            {
                int j = i;
                // Find all ties
                while (j < n - 1 && Math.Abs(indexed[j + 1].value - indexed[i].value) < 1e-10)
                    j++;

                // Average rank for ties (1-based)
                double avgRank = (i + j) / 2.0 + 1;
                for (int k = i; k <= j; k++)
                    ranks[indexed[k].index] = avgRank;

                i = j + 1;
            }

            return ranks;
        }

        /// <summary>
        /// Compute Pearson correlation coefficient
        /// </summary>
        private static double PearsonCorrelation(double[] x, double[] y)
        {
            int n = x.Length;
            if (n == 0) return 0;

            double sumX = 0, sumY = 0, sumXY = 0, sumX2 = 0, sumY2 = 0;
            for (int i = 0; i < n; i++)
            {
                sumX += x[i];
                sumY += y[i];
                sumXY += x[i] * y[i];
                sumX2 += x[i] * x[i];
                sumY2 += y[i] * y[i];
            }

            double denom = Math.Sqrt((n * sumX2 - sumX * sumX) * (n * sumY2 - sumY * sumY));
            if (denom < 1e-10)
                return 0;

            return (n * sumXY - sumX * sumY) / denom;
        }
    }

    #region Distillation Models

    /// <summary>
    /// Record of a single cell's reclassification during distillation
    /// </summary>
    public class ReclassificationRecord
    {
        public string Run { get; set; }
        public string OriginalLabel { get; set; }
        public string DistilledLabel { get; set; }
        public double OriginalScore { get; set; }
        public double DistilledScore { get; set; }
        public double ScoreGap { get; set; }
        public double OriginalDelta { get; set; }
        public string Reason { get; set; }

        public bool WasReclassified => OriginalLabel != DistilledLabel;
    }

    /// <summary>
    /// User-defined expected distribution of cell types
    /// </summary>
    public class ExpectedDistribution
    {
        /// <summary>
        /// Cell types in order of expected abundance (index 0 = most expected)
        /// </summary>
        public List<string> RankedCellTypes { get; set; } = new List<string>();

        /// <summary>
        /// Optional: explicit proportions (if user wants to specify percentages)
        /// </summary>
        public Dictionary<string, double> Proportions { get; set; } = new Dictionary<string, double>();

        /// <summary>
        /// Get rank of a cell type (1-based, lower = more expected)
        /// </summary>
        public int GetRank(string cellType)
        {
            int idx = RankedCellTypes.IndexOf(cellType);
            return idx >= 0 ? idx + 1 : RankedCellTypes.Count + 1;
        }

        /// <summary>
        /// Convert rank ordering to proportions using exponential decay
        /// </summary>
        public Dictionary<string, double> ToProportions(double decayFactor = 0.5)
        {
            var result = new Dictionary<string, double>();
            double total = 0;

            for (int i = 0; i < RankedCellTypes.Count; i++)
            {
                double weight = Math.Pow(decayFactor, i);
                result[RankedCellTypes[i]] = weight;
                total += weight;
            }

            // Normalize to sum to 1
            foreach (var key in result.Keys.ToList())
            {
                result[key] /= total;
            }

            return result;
        }
    }

    /// <summary>
    /// Result of the distillation process
    /// </summary>
    public class DistilledDataset
    {
        public ExpectedDistribution ExpectedDistribution { get; set; }
        public double Sensitivity { get; set; }
        public bool DistillationApplied { get; set; }

        /// <summary>
        /// All cells with their (potentially updated) labels
        /// </summary>
        public List<CellClassification> DistilledCells { get; set; } = new List<CellClassification>();

        /// <summary>
        /// Mapping from Run to distilled label (for quick lookup)
        /// </summary>
        public Dictionary<string, string> DistilledLabels { get; set; } = new Dictionary<string, string>();

        /// <summary>
        /// Record of all reclassifications made
        /// </summary>
        public List<ReclassificationRecord> ReclassificationHistory { get; set; } = new List<ReclassificationRecord>();

        /// <summary>The markers chosen together with these labels; empty for a distillation that chooses none.</summary>
        public List<ProteinStatistics> AutoSelectedMarkers { get; set; } = new List<ProteinStatistics>();

        /// <summary>The same distillation on other cells, as the cross-validation needs it for the training cells of a fold.</summary>
        public Func<List<CellClassification>, DistilledDataset> Retrain { get; set; }

        // Statistics
        public int TotalCells => DistilledCells.Count;
        public int ReclassifiedCount => ReclassificationHistory.Count(r => r.WasReclassified);
        public double ReclassificationPercent => TotalCells > 0 ? (ReclassifiedCount * 100.0 / TotalCells) : 0;

        /// <summary>
        /// Get original distribution (before distillation)
        /// </summary>
        public Dictionary<string, int> GetOriginalDistribution()
        {
            return ReclassificationHistory
                .GroupBy(r => r.OriginalLabel)
                .ToDictionary(g => g.Key, g => g.Count());
        }

        /// <summary>
        /// Get distilled distribution (after distillation)
        /// </summary>
        public Dictionary<string, int> GetDistilledDistribution()
        {
            return DistilledLabels.Values
                .GroupBy(v => v)
                .ToDictionary(g => g.Key, g => g.Count());
        }

        /// <summary>
        /// Get reclassifications grouped by original -> distilled transition
        /// </summary>
        public Dictionary<(string From, string To), int> GetTransitionCounts()
        {
            return ReclassificationHistory
                .Where(r => r.WasReclassified)
                .GroupBy(r => (r.OriginalLabel, r.DistilledLabel))
                .ToDictionary(g => g.Key, g => g.Count());
        }

        /// <summary>
        /// Compute KL divergence between observed and expected distributions
        /// </summary>
        public double ComputeKLDivergence(Dictionary<string, double> expectedProportions)
        {
            var observed = GetDistilledDistribution();
            int total = observed.Values.Sum();
            if (total == 0) return 0;

            double kl = 0;
            foreach (var kvp in expectedProportions)
            {
                double p = kvp.Value; // Expected
                double q = observed.TryGetValue(kvp.Key, out var count) ? (double)count / total : 1e-10;
                q = Math.Max(q, 1e-10); // Avoid log(0)

                if (p > 0)
                {
                    kl += p * Math.Log(p / q);
                }
            }

            return kl;
        }
    }

    #endregion

    #region Feature Selection Models

    /// <summary>
    /// Per-cell-type metrics for a protein
    /// </summary>
    public class ProteinCellTypeMetrics
    {
        public string CellType { get; set; }
        public double DetectionRate { get; set; }      // 0-1, fraction of cells where detected
        public double MedianExpression { get; set; }   // Log2 intensity when detected
        public double MeanRank { get; set; }           // Average rank within this cell type
        public int CellCount { get; set; }             // Number of cells contributing
        public int DetectedCount { get; set; }         // Number of cells where detected
    }

    /// <summary>
    /// Complete statistics for a single protein
    /// </summary>
    public class ProteinStatistics
    {
        public string ProteinName { get; set; }

        // Per-cell-type metrics
        public Dictionary<string, ProteinCellTypeMetrics> CellTypeMetrics { get; set; }
            = new Dictionary<string, ProteinCellTypeMetrics>();

        // Global discrimination metrics
        public double KruskalWallisH { get; set; }
        public double KruskalWallisPValue { get; set; }
        public double QValue { get; set; } = 1.0;  // FDR-corrected p-value (Benjamini-Hochberg)

        // Specificity metrics (like delta.next but for proteins)
        public string BestCellType { get; set; }
        public double BestCellTypeExpression { get; set; }
        public double BestCellTypeDetection { get; set; }
        public string SecondBestCellType { get; set; }
        public double SecondBestCellTypeExpression { get; set; }
        public double SecondBestCellTypeDetection { get; set; }
        public double SpecificityDelta { get; set; }   // Gap between best and second-best median intensity
        public double DetectionDelta { get; set; }     // Gap between best and second-best detection rate
        public double WeightedSpecificityScore { get; set; }  // Composite score combining intensity and detection

        // Robustness flags
        public bool IsRobust { get; set; }             // Passes minimum cell count
        public int MinCellCount { get; set; }          // Smallest group contributing
        public double OverallDetectionRate { get; set; } // Detection across all cells

        // Selection state
        public bool IsSelected { get; set; }
        public bool PassesFilter { get; set; }

        // Display helpers
        public string PValueFormatted => KruskalWallisPValue < 0.001
            ? KruskalWallisPValue.ToString("0.0e0")
            : KruskalWallisPValue.ToString("F4");

        public string RobustFlag => IsRobust ? "✓" : "⚠️";

        public double BestDetectionPercent => BestCellTypeDetection * 100;
    }

    /// <summary>
    /// Criteria for selecting marker proteins
    /// </summary>
    public class FeatureSelectionCriteria
    {
        public double MaxPValue { get; set; } = 0.01;
        public double MaxQValue { get; set; } = 0.05;            // FDR threshold (Benjamini-Hochberg)
        public double MinDetectionRate { get; set; } = 0.30;      // In best cell type
        public double MinSpecificityDelta { get; set; } = 0.50;
        public double MinCellFraction { get; set; } = 0.30;       // Min 30% of cells per type
        public double MaxMissingRate { get; set; } = 0.70;        // Exclude if >70% missing overall
        public bool RequireRobustness { get; set; } = true;
        public bool UseFDR { get; set; } = true;                  // Use q-value instead of p-value
        public bool UseRedundancyFilter { get; set; } = true;     // Apply correlation-based redundancy filtering
        public double MaxCorrelation { get; set; } = 0.70;        // Max Spearman correlation for redundancy filtering
    }

    /// <summary>
    /// The data a feature selection was made from. It travels with the result, so that an exported panel can only be
    /// described by the files, the threshold and the labels its markers came from.
    /// </summary>
    public sealed record FeatureSource
    {
        public string DataFile { get; init; } = "";
        public string ClassificationFile { get; init; } = "";
        public double DeltaThreshold { get; init; }
        public int CellCount { get; init; }
        public IReadOnlyList<string> CellTypes { get; init; } = Array.Empty<string>();
        public bool DistillationApplied { get; init; }
        public double DistillationSensitivity { get; init; }
        public int CellsReclassified { get; init; }
    }

    /// <summary>What a set of training cells teaches: a label for each of them and the names of the markers.</summary>
    public sealed record TrainedPanel(IReadOnlyDictionary<string, string> Labels, IReadOnlyList<string> Markers);

    /// <summary>
    /// Result of feature selection process
    /// </summary>
    public class FeatureSelectionResult
    {
        public FeatureSource Source { get; init; } = new FeatureSource();

        /// <summary>
        /// The whole way to this panel repeated on other cells: the distillation when there was one, then the markers by the
        /// same criteria. Markers ticked or unticked by hand are not repeated.
        /// </summary>
        public Func<List<CellClassification>, TrainedPanel> Retrain { get; set; }

        /// <summary>True when the selection is the list Smart Distillation chose, false when it is every protein that passes.</summary>
        public bool SelectionFromDistillation { get; set; }
        public List<ProteinStatistics> AllProteinStats { get; set; } = new List<ProteinStatistics>();
        public List<ProteinStatistics> SelectedMarkers { get; set; } = new List<ProteinStatistics>();
        public FeatureSelectionCriteria Criteria { get; set; }

        // Grouped view by best cell type
        public Dictionary<string, List<ProteinStatistics>> MarkersByCellType { get; set; }
            = new Dictionary<string, List<ProteinStatistics>>();

        // Summary stats
        public int TotalProteinsAnalyzed => AllProteinStats.Count;
        public int TotalMarkersSelected => SelectedMarkers.Count;
        public int TotalNonRedundantMarkers => NonRedundantMarkers?.Count ?? SelectedMarkers.Count;
        public int RedundantMarkersFiltered => TotalMarkersSelected - TotalNonRedundantMarkers;
        public double MedianSpecificityDelta => SelectedMarkers.Count > 0
            ? StatisticsHelper.Median(SelectedMarkers.Select(m => m.SpecificityDelta))
            : 0;

        // Non-redundant markers after correlation filtering
        public List<ProteinStatistics> NonRedundantMarkers { get; set; }

        public DateTime GeneratedAt { get; set; } = DateTime.Now;
    }

    #endregion

    #region Proteomics Reference Export Models

    /// <summary>
    /// Metadata for the proteomics reference file
    /// </summary>
    public class ProteomicsReferenceMetadata
    {
        public string Version { get; set; } = "1.0";
        public string GeneratedBy { get; set; } = "TransmutationLearning";
        public DateTime GeneratedDate { get; set; } = DateTime.Now;
        public string SourceDataset { get; set; }
        public string ClassificationSource { get; set; }
        public double DeltaThreshold { get; set; }
        public int TotalCellsRetained { get; set; }
        public int FeatureCount { get; set; }
        public List<string> CellTypes { get; set; } = new List<string>();
        public string SelectionCriteria { get; set; }

        // Distillation info
        public bool DistillationApplied { get; set; }
        public double DistillationSensitivity { get; set; }
        public int CellsReclassified { get; set; }
    }

    /// <summary>
    /// Complete proteomics reference for export to .pref file
    /// </summary>
    public class ProteomicsReference
    {
        public ProteomicsReferenceMetadata Metadata { get; set; } = new ProteomicsReferenceMetadata();

        // Expression matrix: Protein -> CellType -> MedianLog2Expression
        public Dictionary<string, Dictionary<string, double>> ExpressionMatrix { get; set; }
            = new Dictionary<string, Dictionary<string, double>>();

        // Detection matrix: Protein -> CellType -> DetectionRate (0-1)
        public Dictionary<string, Dictionary<string, double>> DetectionMatrix { get; set; }
            = new Dictionary<string, Dictionary<string, double>>();

        // Marker statistics for export
        public List<ProteinStatistics> MarkerStats { get; set; } = new List<ProteinStatistics>();

        // Helper to get cell types in consistent order
        public List<string> GetOrderedCellTypes() => Metadata.CellTypes.OrderBy(c => c).ToList();

        // Helper to get proteins in order (grouped by best cell type, then by specificity)
        public List<string> GetOrderedProteins()
        {
            return MarkerStats
                .OrderBy(m => m.BestCellType)
                .ThenByDescending(m => m.SpecificityDelta)
                .Select(m => m.ProteinName)
                .ToList();
        }
    }

    #endregion
}