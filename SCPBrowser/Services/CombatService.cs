using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MathNet.Numerics.LinearAlgebra;
using MathNet.Numerics.LinearAlgebra.Double;

namespace SCPBrowser.Services
{
    /// <summary>
    /// Production-grade ComBat batch effect correction.
    /// Based on Johnson et al. 2007 "Adjusting batch effects in microarray expression data 
    /// using empirical Bayes methods" (Biostatistics 8:118-127).
    /// 
    /// Ported from scanpy's combat.py implementation.
    /// 
    /// REQUIREMENTS:
    /// - NuGet: MathNet.Numerics
    /// - Input data must be IMPUTED (no NaN/Inf values)
    /// </summary>
    public class ComBatService
    {
        private const double ConvergenceThreshold = 0.0001;
        private const int MaxIterations = 1000;

        /// <summary>The refusal of a correction that would leave no spread to estimate, for example with one cell per plate.</summary>
        public const string TooFewCells = "there are too few cells for the plates and conditions to estimate a correction from";
        private const string TooFewProteins = "it needs at least two proteins";

        public class ComBatResult
        {
            public double[,] CorrectedData { get; set; }
            public bool Success { get; set; }
            public string ErrorMessage { get; set; }
            public int NumBatches { get; set; }
            public int NumSamples { get; set; }
            public int NumFeatures { get; set; }

            /// <summary>
            /// Features <see cref="ApplyOnObserved"/> returned unchanged: measured in fewer than two batches, or with
            /// measured cells that cannot separate the covariate from the batches. Always 0 for <see cref="Apply"/>.
            /// </summary>
            public int FeaturesNotCorrected { get; set; }
        }

        /// <summary>
        /// Applies ComBat batch correction using empirical Bayes framework.
        /// </summary>
        /// <param name="data">Data matrix [Samples x Features]. MUST be imputed (no NaN/Inf).</param>
        /// <param name="batchLabels">Batch assignment for each sample.</param>
        /// <param name="biologicalCovariates">Optional biological condition labels to preserve.</param>
        /// <returns>ComBatResult with corrected data in [Samples x Features] format.</returns>
        public ComBatResult Apply(double[,] data, List<int> batchLabels, List<int> biologicalCovariates = null)
        {
            // Input validation
            if (data == null)
                return Fail("Data cannot be null.");

            int nSamples = data.GetLength(0);
            int nFeatures = data.GetLength(1);

            if (batchLabels == null || batchLabels.Count != nSamples)
                return Fail("Batch labels must match number of samples.");

            if (biologicalCovariates != null && biologicalCovariates.Count != nSamples)
                return Fail("Biological covariates must match number of samples.");

            // Check for NaN/Inf - ComBat requires complete matrix
            for (int i = 0; i < nSamples; i++)
            {
                for (int j = 0; j < nFeatures; j++)
                {
                    if (double.IsNaN(data[i, j]) || double.IsInfinity(data[i, j]))
                        return Fail("ComBat requires a complete matrix. Please impute missing values first.");
                }
            }

            var uniqueBatches = batchLabels.Distinct().OrderBy(x => x).ToArray();
            int nBatches = uniqueBatches.Length;

            if (nBatches < 2)
            {
                return new ComBatResult
                {
                    Success = true,
                    CorrectedData = (double[,])data.Clone(),
                    ErrorMessage = "Only one batch found, no correction applied.",
                    NumBatches = 1,
                    NumSamples = nSamples,
                    NumFeatures = nFeatures
                };
            }
            if (nFeatures < 2)
                return Fail(TooFewProteins);

            // Build batch index lookup
            var batchIndices = new List<int[]>();
            var nPerBatch = new int[nBatches];
            for (int b = 0; b < nBatches; b++)
            {
                int batchLabel = uniqueBatches[b];
                var indices = Enumerable.Range(0, nSamples)
                    .Where(i => batchLabels[i] == batchLabel)
                    .ToArray();
                batchIndices.Add(indices);
                nPerBatch[b] = indices.Length;
            }

            // Convert to MathNet matrices
            var dataMatrix = Matrix<double>.Build.DenseOfArray(data);
            var dataT = dataMatrix.Transpose(); // [Features x Samples]

            // Step 1: Build design matrix
            var design = BuildDesignMatrix(nSamples, batchLabels.ToArray(), uniqueBatches, biologicalCovariates?.ToArray());

            // Guard: a covariate confounded with batch (or any collinear design) makes (X'X) singular, so the OLS
            // solve below would silently emit NaN. Detect it up front and fail cleanly so the caller can fall back.
            int designRank = design.Rank();
            if (designRank < design.ColumnCount)
                return Fail($"Batch-correction design is rank-deficient (rank {designRank} of {design.ColumnCount} columns) — " +
                            "the biological covariate is confounded with batch and cannot be separated from it.");
            // As many columns as cells: the fit passes through every value, and the "corrected" values are its means.
            if (nSamples <= design.ColumnCount)
                return Fail(TooFewCells);

            // Step 2: Standardize data
            var (sData, varPooled, standMean) = StandardizeData(
                dataT, design, nBatches, nPerBatch, nSamples, nFeatures);

            // Step 3: Estimate batch parameters
            var (gammaHat, deltaHat) = EstimateBatchParameters(sData, batchIndices, nBatches, nFeatures);

            // Step 4: Compute EB priors and run iterative solver
            var (gammaStar, deltaStar) = RunEmpiricalBayes(
                sData, gammaHat, deltaHat, batchIndices, nBatches, nFeatures);

            // Step 5: Adjust data
            var correctedT = AdjustData(sData, gammaStar, deltaStar, varPooled, standMean,
                batchIndices, nBatches, nFeatures, nSamples);

            // Transpose back to [Samples x Features]
            var corrected = correctedT.Transpose();

            return new ComBatResult
            {
                Success = true,
                CorrectedData = corrected.ToArray(),
                NumBatches = nBatches,
                NumSamples = nSamples,
                NumFeatures = nFeatures
            };
        }

