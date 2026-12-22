using SCPBrowser.Models;
using SCPBrowser.Services;
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;

namespace SCPBrowser
{
    public partial class MainWindow : Window
    {
        // Routed command for the F5 / menu "Reload Project Data" action.
        public static readonly System.Windows.Input.RoutedCommand ReloadProjectDataCommand =
            new System.Windows.Input.RoutedCommand("ReloadProjectData", typeof(MainWindow));

        // Routed command for F1 / Help ▸ User Guide. Available with no project open, which is exactly when a
        // first-time user needs it.
        public static readonly System.Windows.Input.RoutedCommand UserGuideCommand =
            new System.Windows.Input.RoutedCommand("UserGuide", typeof(MainWindow));

        // The open project: its path, database services, filter pipeline and the data loaded into it (see
        // ProjectSession). Created when a project opens and dropped when it closes; the members below forward to it,
        // so nothing of one project can outlive it into the next.
        private ProjectSession? _session;
        private string _currentProjectPath => _session?.ProjectPath;
        private ProjectDatabaseService _projectDatabaseService => _session?.Database;
        private ParquetDataService _parquetService => _session?.Parquet;
        private PlateService _plateService => _session?.Plates;
        private CellTypeClassificationService _cellTypeService => _session?.CellTypes;
        private bool _hasOpenProject = false;
        // The project database is also the reference database (one file holds both).
        private string _projectReferenceDatabasePath => _session?.ReferenceDatabasePath;
        private DataFilterService _dataFilterService => _session?.Filters;

        /// <summary>
        /// True while OpenProjectAsync is running. A project load yields to the dispatcher repeatedly
        /// (service construction, table migrations, GO enrichment) and the loading overlay does not cover
        /// the menu bar, so without this a second load can start on top of the first: it overwrites every
        /// service field, and the first load's DataLoaded then writes project A's classifications into
        /// project B's database.
        /// </summary>
        private bool _projectLoadInProgress;

        /// <summary>
        /// How many loads are running (an open contains a data load, so they nest). While it is above zero the whole menu
        /// bar, F5 and the welcome screen's open buttons are disabled: the wait screen covers only the content area, and
        /// a reload, close or import started from the menu in the middle of a load ran a second load over the first.
        /// </summary>
        private int _busyDepth;

        /// <summary>True while a project open, a data load or a reload is running.</summary>
        public bool IsBusy => _busyDepth > 0;

        /// <summary>
        /// What each view shows now, always in this order: Explorer, Protein Groups, Protein Matrix, Project Browser,
        /// export panel, then the cohort the filters make (see <see cref="DescribeAnalysisCohort"/>). The Project Browser
        /// and the export panel are snapshots filled when they are opened. Reads only.
        /// </summary>
        public IReadOnlyList<ViewState> DescribeViews() => new[]
        {
            PeptideTicTab.DescribeState(),
            MainControlTab.DescribeState(),
            ProteinMatrixTab.DescribeState(),
            ProjectBrowserDialog.DescribeState(),
            ExportPLPControl.DescribeState(),
            DescribeAnalysisCohort().ToViewState(_dataFilterService?.FilteredData),
        };

        /// <summary>
        /// How many operations that change the open project's data across awaits are running (a condition delete from
        /// its backup to its end, a reference import from its first read to its end). While it is above zero the window
        /// is busy and no project is opened or closed.
        /// </summary>
        private int _projectChangesHeld;

        /// <summary>
        /// Holds the window for an operation that changes the open project's data across awaits: the menu bar, F5 and
        /// every route that opens a project are disabled, as during a load, and <see cref="OpenProjectAsync"/> and
        /// Close Project refuse to run, so the operation ends on the project it began on. Disposing the result releases
        /// the window; a second dispose does nothing.
        /// </summary>
        public IDisposable HoldProjectForChange()
        {
            _projectChangesHeld++;
            BeginBusy();
            return new ProjectChangeHold(this);
        }

        private sealed class ProjectChangeHold(MainWindow window) : IDisposable
        {
            private MainWindow? _window = window;

            public void Dispose()
            {
                var held = _window;
                if (held == null)
                    return;
                _window = null;
                held._projectChangesHeld--;
                held.EndBusy();
            }
        }

