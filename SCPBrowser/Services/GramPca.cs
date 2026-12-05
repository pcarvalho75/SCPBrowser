using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MathNet.Numerics.LinearAlgebra;
using PCANipals;

namespace SCPBrowser.Services
{
    /// <summary>
    /// Principal components of a complete matrix (no missing value) from one eigen-decomposition of its Gram matrix on
    /// the smaller side: X Xt (runs by runs) when there are fewer runs than columns, Xt X otherwise, after centring each
    /// column. It gives the components NIPALS converges to, without NIPALS's iterations: for each component NIPALS
    /// repeats two matrix products until the scores stop changing, up to 500 times, so a matrix of 3,000 cells took
    /// minutes. The result has NIPALS's shape (<see cref="PcaResult"/>): scores t = X p, unit loadings p, the share of the
    /// total sum of squares each component explains.
    /// <para>
    /// Signs follow NIPALS: it starts each component from the column of the remaining matrix with the most energy and
    /// keeps the sign that column projects onto, which comes to the loading of that column being positive. The same rule
    /// is applied here, so a plot does not come out mirrored against one drawn before.
    /// </para>
    /// </summary>
    public static class GramPca
    {
        /// <summary>True when every value is a number, so the Gram matrix gives the same components NIPALS would.</summary>
        public static bool IsComplete(double[,] data)
        {
            foreach (double v in data)
                if (double.IsNaN(v) || double.IsInfinity(v))
                    return false;
            return true;
        }

