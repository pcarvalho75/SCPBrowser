using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Microsoft.Win32;
using SCPBrowser.Controls;
using SCPBrowser.Models;
using SCPBrowser.Services;

namespace SCPBrowser
{
    public partial class ImportParquetDialog : Window, INotifyPropertyChanged
    {
        private readonly ParquetDataService _parquetService;
        private readonly PlateService _plateService;
        private readonly string _projectDirectory;
        // The report picked (read for the preview and the checks) and where the project keeps it, imports/<name>. The
        // two differ for a file picked outside the imports folder: it is copied there by Import, never at pick time.
        private string _selectedParquetPath;
        private string _previewFileHash;
        private string _importTargetPath;
        // The engine whose result the picked file is (SearchEngines), checked against the project's at pick and write.
        private string _pickedEngine;
        // For an Orion pick: the search's q limit and whether the file records which identifications Parallax added.
        private double? _pickedSearchQ;
        private bool _pickedHasProvenance;
        // True while the Parallax box is set by the dialog itself, not by the user.
        private bool _settingParallaxBox;
        // True while that box's re-read is in flight. Import stays off so a write cannot record the new choice against the counts still on the grid.
        private bool _rereadingParallax;
        private string _currentFilter = string.Empty;

        // True only while Import_Click is writing to the database. Cancel/Esc/the close box must not
        // fire during that window: they would set DialogResult on a window that is closing under a
        // running import and report failure for an import that actually succeeded.
        private bool _importing;

        // Runs in the selected file that are already registered in raw_files. Importing them again
        // duplicates the run under a second raw_file_id, which nothing downstream can disambiguate.
        private readonly List<string> _conflictingRunNames = new List<string>();

        // Set when a failed import could not be rolled back. Sticky: the dialog stays blocked until
        // it is closed, because retrying on top of a half-written import would double-insert.
        private string _blockedReason;

        // Distinct protein groups in the previewed file, for the import record (every run of the file is imported).
        private int _previewProteinGroups;
        private ProteinGroupFilter? _previewProteinFilter;
        private int _previewRunMinimum;

        // The runs of the report the grid shows, as its preview parsed them. Import checks the grid against it.
        private HashSet<string> _previewRunNames;

        // Counts the picks: a pick whose preview ends after a later pick (or after Import began) publishes nothing.
        private int _previewGeneration;

        private bool IsCurrentPick(int generation) => generation == _previewGeneration && !_importing;

        // Tests only: runs once a pick's preview is parsed, before it is published; and inside the import's write,
        // just before it commits.
        private Func<string, System.Threading.Tasks.Task> _afterPreviewParsedForTest;

        // The import that holds the first run of the picked file the project already has, for the reason Import is off.
        private string _conflictingImport;
        private Action _beforeImportCommitForTest;

        // The earlier import of the picked file that the user chose to replace, and its runs. Import removes it in the
        // transaction that writes the new import, so it goes only when the new import is completely written; picking a
        // file and closing the dialog never touches it.
        private int? _replacedImportId;
        private string _replacedImportName;
        private readonly HashSet<string> _replacedRunNames = new HashSet<string>(StringComparer.Ordinal);

        /// <summary>
        /// Shows a message and returns the answer. Every message of this dialog goes through it; it is a property so a
        /// test can answer instead of a person.
        /// </summary>
        public Func<string, string, MessageBoxButton, MessageBoxImage, MessageBoxResult> ShowMessage { get; set; } =
            (text, caption, buttons, image) => MessageBox.Show(text, caption, buttons, image);

        private ObservableCollection<RawFileInfo> _rawFiles;
        private ObservableCollection<RawFileInfo> _filteredRawFiles;
        private ObservableCollection<PlateInfo> _plates;
        private ObservableCollection<string> _conditionNames;

        public ObservableCollection<RawFileInfo> RawFiles
        {
            get => _rawFiles;
            set
            {
                _rawFiles = value;
                OnPropertyChanged(nameof(RawFiles));
            }
        }

        public ObservableCollection<RawFileInfo> FilteredRawFiles
        {
            get => _filteredRawFiles;
            set
            {
                _filteredRawFiles = value;
                OnPropertyChanged(nameof(FilteredRawFiles));
            }
        }

        public ObservableCollection<PlateInfo> Plates
        {
            get => _plates;
            set
            {
                _plates = value;
                PlateComboBox.ItemsSource = value;
                OnPropertyChanged(nameof(Plates));
            }
        }

        public ObservableCollection<string> ConditionNames
        {
            get => _conditionNames;
            set
            {
                _conditionNames = value;
                OnPropertyChanged(nameof(ConditionNames));
            }
        }

        public PlateInfo SelectedPlate { get; private set; }

        /// <summary>
        /// Picks the search database (FASTA) to import when an Orion result carries none, as Import > Search Database
        /// (FASTA)... does; null when the user cancels (and while unattended, as FilePicker answers). A property so a
        /// test can pick instead of a person.
        /// </summary>
        public Func<string> PickFasta { get; set; } = () =>
        {
            var dialog = new OpenFileDialog
            {
                Filter = "FASTA files (*.fasta;*.fa;*.faa)|*.fasta;*.fa;*.faa|All files (*.*)|*.*",
                Title = "Select Search Database FASTA File"
            };
            return FilePicker.Show(dialog) ? dialog.FileName : null;
        };

        /// <summary>The engine of the import this dialog wrote (SearchEngines), or null before one is written.</summary>
        public string ImportedEngine { get; private set; }

        public event PropertyChangedEventHandler PropertyChanged;

        public ImportParquetDialog(ParquetDataService parquetService, PlateService plateService, string projectDirectory)
        {
            InitializeComponent();
            var defaults = ProteinFilterValues.NewImportDefaults;
            var off = ProteinFilterValues.Off;
            ProteinGroupQEditor.Configure(QEditorValue(defaults.ProteinGroupQ), QEditorValue(ProteinFilterValues.MinimumQ),
                QEditorValue(ProteinFilterValues.MaximumQ), QEditorValue(ProteinFilterValues.QStep),
                wholeNumbers: false, offValue: QEditorValue(off.ProteinGroupQ));
            MinimumPeptidesEditor.Configure(defaults.MinimumPeptides, off.MinimumPeptides,
                ProteinFilterValues.MaximumMinimumPeptides, 1m, wholeNumbers: true);
            MinimumFragmentsEditor.Configure(defaults.MinimumFragments, off.MinimumFragments,
                ProteinFilterValues.MaximumMinimumFragments, 1m, wholeNumbers: true);
            ProteinGroupQEditor.ValueChanged += ProteinFilterValueChanged;
            MinimumPeptidesEditor.ValueChanged += ProteinFilterValueChanged;
            MinimumFragmentsEditor.ValueChanged += ProteinFilterValueChanged;
            DataContext = this;

            _parquetService = parquetService;
            _plateService = plateService;
            _projectDirectory = projectDirectory;

            RawFiles = new ObservableCollection<RawFileInfo>();
            FilteredRawFiles = new ObservableCollection<RawFileInfo>();
            Plates = new ObservableCollection<PlateInfo>();
            ConditionNames = new ObservableCollection<string>();

            // Load plates and existing conditions
            Loading = LoadPlatesAndConditionsAsync();
            // The failure of the load is shown by the load itself; nobody has to wait for it to have it observed.
            Loading.ContinueWith(load => _ = load.Exception, TaskContinuationOptions.OnlyOnFaulted);
        }

        // The spinner uses the displayed decimal values of the shared double cutoffs for its bounds and steps.
        private static decimal QEditorValue(double value) =>
            decimal.Parse(value.ToString("R", CultureInfo.InvariantCulture), NumberStyles.Float, CultureInfo.InvariantCulture);

        /// <summary>
        /// The load of the project's plates and conditions the dialog starts when it is built (a constructor cannot wait
        /// for it); it ends once both are shown, and reports its own failure.
        /// </summary>
        public Task Loading { get; }

