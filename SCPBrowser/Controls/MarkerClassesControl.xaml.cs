using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using SCPBrowser.Models;
using SCPBrowser.Services;

namespace SCPBrowser.Controls
{
    /// <summary>
    /// Project Browser tab for defining marker-only cell classes (name + marker genes) and classifying cells on
    /// markers alone — no transcriptomic/proteomic reference profile required.
    /// </summary>
    public partial class MarkerClassesControl : UserControl
    {
        private string? _dbPath;
        private MarkerClassificationService? _service;

        /// <summary>Raised after the user classifies cells, so the host (ProjectBrowser2 → MainWindow) can unlock and
        /// colour the main-screen "Cell Type" view from the freshly-saved marker results.</summary>
        public event EventHandler? CellsClassified;

        private MarkerClassDiagnostics? _diag; // null = stale, recompute when the Diagnostics tab is shown
        private MarkerClass? _selectedClass;

        /// <summary>Row VM for the per-marker enable/disable checkbox list in the Classes editor.</summary>
        private sealed class MarkerToggle
        {
            public string Gene { get; set; } = "";
            public bool Enabled { get; set; } = true;
        }

        /// <summary>The negative-control background removal applied on the last load (null when none). Set by the host.</summary>
        public Func<BackgroundRemovalResult?>? AppliedRemovalSource { get; set; }

        /// <summary>The project's data as loaded, which the cells are classified on (null when none is). Set by the host.</summary>
        public Func<ProteomicsData?>? LoadedDataSource { get; set; }

        public MarkerClassesControl()
        {
            InitializeComponent();
        }

        /// <summary>
        /// Forgets the diagnostics; they are recomputed when the Diagnostics tab is next shown. Every change of a class, a
        /// marker or a setting comes here, so the tab never shows the numbers of earlier settings as current. A computation
        /// still running is not kept either: it may have read the settings before the change.
        /// </summary>
        public void InvalidateDiagnostics()
        {
            _diag = null;
            _diagVersion++;
        }

        private int _diagVersion;

        // Read at every pass: the data can be loaded again and the negative controls re-applied while this tab stays open.
        private void PassLoadedData()
        {
            if (_service == null)
                return;
            _service.BackgroundRemoval = AppliedRemovalSource?.Invoke();
            _service.LoadedData = LoadedDataSource?.Invoke();
        }

        /// <summary>Forgets the open project: its classes, the text in the editor, and the results and diagnostics on screen.</summary>
        public void ResetForProjectSwitch()
        {
            _dbPath = null;
            _service = null;
            InvalidateDiagnostics();
            ClassList.ItemsSource = null;
            NameBox.Text = MarkersBox.Text = StatusText.Text = SummaryText.Text = DiagStatusText.Text = "";
            ClassBars.ItemsSource = PrevalenceBars.ItemsSource = ContributionBars.ItemsSource = MarkerGrid.ItemsSource = null;
        }

        public async Task LoadAsync(string dbPath)
        {
            _dbPath = dbPath;
            _service = new MarkerClassificationService(dbPath);
            InvalidateDiagnostics();
            await ShowStoredAsync();
        }

        /// <summary>Reads the classes again and keeps <paramref name="selected"/> (else the one selected) selected, when it is still there.</summary>
        private async Task ReloadClassesAsync(string? selected = null)
        {
            if (_service == null) return;
            selected ??= _selectedClass?.Name;
            var classes = await _service.GetClassesAsync();
            ClassList.ItemsSource = classes;
            ClassList.SelectedItem = classes.FirstOrDefault(c => c.Name == selected);
        }

        /// <summary>
        /// Makes one change of the classes or settings in the project. A change that fails (a locked or full database) is
        /// told, and the tab is read again, so that it never shows as stored what the project does not hold.
        /// </summary>
        private async Task<bool> ChangeAsync(string what, Func<MarkerClassificationService, Task> change)
        {
            if (_service == null) return false;
            try
            {
                await change(_service);
                InvalidateDiagnostics();
                return true;
            }
            catch (Exception ex)
            {
                Warn($"The project could not store {what}, so it keeps what it had:\n\n{ex.Message}");
                try { await ShowStoredAsync(); }
                catch (Exception reading) { StatusText.Text = "Error: " + reading.Message; }
                return false;
            }
        }

        private bool _showingStored;

