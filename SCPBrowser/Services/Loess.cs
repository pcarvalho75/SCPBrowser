using System;
using System.Collections.Generic;
using System.Linq;

namespace SCPBrowser.Services
{
    /// <summary>
    /// LOESS (locally estimated scatterplot smoothing): at each point, a quadratic fitted by weighted least squares to
    /// its nearest neighbours in x, with tricube weights. Used for the mean-variance trend of the highly variable
    /// protein ranking.
    /// </summary>
    public static class Loess
    {
        /// <summary>
        /// Fitted y at every x. The window is the <paramref name="span"/> fraction of the points (at least 3, at most
        /// all of them) nearest in x, nearest first, points at the same distance in input order; the weight of a
        /// neighbour is the tricube of its distance over the farthest one's.
        /// <para>
        /// The points are sorted by x once, and each window is read outward from the point in both directions, so a
        /// fit costs the window's size instead of a sort of every point. The neighbours are visited in the same order
        /// as a full sort by distance and input position would give, so the sums, and the fit, are the same to the bit.
        /// </para>
        /// </summary>
        /// <param name="progress">Called with the number of points fitted so far, every 100 points; optional.</param>
        public static double[] Fit(double[] x, double[] y, double span, Action<int> progress = null)
        {
            int n = x.Length;

            // Need minimum points for quadratic fit
            if (n < 5)
                return (double[])y.Clone();

            // Calculate window size, ensuring it's within valid bounds
            int windowSize = (int)(span * n);
            windowSize = Math.Max(3, windowSize);   // At least 3 points for quadratic fit
            windowSize = Math.Min(windowSize, n);   // At most n points

            // Positions sorted by x, equal x in input order; and where each run of equal x starts and ends.
            int[] order = Enumerable.Range(0, n).OrderBy(j => x[j]).ToArray();
            var position = new int[n];
            for (int p = 0; p < n; p++) position[order[p]] = p;
            var groupStart = new int[n];
            var groupEnd = new int[n];
            for (int p = 0; p < n; )
            {
                int q = p;
                while (q + 1 < n && x[order[q + 1]] == x[order[p]]) q++;
                for (int r = p; r <= q; r++) { groupStart[r] = p; groupEnd[r] = q; }
                p = q + 1;
            }

            var fitted = new double[n];
            var neighbour = new int[windowSize];
            var distance = new double[windowSize];
            var tie = new List<int>();
            var xLocal = new double[windowSize];
            var yLocal = new double[windowSize];
            var wLocal = new double[windowSize];

            for (int i = 0; i < n; i++)
            {
                double xi = x[i];

                // Right stream: from the start of xi's run of equal x upward (distance never decreases, equal x in
                // input order). Left stream: the runs below it, nearest run first, each run in input order.
                int right = groupStart[position[i]];
                int leftRunEnd = right - 1;
                int left = leftRunEnd >= 0 ? groupStart[leftRunEnd] : -1;

                int taken = 0;
                while (taken < windowSize)
                {
                    double dRight = right < n ? Math.Abs(x[order[right]] - xi) : double.PositiveInfinity;
                    double dLeft = left >= 0 ? Math.Abs(x[order[left]] - xi) : double.PositiveInfinity;
                    double d = Math.Min(dRight, dLeft);

                    // Every point at distance d, from both streams, in input order: a full sort by (distance,
                    // position) puts them in exactly that order.
                    tie.Clear();
                    while (right < n && Math.Abs(x[order[right]] - xi) == d)
                        tie.Add(order[right++]);
                    while (left >= 0 && Math.Abs(x[order[left]] - xi) == d)
                    {
                        tie.Add(order[left]);
                        if (left < leftRunEnd)
                            left++;
                        else
                        {
                            leftRunEnd = groupStart[left] - 1;
                            left = leftRunEnd >= 0 ? groupStart[leftRunEnd] : -1;
                        }
                    }
                    if (tie.Count == 0)
                        break; // no comparable distance left (a NaN x): fit with the neighbours taken so far
                    if (tie.Count > 1)
                        tie.Sort();
                    foreach (int j in tie)
                    {
                        if (taken == windowSize) break;
                        neighbour[taken] = j;
                        distance[taken] = d;
                        taken++;
                    }
                }

                if (taken < 3)
                {
                    fitted[i] = y[i];
                    continue;
                }

                // Maximum distance for weight calculation
                double maxDist = distance[taken - 1];
                if (maxDist < 1e-10) maxDist = 1.0;

                for (int k = 0; k < taken; k++)
                {
                    int idx = neighbour[k];
                    xLocal[k] = x[idx];
                    yLocal[k] = y[idx];
                    wLocal[k] = TricubeWeight(distance[k] / maxDist);
                }

                fitted[i] = WeightedLocalRegression(xi, xLocal, yLocal, wLocal, taken);

                if (progress != null && i % 100 == 0)
                    progress(i);
            }

            return fitted;
        }

        /// <summary>
        /// Weighted local polynomial regression (degree 2 = quadratic) over the first <paramref name="n"/> points,
        /// solved by Cramer's rule; the weighted mean when the points are collinear.
        /// </summary>
        private static double WeightedLocalRegression(double xi, double[] x, double[] y, double[] w, int n)
        {
            double sumW = 0, sumWX = 0, sumWX2 = 0, sumWX3 = 0, sumWX4 = 0;
            double sumWY = 0, sumWXY = 0, sumWX2Y = 0;

            for (int i = 0; i < n; i++)
            {
                double wi = w[i];
                double xi_val = x[i];
                double yi = y[i];
                double xi2 = xi_val * xi_val;

                sumW += wi;
                sumWX += wi * xi_val;
                sumWX2 += wi * xi2;
                sumWX3 += wi * xi2 * xi_val;
                sumWX4 += wi * xi2 * xi2;
                sumWY += wi * yi;
                sumWXY += wi * xi_val * yi;
                sumWX2Y += wi * xi2 * yi;
            }

            double[,] A = {
                { sumW,   sumWX,  sumWX2 },
                { sumWX,  sumWX2, sumWX3 },
                { sumWX2, sumWX3, sumWX4 }
            };
            double[] B = { sumWY, sumWXY, sumWX2Y };

            double det = Determinant3x3(A);

            // If matrix is singular (collinear points), fall back to weighted mean
            if (Math.Abs(det) < 1e-10)
                return sumW > 0 ? sumWY / sumW : 0;

            double a = Determinant3x3(ReplaceColumn(A, B, 0)) / det;
            double b = Determinant3x3(ReplaceColumn(A, B, 1)) / det;
            double c = Determinant3x3(ReplaceColumn(A, B, 2)) / det;

            return a + b * xi + c * xi * xi;
        }

        /// <summary>Tricube weight: (1 - |u|³)³ for |u| &lt; 1, else 0.</summary>
        private static double TricubeWeight(double u)
        {
            if (u >= 1.0) return 0.0;
            double t = 1.0 - u * u * u;
            return t * t * t;
        }

        private static double Determinant3x3(double[,] m)
        {
            return m[0, 0] * (m[1, 1] * m[2, 2] - m[1, 2] * m[2, 1])
                 - m[0, 1] * (m[1, 0] * m[2, 2] - m[1, 2] * m[2, 0])
                 + m[0, 2] * (m[1, 0] * m[2, 1] - m[1, 1] * m[2, 0]);
        }

        private static double[,] ReplaceColumn(double[,] m, double[] col, int colIndex)
        {
            var result = (double[,])m.Clone();
            result[0, colIndex] = col[0];
            result[1, colIndex] = col[1];
            result[2, colIndex] = col[2];
            return result;
        }
    }
}