        /// <summary>The first <paramref name="nComponents"/> principal components of the centred, unscaled columns of <paramref name="data"/>.</summary>
        public static PcaResult Compute(double[,] data, int nComponents)
        {
            if (data == null) throw new ArgumentNullException(nameof(data));
            int n = data.GetLength(0);
            int p = data.GetLength(1);
            if (n == 0 || p == 0) throw new ArgumentException("Input matrix must be non-empty.", nameof(data));
            if (!IsComplete(data)) throw new ArgumentException("The matrix has missing values; use NIPALS.", nameof(data));
            int k = Math.Min(nComponents, Math.Min(n, p));

            // Centre each column, as NIPALS does before its first component.
            var means = new double[p];
            for (int j = 0; j < p; j++)
            {
                double sum = 0;
                for (int i = 0; i < n; i++) sum += data[i, j];
                means[j] = sum / n;
            }
            var x = new double[n, p];
            double totalSse = 0;
            var columnEnergy = new double[p];
            for (int i = 0; i < n; i++)
                for (int j = 0; j < p; j++)
                {
                    double v = data[i, j] - means[j];
                    x[i, j] = v;
                    totalSse += v * v;
                    columnEnergy[j] += v * v;
                }

            var scores = new double[n, k];
            var loadings = new double[p, k];
            var eigenvalues = new double[k];
            if (n <= p)
            {
                // G = X Xt; its eigenvectors u give the scores t = sqrt(lambda) u and the loadings p = Xt u / sqrt(lambda).
                var g = new double[n, n];
                Parallel.For(0, n, i =>
                {
                    for (int r = i; r < n; r++)
                    {
                        double s = 0;
                        for (int j = 0; j < p; j++) s += x[i, j] * x[r, j];
                        g[i, r] = s;
                    }
                });
                for (int i = 0; i < n; i++)
                    for (int r = 0; r < i; r++)
                        g[i, r] = g[r, i];
                var (values, vectors) = TopEigen(g, k);
                for (int h = 0; h < k; h++)
                {
                    double lambda = values[h];
                    eigenvalues[h] = lambda;
                    if (lambda <= 0) continue;
                    double root = Math.Sqrt(lambda);
                    for (int i = 0; i < n; i++) scores[i, h] = vectors[i, h] * root;
                    int col = h;
                    Parallel.For(0, p, j =>
                    {
                        double s = 0;
                        for (int i = 0; i < n; i++) s += x[i, j] * vectors[i, col];
                        loadings[j, col] = s / root;
                    });
                }
            }
            else
            {
                // C = Xt X; its eigenvectors are the loadings and the scores are t = X p.
                var c = new double[p, p];
                Parallel.For(0, p, a =>
                {
                    for (int b = a; b < p; b++)
                    {
                        double s = 0;
                        for (int i = 0; i < n; i++) s += x[i, a] * x[i, b];
                        c[a, b] = s;
                    }
                });
                for (int a = 0; a < p; a++)
                    for (int b = 0; b < a; b++)
                        c[a, b] = c[b, a];
                var (values, vectors) = TopEigen(c, k);
                for (int h = 0; h < k; h++)
                {
                    eigenvalues[h] = values[h];
                    for (int j = 0; j < p; j++) loadings[j, h] = vectors[j, h];
                    for (int i = 0; i < n; i++)
                    {
                        double s = 0;
                        for (int j = 0; j < p; j++) s += x[i, j] * vectors[j, h];
                        scores[i, h] = s;
                    }
                }
            }

            // NIPALS's sign: the start column of component h is the one with the most energy left after the components
            // before it (its energy minus lambda times its loading squared, for each of them); the loading of that column
            // comes out positive.
            var remaining = (double[])columnEnergy.Clone();
            for (int h = 0; h < k; h++)
            {
                int start = 0;
                for (int j = 1; j < p; j++)
                    if (remaining[j] > remaining[start]) start = j;
                if (loadings[start, h] < 0)
                {
                    for (int j = 0; j < p; j++) loadings[j, h] = -loadings[j, h];
                    for (int i = 0; i < n; i++) scores[i, h] = -scores[i, h];
                }
                for (int j = 0; j < p; j++) remaining[j] -= eigenvalues[h] * loadings[j, h] * loadings[j, h];
            }

            // Components past the matrix's rank carry no energy: NIPALS stops there, and so does this.
            int extracted = 0;
            var explained = new double[k];
            double residual = totalSse;
            for (int h = 0; h < k; h++)
            {
                if (residual <= 1e-15 || totalSse <= 1e-15 || eigenvalues[h] <= 0)
                {
                    for (int i = 0; i < n; i++) scores[i, h] = 0;
                    for (int j = 0; j < p; j++) loadings[j, h] = 0;
                    continue;
                }
                explained[h] = eigenvalues[h] / totalSse;
                residual = Math.Max(0, residual - eigenvalues[h]);
                extracted++;
            }

            var supportPerSample = new int[n];
            Array.Fill(supportPerSample, p);
            var supportPerVariable = new int[p];
            Array.Fill(supportPerVariable, n);
            var supportPerScore = new int[n, k];
            for (int i = 0; i < n; i++)
                for (int h = 0; h < k; h++)
                    supportPerScore[i, h] = p;
            var stds = new double[p];
            Array.Fill(stds, 1.0);
            var converged = new bool[k];
            Array.Fill(converged, true);

            return new PcaResult
            {
                Scores = scores,
                Loadings = loadings,
                VarianceExplained = explained,
                Iterations = new int[k],
                Converged = true,
                ComponentConverged = converged,
                Means = means,
                StandardDeviations = stds,
                SupportPerSample = supportPerSample,
                SupportPerVariable = supportPerVariable,
                SupportPerScore = supportPerScore,
                MinimumSupport = 2,
                WasCentered = true,
                WasScaled = false,
                ExtractedComponents = extracted,
                InitialSse = totalSse,
                ResidualSse = residual,
            };
        }

        /// <summary>Above this size the top eigenpairs come from Lanczos iterations instead of a full decomposition.</summary>
        public const int FullDecompositionLimit = 400;

        // The k largest eigenvalues of a symmetric positive semi-definite matrix, largest first, and their unit
        // eigenvectors as columns: a full decomposition for a small matrix, Lanczos for a large one, the full
        // decomposition again when Lanczos does not converge.
        public static (double[] Values, double[,] Vectors) TopEigen(double[,] symmetric, int k) =>
            symmetric.GetLength(0) > FullDecompositionLimit && TopEigenLanczos(symmetric, k) is { } lanczos
                ? lanczos
                : TopEigenFull(symmetric, k);