        private async Task LoadPlatesAndConditionsAsync()
        {
            try
            {
                // Load plates
                var plates = await _plateService.GetPlatesAsync().ConfigureAwait(true);
                Plates.Clear();
                foreach (var plate in plates)
                {
                    Plates.Add(plate);
                }

                if (Plates.Count > 0)
                {
                    PlateComboBox.SelectedItem = Plates[0];
                }
                PlateEmptyHint.Visibility = Plates.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

                // With no plates the combo raises no SelectionChanged, so state the blocking reason
                // here too - otherwise the Import button sits dead with nothing said about it.
                ValidateImportButton();

                // Load existing biological conditions from database

                var existingConditions = await _parquetService.GetBiologicalConditionsAsync();

                ConditionNames.Clear();
                foreach (var condition in existingConditions)
                {
                    ConditionNames.Add(condition);

                }


            }
            catch (Exception ex)
            {
                ShowMessage(
                    $"Error loading data:\n\n{ex.Message}",
                    "Error",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
                throw;
            }
        }

        /// <summary>The picker Browse opens: Orion's results first, and it opens on them; DIA-NN's reports one choice away.</summary>
        public static OpenFileDialog NewFilePicker() => new OpenFileDialog
        {
            Filter = "Orion results (*.orn)|*.orn|DIA-NN reports (*.parquet)|*.parquet|All files (*.*)|*.*",
            FilterIndex = 1,
            Title = "Select Search Results"
        };

        private async void BrowseFile_Click(object sender, RoutedEventArgs e)
        {
            var dialog = NewFilePicker();

            if (FilePicker.Show(dialog))
            {
                await ValidateAndLoadParquetFileAsync(dialog.FileName);
            }
        }

        /// <summary>
        /// Takes a picked report: checks it against the project (asking what to do with a file of the same name or the
        /// same contents), parses its preview, and only when all of that has succeeded publishes the file, the import
        /// it replaces and its runs in the grid together. A pick overtaken by a later one, or by Import, publishes
        /// nothing; a pick while Import writes is ignored. A preview that fails clears the file, the replacement and
        /// the grid, so nothing is left that Import could write under the wrong file.
        /// </summary>
        private async System.Threading.Tasks.Task ValidateAndLoadParquetFileAsync(string filePath)
        {
            // Browse is off while Import writes; a pick arriving then would change what the write reads.
            if (_importing)
                return;
            int generation = ++_previewGeneration;

            // The import this file would replace. Kept apart until the file is taken, so a pick abandoned half-way
            // leaves the earlier file and the import it replaces as they were.
            int? replacedImportId = null;
            string replacedImportName = null;
            HashSet<string> replacedRunNames = null;

            try
            {
                string fileName = Path.GetFileName(filePath);

                // Format and engine check: an unreadable file or a result of the other search engine is refused before anything is asked.
                async System.Threading.Tasks.Task<string> DetectAllowedEngineAsync(string path)
                {
                    var format = await System.Threading.Tasks.Task.Run(() => SearchResultFormat.Detect(path));
                    if (!IsCurrentPick(generation))
                        return null;
                    if (format.Refusal != null)
                    {
                        ClearPick();
                        ShowMessage($"Error reading the file's preview:\n\n{format.Refusal}", "Preview Error",
                            MessageBoxButton.OK, MessageBoxImage.Error);
                        return null;
                    }
                    string refusal = await OneEnginePerProject.RefusalAsync(_parquetService, format.Engine, Path.GetFileName(path));
                    if (!IsCurrentPick(generation))
                        return null;
                    if (refusal != null)
                    {
                        ClearPick();
                        ShowMessage(refusal, OneEnginePerProject.Caption, MessageBoxButton.OK, MessageBoxImage.Warning);
                        return null;
                    }
                    return format.Engine;
                }

                string engine = await DetectAllowedEngineAsync(filePath);
                if (engine == null)
                    return;

                string importsPath = Path.Combine(_projectDirectory, "imports");
                string expectedPath = Path.Combine(importsPath, fileName);

                // Check if file is in imports folder
                if (!filePath.Equals(expectedPath, StringComparison.OrdinalIgnoreCase))
                {
                    // Check if a file with the same name already exists in imports folder
                    if (File.Exists(expectedPath) && await SameContentsAsync(filePath, expectedPath))
                    {
                        filePath = expectedPath;   // the folder already has this very file
                    }
                    else if (File.Exists(expectedPath))
                    {
                        string free = await GeneMatrixImport.FreeImportNameAsync(_parquetService, importsPath, fileName);
                        var answer = ShowMessage(
                            $"The project's imports folder already has another file named {fileName}, with other contents. " +
                            "Search engines give every result the same name by default, so this may be the result of another plate.\n\n" +
                            $"The selected file:\n{filePath}\n\n" +
                            $"Yes: keep both. The selected file is stored as {free}.\n" +
                            "No: replace the file that is there. You are asked once more.\n" +
                            "Cancel: pick nothing.",
                            "File Already Exists",
                            MessageBoxButton.YesNoCancel,
                            MessageBoxImage.Question);
                        if (!IsCurrentPick(generation))
                            return;

                        if (answer == MessageBoxResult.Yes)
                        {
                            // Import copies it under the free name; until then it is read from where it is.
                            fileName = free;
                            expectedPath = Path.Combine(importsPath, free);
                        }
                        else if (answer == MessageBoxResult.No)
                        {
                            // Offer to replace the existing file
                            var replaceResult = ShowMessage(
                                $"Do you want to replace the existing file with the selected one?\n\n" +
                                $"This will overwrite:\n{expectedPath}\n\n" +
                                "It is overwritten when you press Import; closing this window without importing keeps it.",
                                "Replace Existing File",
                                MessageBoxButton.YesNo,
                                MessageBoxImage.Warning);

                            // The selected file is read from where it is; Import copies it over the existing one.
                            if (replaceResult != MessageBoxResult.Yes)
                                return;
                        }
                        else
                        {
                            // User cancelled
                            return;
                        }
                    }
                    else
                    {
                        // File doesn't exist in imports, offer to copy
                        var result = ShowMessage(
                            $"The selected file is not in the project's imports folder.\n\n" +
                            $"Expected location:\n{importsPath}\n\n" +
                            $"Would you like to copy the file to the imports folder? It is copied when you press Import.",
                            "File Not in Imports Folder",
                            MessageBoxButton.YesNo,
                            MessageBoxImage.Question);

                        if (!IsCurrentPick(generation))
                            return;

                        // Yes: Import copies the file there; until then it is read from where it is.
                        if (result != MessageBoxResult.Yes)
                        {
                            FileValidationText.Text = "⚠️ File must be in the imports folder to continue.";
                            FileValidationText.Visibility = Visibility.Visible;
                            return;
                        }
                    }
                }

                // Check if already imported in database. Identity is the file's CONTENT, not its
                // display name: the same report copied or renamed slips straight past a name-only
                // guard and lands a second time, which nothing downstream can disambiguate. The
                // name check is kept as a fallback for rows written before hashes were recorded.
                // Off the UI thread: a DIA-NN report is large enough that hashing it inline would
                // freeze the dialog while the user is still just picking a file.
                if (!IsCurrentPick(generation))
                    return;

                // Keep the checked file stable until the preview has been parsed.
                using var previewSource = await System.Threading.Tasks.Task.Run(() => File.OpenRead(filePath));
                string fileHash = await System.Threading.Tasks.Task.Run(
                    () => _parquetService.CalculateFileHash(filePath));
                string sameContents = await _parquetService.GetImportedFileNameByHashAsync(fileHash);
                string existingImportName = sameContents ?? await _parquetService.GetImportedFileNameAsync(fileName);

                if (!IsCurrentPick(generation))
                    return;

                if (existingImportName != null)
                {
                    string what = sameContents == null
                        ? $"The project already has an import of a file with this name, and other contents:\n\n{existingImportName}"
                        : "This file has already been imported into the project:\n\n" + existingImportName +
                          (existingImportName.Equals(fileName, StringComparison.OrdinalIgnoreCase) ? "" : "  (imported under a different name; identical contents)");

                    var result = ShowMessage(
                        what + "\n\nDo you want to replace the existing import with this file? The existing import is " +
                        "deleted, with the labels and exclusions of its runs, when you press Import; closing this window without " +
                        "importing keeps it.",
                        "File Already Imported",
                        MessageBoxButton.YesNo,
                        MessageBoxImage.Warning);

                    if (result != MessageBoxResult.Yes || !IsCurrentPick(generation))
                        return;

                    // Remembered, not deleted: Import removes it just before writing the new rows.
                    replacedImportId = await _parquetService.FindImportIdAsync(fileHash, fileName);
                    replacedImportName = existingImportName;
                    if (replacedImportId.HasValue)
                        replacedRunNames = await _parquetService.GetRawFileNamesOfImportAsync(replacedImportId.Value);
                }

                // The preview is built aside; nothing on screen or in the fields changes until it is whole.
                if (!IsCurrentPick(generation))
                    return;

                ParquetPreview preview;
                List<string> conflicts;
                try
                {
                    preview = await BuildPreviewAsync(filePath, engine);
                    if (_afterPreviewParsedForTest != null)
                        await _afterPreviewParsedForTest(filePath);
                    if (!IsCurrentPick(generation))
                        return;
                    conflicts = await FindRunNameConflictsAsync(preview.Rows, replacedImportId);
                }
                catch (Exception previewEx)
                {
                    if (!IsCurrentPick(generation))
                        return;   // overtaken by a later pick, which says what it needs to
                    ClearPick();
                    ShowMessage(
                        $"Error reading the file's preview:\n\n{previewEx.Message}",
                        "Preview Error",
                        MessageBoxButton.OK,
                        MessageBoxImage.Error);
                    return;
                }
                if (!IsCurrentPick(generation))
                    return;   // a later pick or Import began meanwhile: this preview is stale

                _selectedParquetPath = filePath;
                _pickedEngine = engine;
                _previewFileHash = fileHash;
                _importTargetPath = expectedPath;
                _replacedImportId = replacedImportId;
                _replacedImportName = replacedImportName;
                _replacedRunNames.Clear();
                if (replacedRunNames != null)
                    _replacedRunNames.UnionWith(replacedRunNames);
                FilePathTextBox.Text = filePath;
                FileValidationText.Visibility = Visibility.Collapsed;
                _conflictingRunNames.Clear();
                _conflictingRunNames.AddRange(conflicts);
                PublishPreview(preview);
                ValidateImportButton();

                // Another Orion result of the project searched at another q limit: imported, with a warning naming both.
                if (preview.Engine == SearchEngines.Orion)
                {
                    var orionResults = (await _parquetService.GetImportRecordsAsync())
                        .Where(record => record.Engine == SearchEngines.Orion && record.ImportId != replacedImportId)
                        .Select(record => (record.FileName, StoredSearchQ(record)));
                    string limitWarning = OrionSearches.DifferentLimitWarning(fileName, preview.SearchQ, orionResults);
                    if (limitWarning != null && IsCurrentPick(generation))
                        ShowMessage(limitWarning, "Different q Limits", MessageBoxButton.OK, MessageBoxImage.Warning);
                }
            }
            catch (IOException ioEx) when (ioEx.Message.Contains("already exists"))
            {
                if (!IsCurrentPick(generation))
                    return;
                ClearPick();
                ShowMessage(
                    $"Error: A file with the same name already exists in the imports folder.\n\n{ioEx.Message}",
                    "File Already Exists",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
            }
            catch (Exception ex)
            {
                if (!IsCurrentPick(generation))
                    return;
                ClearPick();
                ShowMessage(
                    $"Error validating file:\n\n{ex.Message}",
                    "Validation Error",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
            }
        }

        /// <summary>Whether two files hold the same bytes: the same size, then the same content hash.</summary>
        private System.Threading.Tasks.Task<bool> SameContentsAsync(string first, string second) => System.Threading.Tasks.Task.Run(() =>
            new FileInfo(first).Length == new FileInfo(second).Length
            && _parquetService.CalculateFileHash(first) == _parquetService.CalculateFileHash(second));

        private void NewCondition_Click(object sender, RoutedEventArgs e)
        {


            var dialog = new NewConditionDialog
            {
                Owner = this
            };

            if (dialog.ShowDialog() == true)
            {
                string newConditionName = dialog.ConditionName;


                // Check if condition already exists (case-insensitive)
                if (ConditionNames.Any(c => c.Equals(newConditionName, StringComparison.OrdinalIgnoreCase)))
                {

                    ShowMessage(
                        $"A condition named '{newConditionName}' already exists.",
                        "Duplicate Condition",
                        MessageBoxButton.OK,
                        MessageBoxImage.Warning);
                    return;
                }

                // Add the new condition to the list

                ConditionNames.Add(newConditionName);


                // Print all conditions

                foreach (var cond in ConditionNames)
                {

                }

                // Select the newly added condition in the ComboBox
                BatchConditionComboBox.SelectedItem = newConditionName;





                ShowMessage(
                    $"Condition '{newConditionName}' has been added successfully.\n\n" +
                    $"You can now assign it to raw files.",
                    "Condition Added",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
            }
            else
            {

            }


        }

        /// <summary>A report's preview as one value: its runs for the grid, their names, and its protein groups.</summary>
        private sealed record ParquetPreview(List<RawFileInfo> Rows, HashSet<string> RunNames, int ProteinGroups,
            string Engine, string EngineDetails, double? SearchQ, bool HasProvenance,
            ProteinGroupFilter? ProteinFilter, int RunMinimum, ProteinFilterValues CountedWith);

        /// <summary>
        /// Reads <paramref name="filePath"/>, a result of <paramref name="engine"/>, into a preview; throws when it cannot
        /// be read. The preview keeps the reader's filter record for later edits in memory.
        /// </summary>
        private async System.Threading.Tasks.Task<ParquetPreview> BuildPreviewAsync(string filePath, string engine,
            bool excludeParallaxAdded = false)
        {
            bool orion = engine == SearchEngines.Orion;
            var description = orion ? await Task.Run(() => OrionResultReader.Describe(filePath)) : null;
            double? searchQ = description?.IdentificationQ;
            bool provenance = description?.HasProvenance == true;
            var countedWith = SelectedProteinFilters(engine);   // the values the file is read with, whatever is typed meanwhile
            var options = OptionsForImport(engine, searchQ, provenance && excludeParallaxAdded);
            var data = await _parquetService.ReadImportPreviewAsync(filePath, engine, options);
            string details = description != null
                ? await Task.Run(() => DescribeOrionResult(filePath, description, data))
                : string.Empty;
            int runMinimum = DataFilterService.DefaultProteinCutoff;
            if (data.ProteinFilter != null)
            {
                var project = new ProjectDatabaseService(_parquetService.DatabasePath);
                string saved = await project.GetSettingAsync("ProteinCutoff");
                if (int.TryParse(saved, out int cutoff))
                    runMinimum = cutoff;
            }

            var rows = new List<RawFileInfo>();
            foreach (var rawFileName in data.RawFileNames.OrderBy(x => x))
            {
                rows.Add(new RawFileInfo
                {
                    RawFileName = rawFileName,
                    BiologicalCondition = "", // User will assign
                    ProteinCount = data.ProteinCountPerFile.ContainsKey(rawFileName)
                        ? data.ProteinCountPerFile[rawFileName]
                        : 0,
                    PeptideCount = data.PeptideCountPerFile.ContainsKey(rawFileName)
                        ? data.PeptideCountPerFile[rawFileName]
                        : 0,
                    TotalIonCurrent = data.TotalIonCurrentPerFile.ContainsKey(rawFileName)
                        ? data.TotalIonCurrentPerFile[rawFileName]
                        : 0.0,
                    ParallaxAdded = provenance ? data.ParallaxAddedPerFile.GetValueOrDefault(rawFileName) : null
                });
            }
            return new ParquetPreview(rows, new HashSet<string>(data.RawFileNames, StringComparer.Ordinal), data.TotalProteinGroups,
                engine, details, searchQ, provenance, data.ProteinFilter, runMinimum, countedWith);
        }

        /// <summary>
        /// Builds the selected protein filters for either engine and the read settings specific to Orion.
        /// </summary>
        private ImportOptions OptionsForImport(string engine, double? searchQ, bool excludeParallaxAdded)
        {
            var options = engine == SearchEngines.Orion ? new ImportOptions
            {
                ProteinQuantity = ImportOptions.ProteinGroupQuantity,
                PrecursorQ = _parquetService.QValueThreshold,
                ProteinQ = _parquetService.ProteinQValueThreshold,
                SearchQLimit = searchQ,
                ExcludeParallaxAdded = excludeParallaxAdded,
            } : new ImportOptions
            {
                PrecursorQ = _parquetService.QValueThreshold,
                ProteinQ = _parquetService.ProteinQValueThreshold,
            };
            return SelectedProteinFilters(engine).WriteTo(options, engine);
        }

        private ProteinFilterValues SelectedProteinFilters(string engine) =>
            new((double)ProteinGroupQEditor.Value, (int)MinimumPeptidesEditor.Value,
                engine == SearchEngines.Orion ? (int)MinimumFragmentsEditor.Value : ProteinFilterValues.FragmentsOff);

        private void ProteinFilterValueChanged(object? sender, EventArgs e)
        {
            UpdateProteinFilterCounts();
            QueueRecount();
        }

        // The filter values the peptides and the signal of the grid were counted with. The protein groups follow a value at
        // once, from memory; which peptides and precursors stay is known only by reading the file with it, so those two
        // columns are dimmed until the file has been read again, a moment after the last change.
        private ProteinFilterValues? _countedWith;
        private DispatcherTimer? _recountTimer;
        private int _recountGeneration;

        private void QueueRecount()
        {
            _recountGeneration++;   // a count still running was asked with other values: it shows nothing
            _recountTimer?.Stop();
            bool pending = _previewProteinFilter != null && _countedWith != null && !SelectedProteinFilters(_pickedEngine).Equals(_countedWith);
            ShowRecountPending(pending);
            if (!pending || _importing)
                return;
            if (_recountTimer == null)
            {
                _recountTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
                _recountTimer.Tick += async (_, _) => await RecountAsync();
            }
            _recountTimer.Start();
        }

        /// <summary>Reads the picked file with the values shown and gives the grid the peptides and the signal the import will store.</summary>
        private async System.Threading.Tasks.Task RecountAsync()
        {
            _recountTimer?.Stop();
            if (_importing || _rereadingParallax || _selectedParquetPath is not string path)
                return;
            int generation = _previewGeneration, recount = _recountGeneration;
            try
            {
                var preview = await BuildPreviewAsync(path, _pickedEngine, _pickedHasProvenance && ExcludeParallaxCheckBox.IsChecked == true);
                if (!IsCurrentPick(generation) || recount != _recountGeneration || path != _selectedParquetPath)
                    return;
                TakeCounts(preview);
                _countedWith = preview.CountedWith;
                ShowRecountPending(false);
            }
            catch (Exception ex)
            {
                // The columns stay dimmed with their note; the import counts again and says what is wrong with the file.
                System.Diagnostics.Debug.WriteLine($"[RecountAsync] {ex.Message}");
            }
        }

        private void ShowRecountPending(bool pending)
        {
            PeptidesColumn.ElementStyle = pending ? (Style)FindResource("PendingCount") : (Style)FindResource("RunCount");
            SignalColumn.ElementStyle = PeptidesColumn.ElementStyle;
            RecountNote.Visibility = pending ? Visibility.Visible : Visibility.Collapsed;
        }

        /// <summary>Puts the counts of a preview of the same file on the rows of the grid; their conditions and plates stay.</summary>
        private void TakeCounts(ParquetPreview preview)
        {
            var counted = preview.Rows.ToDictionary(row => row.RawFileName, StringComparer.Ordinal);
            foreach (var row in RawFiles)
            {
                if (!counted.TryGetValue(row.RawFileName, out var fresh))
                    continue;
                row.ProteinCount = fresh.ProteinCount;
                row.PeptideCount = fresh.PeptideCount;
                row.TotalIonCurrent = fresh.TotalIonCurrent;
            }
        }

        private void AdoptProteinFilter(ParquetPreview preview)
        {
            _previewProteinFilter = preview.ProteinFilter;
            _previewRunMinimum = preview.RunMinimum;
            _countedWith = preview.CountedWith;
            UpdateProteinFilterEditors(preview.Engine, _previewProteinFilter?.HasFragmentCounts == true);
            UpdateProteinFilterCounts();
            QueueRecount();   // a value may have changed while the file was read
        }

        private void UpdateProteinFilterCounts()
        {
            var filter = _previewProteinFilter;
            ProteinFilterCounts.Visibility = filter != null ? Visibility.Visible : Visibility.Collapsed;
            if (filter == null)
            {
                PeptideFilterHistogram.ShowPeptideCounts([], ProteinFilterValues.PeptidesOff);
                PeptideFilterHistogram.Visibility = Visibility.Collapsed;
                FragmentFilterHistogram.ShowFragmentCounts([], ProteinFilterValues.FragmentsOff);
                FragmentFilterHistogram.Visibility = Visibility.Collapsed;
                UpdateHistogramSaveActions();
                return;
            }

            var values = SelectedProteinFilters(_pickedEngine);
            var summary = filter.Summarize(values, _previewRunMinimum);
            _previewProteinGroups = summary.KeptGroups;
            foreach (var run in RawFiles)
                run.ProteinCount = summary.ProteinsPerRun.GetValueOrDefault(run.RawFileName);

            ProteinFiltersHeadline.Text = $"{summary.KeptGroups:N0} of {summary.TotalGroups:N0} protein groups kept";
            ProteinFilterQCount.Text = summary.QColumn == null ? "No protein q-values in this input"
                : summary.ProteinGroupQ == ProteinFilterValues.QOff ? $"q-value removes 0 ({summary.QColumn}, off)"
                : $"q-value removes {summary.RemovedByQ:N0} ({summary.QColumn} <= {summary.ProteinGroupQ.ToString(CultureInfo.InvariantCulture)})";
            if (_pickedEngine == SearchEngines.Orion && summary.PrecursorsRemovedByQ > 0)
            {
                int precursorRows = summary.PrecursorsRemovedByQ;
                string scope = summary.RemovedByQ == 0 ? "of groups without a protein value" : "removed by q-value";
                ProteinFilterQCount.Text += $" \u00b7 {precursorRows:N0} precursor {(precursorRows == 1 ? "row" : "rows")} {scope}";
            }
            ProteinFilterPeptideCount.Visibility = filter.HasPeptideLists ? Visibility.Visible : Visibility.Collapsed;
            ProteinFilterPeptideCount.Text = $"minimum peptides removes {summary.RemovedByPeptides:N0}";
            ProteinFilterFragmentCount.Visibility = filter.HasFragmentCounts ? Visibility.Visible : Visibility.Collapsed;
            int identifications = summary.IdentificationsRemovedByFragments;
            int groups = summary.RemovedByFragments;
            ProteinFilterFragmentCount.Text = $"fragment minimum removes {identifications:N0} {(identifications == 1 ? "identification" : "identifications")} "
                + $"({groups:N0} protein {(groups == 1 ? "group" : "groups")})";
            ProteinFilterUnionCount.Text = $"{summary.RemovedAcrossAll:N0} removed across all filters";
            int runs = summary.RunsBelowMinimum.Count;
            ProteinFilterRunCount.Text = $"{runs:N0} {(runs == 1 ? "run" : "runs")} pushed below the run minimum "
                + $"({_previewRunMinimum:N0} protein {(_previewRunMinimum == 1 ? "group" : "groups")})";
            PeptideFilterHistogram.ShowPeptideCounts(summary.PeptideBins, values.MinimumPeptides);
            PeptideFilterHistogram.Visibility = PeptideFilterHistogram.HasData ? Visibility.Visible : Visibility.Collapsed;
            FragmentFilterHistogram.ShowFragmentCounts(summary.FragmentBins, values.MinimumFragments);
            FragmentFilterHistogram.Visibility = FragmentFilterHistogram.HasData ? Visibility.Visible : Visibility.Collapsed;
            UpdateHistogramSaveActions();
        }

        private void UpdateHistogramSaveActions()
        {
            SavePeptideHistogramButton.IsEnabled = SavePeptideHistogramMenu.IsEnabled = PeptideFilterHistogram.HasData;
            SaveFragmentHistogramButton.IsEnabled = SaveFragmentHistogramMenu.IsEnabled = FragmentFilterHistogram.HasData;
        }

        private void SavePeptideHistogram_Click(object sender, RoutedEventArgs e) =>
            SaveFilterHistogram(PeptideFilterHistogram, "peptides-per-protein-group");

        private void SaveFragmentHistogram_Click(object sender, RoutedEventArgs e) =>
            SaveFilterHistogram(FragmentFilterHistogram, "fragments-per-identification");

        private void SaveFilterHistogram(ProteinFilterHistogram chart, string slug)
        {
            if (_selectedParquetPath is not string input)
                return;

            ChartPngExporter.SaveWithDialog(chart, chart.HasData, ChartPngExporter.SuggestedPath(input, slug),
                "Save Chart as PNG", path => ChartPngExporter.Save(ChartPngExporter.Render(chart), path));
        }

        /// <summary>
        /// The Parallax box changed: the picked Orion result is read again with the choice, and the grid's counts, the
        /// protein groups and the strip follow; the conditions and plates already set stay.
        /// </summary>
        private async void ExcludeParallax_Changed(object sender, RoutedEventArgs e)
        {
            if (_settingParallaxBox || _importing || _rereadingParallax || !_pickedHasProvenance || string.IsNullOrEmpty(_selectedParquetPath))
                return;
            int generation = _previewGeneration;
            string path = _selectedParquetPath;
            bool exclude = ExcludeParallaxCheckBox.IsChecked == true;
            _rereadingParallax = true;
            ExcludeParallaxCheckBox.IsEnabled = false;
            ValidateImportButton();
            try
            {
                var preview = await BuildPreviewAsync(path, SearchEngines.Orion, exclude);
                if (!IsCurrentPick(generation) || path != _selectedParquetPath)
                    return;
                TakeCounts(preview);
                _previewProteinGroups = preview.ProteinGroups;
                AdoptProteinFilter(preview);
                EngineDetails.Text = preview.EngineDetails;
            }
            catch (Exception ex)
            {
                ShowMessage($"Error reading the file again:\n\n{ex.Message}", "Preview Error", MessageBoxButton.OK, MessageBoxImage.Error);
                // The box already shows the choice the read did not apply. Put it back so a later write records the counts still on the grid.
                if (!_importing && IsCurrentPick(generation) && ExcludeParallaxCheckBox.IsChecked == exclude)
                {
                    _settingParallaxBox = true;
                    ExcludeParallaxCheckBox.IsChecked = !exclude;
                    _settingParallaxBox = false;
                }
            }
            finally
            {
                _rereadingParallax = false;
                ExcludeParallaxCheckBox.IsEnabled = true;
                if (!_importing)
                    ValidateImportButton();
                if (_afterParallaxCountsForTest != null)
                    await _afterParallaxCountsForTest();
            }
        }

        // Lets a test wait for the counts the Parallax box asked for.
        private Func<System.Threading.Tasks.Task> _afterParallaxCountsForTest;

        /// <summary>
        /// The strip's words for an Orion result: its Orion version, the search's q limit, whether it carries its search
        /// database, and the identifications Parallax added, for example "version 1.0.0.9 · q limit 1% · search database
        /// hye.fasta included · 17,582 IDs added by Parallax (included)".
        /// </summary>
        private static string DescribeOrionResult(string filePath, OrionResultReader.Description description, ProteomicsData data)
        {
            var parts = new List<string>
            {
                description.OrionVersion != null ? $"version {description.OrionVersion}" : "version not recorded",
                description.IdentificationQ is double q
                    ? $"q limit {q.ToString("0.##%", System.Globalization.CultureInfo.InvariantCulture)}"
                    : "q limit not recorded",
            };
            using (var orn = OrionMS.OrnReading.OrnFile.Open(filePath))
            {
                var fasta = orn.ReadEmbeddedFasta(EmbeddedFasta.MaxBytes, System.Threading.CancellationToken.None);
                parts.Add(fasta.IsAvailable ? $"search database {fasta.Name} included" : "no search database included");
            }
            string parallax = data.DescribeParallax();
            if (parallax.Length > 0)
                parts.Add(parallax);
            return string.Join(" \u00b7 ", parts);
        }

        /// <summary>The search's q limit an import's record holds; null when none is recorded or it cannot be read.</summary>
        private static double? StoredSearchQ(ParquetImportInfo record)
        {
            try { return ImportOptions.FromJson(record.ImportOptionsJson)?.SearchQLimit; }
            catch (System.Text.Json.JsonException) { return null; }
        }

        /// <summary>Shows which engine made the picked file: Orion with its mark and details, or a DIA-NN report.</summary>
        private void ShowEngine(string engine, string details)
        {
            bool orion = engine == SearchEngines.Orion;
            EngineBadge.Background = orion
                ? new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x0B, 0x1A, 0x33))
                : new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xE2, 0xE8, 0xF0));
            EngineMark.Visibility = orion ? Visibility.Visible : Visibility.Collapsed;
            EngineName.Text = orion ? "Orion" : "DIA-NN report";
            EngineName.Foreground = orion ? System.Windows.Media.Brushes.White
                : new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x33, 0x41, 0x55));
            EngineDetails.Text = details;
            EngineStrip.Visibility = Visibility.Visible;
        }

        private void UpdateProteinFilterEditors(string? engine, bool hasFragmentCounts)
        {
            bool orion = engine == SearchEngines.Orion;
            ProteinFiltersPanel.IsEnabled = engine != null;
            MinimumFragmentsEditor.IsEnabled = orion && hasFragmentCounts;
            MinimumFragmentsHelp.Text = !orion ? "Orion files only"
                : hasFragmentCounts ? "Use 0 to turn off. Unmeasured identifications are kept."
                : "No co-eluting fragment counts in this input.";
        }

        /// <summary>Puts a preview's runs in the grid and remembers its run set and protein groups.</summary>
        private void PublishPreview(ParquetPreview preview)
        {
            _previewProteinGroups = preview.ProteinGroups;
            _previewRunNames = preview.RunNames;
            _pickedSearchQ = preview.SearchQ;
            _pickedHasProvenance = preview.HasProvenance;
            ShowEngine(preview.Engine, preview.EngineDetails);
            _settingParallaxBox = true;
            ExcludeParallaxCheckBox.IsChecked = false;
            _settingParallaxBox = false;
            ExcludeParallaxCheckBox.Visibility = preview.HasProvenance ? Visibility.Visible : Visibility.Collapsed;
            ParallaxColumn.Visibility = preview.HasProvenance ? Visibility.Visible : Visibility.Collapsed;
            RawFiles.Clear();
            // The default can change while the report is read. Use the plate selected when the runs are published.
            int? defaultPlateId = SelectedPlate?.PlateId;
            foreach (var row in preview.Rows)
            {
                row.PlateId = defaultPlateId;
                RawFiles.Add(row);
            }
            AdoptProteinFilter(preview);
            ApplyFilter();
        }

        /// <summary>Forgets the picked file: its path, the import it would replace, its preview and the grid.</summary>
        private void ClearPick()
        {
            _selectedParquetPath = null;
            _pickedEngine = null;
            _previewFileHash = null;
            _importTargetPath = null;
            _replacedImportId = null;
            _replacedImportName = null;
            _replacedRunNames.Clear();
            _previewRunNames = null;
            _previewProteinGroups = 0;
            _previewProteinFilter = null;
            _countedWith = null;
            UpdateProteinFilterCounts();
            QueueRecount();
            _conflictingRunNames.Clear();
            FilePathTextBox.Text = string.Empty;
            FileValidationText.Visibility = Visibility.Collapsed;
            EngineStrip.Visibility = Visibility.Collapsed;
            UpdateProteinFilterEditors(null, hasFragmentCounts: false);
            _pickedSearchQ = null;
            _pickedHasProvenance = false;
            ExcludeParallaxCheckBox.Visibility = Visibility.Collapsed;
            ParallaxColumn.Visibility = Visibility.Collapsed;
            RawFiles.Clear();
            ApplyFilter();
            ValidateImportButton();
        }

        // Plate creation moved to the dedicated "Import Plate Metadata" entry on the Import menu;
        // this dialog now only selects among already-registered plates.

        private void PlateComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            SelectedPlate = PlateComboBox.SelectedItem as PlateInfo;

            // This combo is the default for the run grid, not the plate of the whole import: a single
            // DIA-NN report covers every plate in the study. Only fill rows the user has not pointed
            // at a plate themselves, so changing the default never silently undoes per-row work.
            if (SelectedPlate != null && RawFiles != null)
            {
                foreach (var rawFile in RawFiles)
                {
                    if (!rawFile.PlateId.HasValue)
                        rawFile.PlateId = SelectedPlate.PlateId;
                }
            }

            ValidateImportButton();
        }

        /// <summary>
        /// Refreshes the list of runs in the selected file that raw_files already holds. Re-importing
        /// such a run creates a second row with the same name, which the project-load pipeline cannot
        /// resolve to one cell.
        /// </summary>
        private async System.Threading.Tasks.Task<List<string>> FindRunNameConflictsAsync(
            IEnumerable<RawFileInfo> rows, int? replacedImportId)
        {
            // The runs of the import this one replaces are removed before the write.
            var otherImportsNames = replacedImportId.HasValue
                ? await _parquetService.GetAllRawFileNamesAsync(exceptImportId: replacedImportId.Value)
                : await _parquetService.GetAllRawFileNamesAsync();

            var conflicts = rows.Select(row => row.RawFileName).Where(otherImportsNames.Contains).ToList();
            _conflictingImport = conflicts.Count > 0 ? await _parquetService.GetImportOfRunAsync(conflicts[0]) : null;
            return conflicts;
        }

        private void FilterTextBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            _currentFilter = FilterTextBox.Text?.Trim() ?? string.Empty;

            if (string.IsNullOrEmpty(_currentFilter))
            {
                FilterClearButton.Visibility = Visibility.Collapsed;
            }
            else
            {
                FilterClearButton.Visibility = Visibility.Visible;
            }

            ApplyFilter();
        }

        private void FilterClearButton_Click(object sender, RoutedEventArgs e)
        {
            FilterTextBox.Clear();
        }

        private void ApplyFilter()
        {
            if (RawFiles == null)
            {
                FilteredRawFiles = new ObservableCollection<RawFileInfo>();
                UpdateFilterStatus(0, 0);
                UpdateNoResultsVisibility(false, false);
                return;
            }

            var filtered = new RunListFilter(_currentFilter).Apply(RawFiles, rf => rf.RawFileName, rf => rf.BiologicalCondition);

            FilteredRawFiles = new ObservableCollection<RawFileInfo>(filtered);
            RawFilesDataGrid.ItemsSource = FilteredRawFiles;

            UpdateFilterStatus(filtered.Count, RawFiles.Count);

            bool hasFilter = !string.IsNullOrEmpty(_currentFilter);
            bool hasNoResults = filtered.Count == 0;
            UpdateNoResultsVisibility(hasFilter, hasNoResults);
        }

        private void UpdateFilterStatus(int filteredCount, int totalCount)
        {
            FilterStatusText.Text = RunListFilter.Status(filteredCount, totalCount, "raw files");
            if (filteredCount == totalCount)
            {
                FilterStatusText.Foreground = new System.Windows.Media.SolidColorBrush(
                    System.Windows.Media.Color.FromRgb(100, 116, 139));
                RawFilesDataGrid.Tag = null;
            }
            else
            {
                FilterStatusText.Foreground = new System.Windows.Media.SolidColorBrush(
                    System.Windows.Media.Color.FromRgb(37, 99, 235));
                RawFilesDataGrid.Tag = "Filtered";
            }
        }

        private void UpdateNoResultsVisibility(bool hasFilter, bool hasNoResults)
        {
            if (hasFilter && hasNoResults)
            {
                NoResultsBorder.Visibility = Visibility.Visible;
                RawFilesDataGrid.Visibility = Visibility.Collapsed;
                NoResultsHelpText.Text = $"No runs contain '{_currentFilter}'. Try a different search term or clear the filter.";
            }
            else
            {
                NoResultsBorder.Visibility = Visibility.Collapsed;
                RawFilesDataGrid.Visibility = Visibility.Visible;
            }
        }

        private void ApplyBatchAssignment_Click(object sender, RoutedEventArgs e)
        {




            if (BatchConditionComboBox.SelectedItem == null)
            {

                ShowMessage(
                    "Please select a condition to assign.",
                    "No Condition Selected",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
                return;
            }

            string selectedCondition = BatchConditionComboBox.SelectedItem.ToString();


            var filteredList = FilteredRawFiles.ToList();


            if (filteredList.Count == 0)
            {

                ShowMessage(
                    "No runs match the current filter.",
                    "No Runs to Assign",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
                return;
            }

            // Show preview

            var runNames = _previewRunNames;
            if (ShowBatchAssignmentPreview(filteredList, selectedCondition) &&
                ReferenceEquals(runNames, _previewRunNames) && !_importing)
            {

                RunListFilter.AssignToShown(filteredList, rf => rf.BiologicalCondition = selectedCondition);



                RawFilesDataGrid.Items.Refresh();

                // **NEW: Validate Import button after assignment**
                ValidateImportButton();

                // Optional: Clear filter after assignment
                if (!string.IsNullOrEmpty(_currentFilter))
                {
                    var result = ShowMessage(
                        "Clear filter to see all runs?",
                        "Clear Filter",
                        MessageBoxButton.YesNo,
                        MessageBoxImage.Question);

                    if (result == MessageBoxResult.Yes)
                    {

                        FilterTextBox.Clear();
                    }
                }
            }
            else
            {

            }


        }

        private void ApplyBatchPlate_Click(object sender, RoutedEventArgs e)
        {
            if (BatchPlateComboBox.SelectedItem is not PlateInfo selectedPlate)
            {
                ShowMessage(
                    "Please select a plate to assign.",
                    "No Plate Selected",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
                return;
            }

            var filteredList = FilteredRawFiles.ToList();

            if (filteredList.Count == 0)
            {
                ShowMessage(
                    "No runs match the current filter.",
                    "No Runs to Assign",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
                return;
            }

            var runNames = _previewRunNames;
            var confirm = ShowMessage(
                $"Assign plate '{selectedPlate.PlateName}' to the {filteredList.Count} run(s) currently shown?",
                "Preview Batch Assignment",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question);

            if (confirm != MessageBoxResult.Yes || !ReferenceEquals(runNames, _previewRunNames) || _importing)
                return;

            RunListFilter.AssignToShown(filteredList, rf => rf.PlateId = selectedPlate.PlateId);

            RawFilesDataGrid.Items.Refresh();
            ValidateImportButton();
        }

        private void RowPlateComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            // The Plate column is IsReadOnly - its ComboBox lives in the cell template so the grid
            // never opens an edit transaction, which means CellEditEnding never fires for it.
            ValidateImportButton();
        }

        private void RawFilesDataGrid_CellEditEnding(object sender, DataGridCellEditEndingEventArgs e)
        {
            // Schedule validation for after the edit completes
            Dispatcher.BeginInvoke(new Action(() =>
            {
                ValidateImportButton();
            }), System.Windows.Threading.DispatcherPriority.Background);
        }

        private bool ShowBatchAssignmentPreview(List<RawFileInfo> runs, string condition)
        {
            var sb = new System.Text.StringBuilder();
            sb.AppendLine($"About to assign condition '{condition}' to {runs.Count} run(s):");
            sb.AppendLine();

            int displayCount = Math.Min(runs.Count, 10);
            for (int i = 0; i < displayCount; i++)
            {
                var run = runs[i];
                string currentCondition = string.IsNullOrEmpty(run.BiologicalCondition)
                    ? "(unassigned)"
                    : run.BiologicalCondition;
                sb.AppendLine($"• {run.RawFileName}");
                sb.AppendLine($"  Current: {currentCondition} → New: {condition}");

                if (i < displayCount - 1)
                    sb.AppendLine();
            }

            if (runs.Count > 10)
            {
                sb.AppendLine();
                sb.AppendLine($"... and {runs.Count - 10} more run(s)");
            }

            sb.AppendLine();
            sb.AppendLine("Continue with batch assignment?");

            var result = ShowMessage(
                sb.ToString(),
                "Preview Batch Assignment",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question);

            return result == MessageBoxResult.Yes;
        }

        private void ValidateImportButton()
        {
            // Grid virtualisation can raise SelectionChanged from a recycled row while the import is
            // running. Re-enabling the button there would allow a second click mid-write, which is
            // exactly the double-insert this dialog now guards against everywhere else.
            if (_importing || _rereadingParallax)
            {
                ImportButton.IsEnabled = false;
                return;
            }

            bool hasFile = !string.IsNullOrEmpty(_selectedParquetPath);
            bool hasPlate = SelectedPlate != null;
            bool hasRawFiles = RawFiles != null && RawFiles.Count > 0;
            int unassignedConditions = RawFiles == null
                ? 0
                : RawFiles.Count(rf => string.IsNullOrEmpty(rf.BiologicalCondition));
            int unassignedPlates = RawFiles == null
                ? 0
                : RawFiles.Count(rf => !rf.PlateId.HasValue);

            // Say WHY the button is dead. A new project has no plate, so the old silent-disable left
            // the app's own "step 1" with no way forward and no explanation. The reason is derived
            // from the same branches that gate IsEnabled below, so the two cannot drift apart.
            string reason = null;
            if (!string.IsNullOrEmpty(_blockedReason))
                reason = _blockedReason;
            else if (Plates == null || Plates.Count == 0)
                reason = "No plate registered yet - use Import ▸ Import Plate Metadata... to register one first.";
            else if (!hasFile)
                reason = "Choose an Orion result or a DIA-NN report with Browse...";
            else if (!hasRawFiles)
                reason = "No runs were found in this file.";
            else if (!hasPlate)
                reason = "Select the plate these runs belong to.";
            else if (unassignedPlates > 0)
                reason = $"{unassignedPlates} run(s) have no plate assigned.";
            else if (unassignedConditions > 0)
                reason = $"{unassignedConditions} run(s) have no biological condition assigned.";
            else if (_conflictingRunNames.Count > 0)
                reason = ParquetDataService.RunsAlreadyInProjectMessage(_conflictingRunNames, _conflictingImport);

            ImportButton.IsEnabled = reason == null;
            ImportBlockedText.Text = reason ?? string.Empty;
            ImportBlockedText.Visibility = reason == null ? Visibility.Collapsed : Visibility.Visible;
        }


        private async void Import_Click(object sender, RoutedEventArgs e)
        {
            if (await ImportAsync())
                DialogResult = true;
        }

        /// <summary>
        /// The import the Import button runs: checks every run has a condition and a plate, then writes the import with
        /// the file, Browse, the plate and the grid off. True when the import is written.
        /// </summary>
        private async System.Threading.Tasks.Task<bool> ImportAsync()
        {
            // Hoisted above the try: several branches leave the method early from inside it, and the
            // finally has to be able to put the title and cursor back on every one of those paths.
            // Previously an early return left the window reading "Importing... Please wait" forever.
            string originalTitle = this.Title;

            try
            {
                // Validate all raw files have conditions assigned - BLOCK if not all assigned
                var unassignedFiles = RawFiles.Where(rf => string.IsNullOrEmpty(rf.BiologicalCondition)).ToList();
                if (unassignedFiles.Count > 0)
                {
                    // Build list of unassigned file names
                    var sb = new System.Text.StringBuilder();
                    sb.AppendLine($"{unassignedFiles.Count} raw file(s) do not have biological conditions assigned:");
                    sb.AppendLine();

                    int displayCount = Math.Min(unassignedFiles.Count, 10);
                    for (int i = 0; i < displayCount; i++)
                    {
                        sb.AppendLine($"• {unassignedFiles[i].RawFileName}");
                    }

                    if (unassignedFiles.Count > 10)
                    {
                        sb.AppendLine($"... and {unassignedFiles.Count - 10} more");
                    }

                    sb.AppendLine();
                    sb.AppendLine("Please assign biological conditions to all raw files before importing.");

                    ShowMessage(
                        sb.ToString(),
                        "Missing Biological Conditions",
                        MessageBoxButton.OK,
                        MessageBoxImage.Warning);

                    return false; // Block the import
                }

                // Every raw_files row needs a plate: the column is declared NOT NULL, and the plate is
                // the batch variable ComBat corrects on, so a run with no plate is not something to
                // guess at.
                var unplatedFiles = RawFiles.Where(rf => !rf.PlateId.HasValue).ToList();
                if (unplatedFiles.Count > 0)
                {
                    ShowMessage(
                        $"{unplatedFiles.Count} raw file(s) have no plate assigned, starting with " +
                        $"'{unplatedFiles[0].RawFileName}'.\n\n" +
                        "Set the Plate column for every run (the Batch Plate control assigns all " +
                        "currently filtered runs at once) before importing.",
                        "Missing Plate Assignment",
                        MessageBoxButton.OK,
                        MessageBoxImage.Warning);

                    return false; // Block the import
                }

                // Get unique conditions
                var uniqueConditions = RawFiles
                    .Where(rf => !string.IsNullOrEmpty(rf.BiologicalCondition))
                    .Select(rf => rf.BiologicalCondition)
                    .Distinct()
                    .ToList();

                // Update condition names for future use
                foreach (var condition in uniqueConditions)
                {
                    if (!ConditionNames.Contains(condition))
                    {
                        ConditionNames.Add(condition);
                    }
                }

                // Disable UI during import. A preview still being parsed is dropped, and Browse is off, so nothing can
                // change the file, the replacement or the runs while they are written.
                _importing = true;
                _previewGeneration++;
                ImportButton.IsEnabled = false;
                BrowseButton.IsEnabled = false;
                BatchAssignmentControls.IsEnabled = false;
                PlateComboBox.IsEnabled = false;
                RawFilesDataGrid.IsEnabled = false;
                ProteinFiltersPanel.IsEnabled = false;
                this.Cursor = System.Windows.Input.Cursors.Wait;

                // Show progress in status (we don't have LoadingOverlay in dialog, so we'll update window title)
                this.Title = "Importing... Please wait";

                // Writes the import, or undoes what it wrote and says why; nothing is left half-written either way.
                if (!await WriteImportAsync())
                    return false;

                _importing = false; // the write is done; closing is allowed again
                return true;
            }
            catch (Exception ex)
            {
                // Only the checks above run outside WriteImportAsync, and they write nothing.
                ShowMessage(
                    $"Error during import:\n\n{ex.Message}\n\nNothing was written to the project.",
                    "Import Error",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
            }
            finally
            {
                _importing = false;

                // Restore UI. Title and cursor are restored here rather than on the success path only,
                // so no exit route can leave the dialog stuck showing "Importing... Please wait".
                this.Title = originalTitle;
                this.Cursor = System.Windows.Input.Cursors.Arrow;
                BrowseButton.IsEnabled = true;
                BatchAssignmentControls.IsEnabled = true;
                PlateComboBox.IsEnabled = true;
                RawFilesDataGrid.IsEnabled = true;
                ProteinFiltersPanel.IsEnabled = _pickedEngine != null;
                ValidateImportButton();
            }
            return false;
        }

        /// <summary>
        /// Checks the picked file against the project once more and writes the import: the file into imports/, the
        /// import record, its runs and their protein quantities. An import being replaced, and its file, are removed
        /// only together with the new import's write: the new file is copied in beside the old one, then one
        /// transaction removes the old import's rows and writes the new ones, and the files are swapped just before it
        /// commits. A failure at any point rolls the rows back and puts the files back, so the project ends either
        /// with the new import or exactly as it was. Returns false when a check
        /// refused the import or the write failed (the user has been told which, and what the project holds).
        /// </summary>
        private async System.Threading.Tasks.Task<bool> WriteImportAsync()
        {
            // The file keeps the name it was copied into imports/ under. It used to be renamed to
            // {PlateName}.parquet, which asserted one parquet belongs to exactly one plate - untrue
            // for a single DIA-NN report covering several plates, and it also moved the file out
            // from under the duplicate check. The plate now lives per run, in raw_files.plate_id.
            string source = _selectedParquetPath;
            string target = _importTargetPath ?? source;
            string fileName = Path.GetFileName(target);

            bool writeStarted = false; // the import's rows are being written (rolled back as one if the write fails)
            string staged = null;    // the new file, beside the one it replaces until the swap
            string setAside = null;  // the replaced file, kept until the old import is gone
            bool swapped = false;

            try
            {
                // The grid must hold exactly the runs of the report it was parsed from: those are what the write reads.
                var gridRuns = RawFiles.Select(rf => rf.RawFileName).ToList();
                if (_previewRunNames == null || gridRuns.Count != _previewRunNames.Count || !_previewRunNames.SetEquals(gridRuns))
                {
                    ShowMessage(
                        "The list of runs no longer matches the report it was read from. Nothing was written.\n\n" +
                        "Pick the file again with Browse.",
                        "Runs Do Not Match The Report",
                        MessageBoxButton.OK,
                        MessageBoxImage.Warning);
                    return false;
                }

                // The quantities and their displayed QC values must come from the same version of the report.
                using var importSource = await System.Threading.Tasks.Task.Run(() => File.OpenRead(source));
                string fileHash = await System.Threading.Tasks.Task.Run(
                    () => _parquetService.CalculateFileHash(source));
                if (!string.Equals(fileHash, _previewFileHash, StringComparison.Ordinal))
                {
                    ClearPick();
                    ShowMessage(
                        "The report changed after its preview was loaded. Pick the file again with Browse.",
                        "Report Changed",
                        MessageBoxButton.OK,
                        MessageBoxImage.Warning);
                    return false;
                }

                // Re-check identity against the database immediately before writing. The checks in
                // ValidateAndLoadParquetFileAsync ran when the file was picked, and nothing in the schema
                // stops a second insert of the same content or the same run names.
                this.Title = "Importing... Checking for an existing import";

                string alreadyImportedAs = await _parquetService.GetImportedFileNameByHashAsync(fileHash, exceptImportId: _replacedImportId);
                if (alreadyImportedAs != null)
                {
                    ShowMessage(
                        $"This file's contents are already in the project, imported as " +
                        $"'{alreadyImportedAs}'.\n\n" +
                        $"Delete that import first if you want to import this file again: {ParquetDataService.DeleteImportPlace}.",
                        "File Already Imported",
                        MessageBoxButton.OK,
                        MessageBoxImage.Warning);

                    return false;
                }

                _conflictingRunNames.Clear();
                _conflictingRunNames.AddRange(await FindRunNameConflictsAsync(RawFiles, _replacedImportId));
                if (_conflictingRunNames.Count > 0)
                {
                    ShowMessage(
                        $"{_conflictingRunNames.Count} run(s) in this file are already registered in " +
                        $"this project, starting with '{_conflictingRunNames[0]}'.\n\n" +
                        "Importing them again would store the same run twice, and per-run counts and " +
                        "cell-type classifications could no longer be attributed to one cell. Delete " +
                        $"the earlier import first: {ParquetDataService.DeleteImportPlace}.",
                        "Duplicate Run Names",
                        MessageBoxButton.OK,
                        MessageBoxImage.Warning);

                    return false;
                }

                // And the engine rule, for an import that came into the project after the pick.
                string engine = _pickedEngine ?? SearchEngines.DiaNn;
                string engineRefusal = await OneEnginePerProject.RefusalAsync(_parquetService, engine, fileName);
                if (engineRefusal != null)
                {
                    ShowMessage(engineRefusal, OneEnginePerProject.Caption, MessageBoxButton.OK, MessageBoxImage.Warning);
                    return false;
                }

                // Create column mapping JSON (DIA-NN's columns; an Orion result is read through Orion's package)
                bool orion = engine == SearchEngines.Orion;
                string mappingJson = orion ? "{}" : System.Text.Json.JsonSerializer.Serialize(ColumnMapping.CreateDiannDefault());

                // The new file goes in beside the one it may replace; the import reads its quantities from there.
                string readFrom = target;
                if (!string.Equals(Path.GetFullPath(source), Path.GetFullPath(target), StringComparison.OrdinalIgnoreCase))
                {
                    this.Title = "Importing... Copying the file into the project";
                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                    staged = FreeSiblingPath(target, ".importing");
                    await System.Threading.Tasks.Task.Run(() => File.Copy(source, staged));
                    readFrom = staged;
                }

                // The import record: STEP 1 of the write below.
                var importInfo = new ParquetImportInfo
                {
                    PlateId = SelectedPlate.PlateId,
                    FileName = fileName,
                    FileHash = fileHash,
                    ImportTimestamp = DateTime.Now,
                    // Distinct protein groups in the file. Summing the runs' counts counted a protein once per run
                    // that saw it (the same overcount the plate and condition summaries had).
                    ProteinCount = _previewProteinGroups,
                    CellCount = RawFiles.Count,
                    ColumnMappingJson = mappingJson,
                    // The write fills an Orion import's version from the file.
                    Engine = engine,
                    ImportOptionsJson = OptionsForImport(engine, _pickedSearchQ,
                        _pickedHasProvenance && ExcludeParallaxCheckBox.IsChecked == true).ToJson(),
                };

                var progress = new Progress<string>(message =>
                {
                    this.Dispatcher.Invoke(() =>
                    {
                        this.Title = $"Importing... {message}";
                    });
                });

                // STEPS 1 to 4 in one transaction. The import this one replaces goes first, so that runs which keep
                // their names do not clash with its runs (run names are unique in nearly every project); then the
                // import record, the runs and their protein quantities are written, and the new file takes the name
                // just before the commit. A failure anywhere rolls all the rows back, the replaced import's included,
                // and the files are put back below.
                // plate_id is whatever the grid holds per run - see the Plate column. Stamping every
                // row with the dialog's plate would collapse a multi-plate study into one batch.
                this.Title = "Importing... Saving the import";
                writeStarted = true;
                await _parquetService.WriteImportAsync(importInfo, RawFiles.ToList(), readFrom, _replacedImportId,
                    beforeCommit: () =>
                    {
                        _beforeImportCommitForTest?.Invoke();
                        if (staged != null)
                        {
                            if (File.Exists(target))
                            {
                                setAside = FreeSiblingPath(target, ".replaced");
                                File.Move(target, setAside);
                            }
                            File.Move(staged, target);
                            staged = null;
                            swapped = true;
                        }
                        return System.Threading.Tasks.Task.CompletedTask;
                    },
                    progress);

                if (setAside != null)
                {
                    try { File.Delete(setAside); }
                    catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"[ImportParquetDialog] Could not delete {setAside}: {ex.Message}"); }
                }

                _replacedImportId = null;
                _replacedImportName = null;
                _replacedRunNames.Clear();
                ImportedEngine = importInfo.Engine;
                if (orion)
                    await ImportEmbeddedFastaAsync(target, progress);
                return true;
            }
            catch (Exception ex)
            {
                // The rows were written in one transaction, which the failure rolled back; the files are put back here.
                bool fileRestored = true;
                try
                {
                    if (swapped && File.Exists(target))
                        File.Delete(target);
                    if (setAside != null && File.Exists(setAside))
                        File.Move(setAside, target);
                    if (staged != null && File.Exists(staged))
                        File.Delete(staged);
                }
                catch { fileRestored = false; }

                string outcome;
                if (fileRestored && ex is ImportPickOutdatedException)
                {
                    // What the user confirmed at the pick no longer stands. The pick is withdrawn, so that the next
                    // one is checked against what the project holds now.
                    outcome = "Nothing was imported and the project is unchanged. Pick the file again to see what the " +
                              "project now holds.";
                    ClearPick();
                }
                else if (fileRestored)
                {
                    outcome = !writeStarted && staged == null && !swapped
                        ? "Nothing was written to the project."
                        : "What was written has been undone - the project is unchanged.";
                    if (_replacedImportName != null)
                        outcome += $" The earlier import '{_replacedImportName}' is still in the project.";
                }
                else
                {
                    // The imports folder no longer matches the project's import records, so keep the dialog
                    // blocked rather than re-arming it.
                    _selectedParquetPath = null;
                    _blockedReason = "A failed import could not be undone automatically. Close this " +
                                     "dialog and check the project's imports folder before importing again.";
                    outcome = $"The file in the imports folder could NOT be put back automatically; the earlier file was kept as '{Path.GetFileName(setAside ?? target)}'.";
                }

                ShowMessage(
                    $"Error during import:\n\n{ex.Message}\n\n{outcome}",
                    "Import Error",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
                return false;
            }
        }

        /// <summary>
        /// A path beside <paramref name="path"/> with <paramref name="suffix"/> that no file uses yet; an Orion result keeps
        /// its extension last ("x.importing.orn"), as its package requires.
        /// </summary>
        private static string FreeSiblingPath(string path, string suffix) => SearchResultFormat.FreeSiblingPath(path, suffix);

        /// <summary>
        /// After an Orion import: the search database the result carries goes into the project when the project has
        /// none; when the result carries none, the user is asked for the FASTA, which is imported as Import > Search
        /// Database (FASTA)... imports it; otherwise what was done is said. The import itself is already written, so a
        /// failure here is reported and nothing is undone.
        /// </summary>
        private async System.Threading.Tasks.Task ImportEmbeddedFastaAsync(string orn, IProgress<string> progress)
        {
            string project = _parquetService.DatabasePath;
            try
            {
                var outcome = await EmbeddedFasta.ImportAsync(project, orn, progress);
                if (outcome.Message == null)
                    return;
                if (outcome.Result != EmbeddedFastaResult.Unavailable)
                {
                    ShowMessage(outcome.Message, "Search Database", MessageBoxButton.OK, MessageBoxImage.Information);
                    return;
                }
                if (ShowMessage(outcome.Message + "\n\nChoose it now?", "Search Database", MessageBoxButton.YesNo,
                        MessageBoxImage.Question) != MessageBoxResult.Yes)
                    return;
                string fasta = PickFasta();
                if (string.IsNullOrEmpty(fasta))
                    return;
                var database = new ProjectDatabaseService(project);
                await database.EnsureProteinAnnotationsTableExistsAsync();
                await database.MigrateProteinAnnotationsAddSourceColumnAsync();
                var imported = await new FastaParserService(project).ImportFastaAsync(fasta, progress);
                if (imported.RepeatedText.Length > 0)
                    ShowMessage(imported.RepeatedText, "Search Database", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            catch (Exception ex)
            {
                ShowMessage($"The import is complete, but its search database could not be imported:\n\n{ex.Message}\n\n" +
                            "Use Import > Search Database (FASTA)... to import it.",
                    "Search Database", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        private void Cancel_Click(object sender, RoutedEventArgs e)
        {
            // IsCancel="True" means Esc lands here too. Closing mid-write would set DialogResult on a
            // window disappearing under a running import and report failure for an import that in
            // fact succeeded, so the button is inert until the write finishes.
            if (_importing)
                return;

            DialogResult = false;
        }

        protected override void OnClosing(CancelEventArgs e)
        {
            // Same reason as Cancel_Click, for the title-bar close box and Alt+F4.
            if (_importing)
            {
                e.Cancel = true;
                return;
            }

            base.OnClosing(e);
            if (!e.Cancel)
                _previewGeneration++;
        }

        protected void OnPropertyChanged(string propertyName)
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
        }
    }
}
