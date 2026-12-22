using System;
using System.Threading;
using System.Threading.Tasks;
using SCPBrowser.Services;

namespace SCPBrowser
{
    /// <summary>
    /// The excluded runs. The project holds one set (its excluded_runs table, read by the filter service at open), and
    /// every view that changes it goes through here: the histogram's right-click and its clear button, the include box of
    /// the Explorer's Selected Points grid and its clear button, and the Cell Plate Viewer's discards.
    /// </summary>
    public partial class MainWindow
    {
        // One change at a time, each to its end (table, then filter pass), so two quick unticks never interleave.
        private readonly SemaphoreSlim _exclusionChange = new(1, 1);
        private int _exclusionChangesRunning;

        /// <summary>
        /// Applies one change of the excluded runs, which <paramref name="write"/> makes through the filter service (it
        /// writes the project's table and reads it back). Then the filter pass leaves the excluded runs out of the
        /// filtered data and the views are given the set again: the histogram greys the run's bar; the Explorer draws its
        /// point grey, keeps it in the selection so the grid can tick it back, leaves it out of PCA and UMAP, and leaves
        /// its label out of its count. When the change adds or removes a blank that estimates the background, the
        /// analysis data is rebuilt instead, with the views and what depends on it. A write that fails throws before
        /// anything else changes, so the views keep the set the project holds.
        /// </summary>
        private async Task ChangeExclusionsAsync(Func<DataFilterService, ProjectDatabaseService, Task> write)
        {
            var filters = _dataFilterService;
            var database = _projectDatabaseService;
            var parquet = _parquetService;
            if (!_hasOpenProject || filters == null || database == null)
                return;

            Interlocked.Increment(ref _exclusionChangesRunning);
            await _exclusionChange.WaitAsync();
            try
            {
                if (!ReferenceEquals(filters, _dataFilterService))
                    return; // the project was closed or switched while an earlier change ran: nothing is written into it
                await write(filters, database);
                if (!ReferenceEquals(filters, _dataFilterService))
                    return; // the project was closed or switched while the table was written

                // A blank excluded or restored by hand changes which blanks estimate the background: the cleaned data,
                // and everything computed on it, is rebuilt as when the negative controls are applied.
                if (BackgroundRemovalService.BlankSelectionChanges(MainControlTab.BackgroundRemoval?.Plan, filters.ExcludedRuns))
                {
                    await RebuildAnalysisDataAsync();
                    return;
                }

                // The pass's event gives the views the set again. Nothing is classified again: each run is scored on its
                // own, so the other runs' labels are the stored ones whatever is excluded, and the Explorer counts only
                // the labels of runs not excluded (a restored run has its stored label back). The colour mode stays.
                await ApplyFiltersWithWaitScreenAsync(filters, parquet, "the excluded runs");
            }
            finally
            {
                _exclusionChange.Release();
                Interlocked.Decrement(ref _exclusionChangesRunning);
            }
        }
    }
}
