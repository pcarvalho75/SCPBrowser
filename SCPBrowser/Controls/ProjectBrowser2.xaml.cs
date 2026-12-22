// ProjectBrowser2.xaml.cs
// Mother control that coordinates three child browser controls
// Location: SCPBrowser/Controls/ProjectBrowser2.xaml.cs

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using SCPBrowser.Services;

namespace SCPBrowser
{
    public partial class ProjectBrowser2 : UserControl
    {
        private string _databasePath;
        private ProjectDatabaseService _projectDbService;

        // Tracks whether the user actually changed something inside OmicBrowser
        // (key markers, prior weights, or excluded cell types) during this session.
        // Reset whenever ShowWithDatabaseAsync (re)loads from the DB; consulted by
        // CloseButton_Click so we don't fire a needless reclassify on a "look only" close.
        private bool _omicChanged;

        // The prior weights changed: a reason to reclassify on close only when the classifier method chosen then uses them.
        private bool _priorsChanged;

        // Event to bubble reclassify request to MainWindow
        public event EventHandler<ReclassifyRequestedEventArgs> ReclassifyRequested;

        // Event to bubble post-delete refresh up to MainWindow
        public event EventHandler<ConditionDeletedEventArgs>? ConditionDeleted;

        /// <summary>Raised once the Plate Data tab has deleted an import, so MainWindow reads the project again.</summary>
        public event EventHandler? ImportDeleted;

        // Bubbled up from the Marker Classes tab after a marker-only classification, so MainWindow can unlock + colour the scatter.
        public event EventHandler? MarkerCellsClassified;

        /// <summary>
        /// Supplies the data as loaded for analysis to the Plate Data tab, which counts each plate's distinct proteins and
        /// peptides from its per-run identities (the database stores only per-run counts), to both box plots of
        /// identifications per run and to the marker classes (what the database stores per run can predate the FDR filter).
        /// </summary>
        public Func<ProteomicsData?>? LoadedDataSource
        {
            get => PlateBrowser.LoadedDataSource;
            set
            {
                PlateBrowser.LoadedDataSource = value;
                ConditionsBrowser.LoadedDataSource = value;
                MarkerClassesBrowser.LoadedDataSource = value;
            }
        }

        /// <summary>What the applied negative controls did on the last load, for the Conditions tab (null when none apply).</summary>
        public Func<BackgroundRemovalResult?>? AppliedRemovalSource
        {
            get => ConditionsBrowser.AppliedRemovalSource;
            set
            {
                ConditionsBrowser.AppliedRemovalSource = value;
                PlateBrowser.AppliedRemovalSource = value;
                MarkerClassesBrowser.AppliedRemovalSource = value;
            }
        }

        /// <summary>Raised when the Conditions tab saved new negative-control settings and the analyses must be rebuilt.</summary>
        public event EventHandler? NegativeControlsApplied;

        /// <summary>Plate colors by plate id for the box plots; the host passes PlateFilterControl's, the single source.</summary>
        public Func<IReadOnlyDictionary<int, Color>?>? PlateColorSource
        {
            get => PlateBrowser.PlateColorSource;
            set
            {
                PlateBrowser.PlateColorSource = value;
                ConditionsBrowser.PlateColorSource = value;
            }
        }

        /// <summary>Condition colors by name for the Conditions box plot; the host passes the Explorer legend's.</summary>
        public Func<IReadOnlyDictionary<string, Color>?>? ConditionColorSource
        {
            get => ConditionsBrowser.ConditionColorSource;
            set => ConditionsBrowser.ConditionColorSource = value;
        }

