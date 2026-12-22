using Microsoft.Win32;
using SCPBrowser.Models;
using SCPBrowser.Services;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;

namespace SCPBrowser
{
    /// <summary>
    /// Projects: a new one, open and close, the settings a new project starts with, and the list of recent projects.
    /// </summary>
    public partial class MainWindow
    {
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
    }
}
