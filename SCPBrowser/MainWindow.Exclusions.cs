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
        // One change at a time, each to its end (table, filter pass, classification), so two quick unticks never
        // race each other's classification pass.
        private readonly SemaphoreSlim _exclusionChange = new(1, 1);
        private int _exclusionChangesRunning;

        /// <summary>
        /// Applies one change of the excluded runs, which <paramref name="write"/> makes through the filter service (it
        /// writes the project's table and reads it back). Then the filter pass leaves the excluded runs out of the
        /// filtered data, the views are given the set again (the histogram greys the run's bar; the Explorer draws its
        /// point grey, keeps it in the selection so the grid can tick it back, and leaves it out of PCA and UMAP), and the
        /// cells are classified again without it. A write that fails throws before anything else changes, so the views
        /// keep the set the project holds.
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
                await write(filters, database);
                if (!ReferenceEquals(filters, _dataFilterService))
                    return; // the project was closed or switched while the table was written

                await filters.ApplyFiltersAsync(parquet);

                // Which runs are classified changed. Marked first and kept in the project, so a session closed before the
                // pass ends classifies again at the next open instead of serving labels that still count the old set.
                await SetReclassifyPendingAsync(true);
                if (MainControlTab.IsTranscriptomicDatabaseLoaded() && ReferenceEquals(filters, _dataFilterService))
                    await AutoRunCellTypeClassificationAsync();
            }
            finally
            {
                _exclusionChange.Release();
                Interlocked.Decrement(ref _exclusionChangesRunning);
            }
        }
    }
}