        public ProjectBrowser2()
        {
            InitializeComponent();
            
            // Subscribe to key markers change event
            OmicBrowser.KeyMarkersChanged += OmicBrowser_KeyMarkersChanged;
            
            // Subscribe to prior weights change event
            OmicBrowser.PriorWeightsChanged += OmicBrowser_PriorWeightsChanged;

            // Subscribe to excluded cell types change so we know to reclassify on close
            OmicBrowser.ExclusionsChanged += OmicBrowser_ExclusionsChanged;
            
            // Subscribe to reclassify request
            OmicBrowser.ReclassifyRequested += (s, e) => ReclassifyRequested?.Invoke(this, e);

            // Subscribe to condition delete so we can refresh sibling controls and bubble up
            ConditionsBrowser.ConditionDeleted += ConditionsBrowser_ConditionDeleted;
            PlateBrowser.ImportDeleted += (s, e) => ImportDeleted?.Invoke(this, e);
            ConditionsBrowser.NegativeControlsApplied += (s, e) => NegativeControlsApplied?.Invoke(this, e);

            // Bubble the Marker Classes "classified" event up to MainWindow so it can colour the scatter.
            MarkerClassesBrowser.CellsClassified += (s, e) => MarkerCellsClassified?.Invoke(this, e);

            _sessionSync = new SessionViewSync(this, SessionChange.Data, StartReload);

            OmicBrowser.ProblemFound += (_, problem) => ShowNotice(problem);
            PlateBrowser.ProblemFound += (_, problem) => ShowNotice(problem);
            ConditionsBrowser.ProblemFound += (_, problem) => ShowNotice(problem);
        }

        /// <summary>
        /// Says under the browser's title what it could not read or store. What is on screen is then not what the project
        /// holds, so it is never left to a log. Kept until the user closes it or the tabs are loaded again.
        /// </summary>
        private void ShowNotice(string problem)
        {
            var lines = NoticeText.Text.Split('\n', StringSplitOptions.RemoveEmptyEntries).ToList();
            if (!lines.Contains(problem))
                lines.Add(problem);
            NoticeText.Text = string.Join("\n", lines);
            NoticeBar.Visibility = Visibility.Visible;
        }

        private void ClearNotice()
        {
            NoticeText.Text = string.Empty;
            NoticeBar.Visibility = Visibility.Collapsed;
        }

        private void NoticeCloseButton_Click(object sender, RoutedEventArgs e) => ClearNotice();

        // The browser follows the open project's session: after a filter pass (a cutoff, a plate, a run excluded by hand)
        // its Plate Data and Conditions tabs read their runs and the runs excluded by hand again, at once if it is open,
        // otherwise when it is next opened. Opening it loads every tab.
        //
        // Every load of the tabs goes through one queue, in the order asked: the full load of an opening or a reload of
        // the project, the read after a data change, the read after an Apply and the read after a condition is deleted.
        // So no load publishes rows older than the one before it. Each load belongs to the project the browser was bound
        // to when it was asked (_binding) and stops at its next step once another project is bound.
        private readonly SessionViewSync _sessionSync;
        private Task _loads = Task.CompletedTask;
        private int _binding;
        private bool _runsReadQueued;
        private bool _loadEveryTabNext;

        /// <summary>Awaited before each step of a load, with the step and the project's database; a test holds a step here.</summary>
        private Func<string, string, Task> _beforeLoadStep = (_, _) => Task.CompletedTask;

        /// <summary>
        /// Follows <paramref name="session"/>: when its data change, the Plate Data and Conditions tabs are read again,
        /// now if the browser is open, otherwise when it is next opened.
        /// </summary>
        public void FollowSession(ProjectSession? session)
        {
            _sessionSync.Follow(session);
            _sessionSync.SyncIfShown();
        }

        /// <summary>True when the session followed changed since the browser last read it.</summary>
        public bool IsBehindSession => _sessionSync.IsBehind;

        /// <summary>True while a load of the browser's tabs is queued or running.</summary>
        public bool IsReloading => !_loads.IsCompleted;

        /// <summary>Queues <paramref name="load"/> after every load asked before it; it runs only if the browser is still bound to the same project.</summary>
        private Task Enqueue(Func<int, Task> load)
        {
            _loads = RunAfterAsync(_loads, _binding, load);
            return _loads;
        }