        /// <summary>
        /// Tells the user that a change to the project's data is still running and the project cannot be changed yet;
        /// true when one is.
        /// </summary>
        private bool RefuseWhileProjectChangeHeld(string what)
        {
            if (_projectChangesHeld == 0)
                return false;
            MessageBox.Show(
                $"Work on this project's data is still running (an import, or a delete with its backup). " +
                $"Wait for it to finish before you {what}.",
                "Project Busy",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            return true;
        }

        private void BeginBusy()
        {
            if (_busyDepth++ == 0)
                ApplyBusy(true);
        }

        private void EndBusy()
        {
            if (_busyDepth > 0 && --_busyDepth == 0)
                ApplyBusy(false);
        }

        private void ApplyBusy(bool busy)
        {
            MainMenu.IsEnabled = !busy;
            SetProjectEntryPointsEnabled(!busy);
            System.Windows.Input.CommandManager.InvalidateRequerySuggested();
        }

        /// <summary>Project name as shown in the title, kept so the title can be recomputed without it.</summary>
        private string _currentProjectName;

        /// <summary>
        /// Non-null while the loaded dataset is a subset of what the project database records, i.e. some
        /// imports were not found on disk. Every count, figure and export is computed on the subset, so the
        /// fact rides in the window title and the status strip for the whole session.
        /// </summary>
        private string _partialDataNote;

        /// <summary>The imports the last load did not find, by the names it looked for; the analysis report lists them.</summary>
        private List<string> _missingImports = new();

        // Public properties for controls to access
        public bool HasOpenProject => _hasOpenProject;
        public string ProjectReferenceDatabasePath => _projectReferenceDatabasePath;

        public MainWindow()
        {
            InitializeComponent();
            RegisterProjectReset("Explorer", PeptideTicTab.ResetForNewProject);
            _defaultBioTesseraSettings = BioTesseraTab.CaptureSettings();
            BioTesseraTab.Engine.HostProgram = ProgramName.WithBuild();
            BioTesseraTab.SettingsChanged += BioTesseraTab_SettingsChanged;
            // BioTessera opens the GO database manager itself too; this window becomes active again when it closes.
            Activated += async (_, _) => await RefreshAfterGoDatabaseChangeAsync();

            // Subscribe to PeptideTicTab events
            PeptideTicTab.CellTypePredictionsRequested += PeptideTicTab_CellTypePredictionsRequested;
            PeptideTicTab.SelectionChangedForBioTessera += PeptideTicTab_SelectionChangedForBioTessera;
            PeptideTicTab.BioTesseraCellClicked += PeptideTicTab_BioTesseraCellClicked;
            BioTesseraTab.Viewer.CellSelected += BioTesseraViewer_CellSelected;
            BioTesseraTab.GenerationCompleted += (_, result) =>
            {
                if (result.Success)
                    PeptideTicTab.ShowBioTesseraModuleScores(null, null);
            };
            PeptideTicTab.RunInclusionChanged += PeptideTicTab_RunInclusionChanged;
            PeptideTicTab.ClearAllExclusionsRequested += PeptideTicTab_ClearAllExclusionsRequested;
            ForwardExplorerChangesToSession();
            PeptideTicTab.ExportDiagnosticsRequested += PeptideTicTab_ExportDiagnosticsRequested;
            PeptideTicTab.ReclassifyAllRequested += PeptideTicTab_ReclassifyAllRequested;
            PeptideTicTab.ContaminantRatioCutoffChanged += PeptideTicTab_ContaminantRatioCutoffChanged;

            // Subscribe to ProjectBrowser reclassify request
            ProjectBrowserDialog.ReclassifyRequested += ProjectBrowserDialog_ReclassifyRequested;

            // Subscribe to marker-only classification so we can unlock + colour the scatter from the saved results.
            ProjectBrowserDialog.MarkerCellsClassified += ProjectBrowserDialog_MarkerCellsClassified;

            // Subscribe to ProjectBrowser cascade-delete completion so we can reload data
            ProjectBrowserDialog.ConditionDeleted += ProjectBrowserDialog_ConditionDeleted;
            ProjectBrowserDialog.ImportDeleted += ProjectBrowserDialog_ImportDeleted;
            // Deleting a condition or an import holds the window from its backup to its end, so the project cannot change under it.
            ProjectBrowserDialog.ConditionsBrowser.HoldProjectForChange = HoldProjectForChange;
            ProjectBrowserDialog.PlateBrowser.HoldProjectForChange = HoldProjectForChange;

            // What these views keep of the open project goes with it (MainWindow.Session.cs).
            RegisterProjectReset("Protein Groups", MainControlTab.ResetForProjectSwitch);
            RegisterProjectReset("Protein Matrix", ProteinMatrixTab.ResetForProjectSwitch);
            RegisterProjectReset("Export", ExportPLPControl.ResetForProjectSwitch);
            RegisterProjectReset("Project Browser", ProjectBrowserDialog.ResetForProjectSwitch);
            RegisterProjectReset("Cell Plate Viewer", CloseCellPlateViewer);
            RegisterProjectReset("BioTessera", () =>
            {
                ClearBioTesseraMap();
                _bioTesseraAtlasCell = null;
                _bioTesseraNeedsUpdate = true;
            });

            // The Plate Data tab counts each plate's distinct proteins and peptides from the loaded data, and both
            // box plots of identifications per run read their values from it. The plots take plate colors from
            // PlateFilterControl (the single source) and condition colors from the Explorer legend.
            ProjectBrowserDialog.LoadedDataSource = () => MainControlTab.LoadedData;

            // The Conditions tab marks negative controls and previews their background removal on the loaded data;
            // applying them rebuilds the analyses from memory.
            ProjectBrowserDialog.AppliedRemovalSource = () => MainControlTab.BackgroundRemoval;
            ProjectBrowserDialog.NegativeControlsApplied += ProjectBrowserDialog_NegativeControlsApplied;
            ProjectBrowserDialog.PlateColorSource = () => PlateFilterControl.GetPlateColorMapById();
            ProjectBrowserDialog.ConditionColorSource = () => PeptideTicTab.GetBioConditionColorMap();
            ProteinMatrixTab.ConditionColorSource = () => PeptideTicTab.GetBioConditionColorMap();
            MainControlTab.ExclusionReasons = PeptideTicTab.SelectedPointsGridPanel.ExclusionReasons = () => _dataFilterService?.StoredExclusions;

            // Subscribe to Settings changes
            SettingsDialog.SettingsSaved += (s, args) => PeptideTicTab.ApplyConfidenceThresholdFromSettings();
            PeptideTicTab.ConfidenceLabelsChanged += (_, _) => _session?.NotifyChanged(SessionChange.View);

            UpdateWindowTitle();

            // Build the protein-cutoff debounce timer once so rapid slider drags
            // don't accumulate Tick closures.
            _proteinCutoffDebounceTimer = new System.Windows.Threading.DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(ProteinCutoffDebounceDelayMs)
            };
            _proteinCutoffDebounceTimer.Tick += async (s, e) =>
            {
                _proteinCutoffDebounceTimer.Stop();
                await ApplyProteinCutoffAsync(_pendingProteinCutoff);
            };

            // The UPPER cutoff is the same control type driving the same full re-filter, so it needs the same
            // treatment - without it, dragging that spinner fired a complete filter pass per tick.
            _maxProteinCutoffDebounceTimer = new System.Windows.Threading.DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(ProteinCutoffDebounceDelayMs)
            };
            _maxProteinCutoffDebounceTimer.Tick += async (s, e) =>
            {
                _maxProteinCutoffDebounceTimer.Stop();
                await ApplyMaxProteinCutoffAsync(_pendingMaxProteinCutoff);
            };

