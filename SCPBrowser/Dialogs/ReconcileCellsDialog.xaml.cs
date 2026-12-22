using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using SCPBrowser.Models;
using SCPBrowser.Services;

namespace SCPBrowser
{
    /// <summary>
    /// Phase 4: matches isolated cells to DIA-NN raw files. Offers auto-suggestion (by name or by order), lets the
    /// user override any row manually, and persists the chosen links (raw_file_id + method + confidence). Applying
    /// clears the run's existing links in the same transaction, so rows set back to "(none)" become unlinked
    /// without ever leaving the run unlinked if the write fails half-way.
    /// </summary>
    public partial class ReconcileCellsDialog : Window
    {
        private const string None = "(none)";

        private string? _dbPath;
        private CellenOneQueryService? _query;
        private CellRunReconciliationService? _recon;

        /// <summary>A run as read from the project: its cells, the MS runs of its plate and their ids by name.</summary>
        private sealed record LoadedRun(CellRunSummary Run, List<IsolatedCell> Cells, List<RawFileRef> Raws, Dictionary<string, int> IdByName);

        // The run whose cells the rows show, null while a run is being read. Suggest, Apply and Clear work on this one and
        // never on what the run list says, so rows, names and the run written to always belong together.
        private LoadedRun? _shown;

        // Counts the loads: a load that ends after another began shows nothing.
        private int _loadGeneration;

        // True while links are written and read back; the run list, the rows and the buttons wait.
        private bool _saving;

        public ObservableCollection<ReconRow> Rows { get; } = new();
        public ObservableCollection<string> RawFileNames { get; } = new();

        public ReconcileCellsDialog()
        {
            InitializeComponent();
            DataContext = this;
            MatchGrid.ItemsSource = Rows;
        }

        // The load of the run last selected, so Initialize can end when the first run is shown.
        private Task _runLoad = Task.CompletedTask;

        // Tests only: awaited before a run is read, as a read from a slow disk would wait.
        private Func<Task>? _beforeRunReadForTest;

        /// <summary>
        /// Loads runs and (optionally) preselects one; the task ends once that run's cells are shown. A failure (a locked
        /// project.db, missing tables) is reported in the dialog, never thrown.
        /// </summary>
        public async Task Initialize(string dbPath, int? preselectRunId = null)
        {
            try
            {
                _dbPath = dbPath;
                _query = new CellenOneQueryService(dbPath);
                _recon = new CellRunReconciliationService(dbPath);
                StrategyCombo.SelectedIndex = 0;

                var runs = await _query.GetRunsWithCellsAsync();
                RunCombo.ItemsSource = runs;
                if (runs.Count == 0)
                {
                    // An empty grid with no message reads as a broken dialog; say what is missing and how to get it.
                    InfoText.Text = "No cellenONE runs in this project - use Import -> Import Plate Metadata... first.";
                    UpdateActions();
                    return;
                }

                int idx = preselectRunId.HasValue ? runs.FindIndex(r => r.CellenOneRunId == preselectRunId.Value) : 0;
                RunCombo.SelectedIndex = idx < 0 ? 0 : idx;
                await _runLoad;
            }
            catch (Exception ex)
            {
                ReportError("Could not load the cellenONE runs in this project", ex);
                UpdateActions();
            }
        }

        private async void RunCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            // Another run would drop the choices not applied: asked first, and a No goes back to the run shown.
            if (_shown is { } shown)
            {
                if (ReferenceEquals(RunCombo.SelectedItem, shown.Run))
                    return;
                if (!MayDropChoices("Show the other run"))
                {
                    RunCombo.SelectedItem = shown.Run;
                    return;
                }
            }
            _runLoad = LoadSelectedRunAsync();
            await _runLoad;
        }

        /// <summary>Loads the selected run, reporting a failure in the dialog unless another run was chosen meanwhile.</summary>
        private async Task LoadSelectedRunAsync()
        {
            var load = LoadRunAsync();
            int generation = _loadGeneration;   // the number that load took
            try
            {
                await load;
            }
            catch (Exception ex)
            {
                if (generation == _loadGeneration)
                    ReportError("Could not load the selected run", ex);
            }
        }

