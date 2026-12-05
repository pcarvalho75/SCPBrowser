using System.Threading.Tasks;
using System.Windows;
using SCPBrowser.Services;

namespace SCPBrowser
{
    /// <summary>
    /// Filter passes started by the user: the protein cutoffs, the plate bar, the contaminant ratio cutoff, the
    /// contaminant list and the excluded runs. (A project load runs its pass under its own wait screen.)
    /// </summary>
    public partial class MainWindow
    {
        // Passes started here that are still running, and whether the wait screen is up because of them.
        private int _filterPassesRunning;
        private bool _filterPassShowsWaitScreen;

        /// <summary>
        /// Runs one filter pass with the wait screen up, saying what changed. The pass itself runs off the UI thread, so
        /// the screen keeps moving and the window answers. Passes that overlap share one wait screen, taken down when the
        /// last ends; a screen another step put up is left to that step.
        /// </summary>
        private async Task ApplyFiltersWithWaitScreenAsync(DataFilterService filters, ParquetDataService parquet, string what)
        {
            if (_filterPassesRunning++ == 0 && LoadingOverlay.Visibility != Visibility.Visible)
            {
                _filterPassShowsWaitScreen = true;
                LoadingOverlay.SetMessage("Applying filters");
                LoadingOverlay.SetProgress($"After a change of {what}...");
                LoadingOverlay.Show();
            }
            try
            {
                await filters.ApplyFiltersAsync(parquet);
            }
            finally
            {
                if (--_filterPassesRunning == 0 && _filterPassShowsWaitScreen)
                {
                    _filterPassShowsWaitScreen = false;
                    LoadingOverlay.Hide();
                }
            }
        }
    }
}