        private async Task RunAfterAsync(Task previous, int binding, Func<int, Task> load)
        {
            try
            {
                await previous;
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[ProjectBrowser2] an earlier load failed: {ex}");
            }
            if (binding != _binding)
                return;   // another project was bound while this load waited
            try
            {
                await load(binding);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[ProjectBrowser2] load failed: {ex}");
                if (binding == _binding)
                    ShowNotice($"The browser could not be brought up to date ({ex.Message.TrimEnd('.')}). It still shows what it read before; close it and open it again to retry.");
            }
        }

        /// <summary>Before a step of a load: true while the load's project is still the browser's, so the step may read and publish.</summary>
        private async Task<bool> StepAsync(int binding, string step, string databasePath)
        {
            await _beforeLoadStep(step, databasePath);
            return binding == _binding;
        }

        // The sync's refresh: the full load an opening asked for, or a read of the runs after a data change.
        private void StartReload()
        {
            string? databasePath = _databasePath;
            var service = _projectDbService;
            if (string.IsNullOrEmpty(databasePath) || service == null)
                return;
            if (_loadEveryTabNext)
            {
                _loadEveryTabNext = false;
                Enqueue(binding => LoadAllChildControlsAsync(databasePath, service, binding));
                return;
            }
            if (_runsReadQueued)
                return;   // the read already waiting reads the runs as they are when it runs
            _runsReadQueued = true;
            Enqueue(async binding =>
            {
                _runsReadQueued = false;
                if (!await StepAsync(binding, "plate data", databasePath))
                    return;
                await PlateBrowser.ReloadKeepingSelectionAsync();
                // A negative-control change not applied yet stays: the Conditions tab keeps its draft.
                if (!await StepAsync(binding, "conditions", databasePath))
                    return;
                await ConditionsBrowser.ReloadRunsKeepingSelectionAsync();
            });
        }

        private async void ConditionsBrowser_ConditionDeleted(object? sender, ConditionDeletedEventArgs e)
        {
            // Refresh the plate browser so its "Biological Conditions" count and
            // raw_file totals reflect the cascade delete.
            try
            {
                string? databasePath = _databasePath;
                if (!string.IsNullOrEmpty(databasePath))
                    await Enqueue(async binding =>
                    {
                        if (await StepAsync(binding, "plate data", databasePath))
                            await PlateBrowser.LoadDataAsync(databasePath);
                    });
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[ConditionsBrowser_ConditionDeleted] Plate refresh failed: {ex}");
            }

            // Bubble up so MainWindow can reload the proteomics data driving the analysis tabs.
            ConditionDeleted?.Invoke(this, e);
        }

        private async void OmicBrowser_KeyMarkersChanged(object? sender, KeyMarkersChangedEventArgs e)
        {
            _omicChanged = true;

            if (_projectDbService == null || string.IsNullOrEmpty(e.CellType))
                return;

            try
            {
                await _projectDbService.SaveKeyMarkersAsync(e.CellType, e.Markers);

            }
            catch (Exception ex)
            {
                ShowNotice(OmicBrowserControl.NotStored($"The key markers of {e.CellType}", ex));
            }
        }

        private async void OmicBrowser_PriorWeightsChanged(object? sender, PriorWeightsChangedEventArgs e)
        {
            _priorsChanged = true;

            if (_projectDbService == null || string.IsNullOrEmpty(e.CellType))
                return;

            try
            {
                await _projectDbService.SavePriorWeightAsync(e.CellType, e.Weight);

            }
            catch (Exception ex)
            {
                ShowNotice(OmicBrowserControl.NotStored($"The prior weight of {e.CellType}", ex));
            }
        }

        private void OmicBrowser_ExclusionsChanged(object? sender, CellTypeExclusionsChangedEventArgs e)
        {
            // Excluded cell types are read fresh from OmicBrowser at reclassify time,
            // so there is nothing to persist here. We just record that something changed
            // so the close handler knows to reclassify.
            _omicChanged = true;
        }

