using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Microsoft.Win32;
using SCPBrowser.Services;

namespace SCPBrowser
{
    /// <summary>
    /// Cross-validated benchmark of the cell-type classifier against the ground-truth biological conditions.
    ///
    /// Two invariants this dialog must never break:
    ///  - It PERSISTS NOTHING. The normal reference-build path calls WriteTranscriptomicDataAsync(clearExistingData:true),
    ///    which wipes the project's reference, and stored classifications are global (not import-scoped). Every fold
    ///    here builds its reference purely in memory; results leave only through the report and the CSV the user exports.
    ///  - It does not touch the scoring engine, so the number it reports is the method the app actually ships.
    /// </summary>
    public partial class ClassifierEvaluationDialog : Window
    {
        public sealed class ConditionItem : INotifyPropertyChanged
        {
            public string Name { get; set; }
            public int Count { get; set; }
            public string Display => $"{Name}  ({Count} cells)";

            private bool _isIncluded = true;
            public bool IsIncluded
            {
                get => _isIncluded;
                set { _isIncluded = value; PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsIncluded))); }
            }
            public event PropertyChangedEventHandler PropertyChanged;
        }

        private readonly ProteomicsData _data;
        private readonly string _datasetName;
        private readonly ObservableCollection<ConditionItem> _conditions = new();
        private ClassifierEvaluationService.Report _report;
        // Whether _report's run compared the scoring channels; the exported numbers hold what the results box showed.
        private bool _reportHasChannels;
        // The benchmark running now, and whether the window has been closed: closing ends the run.
        private System.Threading.CancellationTokenSource _running;
        private bool _closed;
        private Dictionary<string, string> _runPlates;

        /// <summary>The search engines of the project (Orion or DIA-NN, with versions), for the report's subtitle and the CSV's suggested name.</summary>
        public string ProjectSearchEngines { get; init; }

        public ClassifierEvaluationDialog(ProteomicsData data, string datasetName = null)
        {
            InitializeComponent();
            _data = data ?? throw new ArgumentNullException(nameof(data));
            _datasetName = datasetName;

            var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var kv in _data.BiologicalConditionPerFile)
            {
                if (string.IsNullOrWhiteSpace(kv.Value)) continue;
                counts[kv.Value] = counts.GetValueOrDefault(kv.Value) + 1;
            }
            foreach (var kv in counts.OrderBy(k => k.Key, StringComparer.Ordinal))
                _conditions.Add(new ConditionItem { Name = kv.Key, Count = kv.Value });

            ConditionsList.ItemsSource = _conditions;

            if (_conditions.Count == 0)
                ResultsBox.Text = "No cells have a biological condition, so there is no ground truth to benchmark against.\n\n" +
                                  "Conditions are auto-derived from each run's folder on import.";
        }

        /// <summary>
        /// Leaves these conditions out of the benchmark by default (negative controls: blank runs are not a cell type).
        /// The user can still tick them.
        /// </summary>
        public void UntickConditions(IEnumerable<string> names)
        {
            var set = new HashSet<string>(names ?? Enumerable.Empty<string>(), StringComparer.OrdinalIgnoreCase);
            foreach (var condition in _conditions.Where(c => set.Contains(c.Name)))
                condition.IsIncluded = false;
        }

        /// <summary>
        /// Preselects the scorer the calling project actually classifies with, so the benchmark measures the
        /// method in use rather than whichever one the checkbox defaults to.
        /// </summary>
        public void PreselectScorer(string classificationMethod)
        {
            // Profile and Standard by name; any other method (QScore, or one this dialog cannot benchmark) as QScore.
            string method = string.Equals(classificationMethod, ClassifierMethods.Profile, StringComparison.OrdinalIgnoreCase)
                            || string.Equals(classificationMethod, ClassifierMethods.Standard, StringComparison.OrdinalIgnoreCase)
                ? classificationMethod : ClassifierMethods.QScore;
            ScorerBox.SelectedItem = ScorerBox.Items.OfType<ComboBoxItem>()
                .First(i => string.Equals((string)i.Tag, method, StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>The classifier chosen: "Profile", "Quantitative" (QScore) or "Standard".</summary>
        public string SelectedScorer => (ScorerBox.SelectedItem as ComboBoxItem)?.Tag as string ?? ClassifierMethods.QScore;

        /// <summary>
        /// The plate of each run, so the benchmark can also leave each plate out of the reference in turn. A plate without
        /// a name is called "Plate" and its number. Null or empty maps leave the benchmark as it was.
        /// </summary>
        public void SetRunPlates(IReadOnlyDictionary<string, int> runToPlateId, IReadOnlyDictionary<int, string> plateNames)
        {
            _runPlates = runToPlateId == null || runToPlateId.Count == 0
                ? null
                : runToPlateId.ToDictionary(kv => kv.Key,
                    kv => plateNames != null && plateNames.TryGetValue(kv.Value, out var name) && !string.IsNullOrWhiteSpace(name)
                        ? name : $"Plate {kv.Value}");
        }

        private async void Run_Click(object sender, RoutedEventArgs e)
        {
            var chosen = _conditions.Where(c => c.IsIncluded).Select(c => c.Name).ToList();
            if (chosen.Count < 2)
            {
                MessageBox.Show("Select at least two conditions to compare.",
                    "Evaluate Classifier", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            if (!ReadFoldsAndRepeats(out int folds, out _, out string problem))
            {
                MessageBox.Show(problem, "Evaluate Classifier", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            int smallest = _conditions.Where(c => c.IsIncluded).Min(c => c.Count);
            if (smallest < folds)
            {
                var proceed = MessageBox.Show(
                    $"The smallest selected condition has only {smallest} cell{(smallest == 1 ? "" : "s")} but {folds} folds were requested, " +
                    "so some folds will contain no cell of that class." +
                    (smallest == 1 ? " A condition of one cell cannot be judged: the report names it and leaves it out of the accuracies." : "") +
                    "\n\nContinue anyway?",
                    "Evaluate Classifier", MessageBoxButton.YesNo, MessageBoxImage.Warning);
                if (proceed != MessageBoxResult.Yes) return;
            }

            await RunBenchmarkAsync();
        }

        /// <summary>
        /// The folds and repeats typed. False, with what is wrong in <paramref name="problem"/>, when one is not a whole
        /// number in its range: the benchmark then does not run, rather than with numbers the boxes do not show.
        /// </summary>
        private bool ReadFoldsAndRepeats(out int folds, out int repeats, out string problem)
        {
            static bool Read(string text, int least, out int value) =>
                int.TryParse(text, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out value) && value >= least;
            bool foldsRead = Read(FoldsBox.Text, 2, out folds), repeatsRead = Read(RepeatsBox.Text, 1, out repeats);
            problem = !foldsRead ? $"Folds must be a whole number of at least 2, not '{FoldsBox.Text}'."
                : !repeatsRead ? $"Repeats must be a whole number of at least 1, not '{RepeatsBox.Text}'."
                : null;
            return problem == null;
        }

        /// <summary>
        /// Runs the benchmark on the ticked conditions with the dialog's settings and shows the result, as the Run button
        /// does once its checks have passed. It shows no dialog: a problem ends up in the results box.
        /// </summary>
        public async System.Threading.Tasks.Task RunBenchmarkAsync()
        {
            var chosen = _conditions.Where(c => c.IsIncluded).Select(c => c.Name).ToList();
            if (!ReadFoldsAndRepeats(out int folds, out int repeats, out string problem))
            {
                ResultsBox.Text = problem;
                return;
            }
            int smallest = chosen.Count == 0 ? 0 : _conditions.Where(c => c.IsIncluded).Min(c => c.Count);

            var options = new ClassifierEvaluationService.Options
            {
                IncludeConditions = new HashSet<string>(chosen, StringComparer.OrdinalIgnoreCase),
                Folds = folds,
                Repeats = repeats,
                RunLoocv = LoocvCheck.IsChecked == true,
                RunSubsetStability = StabilityCheck.IsChecked == true,
                UseQuantitativeScorer = SelectedScorer == ClassifierMethods.QScore,
                UseProfileMethod = SelectedScorer == ClassifierMethods.Profile,
                AlsoWithLearnedWeights = SelectedScorer == ClassifierMethods.QScore,
                RunPlates = _runPlates,
                // Learning-curve sizes must stay below the smallest class or it has no test cells left.
                LearningCurveSizes = new List<int> { 2, 3, 5, 10 }.Where(k => k < smallest).ToList()
            };

            using var running = new System.Threading.CancellationTokenSource();
            _running = running;
            RunButton.IsEnabled = false;
            SaveCsvButton.IsEnabled = false;
            SaveReportButton.IsEnabled = false;
            Mouse.OverrideCursor = Cursors.Wait;
            ResultsBox.Text = "Running...";

            // Reuse SCPBrowser's shared wait screen (with rotating tips) over the dialog while the benchmark runs.
            Overlay.SetMessage("Evaluating classifier…");
            Overlay.SetProgress("Preparing cross-validation…");
            Overlay.Show();

            var progress = new Progress<string>(msg => { if (!_closed) { StatusText.Text = msg; Overlay.SetProgress(msg); } });
            try
            {
                // The Profile method has one channel: there is no contribution to compare.
                bool wantChannels = ChannelCheck.IsChecked == true && SelectedScorer != ClassifierMethods.Profile;
                var (report, text) = await System.Threading.Tasks.Task.Run(() =>
                {
                    var rep = ClassifierEvaluationService.Run(_data, options, progress, running.Token);
                    var sb = new StringBuilder();
                    sb.Append(ClassifierEvaluationService.FormatSummary(rep));
                    if (wantChannels)
                    {
                        sb.AppendLine();
                        sb.AppendLine("──────── PER-CHANNEL CONTRIBUTION ────────");
                        sb.AppendLine("How much does each scoring metric actually contribute?");
                        sb.AppendLine();
                        sb.Append(ClassifierEvaluationService.AnalyzeChannels(rep));
                        sb.AppendLine();
                        sb.Append(ClassifierEvaluationService.AnalyzeChannelCombinations(rep));
                    }
                    return (rep, sb.ToString());
                });
                if (_closed)
                    return;

                _report = report;
                _reportHasChannels = wantChannels;
                ResultsBox.Text = text;
                SaveCsvButton.IsEnabled = _report?.PerCell?.Count > 0;
                SaveReportButton.IsEnabled = _report?.PerCell?.Count > 0;
                StatusText.Text = "Done.";
            }
            catch (OperationCanceledException) when (_closed)
            {
                // Ended by the window's close: there is nobody to tell.
            }
            catch (Exception ex)
            {
                ResultsBox.Text = "Evaluation failed:\n\n" + ex;
                StatusText.Text = "Failed.";
            }
            finally
            {
                _running = null;
                if (!_closed)   // the close has already done this, and the wait cursor may be another window's by now
                {
                    Overlay.Hide();
                    RunButton.IsEnabled = true;
                    Mouse.OverrideCursor = null;
                }
            }
        }

        /// <summary>Closing ends a running benchmark, and takes down its wait screen and the program's wait cursor at once.</summary>
        protected override void OnClosed(EventArgs e)
        {
            _closed = true;
            if (_running != null)
            {
                _running.Cancel();
                Overlay.Hide();
                Mouse.OverrideCursor = null;
            }
            base.OnClosed(e);
        }

        /// <summary>Writes a self-contained HTML report (inline SVG figures) and opens it in the default browser.</summary>
        private void SaveReport_Click(object sender, RoutedEventArgs e)
        {
            if (_report == null) return;
            var dlg = new SaveFileDialog
            {
                Filter = "HTML report (*.html)|*.html",
                FileName = "classifier_evaluation_report.html",
                Title = "Export evaluation report"
            };
            if (!FilePicker.Show(dlg)) return;
            string txtPath = System.IO.Path.ChangeExtension(dlg.FileName, ".txt");
            if (!SecondFile.MayWrite(txtPath)) return;

            try
            {
                string html = EvaluationReportBuilder.Build(_report, _datasetName, ProjectSearchEngines);
                System.IO.File.WriteAllText(dlg.FileName, html, System.Text.Encoding.UTF8);

                // Sibling plain-text numbers report: what the results box showed (the channels only when they were compared).
                var numbers = new StringBuilder();
                numbers.AppendLine(ClassifierEvaluationService.FormatSummary(_report));
                if (_reportHasChannels)
                {
                    numbers.AppendLine();
                    numbers.AppendLine(ClassifierEvaluationService.AnalyzeChannels(_report));
                    numbers.AppendLine();
                    numbers.AppendLine(ClassifierEvaluationService.AnalyzeChannelCombinations(_report));
                }
                System.IO.File.WriteAllText(txtPath, numbers.ToString(), System.Text.Encoding.UTF8);

                StatusText.Text = "Report exported (HTML + numbers .txt).";
                AppShell.Open(dlg.FileName);
            }
            catch (Exception ex)
            {
                MessageBox.Show("Could not write the report:" + Environment.NewLine + Environment.NewLine + ex.Message,
                    "Export", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private void SaveCsv_Click(object sender, RoutedEventArgs e)
        {
            if (_report == null) return;
            var dlg = new SaveFileDialog
            {
                Filter = "CSV (*.csv)|*.csv",
                FileName = SearchEngines.SuggestedFileName("classifier_evaluation_per_cell.csv", ProjectSearchEngines),
                Title = "Export per-cell evaluation"
            };
            if (!FilePicker.Show(dlg)) return;

            try
            {
                ClassifierEvaluationService.WritePerCellCsv(_report, dlg.FileName);
                StatusText.Text = "Exported.";
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Could not write the CSV:\n\n{ex.Message}", "Export",
                    MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private void Close_Click(object sender, RoutedEventArgs e) => Close();
    }
}
