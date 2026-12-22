using System;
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
        /// the screen keeps moving and the window answers.
        /// </summary>
        private Task ApplyFiltersWithWaitScreenAsync(DataFilterService filters, ParquetDataService parquet, string what) =>
            WithFilterWaitScreenAsync("Applying filters", $"After a change of {what}...", () => filters.ApplyFiltersAsync(parquet));

        /// <summary>
        /// Runs <paramref name="work"/> (a filter pass and what goes with it) with the wait screen up. Work that overlaps
        /// shares one wait screen, taken down when the last of it ends, whichever path started it; a screen another step
        /// put up (a project load) is left to that step, title included.
        /// </summary>
        private async Task WithFilterWaitScreenAsync(string title, string progress, Func<Task> work)
        {
            if (_filterPassesRunning++ == 0 && LoadingOverlay.Visibility != Visibility.Visible)
            {
                _filterPassShowsWaitScreen = true;
                LoadingOverlay.SetMessage(title);
                LoadingOverlay.SetProgress(progress);
                LoadingOverlay.Show();
            }
            try
            {
                await work();
            }
            finally
            {
                if (--_filterPassesRunning == 0 && _filterPassShowsWaitScreen)
                {
                    _filterPassShowsWaitScreen = false;
                    if (!_projectLoadInProgress)   // then the screen is the opening project's, which takes it down
                        LoadingOverlay.Hide();
                }
            }
        }
    }
}