        /// <summary>
        /// Forgets the open project: the browser is collapsed and let go of its database, so nothing edited in it after a
        /// switch (a key marker, a prior weight, a negative control) can reach the project that went. Opening it again
        /// binds it to the new project. Negative-control edits not applied are discarded with the project. Registered as
        /// the browser's reset for a project switch.
        /// </summary>
        public void ResetForProjectSwitch()
        {
            _binding++;
            _sessionSync.Follow(null);
            _runsReadQueued = false;
            _loadEveryTabNext = false;
            Visibility = Visibility.Collapsed;
            if (ConditionsBrowser.HasPendingNegativeControlChanges)
                ConditionsBrowser.DiscardNegativeControlChanges();
            ConditionsBrowser.IdentificationsPlot.ResetForProjectSwitch();
            PlateBrowser.IdentificationsPlot.ResetForProjectSwitch();
            _databasePath = null;
            _projectDbService = null;
            _omicChanged = _priorsChanged = false;
            ClearNotice();
            // Each tab forgets the project too: a tab the next project cannot fill (no reference, a failed read) would
            // otherwise go on showing, and storing edits of, the one before.
            OmicBrowser.ResetForProjectSwitch();
            PlateBrowser.ResetForProjectSwitch();
            ConditionsBrowser.ResetForProjectSwitch();
            MarkerClassesBrowser.ResetForProjectSwitch();
        }

        public async Task ShowWithDatabaseAsync(string databasePath)
        {
            // Another project than the one bound: loads asked for that one stand down.
            if (!string.Equals(_databasePath, databasePath, StringComparison.OrdinalIgnoreCase))
                _binding++;
            int binding = _binding;
            _databasePath = databasePath;
            _projectDbService = new ProjectDatabaseService(databasePath);

            // Every tab is loaded, through the sync when the session changed since the last load, so that showing the
            // browser below does not read it a second time.
            _loadEveryTabNext = true;
            if (_sessionSync.IsBehind)
                _sessionSync.Sync();
            else
                StartReload();
            await _loads;
            // Shown once its own load is done, so no row of an earlier load is ever on screen in it.
            if (binding == _binding)
                this.Visibility = Visibility.Visible;
        }

        /// <summary>
        /// Reloads every child control from the current database without flipping the
        /// Visibility of this dialog. Called by MainWindow.ReloadProjectDataAsync when
        /// this control is already visible to the user.
        /// </summary>
        public async Task RefreshAsync()
        {
            if (string.IsNullOrEmpty(_databasePath))
                return;

            // Re-create the service so any DB schema migrations or in-process state
            // is fresh, mirroring what ShowWithDatabaseAsync does.
            _projectDbService = new ProjectDatabaseService(_databasePath);
            string databasePath = _databasePath;
            var service = _projectDbService;
            await Enqueue(binding => LoadAllChildControlsAsync(databasePath, service, binding));
        }

        /// <summary>
        /// What the Project Browser shows, as last loaded (it is a snapshot, filled when opened): the runs its Plate Data
        /// tab lists with their plates, the runs excluded by hand its plots leave out, the data its box plots read and the
        /// plate colours. Reads only.
        /// </summary>
        public Models.ViewState DescribeState()
        {
            var inv = System.Globalization.CultureInfo.InvariantCulture;
            var listed = PlateBrowser.ListedRuns;
            var state = new Models.ViewState { View = "Project Browser", HasData = listed.Count > 0 };
            state.Facts["open"] = (Visibility == Visibility.Visible).ToString();
            state.Facts["behind"] = _sessionSync.IsBehind ? "true" : "false";
            state.Facts["plates"] = PlateBrowser.ListedPlates.Count.ToString(inv);
            if (listed.Count == 0)
                return state;

            state.RunsShown = Models.ViewState.Sorted(listed.Select(r => r.RawFileName));
            state.RunsExcluded = Models.ViewState.Sorted(ConditionsBrowser.ExcludedByHand.Where(new HashSet<string>(state.RunsShown).Contains));
            state.RunSets["excludedByHand"] = Models.ViewState.Sorted(ConditionsBrowser.ExcludedByHand);
            state.RunSets["conditionsTab"] = Models.ViewState.Sorted(ConditionsBrowser.ListedRuns.Select(r => r.RawFileName));
            state.DataVersion = Models.ViewState.Fingerprint(PlateBrowser.LoadedDataSource?.Invoke());

            var plateNames = PlateBrowser.ListedPlates.ToDictionary(p => p.PlateId, p => p.PlateName);
            state.ColourMapHash = Models.ViewState.ColourHash(PlateColorSource?.Invoke(), plateNames);
            foreach (var run in listed)
                if (!string.IsNullOrEmpty(run.RawFileName) && run.PlateId is int id)
                    state.PlateOfRun[run.RawFileName] = plateNames.TryGetValue(id, out var name) ? name : $"Plate {id}";
            return state;
        }

