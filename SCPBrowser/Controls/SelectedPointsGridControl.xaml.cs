using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Text;
using System.Windows;
using System.Windows.Controls;

namespace SCPBrowser
{
    public partial class SelectedPointsGridControl : UserControl
    {
        private List<SelectedPointData> _currentGridData;
        private bool _isGeneMatrix;

        public event EventHandler<SelectedPointData> GridSelectionChanged;
        public event EventHandler<RunInclusionChangedEventArgs> RunInclusionChanged;
        public event EventHandler ClearAllExclusionsRequested;

        public SelectedPointsGridControl()
        {
            InitializeComponent();
        }

        /// <summary>
        /// A gene matrix has no peptide dimension: the "Peptides" column would just duplicate the detected-gene
        /// count already shown under "Proteins", so it is hidden (and omitted from the clipboard export) in that mode.
        /// </summary>
        public void SetGeneMatrixMode(bool isGeneMatrix)
        {
            _isGeneMatrix = isGeneMatrix;
            PeptidesColumn.Visibility = isGeneMatrix ? Visibility.Collapsed : Visibility.Visible;
            SignalColumn.Header = Services.SummedSignal.Name(isGeneMatrix);
        }

        public void UpdateGrid(List<SelectedPointData> gridData)
        {
            // Preserve the user's active column sort across selection refreshes — reassigning ItemsSource otherwise
            // clears the sort (and the header arrow) every time the scatter selection changes.
            var priorSorts = SelectedPointsGrid.Items.SortDescriptions.ToList();
            var priorDirs = SelectedPointsGrid.Columns.Select(c => c.SortDirection).ToList();

            _currentGridData = gridData;
            SelectedPointsGrid.ItemsSource = gridData;

            if (priorSorts.Count > 0)
            {
                foreach (var sd in priorSorts)
                    SelectedPointsGrid.Items.SortDescriptions.Add(sd);
                for (int i = 0; i < priorDirs.Count && i < SelectedPointsGrid.Columns.Count; i++)
                    SelectedPointsGrid.Columns[i].SortDirection = priorDirs[i];
                SelectedPointsGrid.Items.Refresh();
            }

            UpdateStatusText();
            UpdateClearExclusionsVisibility();
        }

        /// <summary>
        /// The number of selected runs as the plot's header, the pie and the line above the grid give it, those the
        /// analyses take, and how many of the rows listed are not among them: an unticked run stays listed so that it can
        /// be ticked again.
        /// </summary>
        private void UpdateStatusText()
        {
            int listed = _currentGridData?.Count ?? 0;
            int leftOut = _currentGridData?.Count(d => !d.IsIncluded) ?? 0;
            SelectionStatusText.Text = listed == 0
                ? "Draw a lasso to select cells. Hover over a point for its details; click it to open its map."
                : (leftOut == 0 ? $"{listed} selected {(listed == 1 ? "run" : "runs")}" : $"{listed - leftOut} of {listed} selected {(listed == 1 ? "run" : "runs")}, {leftOut} left out")
                  + ". Click a row to find its point in the plot. Uncheck to leave the run out of the analyses.";
        }

        public void UpdateSelectionRuleText(string ruleText)
        {
            SelectionRuleText.Text = ruleText;
        }

        public void ClearGrid()
        {

            _currentGridData = null;
            SelectedPointsGrid.ItemsSource = null;
            UpdateStatusText();
        }

        private void UpdateClearExclusionsVisibility()
        {
            if (_currentGridData == null || _currentGridData.Count == 0)
            {
                ClearExclusionsButton.Visibility = Visibility.Collapsed;
                return;
            }

            bool hasExclusions = _currentGridData.Any(d => !d.IsIncluded);
            ClearExclusionsButton.Visibility = hasExclusions ? Visibility.Visible : Visibility.Collapsed;
        }

        private void SelectedPointsGrid_LoadingRow(object sender, DataGridRowEventArgs e)
        {
            e.Row.Header = (e.Row.GetIndex() + 1).ToString();
        }

        private void SelectedPointsGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (SelectedPointsGrid.SelectedItem is SelectedPointData selectedData)
            {
                GridSelectionChanged?.Invoke(this, selectedData);
            }
        }

        protected override void OnInitialized(EventArgs e)
        {
            base.OnInitialized(e);
            SelectedPointsGrid.CellEditEnding += SelectedPointsGrid_CellEditEnding;
        }

        private void SelectedPointsGrid_CellEditEnding(object? sender, DataGridCellEditEndingEventArgs e)
        {
            if (e.Column.Header?.ToString() == "✓" && e.Row.Item is SelectedPointData data)
            {
                if (e.EditingElement is CheckBox checkBox)
                {
                    bool isIncluded = checkBox.IsChecked ?? true;

                    RunInclusionChanged?.Invoke(this, new RunInclusionChangedEventArgs
                    {
                        RawFileId = data.RawFileId,
                        RunName = data.RunName,
                        IsIncluded = isIncluded
                    });

                    Dispatcher.BeginInvoke(new Action(() =>
                    {
                        UpdateClearExclusionsVisibility();
                    }), System.Windows.Threading.DispatcherPriority.Background);
                }
            }
        }