        /// <summary>
        /// ComBat estimated and applied on the measured entries only, as sva's ComBat does with missing values: each
        /// feature's regression on the design, its pooled variance, the batch means and variances, the empirical Bayes
        /// priors and the adjustment all use the samples where the feature was measured
        /// (<paramref name="observed"/>). Unmeasured entries come back unchanged, for the caller to fill afterwards from
        /// the corrected values. Filling first and correcting after pulls every batch mean toward the global mean, so
        /// at 60% missing only about 40% of a batch offset is removed; estimated on measured entries the whole offset is.
        /// With every entry measured the result equals <see cref="Apply(double[,], List{int}, List{int})"/> to rounding.
        /// A feature measured in fewer than two batches, or whose measured samples are too few or cannot separate the
        /// covariate from the batches, comes back unchanged and is counted in <see cref="ComBatResult.FeaturesNotCorrected"/>.
        /// </summary>
        /// <param name="data">Data matrix [Samples x Features]; only measured entries are read. Left unchanged: the
        /// result holds a corrected copy (see <see cref="CorrectObservedInPlace"/> for the same correction without it).</param>
        /// <param name="observed">True where the entry was measured, same shape as <paramref name="data"/>.</param>
        /// <param name="referencePerFeature">Protect the covariate of a feature that the first covariate level lacks, by
        /// taking another level as its reference, and leave a feature without residual degrees of freedom alone. Off is the
        /// earlier rule: the first comes back unchanged and the second becomes its fitted means.</param>
        public ComBatResult ApplyOnObserved(double[,] data, bool[,] observed, List<int> batchLabels, List<int> biologicalCovariates = null,
            bool referencePerFeature = false)
        {
            if (data == null || observed == null)
                return Fail("Data cannot be null.");
            return CorrectObservedInPlace((double[,])data.Clone(), observed, batchLabels, biologicalCovariates, referencePerFeature);
        }