        /// <summary>The marker diagnostics were computed on the data before the negative controls changed it.</summary>
        public void InvalidateMarkerDiagnostics() => MarkerClassesBrowser.InvalidateDiagnostics();

        /// <summary>
        /// Reloads the Conditions and Plate Data tabs, keeping their selections, after the negative controls were
        /// applied: both show the counts after removal. Nothing else in this dialog changed.
        /// </summary>
        public async Task RefreshConditionsAsync()
        {
            string? databasePath = _databasePath;
            if (string.IsNullOrEmpty(databasePath))
                return;
            // Queued after any read asked before the Apply, so the applied settings are the last the tabs show.
            await Enqueue(async binding =>
            {
                if (!await StepAsync(binding, "conditions after apply", databasePath))
                    return;
                await ConditionsBrowser.ReloadKeepingSelectionAsync();
                if (!await StepAsync(binding, "plate data after apply", databasePath))
                    return;
                await PlateBrowser.ReloadKeepingSelectionAsync();
            });
        }

        /// <summary>
        /// Loads every tab from <paramref name="databasePath"/> with <paramref name="service"/>, both taken when the load
        /// was asked. Before each tab it checks that the browser is still bound to the load's project
        /// (<paramref name="binding"/>), and stops otherwise.
        /// </summary>
        private async Task LoadAllChildControlsAsync(string databasePath, ProjectDatabaseService service, int binding)
        {
            var mainWindow = Window.GetWindow(this) as MainWindow;
            bool completed = false;
            ClearNotice();

            try
            {
                if (mainWindow != null)
                {
                    mainWindow.LoadingOverlay.SetMessage("Loading Project Browser");
                    mainWindow.LoadingOverlay.Show();
                }

                // Load key markers from database first
                if (mainWindow != null)
                {
                    mainWindow.LoadingOverlay.SetProgress("Loading key markers...");
                }
                if (!await StepAsync(binding, "omic data", databasePath))
                    return;
                var keyMarkers = await service.LoadAllKeyMarkersAsync();
                if (binding != _binding)
                    return;
                OmicBrowser.SetKeyMarkers(keyMarkers);


                // Load prior weights from database
                var priorWeights = await service.LoadAllPriorWeightsAsync();
                if (binding != _binding)
                    return;
                OmicBrowser.SetPriorWeights(priorWeights);


                if (mainWindow != null)
                {
                    mainWindow.LoadingOverlay.SetProgress("Loading reference data...");
                }
                await OmicBrowser.LoadDataAsync(databasePath);

                // Reflect the project's active classification method in the selector, resolved as the classifier
                // resolves it (ProjectClassificationMethod).
                try
                {
                    string method = await ProjectClassificationMethod.ResolveAsync(databasePath);
                    if (binding != _binding)
                        return;   // another project was bound while the method was read
                    OmicBrowser.SetSelectedClassificationMethod(method);
                }
                catch (Exception ex)
                {
                    // The selector stays on the default (ResetForProjectSwitch), never on another project's method.
                    if (binding == _binding)
                        ShowNotice($"The project's classification method could not be read ({ex.Message.TrimEnd('.')}): the Omic Data tab shows the default one. Check it before reclassifying.");
                }


                if (mainWindow != null)
                {
                    mainWindow.LoadingOverlay.SetProgress("Loading plate data...");
                }
                if (!await StepAsync(binding, "plate data", databasePath))
                    return;
                await PlateBrowser.LoadDataAsync(databasePath);


                if (mainWindow != null)
                {
                    mainWindow.LoadingOverlay.SetProgress("Loading biological conditions...");
                }
                if (!await StepAsync(binding, "conditions", databasePath))
                    return;
                await ConditionsBrowser.LoadDataAsync(databasePath);

                if (!await StepAsync(binding, "marker classes", databasePath))
                    return;
                await MarkerClassesBrowser.LoadAsync(databasePath);
                completed = true;

                // Reset dirty flag AFTER loading completes. Hydrating OmicBrowser via
                // SetKeyMarkers / SetPriorWeights fires its change events, which would
                // otherwise leave _omicChanged = true and force a needless reclassify
                // on close.
                _omicChanged = _priorsChanged = false;


            }
            catch (Exception ex)
            {
                if (binding == _binding)
                    MessageBox.Show(
                        $"Error loading project browser:\n\n{ex.Message}",
                        "Browser Error",
                        MessageBoxButton.OK,
                        MessageBoxImage.Error);
            }
            finally
            {
                // Hidden on every way out, a load that stopped for another project included.
                mainWindow?.LoadingOverlay.Hide();
                if (!completed)
                    System.Diagnostics.Debug.WriteLine($"[ProjectBrowser2] the load of {databasePath} stopped before its end");
            }
        }

