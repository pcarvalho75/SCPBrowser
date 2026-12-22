using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using SCPBrowser.Services;

namespace SCPBrowser
{
    /// <summary>
    /// Row model for the runs DataGrid in ParquetReferenceLabelDialog.
    /// </summary>
    public class RunLabelInfo : INotifyPropertyChanged
    {
        private string _cellTypeLabel = "";

        public string RunName { get; set; }
        public int ProteinCount { get; set; }

        /// <summary>The run's cell type, without spaces around it: "Neuron " typed in the grid is the type "Neuron".</summary>
        public string CellTypeLabel
        {
            get => _cellTypeLabel;
            set
            {
                value = value?.Trim() ?? "";
                if (_cellTypeLabel != value)
                {
                    _cellTypeLabel = value;
                    OnPropertyChanged();
                }
            }
        }

        public event PropertyChangedEventHandler PropertyChanged;
        protected void OnPropertyChanged([CallerMemberName] string name = null)
            => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }

    /// <summary>
    /// Dialog for loading search results (Orion or DIA-NN) and assigning cell type labels to runs
    /// to build a proteomic reference for cell type classification.
    /// </summary>
    public partial class ParquetReferenceLabelDialog : Window, INotifyPropertyChanged
    {
        private const int MinRunsPerCellType = 5;

        private string _currentFilter = string.Empty;
        private ObservableCollection<RunLabelInfo> _allRuns;
        private ObservableCollection<RunLabelInfo> _filteredRuns;
        private ObservableCollection<string> _cellTypeLabels;

        public ObservableCollection<RunLabelInfo> AllRuns
        {
            get => _allRuns;
            set { _allRuns = value; OnPropertyChanged(nameof(AllRuns)); }
        }

        public ObservableCollection<RunLabelInfo> FilteredRuns
        {
            get => _filteredRuns;
            set { _filteredRuns = value; OnPropertyChanged(nameof(FilteredRuns)); }
        }

        public ObservableCollection<string> CellTypeLabels
        {
            get => _cellTypeLabels;
            set { _cellTypeLabels = value; OnPropertyChanged(nameof(CellTypeLabels)); }
        }

        /// <summary>
        /// The loaded proteomics data (protein quant matrix, etc.), available after successful build.
        /// </summary>
        public ProteomicsData LoadedData { get; private set; }

        /// <summary>
        /// Run name → cell type label mapping, available after successful build.
        /// </summary>
        public Dictionary<string, string> RunCellTypeMap { get; private set; }

        public bool BuildSuccessful { get; private set; }

        public event PropertyChangedEventHandler PropertyChanged;

        /// <param name="projectDbPath">
        /// The project the reference is for: a file it has imported is read as it was imported. Null for none.
        /// </param>
        public ParquetReferenceLabelDialog(string parquetFilePath, string projectDbPath = null)
        {
            InitializeComponent();
            DataContext = this;

            AllRuns = new ObservableCollection<RunLabelInfo>();
            FilteredRuns = new ObservableCollection<RunLabelInfo>();
            CellTypeLabels = new ObservableCollection<string>();

            Loading = LoadParquetAsync(parquetFilePath, projectDbPath);
            // The failure of the read is shown by the read itself; nobody has to wait for it to have it observed.
            Loading.ContinueWith(read => _ = read.Exception, TaskContinuationOptions.OnlyOnFaulted);
        }

        private bool _closed;

        protected override void OnClosed(EventArgs e)
        {
            _closed = true;
            base.OnClosed(e);
        }

        /// <summary>
        /// The read of the report the dialog starts when it is built (a constructor cannot wait for it); it ends once the
        /// runs are listed, or the failure is shown and the dialog closed. A read the dialog was closed during ends without
        /// either.
        /// </summary>
        public Task Loading { get; }