        /// <summary>
        /// Reads the selected run and shows it. The rows of the run shown before go at once, so nothing on screen belongs to
        /// another run than the one selected; a read that ends after another run was chosen is dropped.
        /// </summary>
        private async Task LoadRunAsync()
        {
            int generation = ++_loadGeneration;
            _shown = null;
            Rows.Clear();
            UpdateActions();
            if (RunCombo.SelectedItem is not CellRunSummary run || _query == null) return;
            InfoText.Text = $"Loading the cells of plate \"{run.PlateName}\"...";
            if (_beforeRunReadForTest != null)
                await _beforeRunReadForTest();

            var cells = await _query.GetCellsAsync(run.CellenOneRunId);
            var raws = await _query.GetRawFilesForPlateAsync(run.PlateId);
            if (generation != _loadGeneration)
                return;
            var idByName = raws.Where(r => r.RawFileName != null)
                               .GroupBy(r => r.RawFileName!)
                               .ToDictionary(g => g.Key, g => g.First().RawFileId);
            var nameById = raws.ToDictionary(r => r.RawFileId, r => r.RawFileName ?? "");

            RawFileNames.Clear();
            RawFileNames.Add(None);
            foreach (var r in raws.Where(r => r.RawFileName != null)) RawFileNames.Add(r.RawFileName!);

            foreach (var c in cells)
            {
                var row = new ReconRow
                {
                    CellId = c.CellId,
                    DropNo = c.DropNo,
                    Well = c.TargetWell ?? "",
                    DiameterText = c.Diameter?.ToString("F1", CultureInfo.InvariantCulture) ?? "",
                };
                // The stored link as it was made; only a raw file the user then picks makes the row manual.
                row.SetMatch(c.RawFileId != null && nameById.TryGetValue(c.RawFileId.Value, out var n) ? n : None,
                    c.LinkMethod ?? "", c.LinkConfidence?.ToString("F2", CultureInfo.InvariantCulture) ?? "");
                row.StoredRawFileName = row.RawFileName;
                row.PropertyChanged += (_, change) =>
                {
                    if (change.PropertyName == nameof(ReconRow.RawFileName) && !_filling)
                        MarkRepeatedRuns();
                };
                Rows.Add(row);
            }
            _shown = new LoadedRun(run, cells, raws, idByName);
            MarkRepeatedRuns();
            UpdateActions();

            InfoText.Text = raws.Count == 0
                // Nothing to link to: the plate exists but its search results have not been imported yet.
                ? $"Plate \"{run.PlateName}\" has no MS runs yet: import its search results before reconciling ({cells.Count} cells waiting)."
                : $"{cells.Count} cells · {raws.Count} MS runs on plate \"{run.PlateName}\"";
        }

        // True while the matcher fills the rows, which are then looked at once, at the end.
        private bool _filling;

        /// <summary>True when a row shows another MS run than the project stores: a choice, or a suggestion, not applied yet.</summary>
        public bool HasUnsavedChoices => _shown != null && Rows.Any(row => row.RawFileName != row.StoredRawFileName);