        /// <summary>
        /// Gets the current key markers (for use by cell type predictor)
        /// </summary>
        public System.Collections.Generic.Dictionary<string, System.Collections.Generic.HashSet<string>> GetKeyMarkers()
        {
            return OmicBrowser.GetKeyMarkers();
        }

        /// <summary>
        /// Gets the excluded cell types (not considered in classification)
        /// </summary>
        public System.Collections.Generic.HashSet<string> GetExcludedCellTypes()
        {
            return OmicBrowser.GetExcludedCellTypes();
        }

        /// <summary>
        /// Gets the current prior weights (for use by cell type predictor)
        /// </summary>
        public System.Collections.Generic.Dictionary<string, double> GetPriorWeights()
        {
            return OmicBrowser.GetPriorWeights();
        }

        /// <summary>
        /// Close button handler - hides the control and triggers reclassification
        /// only if the user actually changed something inside OmicBrowser.
        /// </summary>
        private async void CloseButton_Click(object sender, RoutedEventArgs e)
        {
            // Negative controls edited but not applied would otherwise be lost without a word when the browser reopens.
            if (ConditionsBrowser.HasPendingNegativeControlChanges)
            {
                var answer = MessageBox.Show(
                    "The negative controls were changed in the Conditions tab but not applied.\n\n" +
                    "Apply them and reprocess now? No discards the changes.",
                    "Negative Controls", MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
                if (answer == MessageBoxResult.Cancel)
                    return;
                if (answer == MessageBoxResult.Yes)
                {
                    if (!await ConditionsBrowser.ApplyNegativeControlsAsync())
                        return;
                    // The reprocess classifies again with the current markers, weights and exclusions.
                    _omicChanged = _priorsChanged = false;
                }
                else
                    ConditionsBrowser.DiscardNegativeControlChanges();
            }

            this.Visibility = Visibility.Collapsed;

            if (!_omicChanged && !(_priorsChanged && ClassifierMethods.AppliesPriors(OmicBrowser.SelectedClassificationMethod)))
                return;

            // User changed key markers, prior weights, or excluded cell types.
            // Trigger reclassification so the analysis tabs reflect those edits.
            var priorWeights = OmicBrowser.GetPriorWeights();
            ReclassifyRequested?.Invoke(this, new ReclassifyRequestedEventArgs
            {
                ApplyKeyMarkers = true,
                PriorWeights = priorWeights,
                // Carry the browser's current selector value. The event args default to "Quantitative" and
                // MainWindow persists whatever arrives, so leaving this unset would silently switch a project
                // the user had deliberately set to "Standard" onto the other classifier on a plain close.
                ClassificationMethod = OmicBrowser.SelectedClassificationMethod
            });

            // Edits have been flushed via the reclassify; clear the flag so
            // a subsequent close without further edits doesn't reclassify again.
            _omicChanged = _priorsChanged = false;
        }
    }
}