        /// <summary>
        /// The k largest eigenpairs by Lanczos with full reorthogonalisation and deflated restarts. One Lanczos run builds
        /// the Krylov basis of the matrix from one start vector and holds at most one direction of each repeated
        /// eigenvalue, so a run alone cannot show that a leading eigenvalue is not repeated. After each run the next one
        /// starts from a fresh vector and keeps every basis vector orthogonal to all the eigenvectors found so far: it
        /// works on the rest of the space, where a missing direction of a repeated eigenvalue is the largest one left. The
        /// restarts go on until a run finds nothing above the current k-th eigenvalue. Each run stops when its leading
        /// pairs have residuals |G u - theta u| below 1e-12 of the largest eigenvalue, or when its basis cannot grow (the
        /// space it can reach is exhausted). Null when a run does not converge within its step budget or the restarts do
        /// not settle, so the caller decomposes in full. Fixed start vectors make the result the same on every run.
        /// </summary>
        public static (double[] Values, double[,] Vectors)? TopEigenLanczos(double[,] g, int k)
        {
            int m = g.GetLength(0);
            var foundVectors = new List<double[]>();
            var foundValues = new List<double>();
            for (int restart = 0; restart < k + 5; restart++)
            {
                if (foundVectors.Count >= m)
                    break;
                var run = LanczosRun(g, k, foundVectors, 20261205 + restart);
                if (run == null)
                    return null;
                double kth = foundValues.Count >= k ? foundValues.OrderByDescending(v => v).ElementAt(k - 1) : double.NegativeInfinity;
                double largest = Math.Max(foundValues.Count > 0 ? foundValues.Max() : 0, run.Value.Values.Length > 0 ? run.Value.Values[0] : 0);
                double tolerance = 1e-10 * Math.Max(largest, 1e-300);
                bool added = false;
                for (int h = 0; h < run.Value.Values.Length; h++)
                {
                    if (run.Value.Values[h] <= kth + tolerance)
                        continue;
                    foundValues.Add(run.Value.Values[h]);
                    foundVectors.Add(run.Value.Vectors[h]);
                    added = true;
                }
                if (!added && foundValues.Count >= k)
                {
                    var order = Enumerable.Range(0, foundValues.Count).OrderByDescending(i => foundValues[i]).Take(k).ToArray();
                    var values = new double[k];
                    var vectors = new double[m, k];
                    for (int h = 0; h < k; h++)
                    {
                        values[h] = Math.Max(0, foundValues[order[h]]);
                        for (int i = 0; i < m; i++) vectors[i, h] = foundVectors[order[h]][i];
                    }
                    return (values, vectors);
                }
            }
            return null;
        }