        /// <summary>
        /// <see cref="ApplyOnObserved"/> written into <paramref name="data"/> itself, to the same bits, without a second
        /// matrix: the measured entries of the features it corrects are overwritten, every other entry is left as it was,
        /// and the result's <see cref="ComBatResult.CorrectedData"/> is <paramref name="data"/>. Nothing is written
        /// unless the correction succeeds, so a caller may retry with other covariates after a failure. Each feature
        /// keeps its standardised values only where it was measured, grouped by batch.
        /// </summary>
        public ComBatResult CorrectObservedInPlace(double[,] data, bool[,] observed, List<int> batchLabels, List<int> biologicalCovariates = null,
            bool referencePerFeature = false)
        {
            if (data == null || observed == null)
                return Fail("Data cannot be null.");
            int nSamples = data.GetLength(0);
            int nFeatures = data.GetLength(1);
            if (observed.GetLength(0) != nSamples || observed.GetLength(1) != nFeatures)
                return Fail("The measured-entry mask must match the data.");
            if (batchLabels == null || batchLabels.Count != nSamples)
                return Fail("Batch labels must match number of samples.");
            if (biologicalCovariates != null && biologicalCovariates.Count != nSamples)
                return Fail("Biological covariates must match number of samples.");
            for (int i = 0; i < nSamples; i++)
                for (int j = 0; j < nFeatures; j++)
                    if (observed[i, j] && (double.IsNaN(data[i, j]) || double.IsInfinity(data[i, j])))
                        return Fail("ComBat cannot use a measured value that is not a number.");

            var uniqueBatches = batchLabels.Distinct().OrderBy(x => x).ToArray();
            int nBatches = uniqueBatches.Length;
            if (nBatches < 2)
            {
                return new ComBatResult
                {
                    Success = true,
                    CorrectedData = data,
                    ErrorMessage = "Only one batch found, no correction applied.",
                    NumBatches = 1,
                    NumSamples = nSamples,
                    NumFeatures = nFeatures
                };
            }
            if (nFeatures < 2)
                return Fail(TooFewProteins);

            var batchOf = batchLabels.Select(l => Array.IndexOf(uniqueBatches, l)).ToArray();
            var nPerBatch = new int[nBatches];
            foreach (int b in batchOf) nPerBatch[b]++;

            var design = BuildDesignMatrix(nSamples, batchLabels.ToArray(), uniqueBatches, biologicalCovariates?.ToArray());
            int designRank = design.Rank();
            if (designRank < design.ColumnCount)
                return Fail($"Batch-correction design is rank-deficient (rank {designRank} of {design.ColumnCount} columns) - " +
                            "the biological covariate is confounded with batch and cannot be separated from it.");
            if (nSamples <= design.ColumnCount)
                return Fail(TooFewCells);
            var x = design.ToArray();
            int p = design.ColumnCount;

            // Step 2 per feature, on its measured samples: regression, grand mean, pooled variance, standardised data.
            var fits = new FeatureFit[nFeatures];
            Parallel.For(0, nFeatures, f => fits[f] = FitMeasured(data, observed, f, x, p, batchOf, nBatches, nPerBatch, referencePerFeature));

            // Step 3: batch means and variances of the standardised measured values.
            var gammaHat = new double[nBatches, nFeatures];
            var deltaHat = new double[nBatches, nFeatures];
            var nMeasured = new int[nBatches, nFeatures];
            for (int f = 0; f < nFeatures; f++)
            {
                var fit = fits[f];
                if (fit == null) continue;
                for (int b = 0; b < nBatches; b++)
                {
                    int start = fit.BatchStart[b], end = fit.BatchStart[b + 1];
                    int n = end - start;
                    double sum = 0;
                    for (int r = start; r < end; r++)
                        sum += fit.SData[r];
                    nMeasured[b, f] = n;
                    if (n == 0) continue;
                    double mean = sum / n;
                    gammaHat[b, f] = mean;
                    if (n < 2)
                    {
                        deltaHat[b, f] = 1.0;
                        continue;
                    }
                    double sumSq = 0;
                    for (int r = start; r < end; r++) { double d = fit.SData[r] - mean; sumSq += d * d; }
                    deltaHat[b, f] = sumSq / (n - 1);
                    if (deltaHat[b, f] < 1e-10) deltaHat[b, f] = 1e-10;
                }
            }

            // Step 4: empirical Bayes per batch, over the features measured in it.
            var gammaStar = new double[nBatches, nFeatures];
            var deltaStar = new double[nBatches, nFeatures];
            Parallel.For(0, nBatches, b => ShrinkMeasured(b, fits, gammaHat, deltaHat, nMeasured, gammaStar, deltaStar, nFeatures));

            // Step 5: adjust the measured entries, in place. Every check that can fail the correction is behind us.
            int notCorrected = 0;
            for (int f = 0; f < nFeatures; f++)
            {
                var fit = fits[f];
                if (fit == null) { notCorrected++; continue; }
                double sqrtVarPooled = Math.Sqrt(fit.VarPooled);
                for (int b = 0; b < nBatches; b++)
                {
                    double sqrtDelta = Math.Sqrt(deltaStar[b, f]);
                    if (sqrtDelta < 1e-10) sqrtDelta = 1e-10;
                    for (int r = fit.BatchStart[b]; r < fit.BatchStart[b + 1]; r++)
                    {
                        int s = fit.Rows[r];
                        double adjusted = (fit.SData[r] - gammaStar[b, f]) / sqrtDelta;
                        data[s, f] = adjusted * sqrtVarPooled + fit.StandMean(s, x);
                    }
                }
            }

            return new ComBatResult
            {
                Success = true,
                CorrectedData = data,
                NumBatches = nBatches,
                NumSamples = nSamples,
                NumFeatures = nFeatures,
                FeaturesNotCorrected = notCorrected
            };
        }

