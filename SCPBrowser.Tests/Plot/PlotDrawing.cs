using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;

namespace SCPBrowser.Tests.Plot
{
    /// <summary>
    /// Draws inputs on a plot the way the Explorer does: the embedding they call for is computed on a worker thread
    /// (PrecomputeIfNeededAsync), so the STA thread that every WPF test shares stays free meanwhile, and the plot then
    /// draws from it. The counts of computations are the ones a draw that computes in place gives.
    /// </summary>
    internal static class PlotDrawing
    {
        /// <summary>Call from the test thread. Only for inputs whose embedding succeeds: a failed one is computed again by UpdatePlot.</summary>
        public static void Draw(ScatterPlotControl plot, ProteomicsData data, ScatterPlotOptions options)
        {
            Sta.RunAsync(() => plot.PrecomputeIfNeededAsync(data, options)).GetAwaiter().GetResult();
            Sta.Run(() => plot.UpdatePlot(data, options));
        }
    }
}