        // One Lanczos run on the matrix with the vectors in deflate projected out (start vector and every new basis vector
        // kept orthogonal to them). Returns its converged leading pairs, largest first (fewer than k when the reachable
        // space is smaller), or null when the step budget runs out first.
        private static (double[] Values, double[][] Vectors)? LanczosRun(double[,] g, int k, List<double[]> deflate, int seed)
        {
            int m = g.GetLength(0);
            int maxSteps = Math.Min(m - deflate.Count, Math.Max(20 * k, 600));
            if (maxSteps <= 0)
                return (Array.Empty<double>(), Array.Empty<double[]>());
            var basis = new List<double[]>();
            var alpha = new List<double>();
            var beta = new List<double>();

            var rng = new Random(seed);
            var v = new double[m];
            for (int i = 0; i < m; i++) v[i] = rng.NextDouble() - 0.5;
            for (int pass = 0; pass < 2; pass++)
                foreach (var d in deflate) Subtract(v, d, Dot(v, d));
            if (Math.Sqrt(Dot(v, v)) < 1e-12)
                return (Array.Empty<double>(), Array.Empty<double[]>());
            Normalize(v);

            for (int step = 0; step < maxSteps; step++)
            {
                basis.Add(v);
                var w = new double[m];
                var current = v;
                Parallel.For(0, m, i =>
                {
                    double s = 0;
                    for (int j = 0; j < m; j++) s += g[i, j] * current[j];
                    w[i] = s;
                });
                alpha.Add(Dot(w, v));
                // Full reorthogonalisation, twice, against the deflated vectors and every basis vector: keeps the basis
                // orthonormal in floating point and out of the space already found.
                for (int pass = 0; pass < 2; pass++)
                {
                    foreach (var d in deflate) Subtract(w, d, Dot(w, d));
                    foreach (var b in basis) Subtract(w, b, Dot(w, b));
                }
                double norm = Math.Sqrt(Dot(w, w));
                bool last = step == maxSteps - 1;
                bool exhausted = norm < 1e-12 * Math.Max(1.0, Math.Abs(alpha[0]));

                if (exhausted || basis.Count % 25 == 0 || last)
                {
                    var (theta, s) = TridiagonalEigen(alpha, beta);
                    int size = theta.Length;
                    int wanted = Math.Min(k, size);
                    double largest = Math.Max(theta[0], 1e-300);
                    bool converged = exhausted;
                    if (!exhausted && size >= k)
                    {
                        converged = true;
                        for (int h = 0; h < k && converged; h++)
                            if (norm * Math.Abs(s[size - 1, h]) > 1e-12 * largest) converged = false;
                    }
                    if (converged)
                    {
                        var values = new double[wanted];
                        var vectors = new double[wanted][];
                        for (int h = 0; h < wanted; h++)
                        {
                            values[h] = theta[h];
                            var u = new double[m];
                            for (int r = 0; r < size; r++)
                            {
                                double coefficient = s[r, h];
                                var b = basis[r];
                                for (int i = 0; i < m; i++) u[i] += coefficient * b[i];
                            }
                            vectors[h] = u;
                        }
                        return (values, vectors);
                    }
                    if (last)
                        return null;
                }
                beta.Add(norm);
                for (int i = 0; i < m; i++) w[i] /= norm;
                v = w;
            }
            return null;
        }

        private static void Subtract(double[] v, double[] d, double c)
        {
            for (int i = 0; i < v.Length; i++) v[i] -= c * d[i];
        }

        // Eigenpairs of the symmetric tridiagonal matrix with diagonal alpha and off-diagonal beta, largest first.
        private static (double[] Values, double[,] Vectors) TridiagonalEigen(List<double> alpha, List<double> beta)
        {
            int size = alpha.Count;
            var t = new double[size, size];
            for (int i = 0; i < size; i++)
            {
                t[i, i] = alpha[i];
                if (i + 1 < size) { t[i, i + 1] = beta[i]; t[i + 1, i] = beta[i]; }
            }
            return TopEigenFull(t, size);
        }

        private static double Dot(double[] a, double[] b)
        {
            double s = 0;
            for (int i = 0; i < a.Length; i++) s += a[i] * b[i];
            return s;
        }

        private static void Normalize(double[] v)
        {
            double n = Math.Sqrt(Dot(v, v));
            for (int i = 0; i < v.Length; i++) v[i] /= n;
        }

        // The k largest eigenvalues of a symmetric matrix, largest first, and their unit eigenvectors as columns.
        public static (double[] Values, double[,] Vectors) TopEigenFull(double[,] symmetric, int k)
        {
            int m = symmetric.GetLength(0);
            var evd = Matrix<double>.Build.DenseOfArray(symmetric).Evd(Symmetricity.Symmetric);
            var values = evd.EigenValues;
            var vectors = evd.EigenVectors;
            var order = new int[m];
            for (int i = 0; i < m; i++) order[i] = i;
            Array.Sort(order, (a, b) => values[b].Real.CompareTo(values[a].Real));
            var top = new double[k];
            var columns = new double[m, k];
            for (int h = 0; h < k; h++)
            {
                top[h] = Math.Max(0, values[order[h]].Real);
                for (int i = 0; i < m; i++) columns[i, h] = vectors[i, order[h]];
            }
            return (top, columns);
        }
    }
}
