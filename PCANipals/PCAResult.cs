namespace PCANipals
{
    /// <summary>
    /// Result of PCA computation via NIPALS algorithm.
    /// </summary>
    public class PcaResult
    {
        /// <summary>
        /// Score matrix (n samples × k components).
        /// Each row is a sample projected into PC space.
        /// </summary>
        public double[,] Scores { get; set; } = null!;

        /// <summary>
        /// Loading matrix (p variables × k components).
        /// Each column is a principal component direction.
        /// </summary>
        public double[,] Loadings { get; set; } = null!;

        /// <summary>
        /// Proportion of variance explained by each component (length k).
        /// Computed as reduction in residual SS over observed entries.
        /// </summary>
        public double[] VarianceExplained { get; set; } = null!;

        /// <summary>
        /// Number of iterations for each component to converge.
        /// </summary>
        public int[] Iterations { get; set; } = null!;

        /// <summary>
        /// Whether all components converged within tolerance.
        /// </summary>
        public bool Converged { get; set; }

        /// <summary>
        /// Per component (length k): false when the component was attempted and did not converge within the iteration
        /// limit, could not be initialised, or was degenerate. True otherwise, including components left unextracted
        /// because no residual variance remained.
        /// </summary>
        public bool[] ComponentConverged { get; set; } = null!;

        /// <summary>
        /// Column means used for centering (length p).
        /// Needed for projecting new samples consistently.
        /// </summary>
        public double[] Means { get; set; } = null!;

        /// <summary>
        /// Column standard deviations used for scaling (length p).
        /// All ones if scale=false was used.
        /// </summary>
        public double[] StandardDeviations { get; set; } = null!;

        /// <summary>
        /// Number of observed (non-NaN) values per sample (length n).
        /// Low values indicate unreliable scores.
        /// </summary>
        public int[] SupportPerSample { get; set; } = null!;

        /// <summary>
        /// Number of observed (non-NaN) values per variable (length p).
        /// Low values indicate unreliable loadings.
        /// </summary>
        public int[] SupportPerVariable { get; set; } = null!;

        /// <summary>
        /// Minimum support threshold used during computation.
        /// </summary>
        public int MinimumSupport { get; set; }
        public int[,] SupportPerScore { get; set; } = null!;
        public bool WasCentered { get; set; }
        public bool WasScaled { get; set; }
        public int ExtractedComponents { get; set; }
        public double InitialSse { get; set; }
        public double ResidualSse { get; set; }

        /// <summary>
        /// Projects new data the way the fit scored its own rows, so that transforming the training matrix gives back
        /// <see cref="Scores"/>: each value is preprocessed as recorded (the column mean subtracted only when
        /// <see cref="WasCentered"/>, divided by the column deviation only when <see cref="WasScaled"/>); each component's
        /// score is taken over the row's observed values from what the earlier components left (sequential deflation),
        /// and is 0 when fewer than <see cref="MinimumSupport"/> values are observed or the loading has no weight on them.
        /// </summary>
        /// <param name="newData">New data matrix (m samples × p variables). NaN allowed.</param>
        /// <returns>Projected scores (m samples × k components).</returns>
        public double[,] Transform(double[,] newData)
        {
            if (newData == null) throw new ArgumentNullException(nameof(newData));
            int m = newData.GetLength(0);
            int p = newData.GetLength(1);
            int k = Loadings.GetLength(1);

            if (p != Loadings.GetLength(0))
                throw new ArgumentException($"New data has {p} variables but model expects {Loadings.GetLength(0)}");

            double[,] scores = new double[m, k];
            double[] x = new double[p];

            for (int i = 0; i < m; i++)
            {
                for (int j = 0; j < p; j++)
                {
                    double v = newData[i, j];
                    if (!double.IsNaN(v))
                    {
                        if (WasCentered) v -= Means[j];
                        if (WasScaled) v /= StandardDeviations[j];
                    }
                    x[j] = v;
                }

                for (int h = 0; h < k; h++)
                {
                    double num = 0.0;
                    double denom = 0.0;
                    int support = 0;

                    for (int j = 0; j < p; j++)
                    {
                        double v = x[j];
                        if (!double.IsNaN(v))
                        {
                            double pj = Loadings[j, h];
                            num += v * pj;
                            denom += pj * pj;
                            support++;
                        }
                    }

                    double t = support < MinimumSupport || denom <= 1e-15 ? 0.0 : num / denom;
                    scores[i, h] = t;

                    // What this component leaves for the next, as the fit deflated its residual.
                    if (Math.Abs(t) > 1e-15)
                    {
                        for (int j = 0; j < p; j++)
                        {
                            if (!double.IsNaN(x[j]))
                                x[j] -= t * Loadings[j, h];
                        }
                    }
                }
            }

            return scores;
        }
    }
}