        // One feature's model on its measured samples.
        private sealed class FeatureFit
        {
            public int[] Rows;            // measured samples, grouped by batch, in sample order within a batch
            public int[] BatchStart;      // Rows[BatchStart[b]..BatchStart[b + 1]) are batch b's measured samples
            public double[] SData;        // standardised value of each of Rows, at the same position
            public double VarPooled;
            public double GrandMean;
            public int[] CovariateColumns; // design columns of covariate levels seen among the measured samples
            public double[] CovariateCoefficients;

            public double StandMean(int s, double[,] x)
            {
                double m = GrandMean;
                for (int k = 0; k < CovariateColumns.Length; k++)
                    m += x[s, CovariateColumns[k]] * CovariateCoefficients[k];
                return m;
            }
        }

        // Null when the feature cannot be corrected: measured in fewer than two batches, or a rank-deficient design.
        private static FeatureFit FitMeasured(double[,] data, bool[,] observed, int f, double[,] x, int p, int[] batchOf,
            int nBatches, int[] nPerBatch, bool referencePerFeature)
        {
            int nSamples = data.GetLength(0);
            var rows = new List<int>();
            for (int s = 0; s < nSamples; s++)
                if (observed[s, f]) rows.Add(s);

            var columns = new List<int>();
            for (int c = 0; c < p; c++)
            {
                foreach (int s in rows)
                    if (x[s, c] != 0) { columns.Add(c); break; }
            }
            var batchColumns = columns.Where(c => c < nBatches).ToList();
            if (batchColumns.Count < 2)
                return null;
            // The design has no column for the first covariate level, the reference. When no measured sample is of that level
            // the columns of the others add up to those of the batches: one of them is the reference of this feature then.
            if (referencePerFeature && columns.Count > batchColumns.Count
                && rows.All(s => columns.Any(c => c >= nBatches && x[s, c] != 0)))
                columns.RemoveAt(batchColumns.Count);
            // No more measured samples than columns: no spread is left to estimate. The earlier rule corrected such a feature.
            if (referencePerFeature && rows.Count <= columns.Count)
                return null;

            var xf = Matrix<double>.Build.Dense(rows.Count, columns.Count);
            var y = Vector<double>.Build.Dense(rows.Count);
            for (int r = 0; r < rows.Count; r++)
            {
                for (int k = 0; k < columns.Count; k++)
                    xf[r, k] = x[rows[r], columns[k]];
                y[r] = data[rows[r], f];
            }
            var qr = xf.QR();
            var diag = Enumerable.Range(0, columns.Count).Select(k => Math.Abs(qr.R[k, k])).ToArray();
            if (diag.Length == 0 || diag.Min() <= 1e-10 * Math.Max(1.0, diag.Max()))
                return null;
            var coef = qr.Solve(y);

            // Grand mean: batch coefficients weighted by batch size, over the batches the feature was measured in.
            double weight = batchColumns.Sum(c => (double)nPerBatch[c]);
            double grandMean = 0;
            for (int k = 0; k < columns.Count; k++)
                if (columns[k] < nBatches)
                    grandMean += (nPerBatch[columns[k]] / weight) * coef[k];

            var covariateColumns = new List<int>();
            var covariateCoefficients = new List<double>();
            for (int k = 0; k < columns.Count; k++)
                if (columns[k] >= nBatches) { covariateColumns.Add(columns[k]); covariateCoefficients.Add(coef[k]); }

            var fitted = xf * coef;
            double sumSq = 0;
            for (int r = 0; r < rows.Count; r++)
            {
                double res = y[r] - fitted[r];
                sumSq += res * res;
            }
            double varPooled = sumSq / rows.Count;
            if (varPooled < 1e-10) varPooled = 1e-10;

            // The measured samples grouped by batch, each batch in sample order, so every pass over a batch reads one run of
            // the arrays and sums its values in the order a pass over all samples would.
            var grouped = new int[rows.Count];
            var batchStart = new int[nBatches + 1];
            foreach (int s in rows) batchStart[batchOf[s] + 1]++;
            for (int b = 0; b < nBatches; b++) batchStart[b + 1] += batchStart[b];
            var next = (int[])batchStart.Clone();
            foreach (int s in rows) grouped[next[batchOf[s]]++] = s;

            var fit = new FeatureFit
            {
                Rows = grouped,
                BatchStart = batchStart,
                SData = new double[grouped.Length],
                VarPooled = varPooled,
                GrandMean = grandMean,
                CovariateColumns = covariateColumns.ToArray(),
                CovariateCoefficients = covariateCoefficients.ToArray()
            };
            double sqrtVar = Math.Sqrt(varPooled);
            for (int r = 0; r < grouped.Length; r++)
                fit.SData[r] = (data[grouped[r], f] - fit.StandMean(grouped[r], x)) / sqrtVar;
            return fit;
        }