            // CRITICAL: Ensure loading overlay is hidden on startup
            LoadingOverlay.Hide();

            // Load recent projects
            _ = LoadRecentProjectsUI();

            // Check GO database status
            CheckGoStatus();
        }

        /// <summary>Turns the menu items that work on the open project on or off, all of them together.</summary>
        private void SetProjectMenuItemsEnabled(bool enabled)
        {
            foreach (var item in new[]
                     {
                         ImportPlateMetadataMenuItem, ImportCellenOneRunMenuItem, ImportParquetMenuItem, ImportGeneMatrixMenuItem,
                         ImportFastaMenuItem, ImportOmicProfileMenuItem, EvaluateClassifierMenuItem, ConfidenceMapMenuItem,
                         ClearCellTypeClassificationsMenuItem, EarlierCallsMenuItem, ReloadProjectDataMenuItem, ProjectBrowserMenuItem, ExportPLPMenuItem,
                         ExportAnalysisReportMenuItem, CellViewerMenuItem, ReconcileCellsMenuItem, CloseProjectMenuItem,
                     })
                item.IsEnabled = enabled;
        }

        /// <summary>
        /// Enables/disables every route that can start a project load. The loading overlay sits inside the
        /// content grid and does NOT cover the menu bar, so these have to be turned off explicitly for the
        /// duration of a load.
        /// </summary>
        private void SetProjectEntryPointsEnabled(bool enabled)
        {
            NewProjectMenuItem.IsEnabled = enabled;
            OpenProjectMenuItem.IsEnabled = enabled;
            NewProjectButton.IsEnabled = enabled;
            OpenProjectButton.IsEnabled = enabled;
            RecentProjectsList.IsEnabled = enabled;
        }