        private async Task LoadParquetAsync(string filePath, string projectDbPath)
        {
            try
            {
                // An Orion result or a DIA-NN report, as the detector says (each read by its own reader); any other file is
                // refused with what it is.
                var format = await System.Threading.Tasks.Task.Run(() => SearchResultFormat.Detect(filePath));
                if (format.Refusal != null)
                    throw new System.IO.InvalidDataException(format.Refusal);
                if (_closed)
                    return;
                var (data, readAsImport) = await new ParquetDataService(projectDbPath).LoadForReferenceAsync(filePath, format.Engine);
                if (_closed)
                    return;
                LoadedData = data;

                int runs = data.RawFileNames.Count;
                int groups = data.TotalProteinGroups;
                FileInfoText.Text = $"{System.IO.Path.GetFileName(filePath)}  |  " +
                                    $"{runs} {(runs == 1 ? "run" : "runs")}, " +
                                    $"{groups:N0} {(groups == 1 ? "protein group" : "protein groups")}" +
                                    (readAsImport == null ? "" : $", read with the filters of this project's import {readAsImport}");

                AllRuns.Clear();
                foreach (var runName in LoadedData.RawFileNames.OrderBy(x => x))
                {
                    AllRuns.Add(new RunLabelInfo
                    {
                        RunName = runName,
                        ProteinCount = LoadedData.ProteinCountPerFile.ContainsKey(runName)
                            ? LoadedData.ProteinCountPerFile[runName] : 0
                    });
                }

                ApplyFilter();
            }
            catch (Exception ex)
            {
                if (_closed)
                    return;
                MessageBox.Show(
                    $"The search results could not be read:\n\n{ex.Message}",
                    "Load Error",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
                // A window closed before it is shown cannot be shown: a read that fails that early closes it as it opens.
                if (IsLoaded)
                    Close();
                else
                    Loaded += (_, _) => Close();
                throw;
            }
        }

        #region Cell Type Label Management

        private void NewCellType_Click(object sender, RoutedEventArgs e)
        {
            var dialog = new NewConditionDialog(cellType: true) { Owner = this };

            if (dialog.ShowDialog() == true)
            {
                string newLabel = dialog.ConditionName;

                if (CellTypeLabels.Any(c => c.Equals(newLabel, StringComparison.OrdinalIgnoreCase)))
                {
                    MessageBox.Show($"'{newLabel}' already exists.", "Duplicate",
                        MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }

                CellTypeLabels.Add(newLabel);
                CellTypeLabelComboBox.SelectedItem = newLabel;
            }
        }

        private void ApplyBatchAssignment_Click(object sender, RoutedEventArgs e)
        {
            if (CellTypeLabelComboBox.SelectedItem == null)
            {
                MessageBox.Show("Please select a cell type to assign.",
                    "No Cell Type Selected", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            string selectedLabel = CellTypeLabelComboBox.SelectedItem.ToString();
            var targets = FilteredRuns.ToList();

            if (targets.Count == 0)
            {
                MessageBox.Show("No runs match the current filter.",
                    "No Runs", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            // Preview
            var preview = $"Assign '{selectedLabel}' to {CountText.Of(targets.Count, "run")}?";
            if (targets.Count <= 10)
            {
                preview += "\n\n" + string.Join("\n", targets.Select(r => $"• {r.RunName}"));
            }
            else
            {
                preview += "\n\n" + string.Join("\n", targets.Take(10).Select(r => $"• {r.RunName}"));
                preview += $"\n... and {targets.Count - 10} more";
            }

            if (MessageBox.Show(preview, "Confirm Batch Assignment",
                    MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
                return;

            RunListFilter.AssignToShown(targets, r => r.CellTypeLabel = selectedLabel);

            RunsDataGrid.Items.Refresh();
            ValidateBuildButton();

            if (!string.IsNullOrEmpty(_currentFilter))
            {
                if (MessageBox.Show("Clear filter to see all runs?", "Clear Filter",
                        MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes)
                    FilterTextBox.Clear();
            }
        }

        #endregion

        #region Filter

        private void FilterTextBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            _currentFilter = FilterTextBox.Text?.Trim() ?? string.Empty;
            FilterClearButton.Visibility = string.IsNullOrEmpty(_currentFilter)
                ? Visibility.Collapsed : Visibility.Visible;
            ApplyFilter();
        }

        private void FilterClearButton_Click(object sender, RoutedEventArgs e)
        {
            FilterTextBox.Clear();
        }

        private void ApplyFilter()
        {
            if (AllRuns == null)
            {
                FilteredRuns = new ObservableCollection<RunLabelInfo>();
                return;
            }

            var filtered = new RunListFilter(_currentFilter).Apply(AllRuns, r => r.RunName, r => r.CellTypeLabel);

            FilteredRuns = new ObservableCollection<RunLabelInfo>(filtered);
            RunsDataGrid.ItemsSource = FilteredRuns;

            // Update status
            FilterStatusText.Text = RunListFilter.Status(filtered.Count, AllRuns.Count, "runs");
            if (filtered.Count == AllRuns.Count)
            {
                FilterStatusText.Foreground = new System.Windows.Media.SolidColorBrush(
                    System.Windows.Media.Color.FromRgb(100, 116, 139));
                RunsDataGrid.Tag = null;
            }
            else
            {
                FilterStatusText.Foreground = new System.Windows.Media.SolidColorBrush(
                    System.Windows.Media.Color.FromRgb(37, 99, 235));
                RunsDataGrid.Tag = "Filtered";
            }

            bool hasFilter = !string.IsNullOrEmpty(_currentFilter);
            bool noResults = filtered.Count == 0;
            NoResultsBorder.Visibility = hasFilter && noResults ? Visibility.Visible : Visibility.Collapsed;
            RunsDataGrid.Visibility = hasFilter && noResults ? Visibility.Collapsed : Visibility.Visible;
            if (hasFilter && noResults)
                NoResultsHelpText.Text = $"No runs contain '{_currentFilter}'. Try a different search term.";
        }

        #endregion

        #region Validation

        private void RunsDataGrid_CellEditEnding(object sender, DataGridCellEditEndingEventArgs e)
        {
            // The grid writes the box onto the row as this returns, so the box has to say the words without the spaces
            // before that, or "T cell" and "T cell " become two types.
            if (e.EditAction == DataGridEditAction.Commit
                && e.Column.Header.ToString() == "Cell Type"
                && e.EditingElement is TextBox box
                && e.Row.Item is RunLabelInfo edited)
            {
                string words = box.Text?.Trim() ?? "";
                box.Text = words;
                edited.CellTypeLabel = words;
            }

            Dispatcher.BeginInvoke(new Action(() =>
            {
                // If user typed a new cell type label inline, add it to the ComboBox list
                if (e.Column.Header.ToString() == "Cell Type" && e.EditingElement is TextBox tb)
                {
                    string typed = tb.Text?.Trim();
                    if (!string.IsNullOrEmpty(typed) &&
                        !CellTypeLabels.Any(c => c.Equals(typed, StringComparison.OrdinalIgnoreCase)))
                    {
                        CellTypeLabels.Add(typed);
                    }
                }

                ValidateBuildButton();
            }), System.Windows.Threading.DispatcherPriority.Background);
        }

        private void ValidateBuildButton()
        {
            if (AllRuns == null || AllRuns.Count == 0)
            {
                BuildButton.IsEnabled = false;
                return;
            }

            var labeled = AllRuns.Where(r => !string.IsNullOrWhiteSpace(r.CellTypeLabel)).ToList();
            var unlabeled = AllRuns.Count - labeled.Count;

            // Group by cell type
            var groups = labeled
                .GroupBy(r => r.CellTypeLabel, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.Count());

            // Build summary
            if (groups.Count > 0)
            {
                var parts = groups.OrderBy(g => g.Key)
                    .Select(g => $"{g.Key}: {g.Value} runs");
                LabelSummaryText.Text = string.Join("  |  ", parts);
            }
            else
            {
                LabelSummaryText.Text = "";
            }

            // Validate
            var tooFew = groups.Where(g => g.Value < MinRunsPerCellType).ToList();

            if (unlabeled > 0)
            {
                ValidationText.Text = $"{CountText.Of(unlabeled, "run")} still {CountText.Noun(unlabeled, "needs", "need")} a cell type label.";
                BuildButton.IsEnabled = false;
            }
            else if (tooFew.Count > 0)
            {
                var names = string.Join(", ", tooFew.Select(g => $"'{g.Key}' ({g.Value})"));
                ValidationText.Text = $"Minimum {MinRunsPerCellType} runs per cell type. Too few: {names}";
                BuildButton.IsEnabled = false;
            }
            else
            {
                ValidationText.Text = "";
                BuildButton.IsEnabled = true;
            }
        }

        #endregion

        #region Build / Cancel

        private void Build_Click(object sender, RoutedEventArgs e)
        {
            // A label still being edited is taken first, and the labels are checked as they are now: the check after an edit
            // runs a little later, so the button can still be on for a label just cleared.
            RunsDataGrid.CommitEdit(DataGridEditingUnit.Row, exitEditingMode: true);
            ValidateBuildButton();
            if (!BuildButton.IsEnabled)
                return;
            RunCellTypeMap = AllRuns.ToDictionary(r => r.RunName, r => (r.CellTypeLabel ?? "").Trim());
            BuildSuccessful = true;
            DialogResult = true;
        }

        private void Cancel_Click(object sender, RoutedEventArgs e)
        {
            DialogResult = false;
        }

        #endregion

        protected void OnPropertyChanged(string propertyName)
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
        }
    }
}
