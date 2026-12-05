using System;
using System.Collections.Generic;
using System.Linq;
using SCPBrowser.Services;
using Xunit;

namespace SCPBrowser.Tests.Plot
{
    /// <summary>
    /// Roadmap D11: k-means in the Peptide/TIC view clusters the values the axes display, log10 when log-log is on,
    /// and its basis text says so.
    /// </summary>
    public class KMeansDisplayedAxesTests
    {
        // Peptide counts spread over four decades. On a linear axis 10,000 sits alone far to the right; on a log axis
        // the low four (1 to 4) and the high three (100 to 10,000) are the two groups.
        private static readonly int[] Peptides = { 1, 2, 3, 4, 100, 1000, 10000 };

        private static List<DataPoint> Points() => Peptides
            .Select((p, i) => new DataPoint { RunName = $"run{i}", PeptideCount = p, TicValue = p * 1e6 })
            .ToList();

        [Fact]
        public void LogLog_CoordinatesAreTheLog10TheAxesShow()
        {
            var pts = Points();
            pts.Add(new DataPoint { RunName = "empty", PeptideCount = 0, TicValue = 0 });

            var log = KMeansDisplayedAxes.Coordinates(pts, "PeptideTic", logLog: true);
            var linear = KMeansDisplayedAxes.Coordinates(pts, "PeptideTic", logLog: false);

            for (int i = 0; i < pts.Count; i++)
            {
                Assert.Equal(Math.Log10(Math.Max(pts[i].PeptideCount, 1)), log[i][0], 12);
                Assert.Equal(Math.Log10(Math.Max(pts[i].TicValue, 1)), log[i][1], 12);
                Assert.Equal(pts[i].PeptideCount, linear[i][0]);
                Assert.Equal(pts[i].TicValue, linear[i][1]);
            }
            // A run with nothing measured sits at the axis origin, as drawn, not at minus infinity.
            Assert.Equal(0.0, log[^1][0]);
            Assert.Equal(0.0, log[^1][1]);
        }

        [Fact]
        public void LogLog_ClustersDifferFromLinear()
        {
            var pts = Points();
            var all = Enumerable.Repeat(true, pts.Count).ToArray();

            var linear = KMeansClusteringService.Fit(
                KMeansDisplayedAxes.Coordinates(pts, "PeptideTic", logLog: false), all, k: 2, seed: 42);
            var log = KMeansClusteringService.Fit(
                KMeansDisplayedAxes.Coordinates(pts, "PeptideTic", logLog: true), all, k: 2, seed: 42);

            // Linear: 1 and 100 together, 10,000 on its own.
            Assert.Equal(linear.Assignments[0], linear.Assignments[4]);
            Assert.NotEqual(linear.Assignments[4], linear.Assignments[6]);
            // Log: 1 to 4 against 100 to 10,000.
            Assert.Equal(log.Assignments[0], log.Assignments[3]);
            Assert.NotEqual(log.Assignments[3], log.Assignments[4]);
            Assert.Equal(log.Assignments[4], log.Assignments[6]);
        }

        [Fact]
        public void EmbeddingViews_UseTheEmbeddingWhateverTheLogSetting()
        {
            var pts = Points();
            for (int i = 0; i < pts.Count; i++) { pts[i].XData = i - 3.5; pts[i].YData = 2.0 * i; }

            foreach (var view in new[] { "PCA", "UMAP" })
            {
                var c = KMeansDisplayedAxes.Coordinates(pts, view, logLog: true);
                for (int i = 0; i < pts.Count; i++)
                {
                    Assert.Equal(pts[i].XData, c[i][0]);
                    Assert.Equal(pts[i].YData, c[i][1]);
                }
            }
        }

        [Fact]
        public void Basis_SaysLog10OnlyInLogLogPeptideTic()
        {
            Assert.Contains("log10", KMeansDisplayedAxes.Basis("PeptideTic", logLog: true));
            Assert.DoesNotContain("log10", KMeansDisplayedAxes.Basis("PeptideTic", logLog: false));
            Assert.Equal("PCA axes", KMeansDisplayedAxes.Basis("PCA", logLog: true));
            Assert.Equal("UMAP axes", KMeansDisplayedAxes.Basis("UMAP", logLog: true));
        }
    }
}