        /// <summary>
        /// Refreshes the one-line pipeline strip above the tabs. Best-effort: a failure here must never break
        /// a project load, so the whole body is guarded.
        /// </summary>
        private async Task UpdatePipelineStatusAsync()
        {
            if (!_hasOpenProject)
            {
                PipelineStatusStrip.Visibility = Visibility.Collapsed;
                return;
            }

            try
            {
                int plateCount = _plateService != null
                    ? (await _plateService.GetPlatesAsync())?.Count ?? 0
                    : 0;

                // The runs as loaded: the main tab's current data is the copy the plate bar left, and the strip says totals.
                int runCount = MainControlTab.LoadedData?.RawFileNames.Count ?? 0;

                bool hasReference = MainControlTab.IsTranscriptomicDatabaseLoaded();

                // Prefer the saved table over the in-memory cache: marker-only classification writes straight to
                // raw_file_cell_type_classifications without going through MainControl, so the cache alone would
                // under-report. Counted by the database: the strip needs the number, not the labels and their class
                // scores. Failure here must not cost us the rest of the strip.
                int classifiedCount = _session?.Predictions?.Count ?? 0;
                try
                {
                    if (_projectDatabaseService != null)
                        classifiedCount = await _projectDatabaseService.CountClassifiedRunsAsync();
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"[UpdatePipelineStatusAsync] classification count: {ex}");
                }

                string fastaPath = _projectDatabaseService != null
                    ? await _projectDatabaseService.GetFastaPathAsync()
                    : "";
                bool hasFasta = !string.IsNullOrEmpty(fastaPath) && File.Exists(fastaPath);

                // Name the menu action for each unmet step - the tab names say nothing about the ordering.
                string plates = plateCount > 0
                    ? $"Plates {plateCount}"
                    : "Plates: none (Import ▸ Import Plate Metadata...)";
                string runs = runCount > 0
                    ? $"MS runs {runCount}"
                    : "MS runs: none (Import ▸ Search Results (Orion or DIA-NN)...)";
                string reference = hasReference
                    ? "Reference ✓"
                    : "Reference: none (Import ▸ Omic Profile...)";
                string classified = classifiedCount > 0
                    ? $"Classified {classifiedCount}"
                    : "Classified: none";
                string fasta = hasFasta
                    ? "FASTA ✓"
                    : "FASTA: none (Import ▸ Search Database (FASTA)...)";

                // Build as inlines so an unmet step is CLICKABLE and runs the action it names - telling the user
                // which menu to hunt for is second best when the strip can just do it.
                var normal = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x47, 0x55, 0x69));
                var alert = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xB9, 0x1C, 0x1C));

                PipelineStatusText.Inlines.Clear();
                PipelineStatusText.Foreground = string.IsNullOrEmpty(_partialDataNote) ? normal : alert;

                if (!string.IsNullOrEmpty(_partialDataNote))
                {
                    PipelineStatusText.Inlines.Add(new System.Windows.Documents.Run(_partialDataNote) { Foreground = alert });
                    PipelineStatusText.Inlines.Add(new System.Windows.Documents.Run("     ·     "));
                }
                if (ProteinMatrixTab.ContaminantsNotReadNote is string contaminantsNotRead)
                    PipelineStatusText.Inlines.Add(new System.Windows.Documents.Run(contaminantsNotRead + "     ·     ") { Foreground = alert });

                void AddStep(string label, bool satisfied, RoutedEventHandler action, bool last = false)
                {
                    if (satisfied || action == null)
                    {
                        PipelineStatusText.Inlines.Add(new System.Windows.Documents.Run(label));
                    }
                    else
                    {
                        var link = new System.Windows.Documents.Hyperlink(new System.Windows.Documents.Run(label));
                        // The strip stays in reach of the keyboard while the menu bar is off (see ApplyBusy).
                        link.Click += (s, ev) => { if (!IsBusy) action(s, ev); };
                        PipelineStatusText.Inlines.Add(link);
                    }
                    if (!last) PipelineStatusText.Inlines.Add(new System.Windows.Documents.Run("     ·     "));
                }

                AddStep(plates, plateCount > 0, ImportPlateMetadata_Click);
                AddStep(runs, runCount > 0, ImportParquet_Click);
                AddStep(reference, hasReference, ImportOmicProfile_Click);
                AddStep(classified, classifiedCount > 0, null);
                AddStep(fasta, hasFasta, ImportFasta_Click, last: true);

                PipelineStatusStrip.Visibility = Visibility.Visible;
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[UpdatePipelineStatusAsync] {ex}");
            }
        }

        private void UpdateWindowTitle(string projectName = null)
        {
            string version = ProgramName.Version;

            string name = projectName ?? _currentProjectName;

            // The partial-data marker rides in the title for as long as it holds: once the loaded dataset is a
            // subset of what the project records, every number on screen is a subset number.
            string partial = string.IsNullOrEmpty(_partialDataNote) ? "" : $"  [{_partialDataNote}]";

            if (string.IsNullOrEmpty(name))
            {
                Title = $"SCP Browser v{version}{partial}";
            }
            else
            {
                Title = $"SCP Browser v{version} - {name}{partial}";
            }
        }

        /// <summary>
        /// True while <paramref name="session"/> is the project open in the window. Work started for one project checks
        /// it after each wait, so that nothing it finishes is written into a project opened since.
        /// </summary>
        private bool IsCurrent(ProjectSession? session) => session != null && ReferenceEquals(session, _session);

        // ==================== EXISTING MENU HANDLERS ====================

        private void Exit_Click(object sender, RoutedEventArgs e)
        {
            Close();
        }

        /// <summary>
        /// Refuses to close silently while the project is held for a change (<see cref="HoldProjectForChange"/>): an import,
        /// a condition delete with its backup, a reference import. Ending the process then leaves the project without what
        /// the user believes was written.
        /// </summary>
        protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
        {
            if (_projectChangesHeld > 0)
            {
                var answer = MessageBox.Show(
                    (_cellenOneImportRunning
                        ? "A cellenONE import is still writing to this project.\n\nClosing now leaves the project without the cells and images of that run."
                        : "Work on this project's data is still running (an import, or a delete with its backup).\n\nClosing now can leave it incomplete.")
                    + "\n\nClose anyway?",
                    "Work in progress",
                    MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);

                if (answer != MessageBoxResult.Yes)
                {
                    e.Cancel = true;
                    return;
                }
            }

            base.OnClosing(e);
        }

        /// <summary>Releases what the window holds open: BioTessera with its GO database, and the GO status.</summary>
        protected override void OnClosed(EventArgs e)
        {
            _proteinCutoffDebounceTimer.Stop();
            _maxProteinCutoffDebounceTimer.Stop();
            BioTesseraTab.Dispose();
            _goStatusService?.Dispose();
            base.OnClosed(e);
        }

        /// <summary>
        /// Brings a full-window panel (Settings, the Project Browser, the export panel) in front of the others, so that the
        /// one just asked for is never hidden behind one still open; closing it shows that one again, as it was.
        /// </summary>
        private void BringPanelToFront(UIElement panel)
        {
            foreach (var other in new UIElement[] { SettingsDialog, ProjectBrowserDialog, ExportPLPControl })
                Panel.SetZIndex(other, ReferenceEquals(other, panel) ? 2 : 1);
        }

        private void Settings_Click(object sender, RoutedEventArgs e)
        {
            // Subscribe once. Changing the QC gate in Settings must re-filter the session the user is looking at,
            // not wait for the next project open.
            if (!_settingsCutoffHooked)
            {
                SettingsDialog.ProteinCutoffSaved += Settings_ProteinCutoffSaved;
                _settingsCutoffHooked = true;
            }
            BringPanelToFront(SettingsDialog);
            SettingsDialog.Visibility = Visibility.Visible;
        }

        private bool _settingsCutoffHooked;

        /// <summary>
        /// Applies a protein-cutoff change made in Settings to the open session by driving the Explorer's spinner,
        /// which is the same control the debounced filter pipeline already listens to - so there is exactly one
        /// code path that applies this value, and the two places that display it cannot disagree.
        /// </summary>
        private void Settings_ProteinCutoffSaved(object? sender, int newCutoff)
        {
            if (!_hasOpenProject) return;
            if (MainControlTab.ProteinCutoff == newCutoff) return;
            MainControlTab.ProteinCutoff = newCutoff;
        }

        private async void ProjectBrowser_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                if (!_hasOpenProject)
                    return;

                BringPanelToFront(ProjectBrowserDialog);
                await ProjectBrowserDialog.ShowWithDatabaseAsync(_projectReferenceDatabasePath);
            }
            catch (Exception ex)
            {

                MessageBox.Show($"Error opening project browser:\n\n{ex.Message}", "Error",
                    MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        /// <summary>
        /// Opens the built-in user guide in the default browser. The guide ships next to the executable
        /// (Help\SCPBrowserHelp.html, copied by the build), so it works offline and in a ClickOnce install.
        /// </summary>
        private void UserGuide_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                string helpPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Help", "SCPBrowserHelp.html");

                if (!File.Exists(helpPath))
                {
                    MessageBox.Show(
                        "The user guide could not be found next to the application:\n\n" + helpPath + "\n\n" +
                        "It is also published with the source at github.com/pcarvalho75/SCPBrowser.",
                        "User Guide", MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }

                AppShell.Open(helpPath);
            }
            catch (Exception ex)
            {
                MessageBox.Show("Could not open the user guide:\n\n" + ex.Message,
                    "User Guide", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        /// <summary>
        /// The Help menu's Orion item says Get Orion or Open Orion as the welcome screen's button does, looking again
        /// each time the menu opens.
        /// </summary>
        private void HelpMenu_SubmenuOpened(object sender, RoutedEventArgs e)
        {
            WelcomeOrionButton.Refresh();
            OrionMenuItem.Header = WelcomeOrionButton.OrionInstalled ? "Open _Orion" : "Get _Orion";
            OrionMenuItem.ToolTip = OrionLaunch.Description(WelcomeOrionButton.OrionInstalled);
        }

        private void OrionMenuItem_Click(object sender, RoutedEventArgs e) => OrionLaunch.Open(WelcomeOrionButton.LocalAppData);

        private void About_Click(object sender, RoutedEventArgs e)
        {
            new AboutDialog { Owner = this }.ShowDialog();
        }

        // ==================== TAB CONTROL ====================

        private async void MainTabControl_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            // Only process if this is the MainTabControl (not nested tab controls)
            if (e.Source != MainTabControl)
                return;

            await ReportingFailuresAsync(BioTesseraNotUpdated, RefreshBioTesseraWhenVisibleAsync);
        }

        // ==================== LOADING OVERLAY PROGRESS REPORTER ====================

        private class LoadingOverlayProgressReporter : IProgressReporter
        {
            private readonly LoadingOverlay _loadingOverlay;

            public LoadingOverlayProgressReporter(LoadingOverlay loadingOverlay)
            {
                _loadingOverlay = loadingOverlay;
            }

            public void ReportMessage(string message)
            {
                _loadingOverlay.Dispatcher.InvokeAsync(() =>
                {
                    _loadingOverlay.SetMessage(message);
                }, System.Windows.Threading.DispatcherPriority.Render);
            }

            public void ReportProgress(string progressDetail)
            {
                _loadingOverlay.Dispatcher.InvokeAsync(() =>
                {
                    _loadingOverlay.SetProgress(progressDetail);
                }, System.Windows.Threading.DispatcherPriority.Render);
            }
        }
    }
}