        /// <summary>Shows the classes and settings the project holds; the setting boxes are filled without saving them back.</summary>
        private async Task ShowStoredAsync()
        {
            if (_service == null) return;
            await ReloadClassesAsync();
            int minMarkers = await _service.GetMinMarkersAsync(), topPercent = await _service.GetExprTopPctAsync(), gatePercent = await _service.GetExprGatePctAsync();
            _showingStored = true;
            try
            {
                MinMarkersBox.Value = minMarkers;
                ExprTopPctBox.Value = topPercent;
                ExprGatePctBox.Value = gatePercent;
            }
            finally { _showingStored = false; }
        }

        private void ClassList_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (ClassList.SelectedItem is MarkerClass c)
            {
                _selectedClass = c;
                NameBox.Text = c.Name;
                MarkersBox.Text = string.Join(Environment.NewLine, c.Genes);
                MarkerToggles.ItemsSource = c.Genes
                    .Select(g => new MarkerToggle { Gene = g, Enabled = !c.DisabledGenes.Contains(g) })
                    .ToList();
            }
            else
            {
                _selectedClass = null;
                MarkerToggles.ItemsSource = null;
            }
        }

        /// <summary>Toggling the checkbox beside a class name enables/disables the whole class.</summary>
        private async void ClassEnabled_Click(object sender, RoutedEventArgs e)
        {
            if (sender is CheckBox cb && cb.DataContext is MarkerClass c)
            {
                bool on = cb.IsChecked == true;
                await ChangeAsync($"the change of class \"{c.Name}\"", service => service.SetClassEnabledAsync(c.Name, on));
            }
        }

        /// <summary>Toggling a marker checkbox enables/disables that marker within the selected class.</summary>
        private async void MarkerEnabled_Click(object sender, RoutedEventArgs e)
        {
            if (_selectedClass == null || sender is not CheckBox cb || cb.DataContext is not MarkerToggle mt) return;
            bool on = cb.IsChecked == true;
            var owner = _selectedClass;
            if (await ChangeAsync($"the change of marker {mt.Gene}", service => service.SetMarkerEnabledAsync(owner.Name, mt.Gene, on)))
                owner.SetMarkerEnabled(mt.Gene, on);   // so the toggle survives reselection without a reload
        }

        private void AddClass_Click(object sender, RoutedEventArgs e)
        {
            ClassList.SelectedItem = null;
            NameBox.Text = "";
            MarkersBox.Text = "";
            NameBox.Focus();
        }