        // Priors from the batch's estimates over the features measured in it, then the iterative posterior means with
        // each feature's own number of measured samples in the batch.
        private static void ShrinkMeasured(int b, FeatureFit[] fits, double[,] gammaHat, double[,] deltaHat,
            int[,] nMeasured, double[,] gammaStar, double[,] deltaStar, int nFeatures)
        {
            var features = Enumerable.Range(0, nFeatures).Where(f => fits[f] != null && nMeasured[b, f] > 0).ToArray();
            int m = features.Length;
            if (m == 0)
                return;

            double gammaBar = features.Sum(f => gammaHat[b, f]) / m;
            double t2 = m > 1 ? features.Sum(f => (gammaHat[b, f] - gammaBar) * (gammaHat[b, f] - gammaBar)) / (m - 1) : 0;
            if (t2 < 1e-10) t2 = 1e-10;
            double deltaMean = features.Sum(f => deltaHat[b, f]) / m;
            double deltaVar = m > 1 ? features.Sum(f => (deltaHat[b, f] - deltaMean) * (deltaHat[b, f] - deltaMean)) / (m - 1) : 0;
            if (deltaVar < 1e-10) deltaVar = 1e-10;
            double aPrior = (2 * deltaVar + deltaMean * deltaMean) / deltaVar;
            double bPrior = (deltaMean * deltaVar + deltaMean * deltaMean * deltaMean) / deltaVar;

            var gOld = new double[m];
            var dOld = new double[m];
            var gNew = new double[m];
            var dNew = new double[m];
            for (int k = 0; k < m; k++)
            {
                gOld[k] = gammaHat[b, features[k]];
                dOld[k] = deltaHat[b, features[k]];
            }

            for (int iter = 0; iter < MaxIterations; iter++)
            {
                for (int k = 0; k < m; k++)
                {
                    int f = features[k];
                    int n = nMeasured[b, f];
                    gNew[k] = (t2 * n * gammaHat[b, f] + dOld[k] * gammaBar) / (t2 * n + dOld[k]);
                }
                for (int k = 0; k < m; k++)
                {
                    int f = features[k];
                    var fit = fits[f];
                    double sumSq = 0;
                    for (int r = fit.BatchStart[b]; r < fit.BatchStart[b + 1]; r++) { double d = fit.SData[r] - gNew[k]; sumSq += d * d; }
                    dNew[k] = (0.5 * sumSq + bPrior) / (nMeasured[b, f] / 2.0 + aPrior - 1.0);
                    if (dNew[k] < 1e-10) dNew[k] = 1e-10;
                }

                double maxGammaChange = 0;
                double maxDeltaChange = 0;
                for (int k = 0; k < m; k++)
                {
                    if (Math.Abs(gOld[k]) > 1e-10)
                    {
                        double rel = Math.Abs(gNew[k] - gOld[k]) / Math.Abs(gOld[k]);
                        if (rel > maxGammaChange) maxGammaChange = rel;
                    }
                    if (Math.Abs(dOld[k]) > 1e-10)
                    {
                        double rel = Math.Abs(dNew[k] - dOld[k]) / Math.Abs(dOld[k]);
                        if (rel > maxDeltaChange) maxDeltaChange = rel;
                    }
                }
                if (Math.Max(maxGammaChange, maxDeltaChange) < ConvergenceThreshold)
                    break;
                Array.Copy(gNew, gOld, m);
                Array.Copy(dNew, dOld, m);
            }

            for (int k = 0; k < m; k++)
            {
                gammaStar[b, features[k]] = gNew[k];
                deltaStar[b, features[k]] = dNew[k];
            }
        }

