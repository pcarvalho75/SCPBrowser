using SCPBrowser.Services;
using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using BioTessera.Core.Models;
using BioTessera.Core.Analysis;
using BioTessera.Core.Enums;
using BioTesseraSettings = BioTessera.BioTesseraSettings;

namespace SCPBrowser
{
    /// <summary>
    /// The BioTessera tab: its map, its settings with their species, and the Gene Ontology database it needs.
    /// </summary>
    public partial class MainWindow
    {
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

            if (_goStatusService?.Error != null)
                _goDatabaseStamp = "";   // it could not be read the last time: read again, also when the file is the same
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

        private void ConfigureGoDatabase_Click(object sender, RoutedEventArgs e)
        {
            GoDatabase_Click(sender, e);
        }

        // ==================== GENE ONTOLOGY STATUS CHECK ====================
        private void CheckGoStatus()
        {
            _goStatusService?.Dispose();   // it holds the database open
            _goStatusService = new BioTessera.GO.GoStatusService();

            bool isReady = _goStatusService.IsReady;
            const string notOpened = "The Gene Ontology database could not be opened";
            string? reason = _goStatusService.Error;

            // Update GO status panel visibility and content
            if (reason != null)
            {
                // There, but not readable now (another program is using it, for one): nothing has to be set up.
                GoStatusPanel.Visibility = Visibility.Visible;
                GoStatusTitle.Text = notOpened;
                GoStatusMessage.Text = reason;
            }
            else if (!_goStatusService.DatabaseExists || !_goStatusService.HasOntology)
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
                : reason != null
                ? $"{notOpened}. {reason}"
                : "Needs the Gene Ontology database - set it up via Utils ▸ GO Database...";
        }
    }
}