        private async void SaveClass_Click(object sender, RoutedEventArgs e)
        {
            if (_service == null) return;
            string name = NameBox.Text.Trim();
            if (string.IsNullOrEmpty(name)) { Warn("Enter a class name."); return; }
            var genes = ParseGenes(MarkersBox.Text);
            if (genes.Count == 0) { Warn("Enter at least one marker gene."); return; }

            // The class selected is the one being edited, under whatever name the box now gives it; with none selected
            // (+ Add) it is a new one. Neither may take the name of another class.
            var edited = _selectedClass;
            if (ClassList.Items.OfType<MarkerClass>().Any(c => c.Name != edited?.Name && string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase)))
            {
                Warn($"There is already a class named \"{name}\". Select it in the list to change it, or choose another name.");
                return;
            }
            if (!await ChangeAsync($"class \"{name}\"", service => service.SaveClassAsync(new MarkerClass { Name = name, Color = edited?.Color, Genes = genes }, edited?.Name)))
                return;
            await ReloadClassesAsync(name);
            StatusText.Text = edited != null && edited.Name != name
                ? $"Renamed \"{edited.Name}\" to \"{name}\" ({genes.Count} markers). Classify again to label the cells with it."
                : $"Saved \"{name}\" ({genes.Count} markers).";
        }

        private async void DeleteClass_Click(object sender, RoutedEventArgs e)
        {
            if (_service == null || ClassList.SelectedItem is not MarkerClass c) return;
            if (MessageBox.Show($"Delete class \"{c.Name}\"?", "Delete", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
            if (!await ChangeAsync($"the deletion of class \"{c.Name}\"", service => service.DeleteClassAsync(c.Name)))
                return;
            NameBox.Text = ""; MarkersBox.Text = "";
            await ReloadClassesAsync();
        }

        private async void MinMarkers_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double?> e)
        {
            if (!_showingStored && MinMarkersBox.Value is double v)
                await ChangeAsync("the minimum number of markers", service => service.SetMinMarkersAsync((int)v));
        }

        private async void ExprTopPct_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double?> e)
        {
            if (!_showingStored && ExprTopPctBox.Value is double v)
                await ChangeAsync("the high-expression share", service => service.SetExprTopPctAsync((int)v));
        }

        private async void ExprGatePct_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double?> e)
        {
            if (!_showingStored && ExprGatePctBox.Value is double v)
                await ChangeAsync("the share of cells the cut applies from", service => service.SetExprGatePctAsync((int)v));
        }

        private async void Classify_Click(object sender, RoutedEventArgs e)
        {
            if (_service == null) return;
            ClassifyButton.IsEnabled = false;
            StatusText.Text = "Classifying...";
            try
            {
                var progress = new Progress<string>(m => StatusText.Text = m);
                PassLoadedData();
                var summary = await _service.ClassifyAndStoreAsync(progress);
                if (summary.Count == 0)
                {
                    SummaryText.Text = "No classes defined, or no cells/proteins to classify.";
                    StatusText.Text = "";
                    return;
                }
                int total = summary.Values.Sum();
                var parts = summary.OrderByDescending(kv => kv.Value).Select(kv => $"{kv.Key}={kv.Value}");
                SummaryText.Text = $"Classified {total} cells:  {string.Join(",  ", parts)}\n" +
                                   "Saved. The main-screen \"Cell Type\" color mode is now unlocked and showing these assignments.";
                StatusText.Text = "Done.";
                InvalidateDiagnostics();
                CellsClassified?.Invoke(this, EventArgs.Empty); // unlock + colour the main-screen scatter
            }
            catch (Exception ex)
            {
                StatusText.Text = "Error: " + ex.Message;
            }
            finally { ClassifyButton.IsEnabled = true; }
        }

        // ---------------------------------------------------------------- diagnostics tab

        private async void InnerTabs_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!ReferenceEquals(e.OriginalSource, InnerTabs)) return; // ignore bubbled inner-control selection changes
            if (ReferenceEquals(InnerTabs.SelectedItem, DiagnosticsTab) && _service != null && _diag == null)
                await RefreshDiagnosticsAsync();
        }

        private async void RefreshDiag_Click(object sender, RoutedEventArgs e) => await RefreshDiagnosticsAsync();

        private async void Reclassify_Click(object sender, RoutedEventArgs e)
        {
            if (_service == null) return;
            ReclassifyButton.IsEnabled = false;
            DiagStatusText.Text = "Re-classifying...";
            try
            {
                // Class/marker enable state is persisted live on the Classes tab; just re-score with the current set.
                var progress = new Progress<string>(s => DiagStatusText.Text = s);
                PassLoadedData();
                await _service.ClassifyAndStoreAsync(progress);
                await RefreshDiagnosticsAsync();
                CellsClassified?.Invoke(this, EventArgs.Empty); // recolour the main-screen scatter
            }
            catch (Exception ex) { DiagStatusText.Text = "Error: " + ex.Message; }
            finally { ReclassifyButton.IsEnabled = true; }
        }

        private async Task RefreshDiagnosticsAsync()
        {
            if (_service == null) return;
            DiagStatusText.Text = "Computing diagnostics...";
            try
            {
                var progress = new Progress<string>(s => DiagStatusText.Text = s);
                PassLoadedData();
                int version = _diagVersion;
                var diag = await _service.ComputeDiagnosticsAsync(progress);
                if (version == _diagVersion)
                    _diag = diag;
                ClassBars.ItemsSource = diag.ClassCounts;
                PrevalenceBars.ItemsSource = diag.Markers.Take(12).ToList();
                ContributionBars.ItemsSource = diag.Markers.OrderByDescending(m => m.AssignedHits).Take(12).ToList();
                MarkerGrid.ItemsSource = diag.Markers;
                DiagStatusText.Text = diag.TotalCells == 0
                    ? "No cells or classes to analyze yet: define classes and Classify first."
                    : $"{diag.TotalCells} cells · {diag.ClassCounts.Count} classes · {diag.Markers.Count} markers. " +
                      "Untick abundant markers/classes on the Classes tab, then Re-classify.";
            }
            catch (Exception ex) { DiagStatusText.Text = "Error: " + ex.Message; }
        }

        private static void Warn(string msg) => MessageBox.Show(msg, "Marker class", MessageBoxButton.OK, MessageBoxImage.Warning);

        private static List<string> ParseGenes(string text) =>
            text.Split(new[] { '\n', '\r', ',', ';', ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(s => s.Trim())
                .Where(s => s.Length > 0)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
    }
}