        /// <summary>
        /// Overload accepting MathNet Matrix directly.
        /// </summary>
        public ComBatResult Apply(Matrix<double> data, int[] batchLabels, int[] biologicalCovariates = null)
        {
            return Apply(data.ToArray(), batchLabels.ToList(), biologicalCovariates?.ToList());
        }

        #region Step 1: Design Matrix

        private Matrix<double> BuildDesignMatrix(int nSamples, int[] batches, int[] uniqueBatches, int[] covariates)
        {
            int nBatches = uniqueBatches.Length;
            int nCovCols = 0;
            List<int> uniqueCovs = null;

            if (covariates != null)
            {
                uniqueCovs = covariates.Distinct().OrderBy(c => c).ToList();
                nCovCols = uniqueCovs.Count - 1; // Drop reference level to avoid collinearity
            }

            var design = Matrix<double>.Build.Dense(nSamples, nBatches + nCovCols);

            for (int i = 0; i < nSamples; i++)
            {
                // One-hot encode batch
                int batchIdx = Array.IndexOf(uniqueBatches, batches[i]);
                design[i, batchIdx] = 1.0;

                // One-hot encode covariates (skip first level as reference)
                if (covariates != null && nCovCols > 0)
                {
                    int covIdx = uniqueCovs.IndexOf(covariates[i]);
                    if (covIdx > 0)
                    {
                        design[i, nBatches + (covIdx - 1)] = 1.0;
                    }
                }
            }

            return design;
        }

        #endregion

        #region Step 2: Standardize

        private (Matrix<double> sData, Vector<double> varPooled, Matrix<double> standMean) StandardizeData(
            Matrix<double> dataT,
            Matrix<double> design,
            int nBatches,
            int[] nPerBatch,
            int nSamples,
            int nFeatures)
        {
            // Solve for regression coefficients: B_hat = (X'X)^-1 X' Y
            // Using QR decomposition for numerical stability
            // data is [Samples x Features], design is [Samples x DesignCols]
            // bHat will be [DesignCols x Features]

            var dataSxF = dataT.Transpose(); // Back to [Samples x Features]
            var bHat = design.QR().Solve(dataSxF); // [DesignCols x Features]

            // Grand mean: weighted average of batch coefficients
            var grandMean = Vector<double>.Build.Dense(nFeatures);
            for (int f = 0; f < nFeatures; f++)
            {
                double sum = 0;
                for (int b = 0; b < nBatches; b++)
                {
                    sum += ((double)nPerBatch[b] / nSamples) * bHat[b, f];
                }
                grandMean[f] = sum;
            }

            // Pooled variance from residuals
            var fitted = design * bHat; // [Samples x Features]
            var residuals = dataSxF - fitted;

            var varPooled = Vector<double>.Build.Dense(nFeatures);
            for (int f = 0; f < nFeatures; f++)
            {
                double sumSq = 0;
                for (int s = 0; s < nSamples; s++)
                {
                    sumSq += residuals[s, f] * residuals[s, f];
                }
                varPooled[f] = sumSq / nSamples;
                if (varPooled[f] < 1e-10) varPooled[f] = 1e-10;
            }

            // Compute stand_mean = grand_mean + covariate effects (batch columns zeroed)
            var designNoBatch = design.Clone();
            for (int s = 0; s < nSamples; s++)
            {
                for (int b = 0; b < nBatches; b++)
                {
                    designNoBatch[s, b] = 0;
                }
            }

            var covEffect = designNoBatch * bHat; // [Samples x Features]

            // standMean is [Features x Samples]
            var standMean = Matrix<double>.Build.Dense(nFeatures, nSamples);
            for (int f = 0; f < nFeatures; f++)
            {
                for (int s = 0; s < nSamples; s++)
                {
                    standMean[f, s] = grandMean[f] + covEffect[s, f];
                }
            }

            // Standardize: sData = (data - standMean) / sqrt(varPooled)
            var sData = Matrix<double>.Build.Dense(nFeatures, nSamples);
            for (int f = 0; f < nFeatures; f++)
            {
                double sqrtVar = Math.Sqrt(varPooled[f]);
                for (int s = 0; s < nSamples; s++)
                {
                    if (varPooled[f] < 1e-10)
                        sData[f, s] = 0; // Zero-variance feature
                    else
                        sData[f, s] = (dataT[f, s] - standMean[f, s]) / sqrtVar;
                }
            }

            return (sData, varPooled, standMean);
        }

