using System;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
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

        private async void MainControlTab_RunExcludeRequested(object? sender, string rawFileName)
        {
            if (!_hasOpenProject) return;
            try
            {
                await ChangeExclusionsAsync((filters, database) => filters.ExcludeRunAsync(database, rawFileName));
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[MainControlTab_RunExcludeRequested] {ex}");
                MessageBox.Show($"Error excluding run:\n\n{ex.Message}", "Error",
                    MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private async void MainControlTab_RunRestoreRequested(object? sender, string rawFileName)
        {
            if (!_hasOpenProject) return;
            try
            {
                await ChangeExclusionsAsync((filters, database) => filters.RestoreRunAsync(database, rawFileName));
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[MainControlTab_RunRestoreRequested] {ex}");
                MessageBox.Show($"Error restoring run:\n\n{ex.Message}", "Error",
                    MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private async void MainControlTab_ClearExclusionsRequested(object? sender, EventArgs e)
        {
            if (!_hasOpenProject) return;
            try
            {
                await ChangeExclusionsAsync((filters, database) => filters.ClearExclusionsAsync(database, (e as ClearExclusionsEventArgs)?.OnlyReason));
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[MainControlTab_ClearExclusionsRequested] {ex}");
                MessageBox.Show($"Error clearing exclusions:\n\n{ex.Message}", "Error",
                    MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private async void PeptideTicTab_RunInclusionChanged(object? sender, RunInclusionChangedEventArgs e)
        {
            try
            {
                if (e.IsIncluded)
                    await ChangeExclusionsAsync((filters, database) => filters.RestoreRunAsync(database, e.RunName));
                else
                    await ChangeExclusionsAsync((filters, database) => filters.ExcludeRunAsync(database, e.RunName));
            }
            catch (Exception ex)
            {

                await Dispatcher.InvokeAsync(() =>
                {
                    MessageBox.Show($"Error updating run exclusion:\n\n{ex.Message}", "Error",
                        MessageBoxButton.OK, MessageBoxImage.Error);
                });
            }
        }

        private async void PeptideTicTab_ClearAllExclusionsRequested(object? sender, EventArgs e)
        {
            try
            {
                string? onlyReason = (e as ClearExclusionsEventArgs)?.OnlyReason;
                await ChangeExclusionsAsync((filters, database) => filters.ClearExclusionsAsync(database, onlyReason));

                // Only now is it true that nothing is excluded. Telling the grid here - rather than letting it
                // assume - means a failed delete can never leave the UI showing every run as included while the
                // database still has exclusions. When only some were cleared, the filter pass has given the grid the rest.
                if (onlyReason == null)
                    PeptideTicTab.ConfirmExclusionsCleared();
            }
            catch (Exception ex)
            {

                await Dispatcher.InvokeAsync(() =>
                {
                    MessageBox.Show($"Error clearing exclusions:\n\n{ex.Message}\n\n" +
                        "The exclusions were NOT cleared and are still in effect.", "Error",
                        MessageBoxButton.OK, MessageBoxImage.Error);
                });
            }
        }

        /// <summary>
        /// Takes up the runs the Cell Plate Viewer of <paramref name="viewerProject"/> excluded: the viewer wrote them to the
        /// project itself, so they are read again and count at once.
        /// </summary>
        private async Task TakeViewerExclusionsAsync(string viewerProject)
        {
            if (!string.Equals(viewerProject, _currentProjectPath, StringComparison.OrdinalIgnoreCase)) return;
            await ReportingFailuresAsync(
                "The discarded cells are stored in the project, but the analyses on screen still include them. " +
                "File, Reload Project Data takes them out.",
                () => ChangeExclusionsAsync((filters, database) => filters.ReloadExclusionsAsync(database)));
        }
    }
}