        /// <summary>
        /// Ticks or unticks a run's include box as a click on it does: the row changes and RunInclusionChanged is raised.
        /// False when the run is not in the grid (only selected points are listed).
        /// </summary>
        internal bool SetRunIncluded(string runName, bool included)
        {
            var data = _currentGridData?.FirstOrDefault(d => d.RunName == runName);
            if (data == null)
                return false;
            data.IsIncluded = included;
            SelectedPointsGrid.Items.Refresh();
            RunInclusionChanged?.Invoke(this, new RunInclusionChangedEventArgs { RawFileId = data.RawFileId, RunName = data.RunName, IsIncluded = included });
            UpdateClearExclusionsVisibility();
            return true;
        }

        private void ClearExclusionsButton_Click(object sender, RoutedEventArgs e)
        {
            // The handler behind this button clears the exclusions of the whole project, not just of the runs in the
            // current selection, so the question says so: excluding cells is the QC step and can take an hour to redo.
            int excludedHere = _currentGridData?.Count(d => !d.IsIncluded) ?? 0;
            if (Services.ClearExclusionsEventArgs.Ask(ExclusionReasons?.Invoke(), excludedHere, listed: excludedHere) is not { } answer)
                return;

            // Ask the host to perform the delete. The grid is NOT updated here: the handler is async, so ordering
            // the raise first only means the delete was STARTED, not that it succeeded. If it failed, flipping the
            // rows to "included" would show a state the database does not have. The host calls
            // ConfirmExclusionsCleared() once the delete has actually completed.
            ClearAllExclusionsRequested?.Invoke(this, answer);
        }

        /// <summary>The project's excluded runs with the reason recorded for each. Set by the host.</summary>
        public Func<IReadOnlyDictionary<string, string>?>? ExclusionReasons { get; set; }

        /// <summary>
        /// Marks every row included and hides the clear button. Called by the host AFTER the exclusions have really
        /// been deleted, so the grid can never claim a state the database does not have.
        /// </summary>
        public void ConfirmExclusionsCleared()
        {
            if (_currentGridData != null)
            {
                foreach (var item in _currentGridData)
                {
                    item.IsIncluded = true;
                }
                SelectedPointsGrid.Items.Refresh();
                UpdateStatusText();
            }

            ClearExclusionsButton.Visibility = Visibility.Collapsed;
        }

        private void CopyToClipboard_Click(object sender, RoutedEventArgs e)
        {
            if (_currentGridData == null || _currentGridData.Count == 0)
                return;

            Services.AppClipboard.TrySetText(BuildClipboardText(RowsToCopy(), _isGeneMatrix), "Copy Selected Points");
        }

        /// <summary>The rows in the order the grid shows them, sorted as the user sorted it.</summary>
        private IEnumerable<SelectedPointData> RowsToCopy() => SelectedPointsGrid.Items.OfType<SelectedPointData>();

        /// <summary>
        /// The rows as tab-separated text with a header, as Copy puts them on the clipboard: the visible columns plus
        /// whether each run is included, with numbers written the same way in every culture (a point for decimals, no
        /// grouping, no percent sign), so a spreadsheet or pandas reads them as numbers wherever it runs. A gene matrix
        /// has no peptide column.
        /// </summary>
        public static string BuildClipboardText(IEnumerable<SelectedPointData> rows, bool isGeneMatrix)
        {
            var inv = System.Globalization.CultureInfo.InvariantCulture;
            static string Cell(string text) => (text ?? "").Replace('\t', ' ').Replace('\r', ' ').Replace('\n', ' ');

            var columns = new List<string> { "Run Name", "Included", "Condition" };
            if (!isGeneMatrix) columns.Add("Peptides");
            columns.Add(Services.SummedSignal.Name(isGeneMatrix));
            columns.AddRange(new[] { "Proteins", "Contaminant Ratio (%)", "Cell Type", "Cluster", "Classification Score" });

            var sb = new StringBuilder();
            sb.Append(string.Join("\t", columns)).Append("\r\n");
            foreach (var row in rows)
            {
                var cells = new List<string> { Cell(row.RunName), row.IsIncluded ? "True" : "False", Cell(row.BiologicalCondition) };
                if (!isGeneMatrix) cells.Add(row.PeptideCount.ToString(inv));
                cells.Add(row.TicValue.ToString("E2", inv));
                cells.Add(row.ProteinCount.ToString(inv));
                cells.Add((row.ContaminantRatio * 100).ToString("F2", inv));
                cells.Add(Cell(row.CellType));
                cells.Add(Cell(row.ClusterLabel));
                cells.Add(row.Score.HasValue ? row.Score.Value.ToString("F3", inv) : "");
                sb.Append(string.Join("\t", cells)).Append("\r\n");
            }
            return sb.ToString();
        }
    }

    public class RunInclusionChangedEventArgs : EventArgs
    {
        public int RawFileId { get; set; }
        public string RunName { get; set; }
        public bool IsIncluded { get; set; }
    }
}