        #endregion

        #region Step 3: Estimate Batch Parameters

        private (double[,] gammaHat, double[,] deltaHat) EstimateBatchParameters(
            Matrix<double> sData,
            List<int[]> batchIndices,
            int nBatches,
            int nFeatures)
        {
            var gammaHat = new double[nBatches, nFeatures];
            var deltaHat = new double[nBatches, nFeatures];

            for (int b = 0; b < nBatches; b++)
            {
                var indices = batchIndices[b];
                int n = indices.Length;

                for (int f = 0; f < nFeatures; f++)
                {
                    // Compute mean (gamma) and variance (delta) for this batch
                    double sum = 0;
                    for (int i = 0; i < n; i++)
                        sum += sData[f, indices[i]];
                    double mean = sum / n;
                    gammaHat[b, f] = mean;

                    if (n < 2)
                    {
                        deltaHat[b, f] = 1.0;
                        continue;
                    }

                    double sumSq = 0;
                    for (int i = 0; i < n; i++)
                    {
                        double diff = sData[f, indices[i]] - mean;
                        sumSq += diff * diff;
                    }
                    deltaHat[b, f] = sumSq / (n - 1); // Sample variance
                    if (deltaHat[b, f] < 1e-10) deltaHat[b, f] = 1e-10;
                }
            }

            return (gammaHat, deltaHat);
        }

        #endregion

        #region Step 4: Empirical Bayes

        private (double[,] gammaStar, double[,] deltaStar) RunEmpiricalBayes(
            Matrix<double> sData,
            double[,] gammaHat,
            double[,] deltaHat,
            List<int[]> batchIndices,
            int nBatches,
            int nFeatures)
        {
            var gammaStar = new double[nBatches, nFeatures];
            var deltaStar = new double[nBatches, nFeatures];

            // Parallelize across batches
            Parallel.For(0, nBatches, b =>
            {
                var indices = batchIndices[b];
                int n = indices.Length;

                // Extract batch data [Features x BatchSamples]
                var batchData = new double[nFeatures, n];
                for (int f = 0; f < nFeatures; f++)
                {
                    for (int i = 0; i < n; i++)
                    {
                        batchData[f, i] = sData[f, indices[i]];
                    }
                }

                // Compute priors from gammaHat row
                double gammaBar = 0;
                double t2 = 0;
                for (int f = 0; f < nFeatures; f++)
                    gammaBar += gammaHat[b, f];
                gammaBar /= nFeatures;

                double sumSq = 0;
                for (int f = 0; f < nFeatures; f++)
                {
                    double diff = gammaHat[b, f] - gammaBar;
                    sumSq += diff * diff;
                }
                t2 = sumSq / (nFeatures - 1);
                if (t2 < 1e-10) t2 = 1e-10;

                // Method-of-moments for inverse-gamma priors
                double deltaMean = 0;
                for (int f = 0; f < nFeatures; f++)
                    deltaMean += deltaHat[b, f];
                deltaMean /= nFeatures;

                double deltaVar = 0;
                for (int f = 0; f < nFeatures; f++)
                {
                    double diff = deltaHat[b, f] - deltaMean;
                    deltaVar += diff * diff;
                }
                deltaVar /= (nFeatures - 1);
                if (deltaVar < 1e-10) deltaVar = 1e-10;

                double aPrior = (2 * deltaVar + deltaMean * deltaMean) / deltaVar;
                double bPrior = (deltaMean * deltaVar + deltaMean * deltaMean * deltaMean) / deltaVar;

                // Run iterative EB solver (matching scanpy's _it_sol)
                var (gStar, dStar) = IterativeSolution(
                    batchData, gammaHat, deltaHat, b, n, nFeatures,
                    gammaBar, t2, aPrior, bPrior);

                for (int f = 0; f < nFeatures; f++)
                {
                    gammaStar[b, f] = gStar[f];
                    deltaStar[b, f] = dStar[f];
                }
            });

            return (gammaStar, deltaStar);
        }

