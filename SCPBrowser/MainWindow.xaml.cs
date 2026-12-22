using Microsoft.Win32;
using SCPBrowser.Models;
using SCPBrowser.Services;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using BioTessera.Core.Models;
using BioTessera.Core.Analysis;
using BioTessera.Core.Enums;
using BioTesseraSettings = BioTessera.BioTesseraSettings;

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
        // The GO terms of the map's proteins, in the species BioTessera is set to (see RefreshMapGoTerms).
        private readonly GoTermResolver _goTermResolver = new();
        // The GO database as this window last read it (GoTermResolver.DatabaseStamp).
        private string _goDatabaseStamp = "";
        private string? _goTermFailureTold;
        private BioTessera.GO.GoStatusService _goStatusService;
        private bool _bioTesseraNeedsUpdate = false;
        private bool _bioTesseraRefreshing;
        private string? _bioTesseraAtlasCell;
        private ViewMode? _bioTesseraModeBeforeLasso;
        private readonly BioTesseraSettings _defaultBioTesseraSettings;
        private readonly SemaphoreSlim _bioTesseraSettingsGate = new(1, 1);
        private System.Windows.Threading.DispatcherTimer _proteinCutoffDebounceTimer;
        private const int ProteinCutoffDebounceDelayMs = 300;
        private const string SETTING_PROTEIN_CUTOFF = "ProteinCutoff";
        private const string SETTING_UPPER_PROTEIN_CUTOFF = "UpperProteinCutoff";
        private DataFilterService _dataFilterService => _session?.Filters;
        private int _pendingProteinCutoff;
        private System.Windows.Threading.DispatcherTimer _maxProteinCutoffDebounceTimer;
        private int _pendingMaxProteinCutoff;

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

        // ==================== PROJECT MANAGEMENT ====================


        private async void NewProject_Click(object sender, RoutedEventArgs e)
        {
            var dialog = new NewProjectDialog
            {
                Owner = this
            };

            if (dialog.ShowDialog() == true)
            {
                try
                {
                    string projectDbPath = Path.Combine(dialog.ProjectLocation, "project.db");
                    await OpenProjectAsync(projectDbPath);
                    if (!_hasOpenProject || !string.Equals(_currentProjectPath, projectDbPath, StringComparison.OrdinalIgnoreCase))
                        return;

                    MessageBox.Show(
                        $"Project '{dialog.ProjectName}' created successfully!",
                        "Project Created",
                        MessageBoxButton.OK,
                        MessageBoxImage.Information);
                }
                catch (Exception ex)
                {
                    MessageBox.Show(
                        $"Error opening project:\n\n{ex.Message}",
                        "Error",
                        MessageBoxButton.OK,
                        MessageBoxImage.Error);
                }
            }
        }

        private async void OpenProject_Click(object sender, RoutedEventArgs e)
        {
            var dialog = new OpenFileDialog
            {
                Filter = "Project Database (project.db)|project.db|All Database Files (*.db)|*.db",
                Title = "Open SCP Browser Project"
            };

            if (FilePicker.Show(dialog))
            {
                await OpenProjectAsync(dialog.FileName);
            }
        }

        private async Task OpenProjectAsync(string projectDbPath)
        {
            // A change to the open project's data (a condition delete and its backup) must end on that project.
            if (RefuseWhileProjectChangeHeld("open another project"))
                return;

            // A load in flight owns every service field; a second one would overwrite them mid-flight and the
            // two loads would then cross-write each other's project database.
            if (_projectLoadInProgress)
            {
                MessageBox.Show(
                    "A project is still loading. Please wait for it to finish before opening another one.",
                    "Project Loading",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
                return;
            }

            _projectLoadInProgress = true;
            BeginBusy();
            using var perf = PerfLog.Stage("open", $"project={projectDbPath}");

            try
            {
                LoadingOverlay.SetMessage("Opening Project");
                LoadingOverlay.SetProgress("Loading project information...");
                LoadingOverlay.Show();

                // Allow UI to render the overlay
                await Task.Delay(50);

                // Another program's database, or no file: refused before the open project is let go and before any step
                // below adds this program's tables to the file.
                if (await ProjectDatabaseService.RefusalAsync(projectDbPath) is string refusal)
                {
                    LoadingOverlay.Hide();
                    MessageBox.Show(refusal, "Not a Project", MessageBoxButton.OK, MessageBoxImage.Error);
                    return;
                }

                // Detach the previous project's handlers BEFORE its services are replaced below.
                // PlateFilterControl and MainControlTab are XAML-declared singletons that survive a project
                // switch and no open path calls CloseProject(), so without this the delegates accumulate and
                // every later filter action runs once per project ever opened.
                UnsubscribeProjectEvents();

                // The views clear what they kept of the previous project, then its session (path, services, filters)
                // is dropped here, all at once.
                if (_session != null)
                {
                    ResetViewsForProjectSwitch();
                    DatabaseServiceBase.ReleaseFile(_session.ProjectPath);
                }
                _session = new ProjectSession(projectDbPath);
                // Let the global crash handler name and log beside the project that was actually open;
                // without this a crash in an OPENED project logs to LocalAppData and reports "none open".
                App.CurrentProjectPath = projectDbPath;

                // Run service initialization and database work on background thread
                ProjectInfo projectInfo = null;
                List<string> allImportedFiles = null;

                await Task.Run(async () =>
                {
                    // Ensure new tables exist (migration for existing projects)
                    await _projectDatabaseService.EnsureCellTypeClassificationsTableExistsAsync();

                    await _projectDatabaseService.EnsureExcludedRunsTableExistsAsync();
                    await _projectDatabaseService.EnsureCellenOneTablesExistAsync();

                    // Load project info
                    projectInfo = await _projectDatabaseService.GetProjectInfoAsync();

                    // Get ALL imported files
                    allImportedFiles = await _parquetService.GetAllImportedParquetFilesAsync();
                });

                if (projectInfo == null)
                {
                    throw new Exception("Invalid project database. Project information not found.");
                }

                _hasOpenProject = true;


                // Update UI (must be on UI thread)
                WelcomeScreen.Visibility = Visibility.Collapsed;
                MainTabControl.Visibility = Visibility.Visible;
                SetProjectMenuItemsEnabled(true);   // in reach once the load ends: the menu bar is off until then

                // Load and show plate filter control
                LoadingOverlay.SetProgress("Loading plates...");
                await PlateFilterControl.LoadPlatesAsync(projectDbPath, opening: true);
                PeptideTicTab.SetPlateColorMap(PlateFilterControl.GetPlateColorMap());
                MainControlTab.SetPlateColorMap(PlateFilterControl.GetPlateColorMapById());
                await _dataFilterService.LoadPlateMappingAsync(_parquetService, _plateService);
                // The runs the project excludes leave every filter pass from the first one on.
                await _dataFilterService.LoadStoredExclusionsAsync(_projectDatabaseService);
                PlateFilterControl.Visibility = Visibility.Visible;


                // Subscribe to events (the matching -= pass ran before the services were replaced above)
                PlateFilterControl.PlateSelectionChanged += PlateFilterControl_PlateSelectionChanged;
                PlateFilterControl.PlateColorChanged += PlateFilterControl_PlateColorChanged;
                MainControlTab.ProteinCutoffChanged += MainControlTab_ProteinCutoffChanged;
                MainControlTab.MaxProteinCutoffChanged += MainControlTab_MaxProteinCutoffChanged;
                MainControlTab.RunExcludeRequested += MainControlTab_RunExcludeRequested;
                MainControlTab.RunRestoreRequested += MainControlTab_RunRestoreRequested;
                MainControlTab.ClearExclusionsRequested += MainControlTab_ClearExclusionsRequested;
                _dataFilterService.FilteredDataChanged += DataFilterService_FilteredDataChanged;

                // Load saved protein cutoff
                var savedCutoff = await _projectDatabaseService.GetSettingAsync(SETTING_PROTEIN_CUTOFF);
                if (int.TryParse(savedCutoff ?? DataFilterService.DefaultProteinCutoff.ToString(), out int cutoffValue))
                {
                    MainControlTab.ProteinCutoff = cutoffValue;
                    _dataFilterService.ProteinCutoff = cutoffValue;
                }

                // Load saved upper protein cutoff
                var savedUpperCutoff = await _projectDatabaseService.GetSettingAsync(SETTING_UPPER_PROTEIN_CUTOFF);
                if (int.TryParse(savedUpperCutoff ?? DataFilterService.NoUpperProteinCutoff.ToString(), out int upperCutoffValue))
                {
                    MainControlTab.MaxProteinCutoff = upperCutoffValue;
                    _dataFilterService.UpperProteinCutoff = upperCutoffValue;
                }

                _currentProjectName = projectInfo.ProjectName;
                UpdateWindowTitle(projectInfo.ProjectName);

                // Find and load ALL imported parquet files
                LoadingOverlay.SetProgress("Finding associated data...");

                var (parquetPaths, expectedImportCount) = await ResolveAndReportImportsAsync("Opening Project", allImportedFiles);
                LoadingOverlay.SetProgress(expectedImportCount == 0 ? "No data imported yet. Please import search results."
                    : parquetPaths.Count > 0 ? $"Loading data from {CountText.Of(parquetPaths.Count, "file")}..."
                    : "No data files could be loaded.");

                // Load data into MainControlTab
                // This will trigger the DataLoaded event which populates other tabs
                await RestoreBioTesseraSettingsAsync(_projectDatabaseService);
                var load = await LoadProjectDataAsync(parquetPaths, expectedImportCount - parquetPaths.Count);

                LoadingOverlay.Hide();
                // A data file that cannot be read leaves the project open with no data shown, so that its import can be
                // deleted or replaced from it.
                if (load.Outcome == DataLoadOutcome.Failed)
                    MessageBox.Show($"Error reading file: {load.Error}", "Error", MessageBoxButton.OK, MessageBoxImage.Error);

                await UpdatePipelineStatusAsync();


                // A scripted run opens copies made for the run; they do not belong in the user's recent projects.
                if (!IsScripted)
                    AddToRecentProjects(projectDbPath);

                // Seed per-project settings from global defaults if not yet present
                await SeedProjectSettingsAsync(_projectDatabaseService);

                SettingsDialog.SetDatabaseService(_projectDatabaseService);
            }
            catch (Exception ex)
            {
                LoadingOverlay.Hide();
                CloseProject();
                MessageBox.Show(
                    $"Error opening project:\n\n{ex.Message}",
                    "Error",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
            }
            finally
            {
                _projectLoadInProgress = false;
                EndBusy();
            }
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
        /// Detaches the handlers wired in OpenProjectAsync. PlateFilterControl and MainControlTab are
        /// XAML-declared singletons that outlive a project, so this must run before the next += pass.
        /// </summary>
        private void UnsubscribeProjectEvents()
        {
            PlateFilterControl.PlateSelectionChanged -= PlateFilterControl_PlateSelectionChanged;
            PlateFilterControl.PlateColorChanged -= PlateFilterControl_PlateColorChanged;
            MainControlTab.ProteinCutoffChanged -= MainControlTab_ProteinCutoffChanged;
            MainControlTab.MaxProteinCutoffChanged -= MainControlTab_MaxProteinCutoffChanged;
            MainControlTab.RunExcludeRequested -= MainControlTab_RunExcludeRequested;
            MainControlTab.RunRestoreRequested -= MainControlTab_RunRestoreRequested;
            MainControlTab.ClearExclusionsRequested -= MainControlTab_ClearExclusionsRequested;
            if (_dataFilterService != null)
                _dataFilterService.FilteredDataChanged -= DataFilterService_FilteredDataChanged;
        }

        /// <summary>
        /// Resolves the import filenames recorded in the project database to paths under the project's
        /// imports folder, and reports which of them are not on disk. Only the pure filename component is
        /// used so a stored absolute path or ".." segment cannot escape the imports folder.
        /// </summary>
        private async Task<(List<string> Paths, List<string> Missing)> ResolveImportPathsAsync(
            List<string> importedFileNames, string projectDirectory)
        {
            var paths = new List<string>();
            var missing = new List<string>();

            if (importedFileNames == null)
                return (paths, missing);

            foreach (var fileName in importedFileNames)
            {
                string safeName = Path.GetFileName(fileName ?? string.Empty);
                if (string.IsNullOrEmpty(safeName))
                {
                    System.Diagnostics.Debug.WriteLine($"[ResolveImportPaths] Invalid imported filename: '{fileName}'");
                    missing.Add(string.IsNullOrWhiteSpace(fileName) ? "(blank filename in database)" : fileName);
                    continue;
                }

                string importPath = Path.Combine(projectDirectory, "imports", safeName);
                if (await _importFileExistsAsync(importPath))
                    paths.Add(importPath);
                else
                    missing.Add(safeName);
            }

            return (paths, missing);
        }

        // A test can hold a file lookup while the window opens another project.
        private Func<string, Task<bool>> _importFileExistsAsync = path => Task.Run(() => File.Exists(path));

        /// <summary>
        /// The one way every route that reads the project's imports finds them: the project open, the reload, the refresh
        /// after an import, and the coverage panel. It resolves the imports the database lists (<paramref name="recorded"/>
        /// when the caller has already read them) to files under the project's imports folder and, unless
        /// <paramref name="report"/> is false, reports those not on disk (<see cref="ReportMissingImports"/>), with the
        /// wait screen taken down while the user answers and put back under <paramref name="overlayTitle"/>.
        /// Returns the files found and how many the project lists.
        /// </summary>
        private async Task<(List<string> Paths, int Expected)> ResolveAndReportImportsAsync(string overlayTitle,
            List<string>? recorded = null, bool report = true, bool clearNoteIfNoImports = true)
        {
            recorded ??= await _parquetService.GetAllImportedParquetFilesAsync();
            int expected = recorded?.Count ?? 0;
            if (expected == 0)
            {
                if (report && clearNoteIfNoImports)
                    ReportMissingImports(null, 0, 0);
                return (new List<string>(), 0);
            }

            var resolved = await ResolveImportPathsAsync(recorded, Path.GetDirectoryName(_currentProjectPath));
            if (report)
            {
                // Don't leave the wait screen up underneath a modal the user has to answer.
                if (resolved.Missing.Count > 0)
                    LoadingOverlay.Hide();
                ReportMissingImports(resolved.Missing, expected, resolved.Paths.Count);
                if (resolved.Missing.Count > 0)
                {
                    LoadingOverlay.SetMessage(overlayTitle);
                    LoadingOverlay.Show();
                }
            }
            return (resolved.Paths, expected);
        }

        /// <summary>
        /// After an import (a report or a gene matrix) has been written: reads the plates and every import of the project
        /// again and loads them, through <see cref="ResolveAndReportImportsAsync"/>. A failure is shown, never thrown: the
        /// import itself is already stored.
        /// </summary>
        private async Task RefreshAfterImportAsync()
        {
            using var hold = HoldProjectForChange();
            try
            {
                LoadingOverlay.SetMessage("Refreshing Data");
                LoadingOverlay.SetProgress("Reloading plates...");
                LoadingOverlay.Show();

                await PlateFilterControl.LoadPlatesAsync(_currentProjectPath);
                PeptideTicTab.SetPlateColorMap(PlateFilterControl.GetPlateColorMap());
                MainControlTab.SetPlateColorMap(PlateFilterControl.GetPlateColorMapById());

                // Same rule as project open: a shortened list must never pass for the whole project.
                var (paths, expected) = await ResolveAndReportImportsAsync("Refreshing Data", clearNoteIfNoImports: false);
                if (expected > 0)
                {
                    if (paths.Count > 0)
                    {
                        // The user brought these runs in, so those without a call get one; the stored calls stay as they are.
                        if (_session != null)
                            _session.ClassifyNewRuns = true;
                        LoadingOverlay.SetProgress($"Loading {CountText.Of(paths.Count, "import")}...");
                        ThrowIfLoadFailed(await LoadProjectDataAsync(paths));
                    }
                    else
                        ShowNoProjectData();   // no data file is on disk: nothing of the earlier load stays on screen
                }

                LoadingOverlay.Hide();
                await UpdatePipelineStatusAsync();
            }
            catch (Exception ex)
            {
                LoadingOverlay.Hide();
                MessageBox.Show(
                    $"Data imported but error refreshing display:\n\n{ex.Message}\n\nTry closing and reopening the project.",
                    "Refresh Error",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
            }
            finally
            {
                if (_session != null)
                    _session.ClassifyNewRuns = false;
            }
        }

        /// <summary>
        /// Records, and tells the user about, imports the database lists but that are not on disk.
        /// Everything downstream - run counts, protein counts, PCA, HVP, classification, exports - is computed
        /// on whatever survived, so a silently shortened list presents a subset as the complete project.
        /// The message names the files and the folder: "please re-import" on its own sends the user to import
        /// files that are already registered, which renames and duplicates them into a worse state.
        /// </summary>
        private void ReportMissingImports(List<string> missing, int expectedCount, int loadedCount)
        {
            _missingImports = missing?.ToList() ?? new List<string>();
            _partialDataNote = (missing != null && missing.Count > 0)
                ? $"PARTIAL DATA ({loadedCount} of {expectedCount} imports)"
                : null;
            UpdateWindowTitle();

            if (missing == null || missing.Count == 0)
                return;

            string importsFolder = Path.Combine(
                Path.GetDirectoryName(_currentProjectPath) ?? string.Empty, "imports");

            const int maxListed = 15;
            string list = string.Join(Environment.NewLine, missing.Take(maxListed).Select(m => "    " + m));
            if (missing.Count > maxListed)
                list += Environment.NewLine + $"    ... and {missing.Count - maxListed} more";

            string headline = loadedCount > 0
                ? $"{missing.Count} of the {expectedCount} imports recorded in this project were not found on disk, " +
                  $"so only {loadedCount} were loaded.\n\n" +
                  $"EVERY count, figure and export from here on reflects those {loadedCount} imports only."
                : $"None of the {expectedCount} imports recorded in this project were found on disk, " +
                  "so no data could be loaded.";

            var answer = MessageBox.Show(
                headline + "\n\nExpected in:\n" + importsFolder + "\n\nMissing:\n" + list +
                "\n\nA moved or renamed project folder is the usual cause; putting the files back is the fix. " +
                "Re-importing them would register a second copy.\n\nOpen the imports folder now?",
                loadedCount > 0 ? "Partial Data - Imports Missing" : "Data Files Missing",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning);

            if (answer != MessageBoxResult.Yes)
                return;

            try
            {
                // The folder itself may be gone too, and Explorer throws on a path that does not exist.
                if (Directory.Exists(importsFolder))
                {
                    AppShell.Open(importsFolder);
                }
                else
                {
                    MessageBox.Show(
                        $"The imports folder does not exist either:\n\n{importsFolder}",
                        "Folder Not Found", MessageBoxButton.OK, MessageBoxImage.Warning);
                }
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Could not open the folder:\n\n{ex.Message}", "Open Folder",
                    MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        /// <summary>
        /// Records, and tells the user about, runs the project registers that the files just read do not hold (another
        /// file of the same name took the place of theirs): no count, figure or export includes them, so the load is a
        /// partial one as it is when an import's file is missing.
        /// </summary>
        private void ReportRunsNotInTheirFiles(IReadOnlyList<RegisteredRuns.RunNotInItsFile> runs)
        {
            if (runs.Count == 0)
                return;
            string note = $"{runs.Count} registered {(runs.Count == 1 ? "run is" : "runs are")} not in the import files";
            _partialDataNote = string.IsNullOrEmpty(_partialDataNote) ? $"PARTIAL DATA ({note})" : $"{_partialDataNote}; {note}";
            UpdateWindowTitle();

            const int maxListed = 15;
            string list = string.Join(Environment.NewLine, runs.Take(maxListed).Select(r => $"    {r.Run}  (import {r.File})"));
            if (runs.Count > maxListed)
                list += Environment.NewLine + $"    ... and {runs.Count - maxListed} more";
            LoadingOverlay.Hide();   // not left up under a message the user has to answer
            MessageBox.Show(
                $"{runs.Count} {(runs.Count == 1 ? "run" : "runs")} of this project could not be loaded: the file of their import " +
                $"was read, but it does not hold them.\n\n{list}\n\n" +
                "EVERY count, figure and export from here on leaves them out. The usual cause is another file with the same name " +
                "in the project's imports folder. Putting the right file back and reloading the project brings the runs back.",
                "Partial Data - Runs Not Found",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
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

        private async void DataFilterService_FilteredDataChanged(object? sender, EventArgs e)
        {
            var session = _session;
            try
            {
                if (!_hasOpenProject) return;
                // Capture services up-front so a mid-flight CloseProject that nulls
                // them doesn't NPE us further down.
                var filterService = _dataFilterService;
                var parquetService = _parquetService;
                if (filterService == null || parquetService == null) return;

                RefreshAllTabsWithFilteredData();

                // Re-check after the await: project may have been closed while we
                // were suspended.
                if (!_hasOpenProject) return;
            }
            catch (Exception ex)
            {
                ReportFailure(session, "The views could not be brought up to date after a change of the filters, so some of them " +
                    "still show the data from before it. File, Reload Project Data reads everything again.", ex);
            }
        }

        private void MainControlTab_ProteinCutoffChanged(object? sender, int newCutoff)
        {
            // Use debouncing to avoid excessive filter operations when dragging slider.
            // Timer and Tick handler are wired once in the constructor; here we just
            // update the pending value and restart the timer.
            _pendingProteinCutoff = newCutoff;
            _proteinCutoffDebounceTimer?.Stop();
            _proteinCutoffDebounceTimer?.Start();
        }

        private async Task ApplyProteinCutoffAsync(int newCutoff)
        {
            if (!_hasOpenProject) return;
            try
            {
                // One wait screen with the other filter paths, for the save and the pass: a pass of the upper cutoff that
                // overlaps this one keeps it up until both end. Restoring the saved cutoff at project open fires this from
                // the debounce timer in the middle of the load, whose wait screen is already up (and held): the shared
                // screen leaves its title and progress alone.
                await WithFilterWaitScreenAsync("Applying Filter", "Filtering by protein count...", async () =>
                {
                    // Allow UI to render the overlay
                    await Task.Delay(50);

                    // Save to database
                    if (_projectDatabaseService != null)
                    {
                        await _projectDatabaseService.SetSettingAsync(SETTING_PROTEIN_CUTOFF, newCutoff.ToString());
                    }

                    // Apply filters via service. A load in progress runs its own one pass with the cutoffs the controls
                    // show; this one would be a second.
                    if (_dataFilterService.OriginalData != null && !IsLoadingProjectData)
                    {
                        _dataFilterService.ProteinCutoff = newCutoff;
                        await _dataFilterService.ApplyFiltersAsync(_parquetService);
                    }
                });
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[ApplyProteinCutoffAsync] {ex}");
                MessageBox.Show($"Error applying protein cutoff:\n\n{ex.Message}", "Error",
                    MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private void MainControlTab_MaxProteinCutoffChanged(object? sender, int newUpperCutoff)
        {
            // Debounced for the same reason as the lower cutoff: each change triggers a full re-filter.
            _pendingMaxProteinCutoff = newUpperCutoff;
            _maxProteinCutoffDebounceTimer?.Stop();
            _maxProteinCutoffDebounceTimer?.Start();
        }

        private async Task ApplyMaxProteinCutoffAsync(int newUpperCutoff)
        {
            // A debounced pass can land after the project was closed, so re-check rather than assume.
            if (!_hasOpenProject || _dataFilterService == null) return;
            try
            {
                if (_projectDatabaseService != null)
                {
                    await _projectDatabaseService.SetSettingAsync(SETTING_UPPER_PROTEIN_CUTOFF, newUpperCutoff.ToString());
                }

                // A load in progress runs its own one pass with the cutoffs the controls show; this one would be a second.
                if (!IsLoadingProjectData)
                {
                    _dataFilterService.UpperProteinCutoff = newUpperCutoff;
                    await ApplyFiltersWithWaitScreenAsync(_dataFilterService, _parquetService, "the upper protein cutoff");
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[ApplyMaxProteinCutoffAsync] {ex}");
                MessageBox.Show($"Error applying upper protein cutoff:\n\n{ex.Message}", "Error",
                    MessageBoxButton.OK, MessageBoxImage.Error);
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

        private async void PlateFilterControl_PlateSelectionChanged(object? sender, PlateSelectionChangedEventArgs e)
        {
            try
            {
                if (!_hasOpenProject) return;


                if (_dataFilterService?.OriginalData == null)
                {

                    return;
                }

                _dataFilterService.SelectedPlateIds = e.SelectedPlateIds;
                await ApplyFiltersWithWaitScreenAsync(_dataFilterService, _parquetService, "the plate bar");
            }
            catch (Exception ex)
            {

                await Dispatcher.InvokeAsync(() =>
                {
                    MessageBox.Show($"Error filtering data:\n\n{ex.Message}", "Error",
                        MessageBoxButton.OK, MessageBoxImage.Error);
                });
            }
        }

        private async void PlateFilterControl_PlateColorChanged(object? sender, PlateColorChangedEventArgs e) =>
            await ReportingFailuresAsync("The new plate colours could not be shown everywhere, or not be saved with the project.",
                () => SpreadPlateColorsAsync(e));

        private async Task SpreadPlateColorsAsync(PlateColorChangedEventArgs e)
        {
            if (!_hasOpenProject) return;



            // Propagate updated color map to PeptideTicControl and refresh its chart (drawn at once; its save ends below)
            var explorerColoursSaved = PeptideTicTab.UpdatePlateColors(e.FullColorMap);

            // Propagate updated color map to histogram/distribution via MainControl
            MainControlTab.SetPlateColorMap(PlateFilterControl.GetPlateColorMapById());

            RedrawProteinGroupsCharts();
            await explorerColoursSaved;
        }

        /// <summary>Draws the histogram and the distribution of the Protein Groups tab again, with the plate colours and names set now.</summary>
        private void RedrawProteinGroupsCharts()
        {
            if (_dataFilterService?.FilteredData == null)
                return;
            var dataForBarChart = _dataFilterService.PlateFilteredData ?? _dataFilterService.FilteredData;
            MainControlTab.UpdateChart(dataForBarChart, _dataFilterService.RawFileToPlateId, _dataFilterService.PlateIdToName);
        }

        /// <summary>Gives every tab the result of the last filter pass.</summary>
        private void RefreshAllTabsWithFilteredData()
        {
            if (!_hasOpenProject || _dataFilterService?.FilteredData == null)
                return;

            // Bar chart shows plate-filtered data (all bars) with visual cutoff
            MainControlTab.SetExcludedRuns(_dataFilterService.ExcludedRuns);
            MainControlTab.SetContaminantExclusions(_dataFilterService.ContaminantRatioExcludedRuns, _dataFilterService.ContaminantRatioCutoff);
            RedrawProteinGroupsCharts();

            // Pass HVP results to PeptideTicTab before updating chart
            PeptideTicTab.SetHvpResults(_dataFilterService.HvpResults);

            // Pass plate mapping for batch effect correction (plate = batch)
            PeptideTicTab.SetPlateMapping(_dataFilterService.RawFileToPlateId, _dataFilterService.PlateIdToName);

            // PeptideTicTab gets protein-cutoff-filtered data (broader) so Explorer scatter
            // can show contaminant-excluded runs as grey dots.
            // PCA/UMAP will skip excluded runs via ContaminantRatioExcludedRuns in ScatterPlotOptions.
            var dataForExplorer = _dataFilterService.ProteinCutoffFilteredData ?? _dataFilterService.FilteredData;
            PeptideTicTab.SetContaminantRatioExcludedRuns(_dataFilterService.ContaminantRatioExcludedRuns);
            PeptideTicTab.SetExcludedRuns(_dataFilterService.StoredExclusions);
            PeptideTicTab.UpdateChart(dataForExplorer, clearSelections: false);

            _bioTesseraNeedsUpdate = true;
        }

        /// <summary>
        /// Takes the proteins out of the BioTessera tab, which blanks its map with them, so that it holds nothing of other
        /// data than the data shown.
        /// </summary>
        private void ClearBioTesseraMap() => BioTesseraTab.LoadProteins(new List<Protein>());

        private async Task UpdateBioTesseraTabAsync()
        {
            // This runs because the user clicked the BioTessera tab. Every exit below used to be silent, so a
            // blank panel was indistinguishable from a failure - say which of the three reasons it is.
            var data = _dataFilterService?.FilteredData ?? _dataFilterService?.OriginalData;

            if (data == null)
            {
                ClearBioTesseraMap();
                MessageBox.Show(
                    "There is no data to map yet. Import search results first (Import ▸ Search Results (Orion or DIA-NN)...).",
                    "BioTessera", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            try
            {
                // Get selected runs from PeptideTicTab (null means all runs)
                var selectedRuns = PeptideTicTab.GetSelectedRunNames();
                bool hasLasso = PeptideTicTab.HasBioTesseraLasso;
                var project = _dataFilterService?.OriginalData ?? data;
                var populations = PeptideTicTab.GetBioTesseraPopulations();

                List<Protein> proteins;
                IReadOnlyList<RunMetadata> runs;
                if (hasLasso)
                {
                    var comparison = ProteomicsDataConverter.ConvertLassoComparison(project, data, selectedRuns ?? [],
                        PeptideTicTab.BioTesseraExcludedRuns, populations);
                    if (comparison is not { } cohorts)
                    {
                        ClearBioTesseraMap();
                        MessageBox.Show("The lasso comparison needs measured proteins in both the selected cells and the other included project cells.",
                            "BioTessera", MessageBoxButton.OK, MessageBoxImage.Information);
                        return;
                    }
                    (proteins, runs) = cohorts;
                }
                else
                {
                    RestoreModeAfterLasso();
                    proteins = ProteomicsDataConverter.Convert(data, selectedRuns);
                    runs = ProteomicsDataConverter.GetRunMetadata(data, populations, selectedRuns);
                }

                if (proteins.Count == 0)
                {
                    ClearBioTesseraMap();
                    MessageBox.Show(
                        selectedRuns is { Count: 0 }
                            ? "No run is selected in the Explorer, so there is nothing to map. Tick a class in its legend and try again."
                            : selectedRuns != null
                            ? (selectedRuns.Count == 1 ? "The selected run contributed no proteins. "
                                : $"None of the {selectedRuns.Count} selected runs contributed any proteins. ") +
                              "Widen the Explorer selection or relax the filters and try again."
                            : "The current filters leave no proteins to map. Relax the protein-count cutoff or the " +
                              "plate filter and try again.",
                        "BioTessera", MessageBoxButton.OK, MessageBoxImage.Information);
                    return;
                }

                if (hasLasso)
                {
                    var settings = BioTesseraTab.CaptureSettings();
                    _bioTesseraModeBeforeLasso ??= settings.Mode;
                    if (settings.Mode != ViewMode.Differential)
                        BioTesseraTab.ApplySettings(settings with { Mode = ViewMode.Differential });
                }

                // The terms are read after the proteins are handed over: that settles the species (one no longer installed
                // is replaced), and the map is only drawn below.
                BioTesseraTab.LoadProteins(proteins);
                _goTermResolver.ResolveGoTerms(proteins, BioTesseraTab.SelectedTaxonId);
                BioTesseraTab.Engine.SetRunMetadata(runs);
                await BioTesseraTab.GenerateAsync();
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[BioTessera load/generate] {ex}");
                MessageBox.Show(
                    $"The BioTessera map could not be generated:\n\n{ex.Message}",
                    "BioTessera", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        private void RestoreModeAfterLasso()
        {
            if (_bioTesseraModeBeforeLasso is not { } mode)
                return;

            _bioTesseraModeBeforeLasso = null;
            BioTesseraTab.ApplySettings(BioTesseraTab.CaptureSettings() with { Mode = mode });
        }

        private async Task RestoreBioTesseraSettingsAsync(ProjectDatabaseService database)
        {
            _bioTesseraModeBeforeLasso = null;
            _bioTesseraAtlasCell = null;
            await _bioTesseraSettingsGate.WaitAsync();
            try
            {
                var saved = await database.LoadBioTesseraSettingsAsync();
                BioTesseraTab.ApplySettings(saved ?? _defaultBioTesseraSettings);
            }
            catch (Exception ex) when (ex is JsonException or ArgumentOutOfRangeException)
            {
                System.Diagnostics.Trace.TraceWarning($"Could not restore BioTessera settings: {ex.Message}");
                BioTesseraTab.ApplySettings(_defaultBioTesseraSettings);
            }
            finally
            {
                _bioTesseraSettingsGate.Release();
            }
        }

        private void BioTesseraViewer_CellSelected(object? sender, VoronoiCell? cell)
        {
            var cluster = cell?.Node;
            if (cluster == null)
            {
                PeptideTicTab.ShowBioTesseraModuleScores(null, null);
                return;
            }

            while (cluster.Level > 2 && cluster.Parent != null)
                cluster = cluster.Parent;

            PeptideTicTab.ShowBioTesseraModuleScores(cluster.Name, BioTesseraTab.Engine.GetModuleScores(cluster));
        }

        /// <summary>
        /// Gives the proteins BioTessera holds the GO terms of the species it is set to now, from the GO database as it is
        /// now; does nothing when they have them. BioTessera redraws its map itself after a change of species.
        /// </summary>
        private void RefreshMapGoTerms()
        {
            var proteins = BioTesseraTab.Engine.LoadedProteins;
            int species = BioTesseraTab.SelectedTaxonId;
            if (proteins.Count == 0 || _goTermResolver.IsCurrentFor(species))
                return;
            try
            {
                _goTermResolver.ResolveGoTerms(proteins, species);
                _goTermFailureTold = null;
            }
            catch (Exception ex)
            {
                // Never the terms of another species: without its own, a protein is left out of the map. Said once, as
                // every further change of a setting tries again.
                foreach (var protein in proteins)
                    protein.GoTerms = new List<string>();
                string failure = $"{species}|{ex.Message}";
                if (failure == _goTermFailureTold)
                    return;
                _goTermFailureTold = failure;
                MessageBox.Show(
                    $"The GO terms of the species chosen could not be read, so proteins matched by their gene name are left out of the map:\n\n{ex.Message}",
                    "BioTessera", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        private async void BioTesseraTab_SettingsChanged(object? sender, EventArgs e)
        {
            RefreshMapGoTerms();
            if (_projectLoadInProgress || !_hasOpenProject || _projectDatabaseService is not { } database)
                return;

            var settings = BioTesseraTab.CaptureSettings();
            if (_bioTesseraModeBeforeLasso is { } mode)
                settings = settings with { Mode = mode };
            await _bioTesseraSettingsGate.WaitAsync();
            try
            {
                await database.SaveBioTesseraSettingsAsync(settings);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Trace.TraceWarning($"Could not save BioTessera settings: {ex.Message}");
            }
            finally
            {
                _bioTesseraSettingsGate.Release();
            }
        }

        private long _coverageRequest;

        /// <summary>
        /// Initializes the protein coverage panel with FASTA path, parquet paths, and annotations.
        /// </summary>
        private async Task InitializeProteinCoverageAsync()
        {
            var session = _session;
            if (session == null)
                return;

            // A background file check can finish after another coverage request or project open.
            long request = ++_coverageRequest;
            bool StillCurrent() => request == _coverageRequest && IsCurrent(session);
            try
            {
                string fastaPath = await session.Database.GetFastaPathAsync();
                if (!StillCurrent())
                    return;

                if (string.IsNullOrEmpty(fastaPath) || !System.IO.File.Exists(fastaPath))
                {
                    // Returning silently left the panel showing "Select a protein and click Load" over an empty
                    // dropdown, with nothing anywhere naming the prerequisite. State it in the placeholder.
                    SetProteinCoveragePlaceholder(string.IsNullOrEmpty(fastaPath)
                        ? "Protein coverage needs the search database.\nUse Import ▸ Search Database (FASTA)... to load one."
                        : "The search database recorded for this project is no longer on disk:\n" + fastaPath +
                          "\nRe-import it with Import ▸ Search Database (FASTA)...");
                    return;
                }

                // A previous project (or a previous state of this one) may have left the no-FASTA notice up.
                SetProteinCoveragePlaceholder("Select a protein and click Load to view sequence coverage.");

                // Coverage uses the same path rules as the load and leaves missing-file reporting to the load.
                var (parquetPaths, _) = await ResolveAndReportImportsAsync("", report: false);
                if (!StillCurrent())
                    return;

                var fastaService = new FastaParserService(session.ProjectPath);
                var annotations = await fastaService.GetAllAnnotationsAsync();

                if (StillCurrent())
                    PeptideTicTab.InitializeProteinCoverage(fastaPath, parquetPaths, annotations, session.ProjectPath);


            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[InitializeProteinCoverageAsync] {ex}");
                if (StillCurrent())
                    SetProteinCoveragePlaceholder("Protein coverage could not be initialised:\n" + ex.Message);
            }
        }

        /// <summary>
        /// Sets the Protein Coverage tab's placeholder line. The panel exposes no API for this, and the
        /// placeholder is the only surface the user sees when the panel was never initialised.
        /// </summary>
        private void SetProteinCoveragePlaceholder(string message)
        {
            // Goes through the control's own public API rather than reaching into its XAML-generated field, so a
            // rename or an x:FieldModifier change cannot silently break it.
            PeptideTicTab?.ProteinCoveragePanel?.SetPlaceholderMessage(message);
        }

        private async void ClearCellTypeClassifications_Click(object sender, RoutedEventArgs e)
        {
            var result = MessageBox.Show(
                "This will clear the active cell type classifications and keep them under Utils, Earlier Cell Type Calls.\n\n" +
                (MainControlTab.IsTranscriptomicDatabaseLoaded()
                    ? "With a reference profile loaded, the cells are classified again when you choose Cell Type in the " +
                      "Explorer's Color by list or press Reclassify All Cells."
                    : "No reference profile is loaded, so they come back only when you run the marker classification " +
                      "again in the Project Browser, or import a reference.") +
                "\n\nContinue?",
                "Clear Classifications",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question);

            if (result != MessageBoxResult.Yes)
                return;

            try
            {
                string? message = await ClearCellTypeClassificationsAsync();
                if (message == null)
                {
                    MessageBox.Show("No data imported.", "Error", MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }

                MessageBox.Show(message, "Clear Classifications", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            catch (Exception ex)
            {

                MessageBox.Show($"Error clearing classifications:\n\n{ex.Message}", "Error", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        /// <summary>
        /// Deletes the stored cell-type labels and every in-memory copy of them. Returns the text the user is shown
        /// afterwards, or null when the project has no import.
        /// </summary>
        private async Task<string?> ClearCellTypeClassificationsAsync()
        {
            int? importId = await _parquetService.GetMostRecentImportIdAsync();
            if (!importId.HasValue)
                return null;

            await _cellTypeService.DeleteAllCellTypeClassificationsAsync();

            // Deleting the rows is only half of it: every copy in memory goes too.
            ForgetCellTypeLabels();
            bool referenceLoaded = MainControlTab.IsTranscriptomicDatabaseLoaded();
            await UpdatePipelineStatusAsync();

            return referenceLoaded
                ? "Cell type classifications cleared.\n\n" +
                  "The cells are classified again when you choose Cell Type in the Explorer's Color by list or press " +
                  "Reclassify All Cells."
                : "Cell type classifications cleared.\n\n" +
                  "No reference profile is loaded. To classify the cells again, import one (Import > Omic Profile...) " +
                  "or run the marker classification again in the Project Browser.";
        }

        /// <summary>
        /// Forgets every cell-type label held in memory, once the stored ones are gone: the classification manager's cache
        /// and the main control's copy, the session's labels with the Explorer's and every view that reads the session
        /// (the export panel, the Project Browser). Without it the app carries on showing, and exporting, labels the
        /// project no longer holds. The Explorer keeps Cell Type choosable when a reference is loaded (choosing it
        /// classifies again) and leaves a Cell Type colouring for biological condition, or plate.
        /// </summary>
        private void ForgetCellTypeLabels()
        {
            MainControlTab.ClearCellTypePredictions();
            ShowPredictions(_session, null, null);

            // Without labels the Explorer greys out Cell Type as if no reference existed. With a reference loaded it
            // stays choosable, because choosing it is how the cells are classified again.
            PeptideTicTab.EnableCellTypeClassification(MainControlTab.IsTranscriptomicDatabaseLoaded());

            // Colouring by cell type has nothing left to show, and choosing the item that is already selected starts
            // nothing, so the Explorer moves to biological condition, or to plate when the runs carry no condition.
            if (ExplorerColourMode() == "CellType")
            {
                PeptideTicTab.RestoreViewState(null, "BioCondition");
                if (ExplorerColourMode() == "CellType")
                    PeptideTicTab.RestoreViewState(null, "Plate");
            }
        }

        // Tests only: run when a load is about to classify the project with its reference.
        private Action? _beforeLoadClassificationForTest;

        // Tests only: run once a reference import holds the window, before it writes; and answers the offer to
        // reclassify after a reference change in place of the message box.
        private Func<Task>? _beforeReferenceWriteForTest;
        private Func<bool>? _reclassifyOfferAnswerForTest;

        /// <summary>
        /// The end of every reference import (TSV, .pref, a reference built from runs), once the new reference is written
        /// to the project of <paramref name="session"/>, with the stored labels of the old one removed in that same write.
        /// Nothing happens when another project is open by now. Otherwise every copy of the old labels held in memory
        /// goes (<see cref="ForgetCellTypeLabels"/>), the new reference is loaded from that project, and when the project
        /// had labels the user is offered to classify again.
        /// </summary>
        private async Task CompleteReferenceReplacementAsync(ProjectSession session, bool hadLabels)
        {
            if (!IsCurrent(session))
                return;
            await MainControlTab.ReloadTranscriptomicReferenceAsync(session.ReferenceDatabasePath);
            ForgetCellTypeLabels();
            await OfferReclassifyAfterReferenceChangeAsync(hadLabels);
            await UpdatePipelineStatusAsync();
        }

        /// <summary>The Explorer's Color by mode, by its tag ("CellType", "BioCondition", "Plate", ...).</summary>
        private string ExplorerColourMode() =>
            (PeptideTicTab.ColorModeComboBox.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? string.Empty;

        /// <summary>
        /// After a reference import replaced the profiles, the previous cell-type labels were discarded (they were
        /// derived from a reference that no longer exists). Tell the user plainly and offer to recompute now, so
        /// the project is not left in the confusing state of "reference imported, but nothing is classified".
        /// </summary>
        private async Task OfferReclassifyAfterReferenceChangeAsync(bool clearedStaleLabels)
        {
            if (!clearedStaleLabels) return;
            if (!MainControlTab.IsTranscriptomicDatabaseLoaded()) return;

            bool reclassify = _reclassifyOfferAnswerForTest?.Invoke() ?? MessageBox.Show(
                "The previous cell-type classifications were produced by the reference you just replaced, so they are no " +
                "longer the project's calls. They are kept under Utils, Earlier Cell Type Calls.\n\n" +
                "Reclassify all cells against the new reference now?",
                "Reference Changed",
                MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes;

            if (!reclassify) return;

            try
            {
                await AutoRunCellTypeClassificationAsync();
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Could not reclassify:\n\n{ex.Message}", "Reclassify",
                    MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private void CloseProject_Click(object sender, RoutedEventArgs e)
        {
            if (RefuseWhileProjectChangeHeld("close the project"))
                return;

            var result = MessageBox.Show(
                "Are you sure you want to close the current project?",
                "Close Project",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question);

            if (result == MessageBoxResult.Yes)
            {
                CloseProject();
            }
        }

        private async Task SeedProjectSettingsAsync(ProjectDatabaseService db)
        {
            if (await db.GetSettingAsync("ClassificationConfidenceThreshold") == null)
                await db.SetSettingAsync("ClassificationConfidenceThreshold", PersistedNumber.Write(Settings.Default.ClassificationConfidenceThreshold));
        }

        private void CloseProject()        {
            // Unsubscribe from events to avoid double-subscription on next project open
            UnsubscribeProjectEvents();
            if (_session != null)
                ResetViewsForProjectSwitch();
            _dataFilterService?.Clear();
            PeptideTicTab.ShowBioTesseraModuleScores(null, null);

            // Nothing of the program holds the project's file from here on, so its folder can be moved or deleted.
            if (_session != null)
                DatabaseServiceBase.ReleaseFile(_session.ProjectPath);
            _session = null;
            App.CurrentProjectPath = null;
            SettingsDialog.SetDatabaseService(null);
            _hasOpenProject = false;
            // Nothing of this project fires or stays up after it: no cutoff change still waiting, no wait screen of work it
            // overtook (that work leaves the screen alone once its project is gone).
            _proteinCutoffDebounceTimer.Stop();
            _maxProteinCutoffDebounceTimer.Stop();
            LoadingOverlay.Hide();

            // Reset UI
            WelcomeScreen.Visibility = Visibility.Visible;
            _ = LoadRecentProjectsUI();   // the project just closed is one of them
            MainTabControl.Visibility = Visibility.Collapsed;
            SetProjectMenuItemsEnabled(false);
            ExportPLPControl.Visibility = Visibility.Collapsed;
            SettingsDialog.Visibility = Visibility.Collapsed;   // it shows this project's settings, over the welcome screen

            PlateFilterControl.Visibility = Visibility.Collapsed;
            PipelineStatusStrip.Visibility = Visibility.Collapsed;

            _currentProjectName = null;
            _partialDataNote = null;
            _missingImports = new List<string>();
            UpdateWindowTitle();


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

        private async void ImportPlateMetadata_Click(object sender, RoutedEventArgs e)
        {
            if (!_hasOpenProject || _plateService == null)
            {
                MessageBox.Show(
                    "Please open or create a project first.",
                    "No Project Open",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
                return;
            }

            if (_cellenOneImportRunning)
            {
                MessageBox.Show("A cellenONE import is already running. Please wait for it to finish.",
                    "Import in progress", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            var dialog = new NewPlateDialog { Owner = this, ExistingPlateNames = PlateFilterControl.PlateNames };
            if (dialog.ShowDialog() == true)
                await RegisterPlateAsync(dialog.PlateInfo, dialog.CellenOneRunDir, dialog.CellenOneCellCount);
        }

        /// <summary>
        /// Registers <paramref name="plate"/> in the open project, with the cellenONE run in
        /// <paramref name="cellenOneRunDir"/> when one was attached, and tells the user. No project is opened or closed
        /// until it ends. A failure is shown, never thrown.
        /// </summary>
        private async Task RegisterPlateAsync(PlateInfo plate, string? cellenOneRunDir, int cellenOneCells)
        {
            using var hold = HoldProjectForChange();
            try
            {
                // Persist the plate first so we have a plate_id to attach cellenONE cells to.
                int plateId = await _plateService.CreatePlateAsync(plate);

                // Optionally import the attached cellenONE isolation run (cells + images) against this plate.
                // A fresh plate can never have a pre-existing run, so the returned id is always a new import.
                if (!string.IsNullOrEmpty(cellenOneRunDir))
                    await RunCellenOneImportAsync(cellenOneRunDir, plateId, _currentProjectPath);

                // The new plate is in the plate bar and in every view's plate names and colours at once.
                await PlateFilterControl.LoadPlatesAsync(_currentProjectPath);
                PeptideTicTab.SetPlateColorMap(PlateFilterControl.GetPlateColorMap());
                MainControlTab.SetPlateColorMap(PlateFilterControl.GetPlateColorMapById());
                _dataFilterService.InvalidatePlateMappingCache();
                await _dataFilterService.LoadPlateMappingAsync(_parquetService, _plateService);
                PeptideTicTab.SetPlateMapping(_dataFilterService.RawFileToPlateId, _dataFilterService.PlateIdToName);
                RedrawProteinGroupsCharts();
                await UpdatePipelineStatusAsync();

                string msg = string.IsNullOrEmpty(cellenOneRunDir)
                    ? $"Plate '{plate.PlateName}' registered."
                    : $"Plate '{plate.PlateName}' registered with {cellenOneCells} isolated cells.";
                MessageBox.Show(msg, "Plate Registered", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            catch (Exception ex)
            {
                LoadingOverlay.Hide();
                MessageBox.Show(
                    $"Error registering plate:\n\n{ex.Message}",
                    "Error",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
            }
        }

        /// <summary>True while a cellenONE import is writing; blocks a second one from starting.</summary>
        private bool _cellenOneImportRunning;

        /// <summary>
        /// Imports a cellenONE isolation run against an existing plate id, behind the shared wait screen, and
        /// returns the cellenone_run_id. Both entry points (new-plate attach and the "import into existing plate"
        /// route) funnel through here so the import behaves identically either way.
        ///
        /// The returned id is an EXISTING id when the importer deduplicated the run instead of writing it, so
        /// callers that report an outcome must compare it against the ids known before the import.
        ///
        /// The callers hold the project (<see cref="HoldProjectForChange"/>): the menu bar is off, so no second import
        /// starts mid-write, and no project is opened or closed until the run is written.
        /// </summary>
        private async Task<int> RunCellenOneImportAsync(string runDir, int plateId, string projectPath)
        {
            LoadingOverlay.SetMessage("Importing cellenONE data");
            LoadingOverlay.SetProgress("Reading run...");
            LoadingOverlay.Show();
            // Let the overlay paint before the heavy work starts.
            await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.Render);

            _cellenOneImportRunning = true;
            var importer = new CellenOneImportService(projectPath);
            int runId;
            try
            {
                var progress = new Progress<string>(msg => LoadingOverlay.SetProgress(msg));
                // Run the import (file parse + 800 image decodes/thumbnails + ~65 MB write) on a background
                // thread so the UI thread stays free to render and animate the overlay. The import's WPF
                // imaging works on frozen bitmaps, which is safe off the UI thread.
                runId = await Task.Run(() => importer.ImportRunAsync(runDir, plateId, progress));
            }
            finally
            {
                _cellenOneImportRunning = false;
                LoadingOverlay.Hide();
            }

            // The files of the run that were not read and the image checks that were not made, one line each (the first 20).
            var warnings = importer.Warnings;
            if (warnings.Count > 0)
                MessageBox.Show(
                    "The cellenONE run was imported, but not all of it:\n\n" + string.Join("\n", warnings.Take(20))
                    + (warnings.Count > 20 ? $"\n... and {warnings.Count - 20} more." : string.Empty),
                    "cellenONE import", MessageBoxButton.OK, MessageBoxImage.Warning);
            return runId;
        }

        /// <summary>
        /// Attaches a cellenONE isolation run to a plate that already exists. Use this when the isolation
        /// data arrives after the plate was registered (NewPlateDialog can only attach a run at creation time).
        /// </summary>
        private async void ImportCellenOneRun_Click(object sender, RoutedEventArgs e)
        {
            if (!_hasOpenProject || _currentProjectPath == null)
            {
                MessageBox.Show("Please open or create a project first.", "No Project Open",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            if (_cellenOneImportRunning)
            {
                MessageBox.Show("A cellenONE import is already running. Please wait for it to finish.",
                    "Import in progress", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            var dialog = new ImportCellenOneRunDialog { Owner = this };

            bool hasPlates;
            try
            {
                hasPlates = await dialog.InitializeAsync(_currentProjectPath);
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Could not load the project's plates:\n\n{ex.Message}", "Error",
                    MessageBoxButton.OK, MessageBoxImage.Error);
                return;
            }

            if (!hasPlates)
            {
                MessageBox.Show(
                    "This project has no plates yet, so there is nothing to attach a run to.\n\n" +
                    "Use Import ▸ Import Plate Metadata... to register a plate first; that dialog can also " +
                    "attach the cellenONE run at the same time.",
                    "No plates",
                    MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            if (dialog.ShowDialog() != true || string.IsNullOrEmpty(dialog.RunDir))
                return;

            var knownRunIds = dialog.KnownRunIds;

            // No project is opened or closed until the import and what follows it end, so both stay with this project.
            using var hold = HoldProjectForChange();
            try
            {
                int runId = await RunCellenOneImportAsync(dialog.RunDir, dialog.SelectedPlateId, _currentProjectPath);

                // The importer returns an EXISTING run id when it deduplicated instead of writing, so report what
                // actually happened rather than assuming the cells were added.
                bool wasSkipped = knownRunIds.Contains(runId);

                if (wasSkipped)
                {
                    MessageBox.Show(
                        $"This run is already imported for '{dialog.SelectedPlateName}': it was deduplicated and " +
                        "nothing was added. The existing cells were left untouched.",
                        "Already Imported", MessageBoxButton.OK, MessageBoxImage.Information);
                    return;
                }

                // The importer leaves isolated_cells.raw_file_id NULL on purpose - the reconcile step links cells
                // to their MS runs. On this route the MS data is usually already imported, so reconciling is
                // immediately actionable and the import is only half-useful without it.
                var answer = MessageBox.Show(
                    $"Imported {dialog.CellCount} isolated cells into '{dialog.SelectedPlateName}'.\n\n" +
                    "These cells are not yet linked to their MS runs. Open Reconcile Cells ↔ Runs now?",
                    "cellenONE Import Complete",
                    MessageBoxButton.YesNo, MessageBoxImage.Information);

                // Preselect the run just imported. Without this the reconcile dialog opens on whichever run has the
                // newest acquisition date - typically NOT the late-arriving run imported here - and its Apply
                // clears that other run's links before writing, discarding existing (possibly hand-made) matches.
                if (answer == MessageBoxResult.Yes)
                    await OpenReconcileDialogAsync(runId);
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Error importing cellenONE run:\n\n{ex.Message}", "Error",
                    MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private async void ImportParquet_Click(object sender, RoutedEventArgs e) =>
            await ReportingFailuresAsync("The import of search results could not be started.", ImportSearchResultsAsync);

        private async Task ImportSearchResultsAsync()
        {
            if (!_hasOpenProject || _parquetService == null)
            {
                MessageBox.Show(
                    "Please open or create a project first.",
                    "No Project Open",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
                return;
            }

            // Keep formats separate: a project mixing parquet + xlsx would load only one of them. Block the mix.
            var existingXlsxCheck = await _parquetService.GetAllImportedParquetFilesAsync();
            if (existingXlsxCheck != null && existingXlsxCheck.Any(f => f.EndsWith(".xlsx", StringComparison.OrdinalIgnoreCase)))
            {
                MessageBox.Show(
                    "This project already contains an Excel gene-matrix import, which can't be combined with search results from Orion or DIA-NN.\n\nPlease create a new project for search results.",
                    "Cannot mix import formats",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
                return;
            }

            // The dialog's Import button stays disabled until a plate is selected, and a brand-new project has no
            // plates, so without this the user assigns every condition by hand and then finds Import dead. Block
            // early with the same message the cellenONE route gives.
            try
            {
                var plates = _plateService != null ? await _plateService.GetPlatesAsync() : null;
                if (plates == null || plates.Count == 0)
                {
                    MessageBox.Show(
                        "This project has no plates yet, and each imported run has to be assigned to one.\n\n" +
                        "Use Import ▸ Import Plate Metadata... to register a plate first.",
                        "No plates",
                        MessageBoxButton.OK, MessageBoxImage.Information);
                    return;
                }
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Could not load the project's plates:\n\n{ex.Message}", "Error",
                    MessageBoxButton.OK, MessageBoxImage.Error);
                return;
            }

            string projectDirectory = Path.GetDirectoryName(_currentProjectPath);

            var dialog = new ImportParquetDialog(
                _parquetService,
                _plateService,
                projectDirectory)
            {
                Owner = this
            };

            if (dialog.ShowDialog() == true)
            {
                // The plates and every import read again and loaded (a failure is shown, not thrown).
                await RefreshAfterImportAsync();
            }
        }

        /// <summary>
        /// Cross-validated benchmark of the classifier against the ground-truth biological conditions.
        /// Read-only with respect to the project: the dialog builds every fold's reference in memory and never
        /// writes the reference DB or the classifications table.
        /// </summary>
        private async void EvaluateClassifier_Click(object sender, RoutedEventArgs e) =>
            await ReportingFailuresAsync("The classifier evaluation could not be started.", EvaluateClassifierAsync);

        private async Task EvaluateClassifierAsync()
        {
            var (data, datasetName) = await EvaluationInputAsync();
            if (data == null || data.RawFileNames == null || data.RawFileNames.Count == 0)
            {
                MessageBox.Show(
                    "Load a project with imported data first: the benchmark runs on the data currently loaded.",
                    "Evaluate Classifier", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            // Preselect the classifier THIS PROJECT actually uses. Without this the dialog opened on whatever the
            // checkbox happened to default to, so a project set to Standard was benchmarked as QScore (or vice versa)
            // and the report was branded with the method that was never used to classify it.
            string method = await ProjectClassificationMethodAsync();

            var dialog = new ClassifierEvaluationDialog(data, datasetName)
            {
                Owner = this,
                ProjectSearchEngines = await SearchEngines.DescribeForExportAsync(_hasOpenProject ? _currentProjectPath : null),
            };
            dialog.PreselectScorer(method);
            dialog.SetRunPlates(_dataFilterService?.RawFileToPlateId, _dataFilterService?.PlateIdToName);
            var removal = MainControlTab.BackgroundRemoval;
            if (removal != null)
                dialog.UntickConditions(removal.Plan.Settings.Conditions);
            dialog.ShowDialog();
        }

        /// <summary>
        /// The classifier this project uses, resolved as the classifier resolves it (ProjectClassificationMethod); the
        /// default method when no project is open or it cannot be read.
        /// </summary>
        private async Task<string> ProjectClassificationMethodAsync()
        {
            try
            {
                if (!string.IsNullOrEmpty(_projectReferenceDatabasePath))
                    return await ProjectClassificationMethod.ResolveAsync(_projectReferenceDatabasePath);
            }
            catch { /* unreadable: the default below */ }
            return ProjectClassificationMethod.Default;
        }

        /// <summary>
        /// The cells the classifier benchmark and the confidence map run on, and the name their reports carry, with every
        /// protein group of the analysis data. The cells are those the filters keep (plates, protein-group range,
        /// contaminant ratio, runs excluded by hand), as in the Explorer's embedding, so the analysis data is cut to those
        /// runs. The main tab's own copy ignored every filter but the plates, so moving a cutoff did not change either.
        /// What they classify is <see cref="EvaluationInputAsync"/>: these cells without the contaminants.
        /// </summary>
        private (ProteomicsData? Data, string? DatasetName) EvaluationCohort()
        {
            var filtered = _dataFilterService?.FilteredData;
            var analysis = MainControlTab?.AnalysisData ?? MainControlTab?.LoadedData;
            if (filtered == null || analysis == null)
                return (null, null);

            var data = _dataFilterService!.SubsetRuns(analysis, filtered.RawFileNames);
            return (data, EvaluationCohortName());
        }

        /// <summary>
        /// The name the benchmark and the confidence map reports carry: the project, the cells the filters keep and the
        /// negative controls that cleaned them.
        /// </summary>
        private string EvaluationCohortName()
        {
            string name = $"{_currentProjectName}, {_dataFilterService?.DescribeCohort()}";
            string note = MainControlTab?.BackgroundRemoval?.ShortNote() ?? string.Empty;
            if (note.Length > 0)
                name += $", {note}";
            return name;
        }

        /// <summary>
        /// The input the classifier benchmark and the confidence map classify, and the name their reports carry: the cells
        /// of <see cref="EvaluationCohort"/> without the protein groups the project marks as contaminants, the input live
        /// classification reads too, so every classifier reads one input. Null data when no data is loaded. The cells and
        /// the name are taken together, before the contaminants are read, so the name describes those cells.
        /// </summary>
        private async Task<(ProteomicsData? Data, string? DatasetName)> EvaluationInputAsync()
        {
            var (data, name) = EvaluationCohort();
            if (data == null || string.IsNullOrEmpty(_projectReferenceDatabasePath)) return (data, name);
            var contaminants = await new CellTypeClassificationService(_projectReferenceDatabasePath).GetAppliedContaminantsAsync();
            return (CellTypeClassificationManager.WithoutProteinGroups(data, contaminants), name);
        }

        /// <summary>
        /// The confidence map of the cells the classifier benchmark runs on (<see cref="EvaluationInputAsync"/>), scored with
        /// the project's classifier and classification settings, and the name its report carries; null when no data is
        /// loaded. The map once took the main tab's copy, which ignored every filter but the plates, so runs below the
        /// protein cutoff, above the contaminant ratio or excluded by hand built its reference.
        /// </summary>
        private async Task<(Services.ConfidenceMapBuilder.Result Result, string? DatasetName)?> BuildConfidenceMapAsync()
        {
            var (data, datasetName) = await EvaluationInputAsync();
            if (data == null || data.RawFileNames == null || data.RawFileNames.Count == 0)
                return null;

            // The method the classifier uses, so the figure matches what the app actually classifies with.
            string method = await ProjectClassificationMethodAsync();

            // Score with the same key markers / excluded types / priors the live classifier uses, so the map's
            // predicted labels and held-out ticks agree with the app rather than showing an unaided classifier.
            var classification = await ClassificationSettingsStore.CurrentAsync(_projectReferenceDatabasePath, ProjectBrowserDialog?.OmicBrowser);
            var keyMarkers = classification.MarkersToApply;
            var excludedCellTypes = classification.ExcludedCellTypes;
            var priorWeights = classification.PriorWeights;

            var result = await System.Threading.Tasks.Task.Run(() =>
                Services.ConfidenceMapBuilder.Compute(data, method, null, keyMarkers, excludedCellTypes, priorWeights, classification.MarkerOptions));
            return (result, datasetName);
        }

        /// <summary>
        /// Generates the Classification Confidence figure (Mode B) for the loaded dataset using the project's
        /// selected classifier, writes a self-contained HTML report + a standalone SVG, and opens the report.
        /// Read-only: builds references in memory, persists nothing.
        /// </summary>
        private async void ConfidenceMap_Click(object sender, RoutedEventArgs e) => await SaveConfidenceMapAsync();

        /// <summary>What Classification Confidence Map does, to its end. The figure names the project it was computed from.</summary>
        private async Task SaveConfidenceMapAsync()
        {
            // The menu bar is off until it ends: a project opened meanwhile gave the figure its search engines.
            BeginBusy();
            string? projectPath = _hasOpenProject ? _currentProjectPath : null;
            try
            {
                System.Windows.Input.Mouse.OverrideCursor = System.Windows.Input.Cursors.Wait;
                LoadingOverlay.SetMessage("Building confidence map…");
                LoadingOverlay.SetProgress("Scoring cells and running held-out validation…");
                LoadingOverlay.Show();

                var map = await BuildConfidenceMapAsync();

                LoadingOverlay.Hide();
                System.Windows.Input.Mouse.OverrideCursor = null;

                if (map == null)
                {
                    MessageBox.Show("Load a project with imported data first.", "Classification Confidence Map",
                        MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }
                var result = map.Value.Result;

                var dlg = new Microsoft.Win32.SaveFileDialog
                {
                    Filter = "HTML figure (*.html)|*.html",
                    FileName = "classification_confidence.html",
                    Title = "Save classification confidence figure"
                };
                if (!FilePicker.Show(dlg)) return;
                string svgPath = System.IO.Path.ChangeExtension(dlg.FileName, ".svg");
                if (!SecondFile.MayWrite(svgPath)) return;

                // The name carries the cohort and the negative controls, as the benchmark report's does.
                string html = Services.ConfidenceMapBuilder.BuildHtml(result, map.Value.DatasetName,
                    await SearchEngines.DescribeForExportAsync(projectPath));
                System.IO.File.WriteAllText(dlg.FileName, html, System.Text.Encoding.UTF8);

                // Sibling standalone SVG of the heatmap for vector editing / PNG conversion.
                System.IO.File.WriteAllText(svgPath, Services.ConfidenceMapBuilder.HeatmapStandaloneSvg(result), System.Text.Encoding.UTF8);

                LoadingOverlay.Hide();
                System.Windows.Input.Mouse.OverrideCursor = null;
                MessageBox.Show($"The confidence map was saved as:\n{dlg.FileName}\n\nIts heatmap, as a vector image to edit, as:\n{svgPath}",
                    "Classification Confidence Map", MessageBoxButton.OK, MessageBoxImage.Information);
                AppShell.Open(dlg.FileName);
            }
            catch (Exception ex)
            {
                System.Windows.Input.Mouse.OverrideCursor = null;
                MessageBox.Show("Could not build the confidence map:" + Environment.NewLine + Environment.NewLine + ex.Message,
                    "Classification Confidence Map", MessageBoxButton.OK, MessageBoxImage.Error);
            }
            finally
            {
                LoadingOverlay.Hide();
                System.Windows.Input.Mouse.OverrideCursor = null;
                EndBusy();
            }
        }

        private async void ImportGeneMatrix_Click(object sender, RoutedEventArgs e) =>
            await ReportingFailuresAsync("The import of an Excel gene matrix could not be started.", ImportGeneMatrixAsync);

        private async Task ImportGeneMatrixAsync()
        {
            if (!_hasOpenProject || _parquetService == null)
            {
                MessageBox.Show(
                    "Please open or create a project first.",
                    "No Project Open",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
                return;
            }

            // Keep formats separate: a project mixing parquet + xlsx would load only one of them. Block the mix.
            var existingImports = await _parquetService.GetAllImportedParquetFilesAsync();
            if (existingImports != null && existingImports.Any(f => !f.EndsWith(".xlsx", StringComparison.OrdinalIgnoreCase)))
            {
                MessageBox.Show(
                    "This project already contains search results. Excel gene-matrix intensities aren't comparable to them, so the two can't be combined in one project.\n\nPlease create a new project for the Excel gene matrix.",
                    "Cannot mix import formats",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
                return;
            }

            string projectDirectory = Path.GetDirectoryName(_currentProjectPath);

            var dialog = new ImportGeneMatrixDialog(_parquetService, _plateService, projectDirectory)
            {
                Owner = this
            };

            if (dialog.ShowDialog() == true)
            {
                // The same refresh as after a report import (it reads every import, whatever its format).
                await RefreshAfterImportAsync();
            }
        }

        // ==================== EXISTING MENU HANDLERS ====================

        private async void CellViewer_Click(object sender, RoutedEventArgs e)
        {
            if (!_hasOpenProject || _currentProjectPath == null)
            {
                MessageBox.Show("Please open or create a project first.", "No Project Open", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            CloseCellPlateViewer();   // one viewer, of the open project
            var viewer = new Controls.CellPlateViewerControl();
            var window = new Window
            {
                Title = "Cell Plate Viewer",
                Content = viewer,
                Width = 1150,
                Height = 740,
                Owner = this,
                WindowStartupLocation = WindowStartupLocation.CenterOwner
            };
            // The viewer loads its first run while its window opens; the load reports its own failures in the viewer.
            var loading = viewer.Initialize(_currentProjectPath);
            string viewerProject = _currentProjectPath;
            viewer.RunsExcluded += async (s, args) => await TakeViewerExclusionsAsync(viewerProject);
            window.Closed += (_, _) => { if (ReferenceEquals(_cellPlateViewerWindow, window)) _cellPlateViewerWindow = null; };
            _cellPlateViewerWindow = window;
            window.Show();
            await loading;
        }

        // The Cell Plate Viewer window open on the current project, if any; it closes when the project goes.
        private Window? _cellPlateViewerWindow;

        /// <summary>Closes the Cell Plate Viewer of the open project, if one is open.</summary>
        private void CloseCellPlateViewer()
        {
            var window = _cellPlateViewerWindow;
            _cellPlateViewerWindow = null;
            window?.Close();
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

        private async void ReconcileCells_Click(object sender, RoutedEventArgs e)
        {
            if (!_hasOpenProject || _currentProjectPath == null)
            {
                MessageBox.Show("Please open or create a project first.", "No Project Open", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            await OpenReconcileDialogAsync();
            // A Cell Plate Viewer left open shows the links as they are now.
            if (_cellPlateViewerWindow?.Content is Controls.CellPlateViewerControl viewer)
                await viewer.ReloadRunAsync();
        }

        /// <summary>
        /// Opens the cell/run reconcile dialog, optionally preselecting a run. Preselection matters after a
        /// cellenONE import: the dialog otherwise defaults to the newest-acquired run, and its Apply clears the
        /// selected run's links before writing.
        /// </summary>
        private async Task OpenReconcileDialogAsync(int? preselectRunId = null)
        {
            var dlg = new ReconcileCellsDialog { Owner = this };
            // The dialog loads its run while it is shown; the load reports its own failures in the dialog.
            var loading = dlg.Initialize(_currentProjectPath, preselectRunId);
            dlg.ShowDialog();
            await loading;
        }

        private async void GoDatabase_Click(object sender, RoutedEventArgs e)
        {
            var manager = new BioTessera.GoAnnotationManager();
            var window = new Window
            {
                Title = "GO Database Manager",
                Content = manager,
                Width = 700,
                Height = 550,
                Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x1E, 0x1E, 0x2E)),
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                Owner = this
            };
            window.ShowDialog();

            await RefreshAfterGoDatabaseChangeAsync();
        }

        /// <summary>
        /// Takes up a GO database set up, updated or extended since this window last read it: the welcome screen's status
        /// and the BioTessera tab, BioTessera's own status and species list, and the map, whose proteins get the new terms
        /// at once when it is on screen and otherwise when it is next shown. Does nothing when the file did not change.
        /// </summary>
        private async Task RefreshAfterGoDatabaseChangeAsync()
        {
            if (GoTermResolver.DatabaseStamp() == _goDatabaseStamp)
                return;
            try
            {
                CheckGoStatus();
                BioTesseraTab.RefreshGoStatus();
                _bioTesseraNeedsUpdate = true;
                await RefreshBioTesseraWhenVisibleAsync();
            }
            catch (Exception ex)
            {
                MessageBox.Show($"The GO database was changed, but it could not be read again:\n\n{ex.Message}",
                    "GO Database", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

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
        /// Utils ▸ Export Analysis Report. Same feature as the button on the PLP export panel; surfaced in the menu
        /// because it is the reproducibility record (what settings produced these figures) and should be findable
        /// without knowing it lives in the export tab.
        /// </summary>
        private async void ExportAnalysisReport_Click(object sender, RoutedEventArgs e)
        {
            if (!_hasOpenProject) return;
            // The export brings the panel up to date first, so a panel never opened describes the data the analyses use now.
            await ReportingFailuresAsync("The analysis report was not written.", ExportPLPControl.ExportAnalysisReportAsync);
        }

        private async void ExportPLP_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                if (!_hasOpenProject)
                    return;

                BringPanelToFront(ExportPLPControl);
                if (!await ExportPLPControl.OpenAsync())
                {
                    MessageBox.Show(ExportPLPControl.NoDataReason, "Export",
                        MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }
            }
            catch (Exception ex)
            {

                MessageBox.Show($"Error opening PLP export:\n\n{ex.Message}", "Error",
                    MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        /// <summary>
        /// What the export panel is built from: the data the analyses use now, the negative controls that produced it and
        /// what goes with it. The panel reads it when it opens, before the analysis report, and when the session changes
        /// while it is open (see ExportPLPControl.FollowSession). Null when there is no data.
        /// </summary>
        private async Task<ExportPanelContent> ReadExportPanelContentAsync()
        {
            // Use filtered data (respects plate filter + protein cutoff)
            var filters = _dataFilterService;
            var data = filters?.FilteredData;
            if (data == null)
                return null;

            // Gather all data needed by the export control
            var excludedRuns = await _parquetService.GetExcludedRunNamesAsync();
            // The thresholds are read once: they make the labels handed to the panel, and its report states them.
            var thresholds = PeptideTicTab.ConfidenceThresholds;
            var cellTypePredictions = ConfidenceThresholdView.Apply(_session?.Predictions, thresholds);
            var rawFileToPlateId = _dataFilterService?.RawFileToPlateId;
            var plateIdToName = _dataFilterService?.PlateIdToName;

            // Get checked conditions from PeptideTicControl
            var checkedBioConditions = PeptideTicTab.CheckedBioConditions;
            var checkedCellTypes = PeptideTicTab.CheckedCellTypes;
            var checkedPlates = PeptideTicTab.CheckedPlates;

            // Single source of truth: the runs currently in the Explorer selection (filters + lasso, minus manual
            // exclusions). Supersedes the checkbox sets above so the lasso constrains the export. Null = Explorer
            // not rendered yet → the export falls back to re-deriving from the checkboxes.
            var selectedRunNames = PeptideTicTab.GetSelectedRunNames()?.ToList();

            // Load FASTA annotations
            Dictionary<string, FastaParserService.ProteinAnnotation> fastaAnnotations = null;
            try
            {
                var fastaService = new FastaParserService(_currentProjectPath);
                fastaAnnotations = await fastaService.GetAllAnnotationsAsync();
            }
            catch
            {
                fastaAnnotations = new Dictionary<string, FastaParserService.ProteinAnnotation>();
            }

            // Persisted k-means cluster labels (run → "Cluster N") so "K-means cluster" can be chosen as an
            // export label. Empty/absent if the user has never run k-means.
            Dictionary<string, string> kmeansLabels = null;
            try { kmeansLabels = _projectDatabaseService != null ? await _projectDatabaseService.LoadKMeansLabelsAsync() : null; }
            catch { kmeansLabels = null; }

            return new ExportPanelContent(data, excludedRuns, cellTypePredictions,
                rawFileToPlateId, plateIdToName, fastaAnnotations,
                checkedBioConditions, checkedCellTypes, checkedPlates, selectedRunNames, kmeansLabels,
                MainControlTab.BackgroundRemoval,
                DescribeAnalysisCohort(),   // what the panel's report states about its runs
                thresholds,                 // the thresholds that made its labels
                new AnalysisOutcome(        // and what the load and the last UMAP layout actually did
                    _missingImports.ToList(), PeptideTicTab.ScatterPlot?.UmapEngineUsed, PeptideTicTab.ScatterPlot?.UmapEngineWarning),
                new ProteinCutoffs(filters.ProteinCutoff, filters.UpperProteinCutoff));   // and the cutoffs that made this data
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

        private void ConfigureGoDatabase_Click(object sender, RoutedEventArgs e)
        {
            GoDatabase_Click(sender, e);
        }

        // ==================== IMPORT MENU ====================

        private async void ImportOmicProfile_Click(object sender, RoutedEventArgs e)
        {
            // Project check - menu item is disabled when no project is open
            if (!_hasOpenProject || _projectDatabaseService == null)
            {
                MessageBox.Show(
                    "Please open or create a project first.\n\nOmic profile import requires an active project.",
                    "No Project Open",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
                return;
            }

            // Get the project directory
            string projectDirectory = Path.GetDirectoryName(_currentProjectPath);

            // Unified file dialog accepting all supported reference formats
            var fileDialog = new OpenFileDialog
            {
                Filter = "All supported formats|*.tsv;*.txt;*.orn;*.parquet;*.pref|" +
                        "TSV files (*.tsv)|*.tsv|" +
                        "Orion results (*.orn)|*.orn|" +
                        "Parquet files (*.parquet)|*.parquet|" +
                        "Proteomics Reference (*.pref)|*.pref|" +
                        "Text files (*.txt)|*.txt|" +
                        "All files (*.*)|*.*",
                Title = "Select Omic Reference File",
                InitialDirectory = projectDirectory
            };

            if (!FilePicker.Show(fileDialog))
                return;

            string selectedFilePath = fileDialog.FileName;
            string extension = Path.GetExtension(selectedFilePath).ToLowerInvariant();

            switch (extension)
            {
                case ".orn":
                case ".parquet":
                    await ImportOmicProfile_FromParquet(selectedFilePath);
                    break;

                case ".pref":
                    await ImportOmicProfile_FromPref(selectedFilePath);
                    break;

                case ".tsv":
                case ".txt":
                    await ImportOmicProfile_FromTsv(selectedFilePath, projectDirectory);
                    break;

                default:
                    MessageBox.Show(
                        $"Unrecognized file extension '{extension}'.\n\n" +
                        "Choose a count table (.tsv or .txt), an Orion result (.orn), a DIA-NN report (.parquet), or a proteomics reference (.pref).",
                        "Unsupported File",
                        MessageBoxButton.OK,
                        MessageBoxImage.Warning);
                    break;
            }
        }

        private async Task ImportOmicProfile_FromTsv(string expressionFilePath, string projectDirectory)
        {
            // Step 2: Select Cell Metadata file
            var metadataDialog = new OpenFileDialog
            {
                Filter = "TSV files (*.tsv)|*.tsv|Text files (*.txt)|*.txt|All files (*.*)|*.*",
                Title = $"Select Cell Metadata TSV File (columns: {TranscriptomicTsvParser.MetadataColumns})",
                InitialDirectory = projectDirectory
            };

            if (!FilePicker.Show(metadataDialog))
                return;

            await ImportCountTableAsync(expressionFilePath, metadataDialog.FileName);
        }

        /// <summary>
        /// Imports a count table and its cell metadata as the project's reference and tells the user what was imported and
        /// what was left out. Files that give no usable reference are refused before the old one is touched.
        /// </summary>
        private async Task ImportCountTableAsync(string expressionFilePath, string metadataFilePath)
        {
            // The import writes this project's reference and removes its labels: it stays bound to this project, and
            // no project can be opened or closed until it ends.
            var session = _session;
            if (session == null) return;
            using var hold = HoldProjectForChange();
            try
            {
                LoadingOverlay.SetMessage("Importing Omic Reference Data");
                LoadingOverlay.Show();

                var progressReporter = new LoadingOverlayProgressReporter(LoadingOverlay);
                string referenceDatabasePath = session.ReferenceDatabasePath;
                bool hadLabels = await new ProjectDatabaseService(referenceDatabasePath).CountClassifiedRunsAsync() > 0;

                var importSummary = await TranscriptomicConverterUtility.ConvertTsvToSqliteAsync(
                    expressionFilePath,
                    metadataFilePath,
                    referenceDatabasePath,
                    progressReporter);
                // What could not be read, or was left out, stays on screen after the wait screen closes.
                string skippedNote = importSummary.Describe() is string skipped ? "\n\n" + skipped : "";

                LoadingOverlay.Hide();

                var referenceService = new ReferenceDataService();
                var loadedDatabase = await referenceService.LoadTranscriptomicDataAsync(referenceDatabasePath);

                if (loadedDatabase == null)
                {
                    MessageBox.Show("Import completed but no cell type profiles were found in the data." + skippedNote,
                        "Import Warning", MessageBoxButton.OK, MessageBoxImage.Warning);
                }
                else
                {
                    MessageBox.Show(
                        $"Reference data imported successfully!\n\n" +
                        $"Cell Types: {loadedDatabase.TotalCellTypes}\n" +
                        $"Total Cells: {loadedDatabase.TotalCellsText}\n" +
                        $"Unique Features: {loadedDatabase.TotalGenes:N0}\n\n" +
                        $"Database: {Path.GetFileName(referenceDatabasePath)}" + skippedNote,
                        "Import Complete",
                        MessageBoxButton.OK,
                        skippedNote.Length > 0 ? MessageBoxImage.Warning : MessageBoxImage.Information);
                }



                await CompleteReferenceReplacementAsync(session, hadLabels);
            }
            catch (Exception ex)
            {
                LoadingOverlay.Hide();

                MessageBox.Show(
                    $"Error importing reference data:\n\n{ex.Message}",
                    "Import Error",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
            }
        }

        private async Task ImportOmicProfile_FromPref(string prefFilePath)
        {
            // Bound to this project, and no project can be opened or closed until it ends (see the TSV import).
            var session = _session;
            if (session == null) return;
            using var hold = HoldProjectForChange();
            try
            {
                LoadingOverlay.SetMessage("Importing Proteomics Reference (.pref)");
                LoadingOverlay.Show();

                var progressReporter = new LoadingOverlayProgressReporter(LoadingOverlay);
                string referenceDatabasePath = session.ReferenceDatabasePath;
                bool hadLabels = await new ProjectDatabaseService(referenceDatabasePath).CountClassifiedRunsAsync() > 0;
                if (_beforeReferenceWriteForTest != null)
                    await _beforeReferenceWriteForTest();

                var referenceService = new ReferenceDataService();
                await referenceService.WriteProteomicsReferenceAsync(
                    referenceDatabasePath,
                    prefFilePath,
                    clearExistingData: true,
                    progress: progressReporter);

                LoadingOverlay.Hide();

                var loadedDatabase = await referenceService.LoadTranscriptomicDataAsync(referenceDatabasePath);

                MessageBox.Show(
                    $"Proteomics reference imported successfully!\n\n" +
                    $"Cell Types: {loadedDatabase.TotalCellTypes}\n" +
                    $"Total Cells: {loadedDatabase.TotalCellsText}\n" +
                    $"Proteins: {loadedDatabase.TotalGenes:N0}\n\n" +
                    (loadedDatabase.IsMarkerPanel ? MarkerPanel.Recommendation + "\n\n" : "") +
                    $"Database: {Path.GetFileName(referenceDatabasePath)}",
                    "Import Complete",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);



                await CompleteReferenceReplacementAsync(session, hadLabels);
            }
            catch (Exception ex)
            {
                LoadingOverlay.Hide();

                MessageBox.Show(
                    $"Error importing proteomics reference:\n\n{ex.Message}",
                    "Import Error",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
            }
        }

        /// <summary>
        /// The project's negative controls applied to data read from a parquet outside the load (a reference built from
        /// labelled runs): when the file holds this project's blank runs, the same plan as the analyses cleans it and
        /// blanks left out of the analyses lose their labels. An external dataset has no blank of this project and comes
        /// back unchanged.
        /// </summary>
        private async Task<(ProteomicsData Data, Dictionary<string, string> Labels, string Note)> ApplyProjectNegativeControlsAsync(
            ProteomicsData data, Dictionary<string, string> labels)
        {
            if (_projectDatabaseService == null || string.IsNullOrEmpty(_projectReferenceDatabasePath))
                return (data, labels, string.Empty);
            var settings = await NegativeControlSettings.LoadAsync(_projectDatabaseService);
            if (!settings.ChangesAnalysis)
                return (data, labels, string.Empty);

            var service = new ParquetDataService(_projectReferenceDatabasePath);
            await service.PopulateBiologicalConditionsAsync(data);
            var runToPlate = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var rf in await service.GetRawFilesAsync())
                if (rf.PlateId.HasValue)
                    runToPlate[rf.RawFileName] = rf.PlateId.Value;
            var plateNames = (await new PlateService(_projectReferenceDatabasePath).GetPlatesAsync()).ToDictionary(p => p.PlateId, p => p.PlateName);
            var excluded = await service.GetExcludedRunNamesAsync();   // a failed read ends the import, it is not "none excluded"

            var plan = BackgroundRemovalService.BuildPlan(data, settings, runToPlate, plateNames, excluded);
            if (plan.BlankRuns.Count == 0)
                return (data, labels, string.Empty);
            var result = await Task.Run(() => BackgroundRemovalService.Apply(data, plan));
            var kept = labels.Where(kv => !result.ExcludedBlankRuns.Contains(kv.Key)).ToDictionary(kv => kv.Key, kv => kv.Value);
            return (result.Cleaned ?? data, kept, result.ShortNote());
        }

        /// <summary>
        /// What the import from labelled runs does once its dialog has given the runs: the project's negative controls
        /// applied, the reference built with its own scale, and both written to the project database.
        /// </summary>
        private async Task<(ParsedTranscriptomicData Parsed, Dictionary<string, string> Labels, string RemovalNote)> BuildReferenceFromRunsAsync(
            ProteomicsData loadedData, Dictionary<string, string> runCellTypeMap, string referenceDatabasePath, IProgressReporter progressReporter)
        {
            // A reference built from this project's own runs gets the same negative-control background removal as
            // the cells it will classify; otherwise the profiles would still carry the background proteins.
            progressReporter.ReportMessage("Applying negative controls...");
            var (referenceData, referenceLabels, removalNote) =
                await ApplyProjectNegativeControlsAsync(loadedData, runCellTypeMap);

            // Build CellTypeProfiles from labeled parquet data
            progressReporter.ReportMessage("Computing expression profiles...");
            var referenceService = new ReferenceDataService();
            var parsedData = referenceService.BuildProteomicReferenceWithScale(referenceData, referenceLabels);

            // Write to project DB (same path as TSV flow)
            progressReporter.ReportMessage("Writing reference to database...");
            await referenceService.WriteTranscriptomicDataAsync(
                referenceDatabasePath,
                parsedData,
                clearExistingData: true,
                progress: progressReporter);
            return (parsedData, referenceLabels, removalNote);
        }

        /// <summary>
        /// What a reference built from runs holds. Its proteins are those of all its cell types together, as the other two
        /// imports count them: a profile holds only the proteins its own type detects.
        /// </summary>
        private static string ReferenceBuiltMessage(ParsedTranscriptomicData reference, int runs, string removalNote, string databasePath) =>
            $"Proteomic reference built successfully!\n\n" +
            $"Cell Types: {reference.CellTypeProfiles.Count}\n" +
            $"Total Runs: {runs}\n" +
            $"Proteins: {TranscriptomicDatabase.FromParsed(reference).TotalGenes:N0}\n\n" +
            (removalNote.Length > 0 ? removalNote + "\n\n" : "") +
            $"Database: {Path.GetFileName(databasePath)}";

        private async Task ImportOmicProfile_FromParquet(string parquetFilePath)
        {
            var dialog = new ParquetReferenceLabelDialog(parquetFilePath, _currentProjectPath)
            {
                Owner = this
            };

            if (dialog.ShowDialog() != true || !dialog.BuildSuccessful)
                return;

            // Bound to this project, and no project can be opened or closed until it ends (see the TSV import).
            var session = _session;
            if (session == null) return;
            using var hold = HoldProjectForChange();
            try
            {
                LoadingOverlay.SetMessage("Building Proteomic Reference");
                LoadingOverlay.Show();

                var progressReporter = new LoadingOverlayProgressReporter(LoadingOverlay);
                string referenceDatabasePath = session.ReferenceDatabasePath;
                bool hadLabels = await new ProjectDatabaseService(referenceDatabasePath).CountClassifiedRunsAsync() > 0;
                var (parsedData, referenceLabels, removalNote) = await BuildReferenceFromRunsAsync(
                    dialog.LoadedData, dialog.RunCellTypeMap, referenceDatabasePath, progressReporter);

                LoadingOverlay.Hide();

                MessageBox.Show(
                    ReferenceBuiltMessage(parsedData, referenceLabels.Count, removalNote, referenceDatabasePath),
                    "Import Complete",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);



                await CompleteReferenceReplacementAsync(session, hadLabels);
            }
            catch (Exception ex)
            {
                LoadingOverlay.Hide();

                MessageBox.Show(
                    $"Error building proteomic reference:\n\n{ex.Message}",
                    "Build Error",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
            }
        }

    

        // ==================== TAB CONTROL ====================

        private async void MainTabControl_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            // Only process if this is the MainTabControl (not nested tab controls)
            if (e.Source != MainTabControl)
                return;

            await ReportingFailuresAsync(BioTesseraNotUpdated, RefreshBioTesseraWhenVisibleAsync);
        }

        private const string BioTesseraNotUpdated = "The BioTessera map could not be brought up to date.";

        private async Task RefreshBioTesseraWhenVisibleAsync()
        {
            if (_bioTesseraRefreshing || _projectLoadInProgress || !_hasOpenProject || !BioTesseraTabItem.IsEnabled)
                return;

            _bioTesseraRefreshing = true;
            try
            {
                while (_hasOpenProject && !_projectLoadInProgress
                       && ReferenceEquals(MainTabControl.SelectedItem, BioTesseraTabItem))
                {
                    if (_bioTesseraNeedsUpdate)
                    {
                        _bioTesseraNeedsUpdate = false;
                        await UpdateBioTesseraTabAsync();
                    }
                    else if (_bioTesseraAtlasCell is { } runId)
                    {
                        _bioTesseraAtlasCell = null;
                        BioTesseraTab.ShowAtlasCell(runId);
                    }
                    else
                    {
                        break;
                    }
                }
            }
            finally
            {
                _bioTesseraRefreshing = false;
            }
        }

        // The work DataLoaded starts. LoadDataFromProject raises the event without awaiting its handler, so a caller that
        // hid the wait screen when LoadDataFromProject returned left the slowest part of a load (filters, Explorer,
        // annotations, cell-type classification, restored view) running behind a window that looked ready, with
        // options such as Color by Cell Type still locked. Callers await this through LoadProjectDataAsync.
        private Task _postLoadWork = Task.CompletedTask;

        /// <summary>
        /// Loads the given data files and waits for everything the load triggers, under the wait screen. The caller hides
        /// the overlay afterwards. <paramref name="missingFiles"/> is how many files of the project's imports were not found.
        /// </summary>
        private async Task<DataLoadResult> LoadProjectDataAsync(List<string> paths, int missingFiles = 0)
        {
            var result = await RunProjectLoadAsync(() => MainControlTab.LoadDataFromProject(paths, _projectReferenceDatabasePath, missingFiles));
            if (result.Outcome == DataLoadOutcome.Loaded)
                ReportRunsNotInTheirFiles(MainControlTab.RunsNotInTheirFiles);
            return result;
        }

        /// <summary>
        /// What every view holds when a load of the open project found no data or failed: no run anywhere. The analysis
        /// data, the filter service's stages, the labels (the session's and the Explorer's), the Explorer with its
        /// coverage panel, the Protein Matrix, the export panel and the BioTessera map's proteins are emptied together,
        /// so none keeps the data of an earlier load. The views that follow the session are let go first: emptying the
        /// filter service tells the session its data changed. The project stays open with its settings, exclusions and
        /// plates; the next load fills every view again. The Project Browser stays open and follows the session: it lists
        /// the runs the project registers, so that an import or condition whose file cannot be read can be deleted or
        /// replaced from it, and its plots read the loaded data, which is now none.
        /// </summary>
        private void ShowNoProjectData()
        {
            ProteinMatrixTab.ResetForProjectSwitch();
            ExportPLPControl.ResetForProjectSwitch();
            PeptideTicTab.ProteinCoveragePanel.ResetForProjectSwitch();
            MainControlTab.ClearLoadedData();
            if (_session != null)
                ShowPredictions(_session, null, null);
            _dataFilterService?.ClearData();
            PeptideTicTab.UpdateChart(null);
            PeptideTicTab.ShowBioTesseraModuleScores(null, null);
            ClearBioTesseraMap();
            _bioTesseraNeedsUpdate = true;
        }

        /// <summary>Raises the error of a load that failed, for the caller to show; a load that ended any other way passes.</summary>
        private static void ThrowIfLoadFailed(DataLoadResult load)
        {
            if (load.Outcome == DataLoadOutcome.Failed)
                throw new InvalidOperationException($"The data files could not be read: {load.Error}");
        }

        // A load, or a rebuild of the analyses from the loaded data, and everything its DataLoaded triggers. A load that
        // found no data or failed leaves no view holding a run (ShowNoProjectData); its outcome is returned to the caller.
        private async Task<DataLoadResult> RunProjectLoadAsync(Func<Task<DataLoadResult>> load)
        {
            _postLoadWork = Task.CompletedTask;
            BeginBusy();
            IsLoadingProjectData = true;
            // Held for the whole load: steps inside it (the saved protein-cutoff filter fires from its debounce
            // timer mid-load) show and hide the screen for their own work, and a hide uncovered the window for most
            // of the load (one large project: from 3.7 s to 16.9 s of an 18.6 s open).
            LoadingOverlay.BeginHold();
            // A load, or a rebuild of the analyses from the loaded data, with everything its DataLoaded starts.
            using var perf = PerfLog.Stage("load");
            try
            {
                var result = await load();
                if (result.Outcome == DataLoadOutcome.Loaded)
                    await _postLoadWork;
                else
                {
                    ShowNoProjectData();
                    // As a load with data does: the protein cutoffs restored at open go to the filter service now, and a
                    // debounced re-apply of them is not left to fire later.
                    if (_dataFilterService != null)
                        await TakePendingProteinCutoffsAsync();
                }
                perf.Detail = $"runs={MainControlTab.LoadedData?.RawFileNames.Count ?? 0} "
                            + $"filtered={_dataFilterService?.FilteredData?.RawFileNames.Count ?? 0} outcome={result.Outcome}";
                return result;
            }
            finally
            {
                LoadingOverlay.EndHold();
                IsLoadingProjectData = false;
                EndBusy();
            }
        }

        // Set when the negative controls or the contaminants changed the data the cells are classified on, so the next
        // classification recomputes instead of serving the predictions stored for the old data. It is the open project's
        // (ProjectSession.ReclassifyPending) and is kept in the project too: closing it before any classification ran must
        // not let the next session show the old predictions as if nothing had changed.
        private const string ReclassifyPendingKey = ClassificationSettingsStore.ReclassifyPendingSetting;

        private async Task<bool> ReclassifyPendingAsync()
        {
            if (_session?.ReclassifyPending == true)
                return true;
            try { return _projectDatabaseService != null && await _projectDatabaseService.GetSettingAsync(ReclassifyPendingKey) == "True"; }
            catch { return false; }
        }

        private async Task SetReclassifyPendingAsync(bool pending)
        {
            if (_session is not { } session)
                return;
            session.ReclassifyPending = pending;
            try { await session.Database.SetSettingAsync(ReclassifyPendingKey, pending ? "True" : "False"); }
            catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"[SetReclassifyPendingAsync] {ex.Message}"); }
        }

        /// <summary>
        /// Rebuilds the analyses from the loaded data after the negative controls, or the blanks that estimate their
        /// background, changed: the stored labels are marked for reclassification, the saved k-means clusters are
        /// cleared, and the analysis data and every view are rebuilt as after a load, which classifies the cells again
        /// (the marker cells too, see ShowStoredMarkerLabelsAsync). No project is opened or closed until it ends. The wait
        /// screen is hidden at the end, also when a step fails (the exception reaches the caller).
        /// </summary>
        private async Task RebuildAnalysisDataAsync()
        {
            using var hold = HoldProjectForChange();
            var session = _session;
            try
            {
                await SetReclassifyPendingAsync(true);
                if (_session != null)
                    _session.MarkerLabelsStale = true;
                MainControlTab.ClearCellTypePredictions();
                // Saved k-means clusters were found on the earlier data; in K-means mode they are made again below, once
                // the rebuilt data are on screen.
                try { await _projectDatabaseService.SaveKMeansAssignmentsAsync(new Dictionary<string, int>(), 0, string.Empty); }
                catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"[RebuildAnalysisData] k-means labels: {ex.Message}"); }
                if (session != null)
                    session.ReclassifyAfterBackgroundChange = true;
                var applied = await RunProjectLoadAsync(() => MainControlTab.ReapplyNegativeControlsAsync());
                if (applied.Outcome == DataLoadOutcome.Failed)
                    throw new InvalidOperationException(
                        $"{applied.Error}\n\nNo data is shown until the project data is reloaded (File, Reload Project Data).");
                await PeptideTicTab.ClusterAgainAsync();
                ProjectBrowserDialog.InvalidateMarkerDiagnostics();
                if (ProjectBrowserDialog.Visibility == Visibility.Visible)
                {
                    LoadingOverlay.SetProgress("Refreshing project browser...");
                    await ProjectBrowserDialog.RefreshConditionsAsync();
                }
            }
            catch
            {
                LoadingOverlay.Hide();
                throw;
            }
            finally
            {
                if (session != null)
                    session.ReclassifyAfterBackgroundChange = false;
            }
            LoadingOverlay.Hide();
            await UpdatePipelineStatusAsync();
        }

        private async void ProjectBrowserDialog_NegativeControlsApplied(object? sender, EventArgs e)
        {
            if (!_hasOpenProject) return;
            try
            {
                await RebuildAnalysisDataAsync();
            }
            catch (Exception ex)
            {
                LoadingOverlay.Hide();
                MessageBox.Show($"Applying the negative controls failed:\n\n{ex.Message}", "Negative Controls",
                    MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        /// <summary>
        /// True while a project load owns the wait screen. Steps that run inside a load and normally show and hide the
        /// screen themselves (the Explorer's PCA/UMAP, k-means) then only report progress on it: hiding it would
        /// uncover a window that is still loading.
        /// </summary>
        public bool IsLoadingProjectData { get; private set; }

        private async void MainControlTab_DataLoaded(object sender, EventArgs e)
        {
            var work = PrepareViewsAfterLoadAsync();
            _postLoadWork = work;
            await work;
        }

        private async Task PrepareViewsAfterLoadAsync()
        {
            // MainControl hides the wait screen once the files are read; these steps are the larger part of a load.
            LoadingOverlay.SetProgress("Applying filters...");
            LoadingOverlay.Show();

            try
            {
                // The view, colour mode and contaminant cutoff saved with the project are read first, before any step
                // below touches the Explorer: a change of either list writes it back to the project, so a later read
                // could find what a step of this load selected (Cell Type, after classifying) instead of what the user
                // saved.
                var saved = await ReadSavedExplorerStateAsync();

                // Every Explorer view says when negative controls changed the data it shows.
                var removal = MainControlTab.BackgroundRemoval;
                PeptideTicTab.NegativeControlTag = removal?.HeaderTag() ?? string.Empty;

                // Store original data in filter service: the object the load built (a filter pass started during the
                // load would already have replaced GetCurrentData with its plate-filtered copy of the previous data).
                var originalData = MainControlTab.AnalysisData ?? MainControlTab.LoadedData;
                _dataFilterService.SetOriginalData(originalData);
                _dataFilterService.InvalidatePlateMappingCache();
                await _dataFilterService.LoadPlateMappingAsync(_parquetService, _plateService);
                _dataFilterService.SelectedPlateIds = PlateFilterControl.GetSelectedPlateIds();

                // One filter pass per load: every setting it depends on is in place before it runs. The cutoffs are
                // set on the filter service directly, the contaminants and their ratios are known, and the views that
                // draw from its event have their database.
                await TakePendingProteinCutoffsAsync();
                if (saved.ContaminantCutoff is double contaminantCutoff)
                    _dataFilterService.ContaminantRatioCutoff = contaminantCutoff;
                // The Explorer's embedding settings and confidence thresholds are in place before anything is drawn or
                // classified with them.
                await PeptideTicTab.SetDatabaseService(_projectDatabaseService);

                // Load protein annotations (and the contaminants marked in the project) before the pass and the matrix.
                LoadingOverlay.SetProgress("Loading protein annotations...");
                await ProteinMatrixTab.LoadProteinAnnotationsAsync(_currentProjectPath);
                SetContaminantRatios(originalData);

                LoadingOverlay.SetProgress("Applying filters...");
                await _dataFilterService.ApplyFiltersAsync(_parquetService);

                // When MainControlTab finishes loading, populate other tabs with the same data. The pass's event has
                // already given the Explorer this data; this call also clears a selection left from before the load.
                LoadingOverlay.SetProgress("Building the Explorer...");
                PeptideTicTab.SetContaminantRatioExcludedRuns(_dataFilterService.ContaminantRatioExcludedRuns);
                PeptideTicTab.SetExcludedRuns(_dataFilterService.StoredExclusions);
                PeptideTicTab.UpdateChart(_dataFilterService.ProteinCutoffFilteredData ?? _dataFilterService.FilteredData);

                // Load raw file ID mapping for exclusion tracking
                var rawFileIdMapping = await _parquetService.GetRawFileNameToIdMappingAsync();
                PeptideTicTab.SetRawFileIdMapping(rawFileIdMapping);

                // Pass plate mapping for batch effect correction
                PeptideTicTab.SetPlateMapping(_dataFilterService.RawFileToPlateId, _dataFilterService.PlateIdToName);


                // Initialize protein coverage panel
                LoadingOverlay.SetProgress("Preparing protein coverage...");
                await InitializeProteinCoverageAsync();

                // Subscribe to contaminant changes (unsubscribe first to avoid duplicates)
                ProteinMatrixTab.ContaminantsUpdated -= ProteinMatrixTab_ContaminantsUpdated;
                ProteinMatrixTab.ContaminantsUpdated += ProteinMatrixTab_ContaminantsUpdated;

                // Enable cell type classification if transcriptomic database is loaded
                bool cellTypeAvailable = MainControlTab.IsTranscriptomicDatabaseLoaded();
                PeptideTicTab.EnableCellTypeClassification(cellTypeAvailable);

                // Of the project's runs, not of those the plate bar leaves: with every plate unticked the colouring stays offered.
                PeptideTicTab.EnableBioConditionClassification(originalData?.BiologicalConditionPerFile.Count > 0);



                // The labels the project holds are shown as they are, those of the marker panels whether or not a reference
                // is loaded. An open or a reload computes and writes none: the header says when a pass would make them
                // otherwise now, and how many cells have none. Only a change the user made since is followed by a pass
                // here: an import (the new runs), the negative controls. The
                // Explorer is not turned to Cell Type here: that choice writes the view and colour on screen to the
                // project, and the saved ones are not on yet. The restore below turns it to Cell Type when the project
                // saved no colour mode.
                bool replaceAfterBackgroundChange = _session?.ReclassifyAfterBackgroundChange == true;
                if (await StoredLabelsAreMarkerLabelsAsync())
                {
                    LoadingOverlay.SetProgress("Loading marker classes...");
                    await ShowStoredMarkerLabelsAsync(selectCellTypeMode: false, refresh: replaceAfterBackgroundChange);
                }
                else
                {
                    LoadingOverlay.SetProgress("Reading cell types...");
                    if (cellTypeAvailable)
                        _beforeLoadClassificationForTest?.Invoke();
                    bool storedOnly = !cellTypeAvailable || !replaceAfterBackgroundChange && _session?.ClassifyNewRuns != true;
                    await AutoRunCellTypeClassificationAsync(selectCellTypeMode: false, storedOnly: storedOnly,
                        replaceStored: replaceAfterBackgroundChange);
                }

                // Restore checkbox states from database
                LoadingOverlay.SetProgress("Restoring the saved view...");
                await RestoreCheckedStatesAsync(saved);

                // The Protein Matrix is filled after the restore: its condition headers take the Explorer's condition
                // colours, which the restore has just put back, and it keeps them until it is filled again.
                ProteinMatrixTab.FollowSession(_session, () => (ProteinMatrixData(), _dataFilterService.HvpResults));
                // The views that hold a copy of the data follow the session too: rebuilt now if open, otherwise when shown.
                ExportPLPControl.FollowSession(_session, ReadExportPanelContentAsync);
                ProjectBrowserDialog.FollowSession(_session);
                PeptideTicTab.ProteinCoveragePanel.FollowSession(_session);

                // BioTessera renders only when this flag is set, and until now only an Explorer selection change
                // set it - so going straight to the BioTessera tab after a load gave a permanently blank panel.
                _bioTesseraNeedsUpdate = true;

                // The steps above redraw the Explorer without waiting for it (PCA/UMAP run in the background); the
                // project is not ready until the last redraw has finished.
                LoadingOverlay.SetProgress("Drawing the Explorer...");
                await PeptideTicTab.WhenChartIdleAsync();

                // Views that hold their own copy are rebuilt from the new data when they are on screen (after the
                // negative controls were re-applied, for example): a BioTessera map here; the export panel follows the
                // session (above), so it never exports the earlier data under a settings file describing the new removal.
                if (MainTabControl.SelectedIndex == 3)
                {
                    _bioTesseraNeedsUpdate = false;
                    LoadingOverlay.SetProgress("Updating BioTessera...");
                    await UpdateBioTesseraTabAsync();
                }
                await UpdatePipelineStatusAsync();
            }
            catch (Exception ex)
            {
                // Not under the wait screen: the user has to read and dismiss this.
                LoadingOverlay.Hide();
                MessageBox.Show($"Error loading data:\n\n{ex.Message}", "Error",
                    MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }


        private async void PeptideTicTab_SelectionChangedForBioTessera(object? sender, EventArgs e)
        {
            _bioTesseraNeedsUpdate = true;
            await ReportingFailuresAsync(BioTesseraNotUpdated, RefreshBioTesseraWhenVisibleAsync);
        }

        private async void PeptideTicTab_BioTesseraCellClicked(object? sender, string runId)
        {
            if (!_hasOpenProject || _projectLoadInProgress || !BioTesseraTabItem.IsEnabled)
                return;

            _bioTesseraAtlasCell = runId;
            MainTabControl.SelectedItem = BioTesseraTabItem;
            await ReportingFailuresAsync(BioTesseraNotUpdated, RefreshBioTesseraWhenVisibleAsync);
        }

        private async void ProteinMatrixTab_ContaminantsUpdated(object? sender, EventArgs e) =>
            await ReportingFailuresAsync("The contaminant list is saved, but not everything on screen follows it. " +
                "File, Reload Project Data applies it everywhere.", RecomputeContaminantRatiosAsync);

        private async Task RecomputeContaminantRatiosAsync()
        {
            var originalData = _dataFilterService?.OriginalData;
            if (originalData == null || !_hasOpenProject) return;
            var session = _session;
            bool listChanged = !(originalData.ContaminantIds ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase))
                .SetEquals(ProteinMatrixTab.ContaminantIds);

            SetContaminantRatios(originalData);

            // Re-apply filters so PCA/UMAP/classification/HVP exclude contaminants. The pass's event draws the Explorer again
            // with the new ratios (excluded runs stay in it, grey) and keeps what is selected there.
            await ApplyFiltersWithWaitScreenAsync(_dataFilterService, _parquetService, "the contaminant list");

            // The classifiers read the data without the contaminants, so labels made with the earlier list are stale: they
            // are no longer shown or exported, and the next classification recomputes them (marker labels at once).
            if (listChanged && IsCurrent(session))
                await InvalidateLabelsAfterContaminantsAsync();
        }

        /// <summary>
        /// After a new contaminant list: the labels shown were made from the earlier input, so they are cleared, the next
        /// profile classification recomputes instead of serving stored labels, and marker labels are classified again.
        /// </summary>
        private async Task InvalidateLabelsAfterContaminantsAsync()
        {
            using var hold = HoldProjectForChange();
            await SetReclassifyPendingAsync(true);
            // Forgetting the labels turns a Cell Type colouring away; it comes back with the labels, and no other colouring
            // the user has on is changed.
            bool colouredByCellType = ExplorerColourMode() == "CellType";
            ForgetCellTypeLabels();
            try
            {
                if (_session is { } session && await StoredLabelsAreMarkerLabelsAsync())
                {
                    session.MarkerLabelsStale = true;
                    LoadingOverlay.SetMessage("Applying Contaminants...");
                    LoadingOverlay.SetProgress("Classifying cells on their markers again...");
                    LoadingOverlay.Show();
                    await ShowStoredMarkerLabelsAsync(selectCellTypeMode: colouredByCellType, refresh: true);
                }
                else
                    await AutoRunCellTypeClassificationAsync(selectCellTypeMode: colouredByCellType, storedOnly: true);
            }
            finally
            {
                LoadingOverlay.Hide();
            }
            await UpdatePipelineStatusAsync();
        }

        /// <summary>
        /// Gives <paramref name="originalData"/> the contaminants marked in the Protein Matrix and each run's contaminant
        /// ratio, which the next filter pass uses for its contaminant stages.
        /// </summary>
        private void SetContaminantRatios(ProteomicsData originalData)
        {
            var contaminantIds = ProteinMatrixTab.ContaminantIds;
            originalData.ContaminantIds = new HashSet<string>(contaminantIds, StringComparer.OrdinalIgnoreCase);

            // The ratio is a QC of the sample as injected, so it comes from the data as loaded, for the runs the analyses
            // keep. Negative-control background removal takes out exactly the proteins that make a cell look dirty
            // (keratins and trypsin are frequent in blanks): from the cleaned data the ratio would fall toward 0 and the
            // contaminant cutoff would stop removing contaminated cells.
            var measured = MainControlTab.LoadedData ?? originalData;

            // Build a NEW dictionary to avoid mutating one that FilterByContaminantRatio may be iterating
            var newRatios = new Dictionary<string, double>();
            if (contaminantIds.Count > 0)
            {
                foreach (var rawFile in originalData.RawFileNames)
                    newRatios[rawFile] = measured.SignalShare(rawFile, contaminantIds);
            }

            // Atomic swap - safe even if ApplyFiltersAsync is reading the old reference
            originalData.TargetProteinRatioPerFile = newRatios;
        }

        /// <summary>
        /// What the Protein Matrix shows after a load: the runs the filter pass keeps, with every protein row the loaded
        /// data has for them. The pass takes the contaminant rows out of its data; the matrix keeps every contaminant of
        /// the loaded data, because it is where a contaminant is unmarked: also one that no kept run detects (its runs
        /// filtered out by a plate, a cutoff or the contaminant cutoff itself), with empty cells.
        /// </summary>
        private ProteomicsData? ProteinMatrixData()
        {
            var filtered = _dataFilterService.FilteredData;
            var loaded = _dataFilterService.OriginalData;
            if (filtered == null || loaded == null)
                return null;   // no data loaded: the matrix holds none
            var runs = new HashSet<string>(filtered.RawFileNames, StringComparer.Ordinal);
            // The matrix lists quantities: a protein group identified without one in these runs is counted elsewhere.
            var rows = new Dictionary<string, Dictionary<string, double>>(
                filtered.ProteinQuantMatrix.Where(row => row.Value.Count > 0), filtered.ProteinQuantMatrix.Comparer);
            foreach (string protein in loaded.ContaminantIds)
            {
                if (rows.ContainsKey(protein) || !loaded.ProteinQuantMatrix.TryGetValue(protein, out var perRun))
                    continue;
                rows[protein] = perRun.Where(v => runs.Contains(v.Key)).ToDictionary(v => v.Key, v => v.Value);
            }

            return new ProteomicsData
            {
                RawFileNames = filtered.RawFileNames,
                BiologicalConditionPerFile = filtered.BiologicalConditionPerFile,
                ProteinToGeneMap = filtered.ProteinToGeneMap,
                ContaminantIds = new HashSet<string>(loaded.ContaminantIds, StringComparer.OrdinalIgnoreCase),
                ProteinQuantMatrix = rows,
                IsGeneMatrix = filtered.IsGeneMatrix,
                RowsAreProteinGroups = filtered.RowsAreProteinGroups,
                TotalRawFiles = filtered.RawFileNames.Count,
                TotalProteinGroups = rows.Count,
                // What the numbers are stays with the runs the matrix shows, so its status can say so.
                IdentificationFilter = filtered.IdentificationFilter,
                ProteinQuantityLabel = filtered.ProteinQuantityLabel,
                ParallaxAddedPerFile = filtered.ParallaxAddedPerFile,
                ParallaxExcludedRuns = filtered.ParallaxExcludedRuns,
                FilterRecordPerFile = filtered.FilterRecordPerFile,
            };
        }

        /// <summary>
        /// The protein cutoffs restored at open are set on the filter service directly, and moving their controls to the
        /// same values started a debounced re-apply, which would run a second filter pass during the load. That re-apply
        /// is cancelled; the filter service takes what the controls show, and a change still waiting is saved, as its
        /// own pass would have saved it.
        /// </summary>
        private async Task TakePendingProteinCutoffsAsync()
        {
            bool lowerPending = _proteinCutoffDebounceTimer?.IsEnabled == true;
            bool upperPending = _maxProteinCutoffDebounceTimer?.IsEnabled == true;
            _proteinCutoffDebounceTimer?.Stop();
            _maxProteinCutoffDebounceTimer?.Stop();

            _dataFilterService.ProteinCutoff = MainControlTab.ProteinCutoff;
            _dataFilterService.UpperProteinCutoff = MainControlTab.MaxProteinCutoff;
            if (_projectDatabaseService == null)
                return;
            // The restore itself starts the wait as well: the value the project holds already is not written again.
            if (lowerPending)
                await SaveIfChangedAsync(SETTING_PROTEIN_CUTOFF, MainControlTab.ProteinCutoff.ToString(), "800");
            if (upperPending)
                await SaveIfChangedAsync(SETTING_UPPER_PROTEIN_CUTOFF, MainControlTab.MaxProteinCutoff.ToString(), "99999");
        }

        private async Task SaveIfChangedAsync(string setting, string value, string unset)
        {
            if (await _projectDatabaseService.GetSettingAsync(setting, unset) != value)
                await _projectDatabaseService.SetSettingAsync(setting, value);
        }

        /// <summary>What the project saved about the Explorer: its view, its colour mode and the contaminant cutoff.</summary>
        private sealed record SavedExplorerState(string? View, string? Color, double? ContaminantCutoff);

        /// <summary>The Explorer state saved with the project (each part null when none is saved).</summary>
        private async Task<SavedExplorerState> ReadSavedExplorerStateAsync()
        {
            if (_projectDatabaseService == null) return new SavedExplorerState(null, null, null);
            string? cutoff = await _projectDatabaseService.GetSettingAsync("ContaminantRatioCutoff");
            return new SavedExplorerState(
                await _projectDatabaseService.GetSettingAsync("ViewMode"),
                await _projectDatabaseService.GetSettingAsync("ColorMode"),
                double.TryParse(cutoff, System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out double value) ? value : null);
        }

        /// <summary>
        /// Restores the Explorer's legend, colours, contaminant cutoff, view and colour mode, the last three from
        /// <paramref name="saved"/>, read at the start of the load. The legend, "Hide Grey Dots", the colour mode and the
        /// view together decide which cells an embedding is built from, so they go on together, after the cells are
        /// classified: a PCA or UMAP view is then computed once, from the saved cohort. A project that saved no colour
        /// mode is shown in Cell Type when its cells have classes, without writing that choice to the project.
        /// </summary>
        private async Task RestoreCheckedStatesAsync(SavedExplorerState saved)
        {
            if (_projectDatabaseService == null) return;

            var cellTypeColors = await _projectDatabaseService.GetSettingAsync("CellTypeColors");
            var bioConditionColors = await _projectDatabaseService.GetSettingAsync("BioConditionColors");
            var plateColors = await _projectDatabaseService.GetSettingAsync("PlateColors");

            // The Explorer reads its own legend state: the unticked values, escaped (older projects: the ticked lists).
            await PeptideTicTab.RestoreLegendStateAsync(_projectDatabaseService);

            // "Hide Grey Dots" is restored with the checked sets, not separately: the two together decide which
            // cells the embedding is built from, so reopening a project with one restored and the other not would
            // show a different cohort than the user left.
            var hideGrey = await _projectDatabaseService.GetSettingAsync("HideGreyDots");
            if (!string.IsNullOrEmpty(hideGrey) && bool.TryParse(hideGrey, out bool hideGreyValue))
                PeptideTicTab.RestoreHideGreyDots(hideGreyValue);

            // The colours go on before the view and colour mode, so that whatever those draw is drawn in them.
            if (cellTypeColors != null || bioConditionColors != null || plateColors != null)
            {
                PeptideTicTab.RestoreColorMaps(cellTypeColors, bioConditionColors, plateColors);

                // Also restore plate colors to PlateFilterControl (button rectangles)
                if (!string.IsNullOrEmpty(plateColors))
                {
                    var plateColorMap = ColorMapper.ParseSavedColors(plateColors);
                    if (plateColorMap.Count > 0)
                    {
                        PlateFilterControl.RestorePlateColors(plateColorMap);

                        // Re-push updated colors to all consumers
                        PeptideTicTab.SetPlateColorMap(PlateFilterControl.GetPlateColorMap());
                        MainControlTab.SetPlateColorMap(PlateFilterControl.GetPlateColorMapById());
                        RedrawProteinGroupsCharts();   // drawn by the load's filter pass in the default colours
                    }
                }
            }

            // The cutoff is already in force in the filter service (the load set it before its pass); the slider only
            // shows it.
            if (saved.ContaminantCutoff is double cutoffValue)
                PeptideTicTab.RestoreContaminantCutoff(cutoffValue);

            // The view mode and Color-by mode decide what the Explorer is actually showing. Restoring the
            // dimensionality-reduction settings without them meant a project saved on a UMAP reopened on the
            // Peptides-vs-TIC scatter, looking nothing like the analysis that was saved.
            // With no colour mode saved, Cell Type; it is taken only when its item is enabled (the cells have classes).
            // Without labels the cells are coloured by condition instead; the saved choice stays saved.
            string colour = string.IsNullOrEmpty(saved.Color) ? "CellType" : saved.Color;
            PeptideTicTab.RestoreViewState(saved.View, colour == "CellType" && _session?.Predictions is not { Count: > 0 } ? "BioCondition" : colour);

            // One redraw at the end, with the legend, colours, view and colour mode all in place: when the view and
            // colour mode did not change, nothing else would draw the restored colours.
            PeptideTicTab.RefreshAfterRestore();
        }

        /// <summary>
        /// The data every cell-type classification runs on: all runs of the last load, after negative-control
        /// background removal. Never the copy a filter pass leaves in the Explorer or the bar chart, which holds only
        /// the runs of the ticked plates: the filters decide which classified runs are drawn, not which runs are
        /// classified, so a run of an unticked plate keeps its stored class and has it again when the plate is ticked.
        /// </summary>
        private ProteomicsData? ClassificationData => MainControlTab.AnalysisData;

        /// <summary>What a classification request came to: labels shown, or why none were.</summary>
        private enum ClassificationRequest { Shown, NoData, NoImport, Superseded, NoLabels }

        /// <summary>
        /// The one classification request of the window. It shows the labels the project of <paramref name="session"/> holds,
        /// as they are stored; cells without one are classified with its reference and the project's classification settings
        /// (key markers, excluded types, prior weights, marker options), unless <paramref name="storedOnly"/>. After a change
        /// this session made to the data (<see cref="ProjectSession.ReclassifyPending"/>) every cell is classified again. The
        /// labels go to the Explorer
        /// (<paramref name="selectCellTypeMode"/> turns it to Cell Type; with <paramref name="showNoLabels"/> a pass that
        /// made none is shown too). Progress goes to <paramref name="progress"/>. When another project becomes current
        /// meanwhile, nothing is shown or stored. What the user sees around it, the wait screen and the messages, is the
        /// caller's. A failure is thrown.
        /// </summary>
        private async Task<ClassificationRequest> RequestClassificationAsync(ProjectSession? session, IProgressReporter progress,
            bool selectCellTypeMode, bool showNoLabels, bool storedOnly = false, bool replaceStored = false)
        {
            var proteomicsData = ClassificationData;
            if (proteomicsData == null)
                return ClassificationRequest.NoData;
            // Labels of the marker classes are the project's: only a reclassify the user asks for replaces them.
            if (await StoredLabelsAreMarkerLabelsAsync())
                return await ShowStoredMarkerLabelsAsync(selectCellTypeMode, refresh: replaceStored && !storedOnly)
                    ? ClassificationRequest.Shown : ClassificationRequest.NoLabels;

            int? importId = await _parquetService.GetMostRecentImportIdAsync();
            if (!IsCurrent(session))
                return ClassificationRequest.Superseded;
            if (!importId.HasValue)
                return ClassificationRequest.NoImport;

            // The project's key markers, exclusions and weights, whether or not the reference browser was opened
            var classification = await ClassificationSettingsStore.CurrentAsync(session!.ReferenceDatabasePath, ProjectBrowserDialog?.OmicBrowser);
            bool recompute = replaceStored && !storedOnly;
            var appendRuns = !storedOnly && !recompute && session.ClassifyNewRuns
                ? await _parquetService.GetRawFileNamesOfImportAsync(importId.Value)
                : null;
            if (!IsCurrent(session))
                return ClassificationRequest.Superseded;
            var predictions = await MainControlTab.GetCellTypePredictionsAsync(
                proteomicsData,
                session.ReferenceDatabasePath,
                importId.Value,
                progress,
                classification.MarkersToApply,
                forceRecompute: recompute,
                classification.ExcludedCellTypes,
                classification.PriorWeights,
                markerOptions: classification.MarkerOptions,
                storedOnly: storedOnly,
                appendRuns: appendRuns);
            // Another project opened while the cells were classified: nothing of this one is written into it.
            if (!IsCurrent(session))
                return ClassificationRequest.Superseded;
            bool made = predictions != null && predictions.Count > 0;
            if (recompute && made)
                await SetReclassifyPendingAsync(false);

            if (!made && !showNoLabels)
            {
                PeptideTicTab.ShowNotClassified(MainControlTab.IsTranscriptomicDatabaseLoaded()
                    ? proteomicsData.RawFileNames.Count(run => _dataFilterService?.StoredExclusions?.ContainsKey(run) != true)
                    : 0);
                return ClassificationRequest.NoLabels;
            }
            await ShowPredictionsAsync(session, predictions, MainControlTab.GetCellTypeColorMap(), selectCellTypeMode);
            return made ? ClassificationRequest.Shown : ClassificationRequest.NoLabels;
        }

        /// <summary>
        /// The classification request of a load (<paramref name="storedOnly"/>: the project's labels alone) and of an accepted
        /// offer. With <paramref name="selectCellTypeMode"/> the Explorer turns to Cell Type colouring once the cells have
        /// classes.
        /// </summary>
        private async Task AutoRunCellTypeClassificationAsync(bool selectCellTypeMode = true, bool storedOnly = false, bool replaceStored = false)
        {
            var session = _session;
            try
            {
                // A background pass: no wait screen, and nothing said when there is no data, import or label.
                await RequestClassificationAsync(session, new SilentProgressReporter(), selectCellTypeMode, showNoLabels: false, storedOnly, replaceStored);
            }
            catch (Exception ex)
            {
                // A pass overtaken by a newer one (another reference or method, or another project) publishes nothing.
                if (ex is OperationCanceledException || !IsCurrent(session))
                    return;
                // A background operation: no dialog, but the Explorer header says the classification failed and why.
                PeptideTicTab.ShowClassificationFailure(ex.GetBaseException().Message);
            }
        }

        /// <summary>True when the labels stored with the project come from the marker classifier.</summary>
        private async Task<bool> StoredLabelsAreMarkerLabelsAsync()
        {
            if (string.IsNullOrEmpty(_projectReferenceDatabasePath)) return false;
            try
            {
                string? method = ProjectClassificationMethod.StoredRowMethod(
                    await new CellTypeClassificationService(_projectReferenceDatabasePath).GetStoredScorerMethodAsync());
                return string.Equals(method, MarkerClassificationService.MarkerScorerMethod, StringComparison.OrdinalIgnoreCase);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[StoredLabelsAreMarkerLabelsAsync] {ex.Message}");
                return false;
            }
        }

        /// <summary>
        /// Silent progress reporter that doesn't update UI
        /// </summary>
        private class SilentProgressReporter : IProgressReporter
        {
            public void ReportMessage(string message)
            {

            }

            public void ReportProgress(string progress)
            {
                // Silent
            }
        }

        private async void PeptideTicTab_CellTypePredictionsRequested(object? sender, EventArgs e)
        {
            var session = _session;
            // Asked while a project opens or its data reloads: a restore of a saved Cell Type colouring, not a choice of
            // the user, and the load has shown the labels there are.
            if (_projectLoadInProgress || IsLoadingProjectData)
                return;
            try
            {
                LoadingOverlay.SetMessage("Computing Cell Type Classifications");
                LoadingOverlay.SetProgress("Analyzing protein expression patterns...");
                LoadingOverlay.Show();

                var outcome = await RequestClassificationAsync(session, new LoadingOverlayProgressReporter(LoadingOverlay),
                    selectCellTypeMode: false, showNoLabels: true);
                if (outcome == ClassificationRequest.Superseded)
                    return;   // the wait screen is the project's that is opening now, or was taken down with this one
                LoadingOverlay.Hide();
                if (outcome == ClassificationRequest.NoData)
                    MessageBox.Show("No data loaded.", "Error", MessageBoxButton.OK, MessageBoxImage.Warning);
                else if (outcome == ClassificationRequest.NoImport)
                    MessageBox.Show("No import data found.", "Error", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            catch (Exception ex)
            {
                // A pass overtaken by a newer one (another reference or method, or another project) publishes nothing:
                // no message, and the wait screen is left to the work that overtook it.
                if (ex is OperationCanceledException || !IsCurrent(session))
                    return;
                LoadingOverlay.Hide();
                MessageBox.Show($"Error computing cell type predictions:\n\n{ex.Message}",
                    "Error", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        /// <summary>The marker classifier of the project at <paramref name="databasePath"/>, on the data every view shows.</summary>
        private MarkerClassificationService MarkersOnLoadedData(string databasePath) => new(databasePath)
        {
            LoadedData = MainControlTab.LoadedData,
            BackgroundRemoval = MainControlTab.BackgroundRemoval,
        };

        /// <summary>
        /// After a marker-only classification (no reference profile loaded), the results are already saved to
        /// raw_file_cell_type_classifications. Load them and push them straight into the scatter: this unlocks the
        /// main-screen "Cell Type" colour option, caches the predictions (so re-selecting it works without a profile),
        /// and selects Cell Type mode.
        /// </summary>
        private async void ProjectBrowserDialog_MarkerCellsClassified(object? sender, EventArgs e)
        {
            var session = _session;
            try
            {
                if (await ShowStoredMarkerLabelsAsync(selectCellTypeMode: true))
                    await UpdatePipelineStatusAsync();
            }
            catch (Exception ex)
            {
                ReportFailure(session, "The cells were classified on their markers, but the Explorer could not show the labels. " +
                    "File, Reload Project Data reads them again.", ex);
            }
        }

        /// <summary>
        /// Shows the labels a marker classification stored for the project's runs: they become the session's predictions
        /// and the Explorer's, coloured by marker class, and Cell Type colouring becomes available. With
        /// <paramref name="selectCellTypeMode"/> the Explorer turns to it. False when no labels are stored. Labels made
        /// from another input than the panels' current one (a class or marker switched off, a setting or the data changed)
        /// are shown as they are, and the header says so. Only after a change of the data in this session
        /// (<see cref="ProjectSession.MarkerLabelsStale"/>) are the cells classified on the current panels first; when that
        /// stores nothing (no class left to score) nothing is shown.
        /// </summary>
        private async Task<bool> ShowStoredMarkerLabelsAsync(bool selectCellTypeMode, bool refresh = false)
        {
            var session = _session;
            if (session == null || MainControlTab.LoadedData == null) return false;

            int? importId = await session.Parquet.GetMostRecentImportIdAsync();
            if (!importId.HasValue || !IsCurrent(session)) return false;

            var markers = MarkersOnLoadedData(session.ReferenceDatabasePath);
            bool current = await markers.StoredLabelsMatchCurrentInputAsync();
            if (refresh && session.MarkerLabelsStale)
            {
                if (!IsCurrent(session)) return false;
                bool classified = (await markers.ClassifyAndStoreAsync()).Count > 0;
                if (!classified || !IsCurrent(session) || !(current = await markers.StoredLabelsMatchCurrentInputAsync())) return false;
                session.MarkerLabelsStale = false;
            }
            if (!IsCurrent(session)) return false;

            var predictions = await new CellTypeClassificationService(session.ReferenceDatabasePath)
                .LoadCellTypeClassificationsAsync();
            if (predictions == null || predictions.Count == 0 || !IsCurrent(session)) return false;
            if (!current)
                foreach (var call in predictions.Values)
                    call.MadeOtherwise = StoredCallOrigin.OtherMarkerInput;

            PeptideTicTab.EnableCellTypeClassification(true);
            await ShowPredictionsAsync(session, predictions, BuildMarkerCellTypeColorMap(predictions), selectCellTypeMode);
            return true;
        }

        /// <summary>
        /// The project's labels as the Explorer shows them: the session's stored labels under the Explorer's confidence
        /// thresholds (<see cref="ConfidenceThresholdView"/>). What the views export is what the user sees.
        /// </summary>
        private Dictionary<string, CellTypePredictionResult>? ShownPredictions =>
            ConfidenceThresholdView.Apply(_session?.Predictions, PeptideTicTab.ConfidenceThresholds);

        /// <summary>
        /// As <see cref="ShowPredictions"/>, with the cell types drawn in the colours saved with the project where the user
        /// recoloured them (the project's "CellTypeColors"); the classifier's colours stand for the rest. A recolour so
        /// survives a reclassify, as it survives a reopen.
        /// </summary>
        private async Task ShowPredictionsAsync(ProjectSession? session, Dictionary<string, CellTypePredictionResult>? predictions,
            Dictionary<string, System.Windows.Media.Color>? colorMap, bool selectCellTypeMode = false)
        {
            if (!IsCurrent(session))
                return;
            if (colorMap != null)
            {
                var saved = ColorMapper.ParseSavedColors(await _readSavedCellTypeColours(session!));
                // Another project opened during the read: these labels and colours are not written into it.
                if (!IsCurrent(session))
                    return;
                if (saved.Count > 0)
                {
                    colorMap = new Dictionary<string, System.Windows.Media.Color>(colorMap, colorMap.Comparer);
                    foreach (var (cellType, colour) in saved)
                        if (colorMap.ContainsKey(cellType))
                            colorMap[cellType] = colour;
                }
            }
            ShowPredictions(session, predictions, colorMap, selectCellTypeMode);
        }

        /// <summary>
        /// The one place the project's cell-type labels change: the session holds them for every view that shows or
        /// exports them, and the Explorer draws the same object. Null clears them. Labels of a <paramref name="session"/>
        /// that is no longer the open project are dropped: they belong to a project closed or replaced meanwhile.
        /// </summary>
        private void ShowPredictions(ProjectSession? session, Dictionary<string, CellTypePredictionResult>? predictions,
            Dictionary<string, System.Windows.Media.Color>? colorMap, bool selectCellTypeMode = false)
        {
            if (!IsCurrent(session))
                return;
            session!.Predictions = predictions;
            PeptideTicTab.SetCellTypePredictions(predictions, colorMap, selectCellTypeMode);

            // How many cells of the project have no call, for the header; the marker classes leave the excluded runs out.
            var excluded = _dataFilterService?.StoredExclusions;
            PeptideTicTab.ShowNotClassified(predictions is not { Count: > 0 } && !MainControlTab.IsTranscriptomicDatabaseLoaded() ? 0
                : ClassificationData?.RawFileNames.Count(run => predictions?.GetValueOrDefault(run)?.TopCellType == null
                    && excluded?.ContainsKey(run) != true) ?? 0);
        }

        /// <summary>
        /// True while <paramref name="session"/> is the project open in the window. Work started for one project checks
        /// it after each wait, so that nothing it finishes is written into a project opened since.
        /// </summary>
        private bool IsCurrent(ProjectSession? session) => session != null && ReferenceEquals(session, _session);

        /// <summary>The read of a project's saved cell-type colours ("CellTypeColors"); a field, so that a test can hold it back.</summary>
        private Func<ProjectSession, Task<string?>> _readSavedCellTypeColours =
            async session => await session.Database.GetSettingAsync("CellTypeColors");

        /// <summary>
        /// Assigns each marker class name its colour from the palette the profile classes use, in name order: distinct
        /// for up to 30 classes and never yellow. "Unassigned" is light grey and "Undetermined" a darker grey.
        /// </summary>
        private static Dictionary<string, System.Windows.Media.Color> BuildMarkerCellTypeColorMap(
            Dictionary<string, CellTypePredictionResult> predictions)
        {
            var names = predictions.Values.Select(p => p.TopCellType)
                .Where(s => !string.IsNullOrEmpty(s))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(s => s, StringComparer.OrdinalIgnoreCase)
                .ToList();
            var classes = names.Where(t => !string.Equals(t, "Unassigned", StringComparison.OrdinalIgnoreCase)).ToList();
            var palette = CellTypeClassificationManager.CellTypePalette(classes.Count);

            var map = new Dictionary<string, System.Windows.Media.Color>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < classes.Count; i++)
                map[classes[i]] = palette[i];
            foreach (var t in names.Except(classes, StringComparer.OrdinalIgnoreCase))
                map[t] = System.Windows.Media.Color.FromRgb(0xc8, 0xc8, 0xc8);
            // Cells under the confidence threshold are shown as Undetermined, so the legend and the points need its
            // colour too: the grey the profile classes use for it, apart from Unassigned's lighter grey.
            map[ConfidenceThresholdView.Undetermined] = System.Windows.Media.Color.FromRgb(180, 180, 180);
            return map;
        }

        private async void PeptideTicTab_ExportDiagnosticsRequested(object? sender, EventArgs e)
        {
            try
            {
                var predictions = ShownPredictions;

                if (predictions == null || predictions.Count == 0)
                {
                    MessageBox.Show("No cell type predictions available to export.", 
                        "Export Diagnostics", MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }

                if (ClassificationData == null)
                {
                    MessageBox.Show("No proteomics data loaded.", 
                        "Export Diagnostics", MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }

                // Show save dialog
                var saveDialog = new Microsoft.Win32.SaveFileDialog
                {
                    Filter = "Tab-separated values (*.tsv)|*.tsv|All files (*.*)|*.*",
                    DefaultExt = ".tsv",
                    FileName = "CellType_Diagnostics"
                };

                if (!FilePicker.Show(saveDialog) || !SecondFile.MayWrite(GenePresencePath(saveDialog.FileName)))
                    return;

                LoadingOverlay.SetMessage("Exporting Classification Diagnostics");
                LoadingOverlay.SetProgress("Preparing data...");
                LoadingOverlay.Show();

                string genePresencePath = await ExportDiagnosticsFilesAsync(
                    saveDialog.FileName, new LoadingOverlayProgressReporter(LoadingOverlay));

                LoadingOverlay.Hide();

                MessageBox.Show($"Diagnostics exported successfully to:\n{saveDialog.FileName}\n\nGene presence matrix exported to:\n{genePresencePath}",
                    "Export Complete", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            catch (Exception ex)
            {
                LoadingOverlay.Hide();
                MessageBox.Show($"Error exporting diagnostics:\n\n{ex.Message}",
                    "Error", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        /// <summary>
        /// Writes the classification diagnostics to <paramref name="path"/> and the gene presence by cell type beside it,
        /// and returns the path of the second file. Both read each run's measurements from the data the cells were
        /// classified on, so every predicted run is described by its own values whatever plates or cutoffs are set; the
        /// Explorer's copy holds only the runs it draws, and a run outside it was written with no proteins. Shows no
        /// message: the caller tells the user.
        /// </summary>
        private async Task<string> ExportDiagnosticsFilesAsync(string path, IProgressReporter progress)
        {
            var predictions = ShownPredictions;
            var proteomicsData = ClassificationData
                ?? throw new InvalidOperationException("No proteomics data loaded.");

            await MainControlTab.ExportClassificationDiagnosticsAsync(path, predictions, proteomicsData, progress);

            var genePresencePath = GenePresencePath(path);
            await MainControlTab.ExportGenePresenceByCellTypeAsync(genePresencePath, predictions, proteomicsData, progress);
            return genePresencePath;
        }

        /// <summary>The second file of the diagnostics written to <paramref name="path"/>: the gene presence by cell type.</summary>
        private static string GenePresencePath(string path) => System.IO.Path.Combine(
            System.IO.Path.GetDirectoryName(path),
            System.IO.Path.GetFileNameWithoutExtension(path) + "_GenePresence.tsv");

        private async void PeptideTicTab_ContaminantRatioCutoffChanged(object? sender, double cutoff)
        {
            if (!_hasOpenProject || _dataFilterService == null) return;
            var session = _session;
            double before = _dataFilterService.ContaminantRatioCutoff;
            bool saved = false;
            try
            {
                // Saved with the project first: the cutoff removes cells from the embedding, so a figure made with it
                // has to reopen with the same cohort (as Hide Grey Dots and the checked populations already do), and a
                // cutoff that could not be saved is not put in force.
                if (_projectDatabaseService != null)
                    await _projectDatabaseService.SetSettingAsync("ContaminantRatioCutoff",
                        cutoff.ToString("R", System.Globalization.CultureInfo.InvariantCulture));
                saved = true;
                _dataFilterService.ContaminantRatioCutoff = cutoff;
                await ApplyFiltersWithWaitScreenAsync(_dataFilterService, _parquetService, "the contaminant ratio cutoff");
            }
            catch (Exception ex)
            {
                if (!saved && IsCurrent(session))
                    PeptideTicTab.RestoreContaminantCutoff(before);   // the slider shows the cutoff in force
                ReportFailure(session, saved
                    ? "The new contaminant ratio cutoff is saved, but the cells could not be filtered with it. File, Reload Project Data applies it."
                    : "The new contaminant ratio cutoff could not be saved, so it was not applied. The slider is back at the cutoff in force.", ex);
            }
        }

        private async void ProjectBrowserDialog_ConditionDeleted(object? sender, ConditionDeletedEventArgs e) =>
            await ReloadAfterDeleteAsync("Condition was deleted");

        private async void ProjectBrowserDialog_ImportDeleted(object? sender, EventArgs e) =>
            await ReloadAfterDeleteAsync("The import was deleted");

        /// <summary>Reads the project again after <paramref name="what"/> from it; a failure is said, with what is already done.</summary>
        private async Task ReloadAfterDeleteAsync(string what)
        {
            try
            {
                if (!_hasOpenProject) return;
                await ReloadProjectDataAsync();
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[ReloadAfterDelete] {ex}");
                MessageBox.Show(
                    $"{what} but reloading the project data failed:\n\n{ex.Message}\n\nPlease close and re-open the project.",
                    "Reload Failed",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
            }
        }

        /// <summary>
        /// Click handler for the File &gt; Reload Project Data menu item AND the F5 KeyBinding.
        /// Both routes funnel through here. Signature accepts either RoutedEventArgs (menu)
        /// or ExecutedRoutedEventArgs (KeyBinding) since both inherit from RoutedEventArgs.
        /// </summary>
        private async void ReloadProjectData_Click(object sender, RoutedEventArgs e)
        {
            if (!_hasOpenProject || IsBusy) return;

            try
            {
                await ReloadProjectDataAsync();
            }
            catch (Exception ex)
            {
                MessageBox.Show(
                    $"Reloading project data failed:\n\n{ex.Message}",
                    "Reload Failed",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
            }
        }

        /// <summary>
        /// CanExecute for the F5 KeyBinding: a project is open and no load is running (the menu bar is disabled then too).
        /// </summary>
        private void ReloadProjectData_CanExecute(object sender, System.Windows.Input.CanExecuteRoutedEventArgs e)
        {
            e.CanExecute = _hasOpenProject && !IsBusy;
        }

        /// <summary>
        /// Re-runs the project data load chain after an in-place destructive change
        /// (e.g. cascade delete of a biological condition). Re-pulls the imported
        /// parquet list, reloads plate filter and plate mapping, and pushes the new
        /// data through MainControlTab which propagates to all dependent tabs.
        /// </summary>
        public async Task ReloadProjectDataAsync()
        {
            if (!_hasOpenProject || _parquetService == null) return;

            BeginBusy();
            try
            {
                LoadingOverlay.SetMessage("Reloading Project Data");
                LoadingOverlay.SetProgress("Refreshing imports...");
                LoadingOverlay.Show();
                await Task.Delay(50);

                // 1. Refresh plate filter and plate mapping in the data filter pipeline.
                await PlateFilterControl.LoadPlatesAsync(_currentProjectPath);
                PeptideTicTab.SetPlateColorMap(PlateFilterControl.GetPlateColorMap());
                MainControlTab.SetPlateColorMap(PlateFilterControl.GetPlateColorMapById());
                if (_dataFilterService != null)
                {
                    await _dataFilterService.LoadPlateMappingAsync(_parquetService, _plateService);
                    await _dataFilterService.LoadStoredExclusionsAsync(_projectDatabaseService);
                }

                // 2. Resolve the surviving imports back to disk paths. Imports the database lists but that are not
                //    on disk are reported, never silently dropped - the reload would otherwise quietly shrink the
                //    dataset behind every count and figure on screen.
                var (parquetPaths, expectedImportCount) = await ResolveAndReportImportsAsync("Reloading Project Data");

                // 3. Push refreshed data through MainControlTab; its existing DataLoaded
                //    event chain refreshes ScatterPlot, PeptideTic, ProteinMatrix, etc.
                LoadingOverlay.SetProgress(expectedImportCount > 0
                    ? $"Reloading data from {parquetPaths.Count} of {CountText.Of(expectedImportCount, "file")}..."
                    : "Reloading data from 0 files...");
                var load = await LoadProjectDataAsync(parquetPaths, expectedImportCount - parquetPaths.Count);

                // 4. If the user has the Project Browser dialog open, refresh its inner
                //    controls (omic / plate / conditions) too. When it's collapsed there's
                //    nothing to do; ShowWithDatabaseAsync will reload it next time it opens.
                if (ProjectBrowserDialog.Visibility == Visibility.Visible)
                {
                    LoadingOverlay.SetProgress("Refreshing project browser...");
                    await ProjectBrowserDialog.RefreshAsync();
                }

                LoadingOverlay.Hide();
                await UpdatePipelineStatusAsync();
                // The reload's callers tell the user; a failure is never passed off as a reload that worked.
                ThrowIfLoadFailed(load);
            }
            catch
            {
                LoadingOverlay.Hide();
                throw;
            }
            finally
            {
                EndBusy();
            }
        }

        private async void ProjectBrowserDialog_ReclassifyRequested(object? sender, ReclassifyRequestedEventArgs e) =>
            await ReclassifyFromBrowserAsync(e);

        /// <summary>
        /// What the reference browser's reclassification does, to its end: classifies every run again under the wait
        /// screen and tells the user the outcome. A pass overtaken by a newer one, or by another project, says nothing.
        /// </summary>
        private async Task ReclassifyFromBrowserAsync(ReclassifyRequestedEventArgs e)
        {
            var session = _session;
            try
            {
                // The request's flag and the project's: the browser's close always asks for its markers, and the
                // user's "apply key markers" choice is kept with the project.
                var classification = await ClassificationSettingsStore.CurrentAsync(_projectReferenceDatabasePath, ProjectBrowserDialog?.OmicBrowser);
                bool applyMarkers = e.ApplyKeyMarkers && classification.ApplyKeyMarkers;


                if (applyMarkers)
                {
                    LoadingOverlay.SetMessage("Reclassifying Cells with Key Markers");
                    LoadingOverlay.SetProgress("Applying key marker adjustments...");
                }
                else
                {
                    LoadingOverlay.SetMessage("Reclassifying Cells (Baseline)");
                    LoadingOverlay.SetProgress("Computing baseline scores without marker adjustments...");
                }
                LoadingOverlay.Show();

                if (ClassificationData == null)
                {
                    LoadingOverlay.Hide();
                    MessageBox.Show("No data loaded.", "Error", MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }

                // Calls that a pass would not make the same way (an earlier program, other data) may be behind a figure
                // or a paper: the user is told before they are replaced.
                var held = session?.Predictions;
                if (held?.Values.Any(call => ClassifierMethods.WhyOtherwise(call) != null) == true)
                {
                    LoadingOverlay.Hide();
                    var answer = MessageBox.Show(
                        $"The project holds {held.Values.Count(call => call.TopCellType != null)} cell type calls. {ClassifierMethods.MadeOtherwiseSentence(held.Values)}.\n\n" +
                        "Reclassifying calculates a new set. The present calls are kept in the project: " +
                        "Utils, Earlier Cell Type Calls compares them with the new ones and brings them back.\n\nReclassify all cells now?",
                        "Reclassify All Cells", MessageBoxButton.YesNo, MessageBoxImage.Question);
                    if (answer != MessageBoxResult.Yes || !IsCurrent(session))
                        return;
                    LoadingOverlay.Show();
                }
                var earlierCalls = new EarlierCallsService(_projectReferenceDatabasePath);
                int keptBefore = (await earlierCalls.ListAsync()).Count;

                // Get key markers only if applying them, and get excluded cell types
                var keyMarkers = applyMarkers ? classification.KeyMarkers : null;
                var excludedCellTypes = classification.ExcludedCellTypes;

                var predictions = await ReclassifyAllRunsAsync(e.ClassificationMethod, keyMarkers, excludedCellTypes,
                    classification.PriorWeights, new LoadingOverlayProgressReporter(LoadingOverlay));
                if (!IsCurrent(session))
                {
                    // The project was replaced while its cells were classified; the new one has its own state, the wait
                    // screen included.
                    return;
                }
                if (predictions == null)
                {
                    LoadingOverlay.Hide();
                    MessageBox.Show("No import data found.", "Error", MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }

                LoadingOverlay.Hide();
                await UpdatePipelineStatusAsync();

                // Show summary
                // Distinct marker genes (a gene marking two cell types is still one marker)
                int totalMarkers = keyMarkers?.Values.SelectMany(m => m)
                                       .Distinct(StringComparer.OrdinalIgnoreCase).Count() ?? 0;
                int excludedCount = excludedCellTypes?.Count ?? 0;
                string excludedNote = excludedCount > 0 ? $"\n{CountText.Of(excludedCount, "cell type")} excluded." : "";
                string message = applyMarkers
                    ? $"Reclassification complete!\n\n{predictions.Count} cells reclassified using {CountText.Of(totalMarkers, "key marker")}.{excludedNote}"
                    : $"Baseline reclassification complete!\n\n{predictions.Count} cells reclassified without key marker adjustments.{excludedNote}";
                

                var kept = await earlierCalls.ListAsync();
                if (kept.Count > keptBefore)
                    message += $"\n\n{kept[0].Difference} cell type labels changed. The earlier calls are kept (Utils, Earlier Cell Type Calls).";

                string silent = await Task.Run(() => MainControlTab.SilentChannelsNote());
                if (silent.Length > 0)
                    message += "\n\n" + silent;

                MessageBox.Show(message, "Reclassification Complete", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            catch (Exception ex)
            {
                // A pass overtaken by a newer one (another reference or method, or another project) publishes nothing:
                // no message, and the wait screen is left to the work that overtook it.
                if (ex is OperationCanceledException || !IsCurrent(session))
                    return;
                LoadingOverlay.Hide();
                MessageBox.Show($"Error during reclassification:\n\n{ex.Message}",
                    "Error", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        /// <summary>The Explorer's Reclassify All Cells: the project's own method, markers, weights and exclusions.</summary>
        private async void PeptideTicTab_ReclassifyAllRequested(object? sender, EventArgs e) =>
            await ReclassifyFromBrowserAsync(new ReclassifyRequestedEventArgs { ApplyKeyMarkers = true, ClassificationMethod = await ProjectClassificationMethodAsync() });

        /// <summary>
        /// Utils, Earlier Cell Type Calls: the sets of calls later classifications replaced, to compare with the present
        /// ones, to bring back or to delete.
        /// </summary>
        private async void EarlierCalls_Click(object sender, RoutedEventArgs e)
        {
            if (_session is not { } session || RefuseWhileProjectChangeHeld("show the earlier calls"))
                return;
            try
            {
                var dialog = new EarlierCallsDialog(new EarlierCallsService(session.ReferenceDatabasePath)) { Owner = this };
                await dialog.LoadAsync();
                dialog.ShowDialog();
                if (dialog.Restored)
                    await ShowRestoredCallsAsync(session);
            }
            catch (Exception ex)
            {
                MessageBox.Show($"The earlier cell type calls could not be read:\n\n{ex.Message}", "Earlier Cell Type Calls",
                    MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        /// <summary>Shows the calls the project holds after an earlier set was put back.</summary>
        private async Task ShowRestoredCallsAsync(ProjectSession session)
        {
            if (!IsCurrent(session))
                return;
            MainControlTab.ClearCellTypePredictions();
            // What the user brought back is shown as it is, also after a change of the data in this session.
            session.ReclassifyPending = false;
            session.MarkerLabelsStale = false;
            await RequestClassificationAsync(session, new SilentProgressReporter(), selectCellTypeMode: false, showNoLabels: true, storedOnly: true);
            await UpdatePipelineStatusAsync();
        }

        /// <summary>
        /// Classifies every loaded run again with <paramref name="method"/>, stores the result and hands it to the
        /// Explorer. Returns the predictions, or null when there is no data or no import to store them under. Shows no
        /// message: the caller tells the user.
        /// </summary>
        private async Task<Dictionary<string, CellTypePredictionResult>?> ReclassifyAllRunsAsync(
            string? method,
            Dictionary<string, HashSet<string>>? keyMarkers,
            HashSet<string>? excludedCellTypes,
            Dictionary<string, double>? priorWeights,
            IProgressReporter progress)
        {
            var session = _session;
            var proteomicsData = ClassificationData;
            if (session == null || proteomicsData == null)
                return null;

            // Every step is checked against the project it started for: another one may be opened during a wait, and
            // nothing of this project is written into it.
            int? importId = await session.Parquet.GetMostRecentImportIdAsync();
            if (!importId.HasValue || !IsCurrent(session))
                return null;

            // Persist the selected classifier method to the SAME database the manager reads it from, so its
            // recompute below uses the chosen method. A reclassify that names none keeps the project's own.
            method ??= await ProjectClassificationMethod.ResolveAsync(session.ReferenceDatabasePath);
            if (!IsCurrent(session))
                return null;
            var settings = new ProjectDatabaseService(session.ReferenceDatabasePath);
            string? previousMethod = await settings.GetSettingAsync(ProjectClassificationMethod.Setting, null);
            await settings.SetSettingAsync(ProjectClassificationMethod.Setting, method);
            if (!IsCurrent(session))
                return null;

            // The key markers' strengths and directions, from the same settings the caller read the key markers from.
            var markerOptions = keyMarkers == null ? null
                : (await ClassificationSettingsStore.CurrentAsync(session.ReferenceDatabasePath, ProjectBrowserDialog?.OmicBrowser)).MarkerOptions;
            Dictionary<string, CellTypePredictionResult> predictions;
            try
            {
                predictions = await MainControlTab.GetCellTypePredictionsAsync(
                    proteomicsData,
                    session.ReferenceDatabasePath,
                    importId.Value,
                    progress,
                    keyMarkers,
                    forceRecompute: true,
                    excludedCellTypes,
                    priorWeights,
                    markerOptions);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // A pass that failed or was refused stored nothing: the project's method goes back to the one its stored
                // labels were made with, unless something else has set it since.
                if (IsCurrent(session) && string.Equals(await settings.GetSettingAsync(ProjectClassificationMethod.Setting, null), method, StringComparison.Ordinal))
                    await settings.SetSettingAsync(ProjectClassificationMethod.Setting, previousMethod ?? "");
                throw;
            }

            // Made from the data as it is now: the mark an earlier change of the data left is settled, unless the data
            // changed again meanwhile.
            if (predictions.Count > 0 && IsCurrent(session) && ReferenceEquals(proteomicsData, ClassificationData)
                && await ReclassifyPendingAsync())
                await SetReclassifyPendingAsync(false);

            await ShowPredictionsAsync(session, predictions, MainControlTab.GetCellTypeColorMap());
            return predictions;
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

        // ==================== RECENT PROJECTS MANAGEMENT ====================

        private void AddToRecentProjects(string projectPath)
        {
            // Initialize the collection if it's null
            if (Settings.Default.RecentProjects == null)
            {
                Settings.Default.RecentProjects = new System.Collections.Specialized.StringCollection();
            }

            // Remove the project if it already exists (we'll add it to the front)
            if (Settings.Default.RecentProjects.Contains(projectPath))
            {
                Settings.Default.RecentProjects.Remove(projectPath);
            }

            // Add to the beginning
            Settings.Default.RecentProjects.Insert(0, projectPath);

            // Keep only the last 5 projects
            while (Settings.Default.RecentProjects.Count > 5)
            {
                Settings.Default.RecentProjects.RemoveAt(Settings.Default.RecentProjects.Count - 1);
            }

            // Save settings
            Settings.Default.Save();


        }

        // Counts the listings: one that ends after a newer one began changes nothing on screen.
        private int _recentProjectsRequest;

        /// <summary>
        /// Lists the recent projects of the settings. They are on screen at once, under their folders' names; each is then
        /// read on a worker thread, because a drive that is not connected answers only after a long wait, and gets its own
        /// name and description. One that is not found stays in the list, greyed, until the user removes it. The task ends
        /// when all are read.
        /// </summary>
        private async Task LoadRecentProjectsUI()
        {
            int request = ++_recentProjectsRequest;
            var items = (Settings.Default.RecentProjects?.Cast<string>() ?? Enumerable.Empty<string>())
                .Select(path => new RecentProjectItem(path)).ToList();
            RecentProjectsList.ItemsSource = items.Count > 0 ? items : null;
            NoRecentProjectsText.Visibility = items.Count > 0 ? Visibility.Collapsed : Visibility.Visible;

            await Task.WhenAll(items.Select(async item =>
            {
                var (name, description, missing) = await Task.Run(() => ReadRecentProjectAsync(item.Path));
                if (request == _recentProjectsRequest)
                    item.Show(name, description, missing);
                // Read, not opened: its file is let go again, unless it is the open project's.
                if (!string.Equals(item.Path, _currentProjectPath, StringComparison.OrdinalIgnoreCase))
                    DatabaseServiceBase.ReleaseFile(item.Path);
            }));
        }

        private static async Task<(string? Name, string? Description, bool Missing)> ReadRecentProjectAsync(string path)
        {
            if (!File.Exists(path))
                return (null, "Not found: the project was moved or deleted, or its drive is not connected.", true);
            try
            {
                var info = await new ProjectDatabaseService(path).GetProjectInfoAsync();
                return (info?.ProjectName, info?.Description, false);
            }
            catch (Exception ex)
            {
                return (null, $"The project could not be read: {ex.Message}", false);
            }
        }

        private async void RecentProject_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                if (sender is Button button && button.Tag is RecentProjectItem item)
                {
                    string projectPath = item.Path;


                    // Check if the file still exists
                    if (!await Task.Run(() => File.Exists(projectPath)))
                    {
                        var result = MessageBox.Show(
                            $"This project file no longer exists:\n\n{projectPath}\n\nRemove it from recent projects?",
                            "Project Not Found",
                            MessageBoxButton.YesNo,
                            MessageBoxImage.Warning);

                        if (result == MessageBoxResult.Yes)
                        {
                            // Remove from settings
                            if (Settings.Default.RecentProjects != null && Settings.Default.RecentProjects.Contains(projectPath))
                            {
                                Settings.Default.RecentProjects.Remove(projectPath);
                                Settings.Default.Save();
                            }

                            // Refresh the UI
                            await LoadRecentProjectsUI();
                        }

                        return;
                    }

                    // Open the project
                    await OpenProjectAsync(projectPath);
                }
            }
            catch (Exception ex)
            {

                MessageBox.Show($"Error opening project:\n\n{ex.Message}", "Error",
                    MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private async void RemoveRecentProject_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not Button { Tag: RecentProjectItem item })
                return;
            try
            {
                string projectPath = item.Path;
                // Remove from settings
                if (Settings.Default.RecentProjects != null && Settings.Default.RecentProjects.Contains(projectPath))
                {
                    Settings.Default.RecentProjects.Remove(projectPath);
                    Settings.Default.Save();
                }

                // Refresh the UI
                await LoadRecentProjectsUI();
            }
            catch (Exception ex)
            {
                MessageBox.Show($"The project could not be removed from the recent projects:\n\n{ex.Message}", "Recent Projects",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        private async void EditRecentProject_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                RecentProjectItem item = null;

                if (sender is MenuItem menuItem)
                {
                    // Try Tag first, then walk up to the ContextMenu's PlacementTarget
                    if (menuItem.Tag is RecentProjectItem tagItem)
                        item = tagItem;
                    else if (menuItem.Parent is ContextMenu ctx && ctx.PlacementTarget is Button btn && btn.Tag is RecentProjectItem btnItem)
                        item = btnItem;
                }

                if (item == null) return;

                var service = new ProjectDatabaseService(item.Path);
                var info = await service.GetProjectInfoAsync();

                var dialog = new EditProjectDialog(info?.ProjectName ?? item.Name, info?.Description ?? "");
                dialog.Owner = this;

                if (dialog.ShowDialog() == true)
                {
                    await service.UpdateProjectInfoAsync(dialog.ProjectName, dialog.ProjectDescription);
                    await LoadRecentProjectsUI();
                }
                DatabaseServiceBase.ReleaseFile(item.Path);
            }
            catch (Exception ex)
            {

                MessageBox.Show($"Error editing project:\n\n{ex.Message}", "Error",
                    MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        // ==================== GENE ONTOLOGY STATUS CHECK ====================
        private void CheckGoStatus()
        {
            _goStatusService?.Dispose();   // it holds the database open
            _goStatusService = new BioTessera.GO.GoStatusService();

            bool isReady = _goStatusService.IsReady;

            // Update GO status panel visibility and content
            if (!_goStatusService.DatabaseExists || !_goStatusService.HasOntology)
            {
                GoStatusPanel.Visibility = Visibility.Visible;
                GoStatusTitle.Text = "BioTessera needs a Gene Ontology database";
                GoStatusMessage.Text = "You can open projects and explore data without it.";
            }
            else if (_goStatusService.InstalledSpecies == null || _goStatusService.InstalledSpecies.Count == 0)
            {
                GoStatusPanel.Visibility = Visibility.Visible;
                GoStatusTitle.Text = "BioTessera needs species annotations";
                GoStatusMessage.Text = "Add at least one species to the Gene Ontology database to enable this tab.";
            }
            else
            {
                GoStatusPanel.Visibility = Visibility.Collapsed;
            }

            // GO serves the BioTessera tab alone, so only that tab is gated. Gating Open / New / Recent on it meant a fresh
            // install could not open its own data until an ontology plus species annotations had been downloaded.
            _goDatabaseStamp = GoTermResolver.DatabaseStamp();
            BioTesseraTabItem.IsEnabled = isReady;
            BioTesseraTabItem.ToolTip = isReady
                ? null
                : "Needs the Gene Ontology database - set it up via Utils ▸ GO Database...";
        }

        private async void ImportFasta_Click(object sender, RoutedEventArgs e)
        {
            if (!_hasOpenProject || _projectDatabaseService == null)
            {
                MessageBox.Show(
                    "Please open or create a project first.",
                    "No Project Open",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
                return;
            }

            var dialog = new OpenFileDialog
            {
                Filter = "FASTA files (*.fasta;*.fa;*.faa)|*.fasta;*.fa;*.faa|All files (*.*)|*.*",
                Title = "Select Search Database FASTA File"
            };

            if (!FilePicker.Show(dialog))
                return;

            await ImportFastaFileAsync(dialog.FileName);
        }

        // Reads a FASTA file (project, file, progress) into the project; a test sees where it runs.
        private Func<string, string, IProgress<string>, Task<FastaParserService.FastaImport>> _importFasta = async (project, file, progress) =>
        {
            var database = new ProjectDatabaseService(project);
            await database.EnsureProteinAnnotationsTableExistsAsync();
            await database.MigrateProteinAnnotationsAddSourceColumnAsync();
            return await new FastaParserService(project).ImportFastaAsync(file, progress);
        };

        /// <summary>Imports the protein annotations of a FASTA file into the open project (File > Import FASTA).</summary>
        private async Task ImportFastaFileAsync(string fileName)
        {
            // Large files take a while: no project is opened or closed until the annotations are in and shown.
            using var hold = HoldProjectForChange();
            try
            {
                LoadingOverlay.SetMessage("Importing FASTA Database...");
                LoadingOverlay.SetProgress("Parsing protein headers...");
                LoadingOverlay.Show();

                var progress = new Progress<string>(msg =>
                {
                    Dispatcher.Invoke(() => LoadingOverlay.SetProgress(msg));
                });

                // Records the file as the project's FASTA (the coverage viewer's) with its annotations, together; a
                // file with no protein entry is refused before anything changes. On a worker thread: the rows of a whole
                // proteome take seconds to write, and SQLite waits on the thread that calls it.
                string project = _currentProjectPath;
                var imported = await Task.Run(() => _importFasta(project, fileName, progress));

                // Reload annotations into memory and refresh the matrix
                await ProteinMatrixTab.LoadProteinAnnotationsAsync(_currentProjectPath);
                ProteinMatrixTab.RebuildFromSession();

                // Re-initialize protein coverage with new FASTA
                await InitializeProteinCoverageAsync();

                LoadingOverlay.Hide();
                await UpdatePipelineStatusAsync();

                MessageBox.Show(
                    $"Successfully imported {imported.Proteins:N0} protein annotations from:\n\n{Path.GetFileName(fileName)}" +
                    (imported.RepeatedText.Length == 0 ? "" : $"\n\n{imported.RepeatedText}"),
                    "FASTA Import Complete",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
            }
            catch (Exception ex)
            {
                LoadingOverlay.Hide();
                MessageBox.Show(
                    $"Error importing FASTA file:\n\n{ex.Message}",
                    "Import Error",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
            }
        }
    }
}