        /// <summary>Asks before choices not applied are dropped; true when there are none, or the user lets them go.</summary>
        private bool MayDropChoices(string what)
        {
            int unsaved = _shown == null ? 0 : Rows.Count(row => row.RawFileName != row.StoredRawFileName);
            return unsaved == 0 || MessageBox.Show(
                $"{unsaved} {(unsaved == 1 ? "link was" : "links were")} changed and not applied.\n\n{what} and drop {(unsaved == 1 ? "it" : "them")}?",
                "Links Not Applied", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes;
        }

        /// <summary>
        /// Marks the rows whose MS run is chosen for a cell of another well too, and returns those runs. One MS run is one
        /// injection, of one well: linked to two cells it would give both the same proteome, and discarding either would
        /// exclude it. Cells dispensed into the same well were injected together, so they may share its run.
        /// </summary>
        private List<string> MarkRepeatedRuns()
        {
            var repeated = Rows.Where(row => row.RawFileName != None)
                .GroupBy(row => row.RawFileName, StringComparer.Ordinal)
                .Where(g => g.Count() > 1 && !(g.First().Well.Length > 0 && g.All(row =>
                    string.Equals(row.Well.Trim(), g.First().Well.Trim(), StringComparison.OrdinalIgnoreCase))))
                .Select(g => g.Key).ToHashSet(StringComparer.Ordinal);
            foreach (var row in Rows)
                row.IsRepeated = repeated.Contains(row.RawFileName);
            return repeated.Order(StringComparer.Ordinal).ToList();
        }

        /// <summary>Closing, by whichever way, asks before it drops choices that were not applied.</summary>
        protected override void OnClosing(CancelEventArgs e)
        {
            if (!_saving && !MayDropChoices("Close"))
                e.Cancel = true;
            base.OnClosing(e);
        }

        /// <summary>
        /// What can be used now: with a run shown, Suggest and Apply when its plate has MS runs, and Clear whenever it has
        /// cells (it is the only way to undo links left behind by an earlier reconcile, which is exactly the case when the
        /// plate's MS runs are gone); nothing while a run is read or links are saved. Close always works.
        /// </summary>
        private void UpdateActions()
        {
            bool ready = _shown != null && !_saving;
            SuggestButton.IsEnabled = ready && _shown!.Raws.Count > 0;
            ApplyButton.IsEnabled = ready && _shown!.Raws.Count > 0;
            ClearAllButton.IsEnabled = ready && _shown!.Cells.Count > 0;
            RunCombo.IsEnabled = !_saving;
            MatchGrid.IsEnabled = !_saving;
        }

        /// <summary>Runs <paramref name="work"/>, which writes links of the run shown, with the dialog's controls off until it ends.</summary>
        private async Task WhileSavingAsync(Func<Task> work)
        {
            _saving = true;
            UpdateActions();
            try
            {
                await work();
            }
            finally
            {
                _saving = false;
                UpdateActions();
            }
        }

        /// <summary>Reports a failure in the dialog itself rather than letting it escape an async void handler.</summary>
        private void ReportError(string what, Exception ex)
        {
            InfoText.Text = $"{what}: {ex.Message}";
            MessageBox.Show(
                $"{what}.\n\n{ex.GetType().Name}: {ex.Message}",
                "Reconcile Cells",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }

        private void Suggest_Click(object sender, RoutedEventArgs e) => SuggestMatches();

        /// <summary>Fills every row with the chosen matcher's suggestion, its method and its confidence.</summary>
        public void SuggestMatches()
        {
            if (_shown is not { Cells.Count: > 0 } shown || _saving) return;
            int byHand = Rows.Count(row => row.RawFileName != row.StoredRawFileName && row.Method == CellRunReconciliationService.ManualMethod);
            if (byHand > 0 && MessageBox.Show(
                    $"{byHand} {(byHand == 1 ? "link" : "links")} chosen by hand {(byHand == 1 ? "is" : "are")} not applied yet.\n\nReplace {(byHand == 1 ? "it" : "them")} with the suggestions?",
                    "Links Not Applied", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
                return;
            bool byName = StrategyCombo.SelectedIndex == 0;
            var suggestions = byName
                ? CellRunReconciliationService.SuggestByName(shown.Cells, shown.Raws, null)
                : CellRunReconciliationService.SuggestByOrdinal(shown.Cells, shown.Raws);

            var byCell = suggestions.ToDictionary(s => s.CellId);
            _filling = true;
            try
            {
                foreach (var row in Rows)
                {
                    if (!byCell.TryGetValue(row.CellId, out var s)) continue;
                    row.SetMatch(s.RawFileName ?? None, s.Method,
                        s.Confidence is > 0 ? s.Confidence.Value.ToString("F2", CultureInfo.InvariantCulture) : "");
                }
            }
            finally
            {
                _filling = false;
            }
            MarkRepeatedRuns();

            int matched = suggestions.Count(s => s.RawFileId != null);
            InfoText.Text = $"Suggested {matched} matches ({(byName ? "name" : "order")}). Review/edit any row, then Apply.";
        }

        private async void Apply_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                await ApplyAsync();
            }
            catch (Exception ex)
            {
                ReportError("Could not apply the links", ex);
            }
        }

        /// <summary>
        /// Stores the rows' links for the run they show and reads them back. Does nothing while a run is being read. A row
        /// with no method is a manual link and is stored with no confidence. Refused, with the runs named, while a run is
        /// chosen for cells of two wells (<see cref="MarkRepeatedRuns"/>).
        /// </summary>
        public async Task ApplyAsync()
        {
            if (_recon == null || _shown is not { } shown || _saving) return;
            if (MarkRepeatedRuns() is { Count: > 0 } repeated)
            {
                InfoText.Text = "Nothing was applied: an MS run is chosen for more than one cell (the rows in red).";
                MessageBox.Show(
                    "Each MS run can be linked to the cell or cells of one well. Chosen for more than one:\n\n" +
                    string.Join("\n", repeated.Take(10)) + (repeated.Count > 10 ? $"\n... and {repeated.Count - 10} more" : "") +
                    "\n\nCorrect the rows in red, then apply again.",
                    "MS Run Chosen Twice", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            var links = Rows.Select(row => new CellLinkSuggestion
            {
                CellId = row.CellId,
                RawFileId = row.RawFileName != None && shown.IdByName.TryGetValue(row.RawFileName, out var id) ? id : (int?)null,
                Confidence = double.TryParse(row.ConfidenceText, NumberStyles.Float, CultureInfo.InvariantCulture, out var cf) ? cf : null,
                Method = string.IsNullOrEmpty(row.Method) ? CellRunReconciliationService.ManualMethod : row.Method
            }).Where(l => l.RawFileId != null).ToList();

            await WhileSavingAsync(async () =>
            {
                // Clear and re-link in ONE transaction: rows set back to "(none)" must end up unlinked, but a
                // failure between the two must never leave the run with no links at all.
                int n = await _recon.ApplyLinksAsync(links, shown.Run.CellenOneRunId);
                await LoadRunAsync();
                InfoText.Text = $"Applied {n} links.";
            });
        }

        private async void ClearAll_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                await ClearAllAsync();
            }
            catch (Exception ex)
            {
                ReportError("Could not clear the links for this run", ex);
            }
        }

        /// <summary>Removes every link of the run shown, after asking; the rows are read back.</summary>
        private async Task ClearAllAsync()
        {
            if (_recon == null || _shown is not { } shown || _saving) return;
            var run = shown.Run;
            await WhileSavingAsync(async () =>
            {
                int linked = await _recon.CountLinkedCellsAsync(run.CellenOneRunId);
                if (linked == 0)
                {
                    InfoText.Text = "This run has no links to clear.";
                    return;
                }

                // Clearing is immediate and unrecoverable - name the run and the count before doing it.
                var answer = MessageBox.Show(
                    $"Remove all {linked} cell to raw-file links from run \"{run.RunUid ?? run.CellenOneRunId.ToString(CultureInfo.InvariantCulture)}\" on plate \"{run.PlateName}\"?\n\n" +
                    "This cannot be undone; the run would have to be reconciled again from scratch.",
                    "Clear All Links",
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Warning,
                    MessageBoxResult.No);

                if (answer != MessageBoxResult.Yes) return;

                await _recon.ClearLinksAsync(run.CellenOneRunId);
                await LoadRunAsync();
                InfoText.Text = $"Cleared {linked} links for this run.";
            });
        }

        private void Close_Click(object sender, RoutedEventArgs e) => DialogResult = true;
    }

    /// <summary>Editable grid row for the reconcile dialog.</summary>
    public class ReconRow : INotifyPropertyChanged
    {
        public int CellId { get; set; }
        public int DropNo { get; set; }
        public string Well { get; set; } = "";
        public string DiameterText { get; set; } = "";

        /// <summary>The raw file the project stores for the cell, as last read; "(none)" when it has no link.</summary>
        public string StoredRawFileName { get; set; } = "(none)";

        private bool _isRepeated;

        /// <summary>True when the raw file is also chosen for a cell of another well.</summary>
        public bool IsRepeated { get => _isRepeated; set { if (_isRepeated == value) return; _isRepeated = value; On(nameof(IsRepeated)); } }

        private string _rawFileName = "(none)";

        /// <summary>
        /// The raw file the cell is linked to. Set here (by the grid, when the user picks one) it is a match made by hand:
        /// the method becomes manual and the matcher's confidence goes, since neither describes the user's choice. A row
        /// set back to "(none)" has no link, so no method and no confidence. A null, which the grid's list gives while it
        /// is refilled, is not a choice and changes nothing.
        /// </summary>
        public string RawFileName
        {
            get => _rawFileName;
            set
            {
                if (value == null || value == _rawFileName) return;
                SetMatch(value, value == "(none)" ? "" : CellRunReconciliationService.ManualMethod, "");
            }
        }

        private string _method = "";
        public string Method { get => _method; set { _method = value; On(nameof(Method)); } }

        private string _confidenceText = "";
        public string ConfidenceText { get => _confidenceText; set { _confidenceText = value; On(nameof(ConfidenceText)); } }

        /// <summary>Sets a link as a matcher or the project made it, with its own method and confidence.</summary>
        public void SetMatch(string rawFileName, string method, string confidenceText)
        {
            _rawFileName = rawFileName;
            On(nameof(RawFileName));
            Method = method;
            ConfidenceText = confidenceText;
        }

        public event PropertyChangedEventHandler? PropertyChanged;
        private void On(string n) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(n));
    }
}