        /// <summary>
        /// Iterative solver for conditional posterior means (matches scanpy's _it_sol).
        /// Updates all features together and uses relative convergence.
        /// </summary>
        private (double[] gammaStar, double[] deltaStar) IterativeSolution(
            double[,] batchData,
            double[,] gammaHat,
            double[,] deltaHat,
            int batchIndex,
            int n,
            int nFeatures,
            double gBar,
            double t2,
            double a,
            double b)
        {
            var gOld = new double[nFeatures];
            var dOld = new double[nFeatures];
            var gNew = new double[nFeatures];
            var dNew = new double[nFeatures];

            for (int f = 0; f < nFeatures; f++)
            {
                gOld[f] = gammaHat[batchIndex, f];
                dOld[f] = deltaHat[batchIndex, f];
            }

            for (int iter = 0; iter < MaxIterations; iter++)
            {
                // Update gamma (posterior mean under normal prior)
                for (int f = 0; f < nFeatures; f++)
                {
                    gNew[f] = (t2 * n * gammaHat[batchIndex, f] + dOld[f] * gBar) / (t2 * n + dOld[f]);
                }

                // Update delta (posterior mean under inverse-gamma prior)
                for (int f = 0; f < nFeatures; f++)
                {
                    double sumSq = 0;
                    for (int i = 0; i < n; i++)
                    {
                        double diff = batchData[f, i] - gNew[f];
                        sumSq += diff * diff;
                    }
                    dNew[f] = (0.5 * sumSq + b) / (n / 2.0 + a - 1.0);
                    if (dNew[f] < 1e-10) dNew[f] = 1e-10;
                }

                // Check relative convergence (matching scanpy)
                double maxGammaChange = 0;
                double maxDeltaChange = 0;
                for (int f = 0; f < nFeatures; f++)
                {
                    if (Math.Abs(gOld[f]) > 1e-10)
                    {
                        double rel = Math.Abs(gNew[f] - gOld[f]) / Math.Abs(gOld[f]);
                        if (rel > maxGammaChange) maxGammaChange = rel;
                    }
                    if (Math.Abs(dOld[f]) > 1e-10)
                    {
                        double rel = Math.Abs(dNew[f] - dOld[f]) / Math.Abs(dOld[f]);
                        if (rel > maxDeltaChange) maxDeltaChange = rel;
                    }
                }

                double change = Math.Max(maxGammaChange, maxDeltaChange);
                if (change < ConvergenceThreshold)
                    break;

                Array.Copy(gNew, gOld, nFeatures);
                Array.Copy(dNew, dOld, nFeatures);
            }

            return (gNew, dNew);
        }

        #endregion

        #region Step 5: Adjust Data

        private Matrix<double> AdjustData(
            Matrix<double> sData,
            double[,] gammaStar,
            double[,] deltaStar,
            Vector<double> varPooled,
            Matrix<double> standMean,
            List<int[]> batchIndices,
            int nBatches,
            int nFeatures,
            int nSamples)
        {
            var result = Matrix<double>.Build.Dense(nFeatures, nSamples);

            for (int b = 0; b < nBatches; b++)
            {
                var indices = batchIndices[b];

                for (int f = 0; f < nFeatures; f++)
                {
                    double gamma = gammaStar[b, f];
                    double sqrtDelta = Math.Sqrt(deltaStar[b, f]);
                    if (sqrtDelta < 1e-10) sqrtDelta = 1e-10;

                    double sqrtVarPooled = Math.Sqrt(varPooled[f]);

                    foreach (int s in indices)
                    {
                        // Adjust standardized data
                        double adjusted = (sData[f, s] - gamma) / sqrtDelta;
                        // Transform back to original scale
                        result[f, s] = adjusted * sqrtVarPooled + standMean[f, s];
                    }
                }
            }

            return result;
        }

        #endregion

        private ComBatResult Fail(string message)
        {
            return new ComBatResult { Success = false, ErrorMessage = message };
        }
    }
}