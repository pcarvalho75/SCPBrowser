using Microsoft.Win32;
using SCPBrowser.Services;
using System;
using System.Collections.Generic;
using System.Data;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace SCPBrowser
{
    public partial class ProteinMatrixControl : UserControl
    {
        private ProteomicsData _currentData;
        private List<HvpResult> _hvpResults;
        private Dictionary<string, double> _hvpLookup;
        private Dictionary<string, Color> _bioConditionHeaderColors;
        private DataTable _fullDataTable;
        private Dictionary<string, FastaParserService.ProteinAnnotation> _proteinAnnotations;
        // The contaminants in use: the set saved in the project, which the Explorer and the analyses read
        // (ContaminantIds). It changes only when Apply Contaminants has saved a new set.
        private HashSet<string> _contaminantIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // The contaminants as ticked in the grid: the set in use with the edits not applied yet. Every tick (the
        // checkbox, the context menu, the toolbar, a list) edits this draft; Apply saves it. It is kept when a save
        // fails, so the user can apply it again, and through rebuilds of the same project.
        private HashSet<string> _draftContaminantIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private string _projectDbPath;

        // Why the contaminants saved in the open project could not be read (null: they were read). While it is set the
        // set in use is empty for want of a read, not because the project marks none.
        private string? _contaminantsNotRead;

        // Why the protein annotations could not be read (null: they were read, including a project that has none).
        // A failed read leaves the gene and description columns blank, which otherwise looks like a FASTA with no names.
        private string? _annotationsNotRead;

        /// <summary>
        /// Says that the contaminants saved in the open project could not be read, so that none is left out of the
        /// analyses; null when they were read.
        /// </summary>
        public string? ContaminantsNotReadNote => _contaminantsNotRead == null ? null
            : "The contaminants saved in this project could not be read, so none is left out of the analyses";

        /// <summary>
        /// Says that the protein annotations could not be read, so the gene and description columns are blank; null when
        /// they were read.
        /// </summary>
        public string? AnnotationsNotReadNote => _annotationsNotRead == null ? null
            : "The protein annotations of this project could not be read, so gene and description columns are blank";

        /// <summary>
        /// Raised when contaminant IDs are applied and ratios recalculated.
        /// </summary>
        public event EventHandler ContaminantsUpdated;

        /// <summary>
        /// The contaminants in use: the protein groups saved in the project as contaminants. Ticks not applied yet are
        /// not in it.
        /// </summary>
        public HashSet<string> ContaminantIds => _contaminantIds;

        public ProteinMatrixControl()
        {
            InitializeComponent();
            AddBulkContaminantMenuItems();
            _sessionSync = new SessionViewSync(this, SessionChange.Data, RefreshFromSession);
            _searchTimer.Tick += (_, _) => ApplySearchNow();
        }

        // Typing in the search box filters the rows once the typing pauses, not at every keystroke: each filter pass
        // walks every row of the table and redraws the grid.
        private readonly DispatcherTimer _searchTimer = new(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(250) };

        // Completed once the text in the search box has been applied to the rows; a keystroke that starts the pause
        // starts a new one.
        private TaskCompletionSource _searchApplied = AppliedSearch();

        private static TaskCompletionSource AppliedSearch()
        {
            var applied = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            applied.SetResult();
            return applied;
        }

        /// <summary>
        /// Completes when the text in the search box has been applied to the rows: at once when no typing waits for its
        /// pause, otherwise when the pause has passed and the rows are filtered.
        /// </summary>
        public Task WhenSearchApplied => _searchApplied.Task;

        // Bumped by every build that takes new data; a table built off the UI thread goes into the grid only if no build
        // started after it.
        private int _buildGeneration;
        private Task _lastBuild = Task.CompletedTask;

        /// <summary>
        /// Completes when the latest build of the matrix is in the grid. A build after a filter pass runs off the UI
        /// thread: until it is done the grid keeps showing the table it had.
        /// </summary>
        public Task WhenBuilt => _lastBuild;

        // The matrix follows the open project's session: after a filter pass it is built again from _sessionContent,
        // at once if it is shown, otherwise when it is next shown.
        private readonly SessionViewSync _sessionSync;
        private Func<(ProteomicsData? Data, List<HvpResult>? Hvp)>? _sessionContent;

        /// <summary>
        /// Builds the matrix now from <paramref name="content"/> (its data and HVP results) and then follows
        /// <paramref name="session"/>: when a filter pass changes the session's data, the matrix is built again from
        /// <paramref name="content"/>, at once if it is shown, otherwise the next time it is shown.
        /// </summary>
        public void FollowSession(ProjectSession? session, Func<(ProteomicsData? Data, List<HvpResult>? Hvp)> content)
        {
            _sessionContent = content;
            _sessionSync.Follow(session);
            // The first build is part of opening the project, which waits for it, as it always has; the builds after
            // a filter pass run off the UI thread.
            _buildOnThisThread = true;
            try { _sessionSync.Sync(); }
            finally { _buildOnThisThread = false; }
        }

        private bool _buildOnThisThread;

        /// <summary>
        /// True when the session followed has new data the matrix does not show yet: not built from it, or a build from
        /// it still running off the UI thread.
        /// </summary>
        public bool IsBehindSession => _sessionSync.IsBehind || !_lastBuild.IsCompleted;

        /// <summary>
        /// Builds the matrix again now from the content it follows (the same data and rows as every other build), for a
        /// change the session does not count, such as annotations imported from a FASTA file.
        /// </summary>
        public void RebuildFromSession() => _sessionSync.Refresh();

        private void RefreshFromSession()
        {
            if (_sessionContent == null)
                return;
            var (data, hvp) = _sessionContent();
            if (data == null)
                return;
            if (_buildOnThisThread)
                UpdateMatrix(data, hvp!);   // null HVP results are taken (no Var_Std column)
            else
                _lastBuild = UpdateMatrixAsync(data, hvp);
        }

        /// <summary>
        /// As <see cref="UpdateMatrix(ProteomicsData, List{HvpResult})"/>, with the table built off the UI thread. The
        /// inputs (HVP scores, header colours, contaminant marks, annotations, the order of the rows) are taken here, on
        /// the UI thread; the new data is adopted and the table put in the grid when it is built, unless a later build
        /// started meanwhile.
        /// </summary>
        private async Task UpdateMatrixAsync(ProteomicsData data, List<HvpResult>? hvpResults)
        {
            int generation = ++_buildGeneration;
            var hvpLookup = HvpLookup(hvpResults);
            var headerColours = GenerateBioConditionHeaderColors(data);
            var contaminants = new HashSet<string>(_draftContaminantIds, StringComparer.OrdinalIgnoreCase);
            var annotations = _proteinAnnotations;
            var rowOrder = StringComparer.Create(CultureInfo.CurrentCulture, ignoreCase: false);
            var table = await Task.Run(() => BuildTable(data, hvpLookup, contaminants, annotations, rowOrder));
            if (generation != _buildGeneration)
                return;
            Adopt(data, hvpResults, hvpLookup, headerColours);
            InstallTable(table, contaminants);
        }

        /// <summary>
        /// Appends the list-driven contaminant actions to the grid's context menu. Wired in code so the
        /// shipped accession list lives next to the matching logic it drives.
        /// </summary>
        private void AddBulkContaminantMenuItems()
        {
            var menu = ProteinMatrixGrid?.ContextMenu;
            if (menu == null)
                return;

            // These actions now have toolbar buttons, which is where users actually look. Keep them on the context
            // menu too - it is the natural place after right-clicking a row - but guard against adding them twice
            // if this ever runs more than once.
            const string bundledHeader = "Mark bundled contaminants (cRAP subset)...";
            foreach (var existing in menu.Items)
                if (existing is MenuItem mi && string.Equals(mi.Header as string, bundledHeader, StringComparison.Ordinal))
                    return;

            menu.Items.Add(new Separator());

            var bundledItem = new MenuItem { Header = bundledHeader };
            bundledItem.Click += MarkBundledContaminants_Click;
            menu.Items.Add(bundledItem);

            var fileItem = new MenuItem { Header = "Load contaminant list from file..." };
            fileItem.Click += LoadContaminantList_Click;
            menu.Items.Add(fileItem);
        }

        /// <summary>
        /// Updates the matrix with proteomics data only (backward compatible)
        /// </summary>
        public void UpdateMatrix(ProteomicsData data)
        {
            UpdateMatrix(data, null);
        }

        /// <summary>
        /// Updates the matrix with proteomics data and HVP results
        /// </summary>
        public void UpdateMatrix(ProteomicsData data, List<HvpResult> hvpResults)
        {
            _buildGeneration++;   // a build still running off the UI thread is older than this one
            var hvpLookup = HvpLookup(hvpResults);
            Adopt(data, hvpResults, hvpLookup, GenerateBioConditionHeaderColors(data));
            RefreshMatrix();
        }

        /// <summary>The HVP score of each protein of <paramref name="hvpResults"/> (empty without results).</summary>
        private static Dictionary<string, double> HvpLookup(List<HvpResult>? hvpResults) =>
            hvpResults?.ToDictionary(h => h.ProteinId, h => h.VarianceStandardized) ?? new Dictionary<string, double>();

        /// <summary>Takes <paramref name="data"/> as the matrix's data, with its HVP results and header colours.</summary>
        private void Adopt(ProteomicsData data, List<HvpResult>? hvpResults, Dictionary<string, double> hvpLookup,
            Dictionary<string, Color> headerColours)
        {
            _currentData = data;
            _hvpResults = hvpResults;

            // Sync DB-loaded contaminants into ProteomicsData
            if (_contaminantIds.Count > 0 && _currentData != null)
            {
                _currentData.ContaminantIds = new HashSet<string>(_contaminantIds, StringComparer.OrdinalIgnoreCase);
            }

            _hvpLookup = hvpLookup;
            _bioConditionHeaderColors = headerColours;
            _conditionHeaderStyles.Clear();
        }

        /// <summary>
        /// Forgets the open project: its data, table, annotations, contaminant marks and database path, so nothing of it
        /// is shown, exported or written (Apply Contaminants) once another project is open, and stops following its
        /// session. Registered as the matrix's reset for a project switch.
        /// </summary>
        public void ResetForProjectSwitch()
        {
            _buildGeneration++;   // a table still being built is the project's that goes: it is not put in the grid
            _searchTimer.Stop();
            _sessionSync.Follow(null);
            _sessionContent = null;
            _currentData = null;
            _hvpResults = null;
            _hvpLookup = null;
            _bioConditionHeaderColors = null;
            _fullDataTable = null;
            _proteinAnnotations = null;
            _contaminantIds.Clear();
            _draftContaminantIds.Clear();
            _contaminantsNotRead = null;
            _annotationsNotRead = null;
            _projectDbPath = null;
            ProteinMatrixGrid.ItemsSource = null;
            ProteinMatrixGrid.Columns.Clear();
            SearchTextBox.Text = string.Empty;
            StatusText.Text = "No data to display";
            ExportButton.IsEnabled = false;
        }

        /// <summary>
        /// What the Protein Matrix shows now: one column per run, one row per protein group, header colours by condition,
        /// the proteins marked as contaminants and the rows selected, and whether it is behind its session (new data it
        /// is built from only when it is next shown). Reads only: describing a matrix that is behind does not build it.
        /// </summary>
        public Models.ViewState DescribeState()
        {
            var inv = CultureInfo.InvariantCulture;
            var state = new Models.ViewState { View = "Protein Matrix", HasData = _currentData != null };
            state.Facts["behind"] = IsBehindSession ? "true" : "false";
            state.Facts["proteinRows"] = (_fullDataTable?.Rows.Count ?? 0).ToString(inv);
            state.Facts["contaminantsMarked"] = _contaminantIds.Count.ToString(inv);
            state.Facts["contaminantChangesPending"] = PendingContaminantChanges().ToString(inv);
            state.Facts["selectedRows"] = (ProteinMatrixGrid?.SelectedItems.Count ?? 0).ToString(inv);
            if (_currentData == null)
                return state;

            state.RunsShown = Models.ViewState.Sorted(_currentData.RawFileNames);
            state.DataVersion = Models.ViewState.Fingerprint(_currentData);
            state.ColourMapHash = Models.ViewState.ColourHash(_bioConditionHeaderColors);
            return state;
        }

        /// <summary>
        /// Loads the protein annotations of the project and the contaminants saved in it. Contaminants that cannot be read
        /// are never taken for "none marked": the user is told, the status line keeps saying it, and Apply Contaminants
        /// reads them first (<see cref="ReadSavedContaminantsFirstAsync"/>), so it cannot replace a list it has not seen.
        /// </summary>
        public async Task LoadProteinAnnotationsAsync(string projectDbPath)
        {
            bool sameProject = string.Equals(_projectDbPath, projectDbPath, StringComparison.OrdinalIgnoreCase);
            _projectDbPath = projectDbPath;

            try
            {
                var fastaService = new FastaParserService(projectDbPath);
                _proteinAnnotations = await fastaService.GetAllAnnotationsAsync();
                _annotationsNotRead = null;
            }
            catch (Exception ex)
            {
                // Soft, as a missing name must not stop the matrix, but the blank columns have to say why.
                System.Diagnostics.Debug.WriteLine($"[ProteinMatrixControl load annotations] {ex}");
                _proteinAnnotations = new Dictionary<string, FastaParserService.ProteinAnnotation>();
                _annotationsNotRead = ex.Message;
            }

            if (!sameProject)
            {
                _contaminantIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                _contaminantsNotRead = null;
            }
            bool readBefore = sameProject && _contaminantsNotRead == null;
            try
            {
                _contaminantIds = await ReadSavedContaminantsAsync(projectDbPath);
                _contaminantsNotRead = null;
                if (sameProject && !readBefore)
                    _draftContaminantIds.UnionWith(_contaminantIds);   // read at last: ticked beside the ticks made since
            }
            catch (Exception ex) when (readBefore)
            {
                // Read again for the same project: the set read before is still the one the project holds.
                System.Diagnostics.Debug.WriteLine($"[ProteinMatrixControl load contaminants again] {ex}");
            }
            catch (Exception ex)
            {
                _contaminantsNotRead = ex.Message;
                MessageBox.Show(
                    $"The contaminants saved in this project could not be read:\n\n{ex.Message}\n\n" +
                    "Until they are read, no contaminant is left out of the analyses and the contaminant ratio of every run is 0. " +
                    "Close any other program that uses the project, then choose File, Reload Project Data.",
                    "Contaminants Not Read", MessageBoxButton.OK, MessageBoxImage.Warning);
            }

            // A project opened starts from its saved set; read again for the same project (after a FASTA import), the
            // ticks not applied yet stay.
            if (!sameProject)
                _draftContaminantIds = new HashSet<string>(_contaminantIds, StringComparer.OrdinalIgnoreCase);
            if (_fullDataTable != null)
                UpdateContaminantStatusText();
        }

        private static async Task<HashSet<string>> ReadSavedContaminantsAsync(string projectDbPath)
        {
            var database = new ProjectDatabaseService(projectDbPath);
            await database.EnsureProteinContaminantsTableExistsAsync();
            return await database.LoadContaminantsAsync();
        }

        /// <summary>
        /// Before an Apply, when the saved contaminants could not be read at open: reads them now, puts them in use and
        /// ticks them beside the ticks made since. False, with a message, when they still cannot be read: a save would
        /// replace a list nobody has seen.
        /// </summary>
        private async Task<bool> ReadSavedContaminantsFirstAsync()
        {
            if (_contaminantsNotRead == null || string.IsNullOrEmpty(_projectDbPath))
                return true;
            string project = _projectDbPath;
            bool Switched() => !string.Equals(project, _projectDbPath, StringComparison.OrdinalIgnoreCase);
            try
            {
                var saved = await ReadSavedContaminantsAsync(project);
                if (Switched())
                    return false;
                _contaminantIds = saved;
                _contaminantsNotRead = null;
            }
            catch (Exception ex)
            {
                if (Switched())
                    return false;
                _contaminantsNotRead = ex.Message;
                UpdateContaminantStatusText();
                MessageBox.Show(
                    $"The contaminants saved in this project still cannot be read:\n\n{ex.Message}\n\n" +
                    "Nothing was applied: applying now would replace the saved list. Your changes are kept in the matrix, to apply again.",
                    "Apply Contaminants", MessageBoxButton.OK, MessageBoxImage.Error);
                return false;
            }
            _draftContaminantIds.UnionWith(_contaminantIds);
            if (_fullDataTable != null)
                foreach (DataRow row in _fullDataTable.Rows)
                    if (_contaminantIds.Contains(row["Protein Group"].ToString()))
                        row["Contaminant"] = true;
            return true;
        }

        /// <summary>Condition colours by name, from the Explorer's condition legend; header backgrounds are these colours lightened, so header text stays readable.</summary>
        public Func<IReadOnlyDictionary<string, Color>?>? ConditionColorSource { get; set; }

        /// <summary>
        /// Background colours of the biological condition column headers: each condition's colour in the Explorer's
        /// condition legend (<see cref="ConditionColorSource"/>), blended 70 percent toward white so the header text stays
        /// readable; a light pastel hue for a condition the legend has no colour for, or when no source is set.
        /// </summary>
        private Dictionary<string, Color> GenerateBioConditionHeaderColors(ProteomicsData data)
        {
            var colorMap = new Dictionary<string, Color>();

            if (data?.BiologicalConditionPerFile == null || data.BiologicalConditionPerFile.Count == 0)
                return colorMap;

            var uniqueConditions = data.BiologicalConditionPerFile.Values
                .Where(c => !string.IsNullOrEmpty(c))
                .Distinct()
                .OrderBy(c => c)
                .ToList();

            var shared = ConditionColorSource?.Invoke();
            for (int i = 0; i < uniqueConditions.Count; i++)
            {
                if (shared != null && shared.TryGetValue(uniqueConditions[i], out Color c))
                {
                    colorMap[uniqueConditions[i]] = Color.FromRgb(
                        (byte)(255 - (255 - c.R) * 3 / 10), (byte)(255 - (255 - c.G) * 3 / 10), (byte)(255 - (255 - c.B) * 3 / 10));
                    continue;
                }
                // Generate hue-based colors with HIGH lightness (pastel)
                double hue = (double)i / uniqueConditions.Count * 360.0;
                colorMap[uniqueConditions[i]] = ColorMapper.HsvToRgb(hue, 0.25, 0.95); // Low saturation, high value = light pastel
            }

            return colorMap;
        }

        /// <summary>The SwissProt annotation of an accession of the group if there is one, else the first annotated.</summary>
        private static FastaParserService.ProteinAnnotation BestAnnotation(
            Dictionary<string, FastaParserService.ProteinAnnotation> annotations, string proteinGroup)
        {
            if (string.IsNullOrEmpty(proteinGroup) || annotations == null || annotations.Count == 0)
                return null;

            var accessions = proteinGroup.Split(';').Select(a => a.Trim()).Where(a => !string.IsNullOrEmpty(a)).ToArray();

            FastaParserService.ProteinAnnotation bestAnnotation = null;

            foreach (var accession in accessions)
            {
                if (annotations.TryGetValue(accession, out var annotation))
                {
                    if (string.Equals(annotation.Source, "sp", StringComparison.OrdinalIgnoreCase))
                    {
                        bestAnnotation = annotation;
                        break;
                    }

                    if (bestAnnotation == null)
                        bestAnnotation = annotation;
                }
            }

            return bestAnnotation;
        }

        private static string Description(FastaParserService.ProteinAnnotation best)
        {
            if (best == null)
                return "";

            var parts = new List<string>();
            if (!string.IsNullOrEmpty(best.ProteinName))
                parts.Add(best.ProteinName);
            if (!string.IsNullOrEmpty(best.GeneName))
                parts.Add($"GN={best.GeneName}");
            return string.Join(" ", parts);
        }


        /// <summary>Builds the table of the matrix's data again and puts it in the grid (same data, new marks or annotations).</summary>
        private void RefreshMatrix()
        {
            var contaminants = new HashSet<string>(_draftContaminantIds, StringComparer.OrdinalIgnoreCase);
            InstallTable(BuildTable(_currentData, _hvpLookup ?? new Dictionary<string, double>(), contaminants, _proteinAnnotations,
                StringComparer.Create(CultureInfo.CurrentCulture, ignoreCase: false)), contaminants);
        }

        /// <summary>
        /// The table of the matrix: a contaminant tick, the protein group, its description and gene from the FASTA
        /// annotations, the HVP score when there are scores, and one column per run, one row per protein in
        /// <paramref name="rowOrder"/>. Null when there is nothing to show (no protein or no run). Reads only its
        /// arguments, so it runs on any thread; the rows are loaded from arrays in one pass.
        /// </summary>
        private static DataTable BuildTable(ProteomicsData data, Dictionary<string, double> hvpLookup, HashSet<string> contaminants,
            Dictionary<string, FastaParserService.ProteinAnnotation> annotations, StringComparer rowOrder)
        {
            if (data == null || data.ProteinQuantMatrix.Count == 0 || data.RawFileNames.Count == 0)
                return null;

            var table = new DataTable();
            table.Columns.Add("Contaminant", typeof(bool));
            table.Columns.Add("Protein Group", typeof(string));
            table.Columns.Add("Description", typeof(string));   // from FASTA annotations
            table.Columns.Add("Gene", typeof(string));          // from FASTA annotations, SwissProt first

            // Variance standardized (HVP score), only with HVP data. "Var_Std", not "Var. Std.": dots in a column name
            // break WPF binding paths.
            bool hasHvpData = hvpLookup.Count > 0;
            if (hasHvpData)
                table.Columns.Add("Var_Std", typeof(double));

            var runs = data.RawFileNames;
            foreach (var rawFile in runs)
                table.Columns.Add(rawFile, typeof(double));

            int firstRun = hasHvpData ? 5 : 4;
            var values = new object[firstRun + runs.Count];
            table.BeginLoadData();
            foreach (var protein in data.ProteinQuantMatrix.Keys.OrderBy(p => p, rowOrder))
            {
                var best = BestAnnotation(annotations, protein);
                values[0] = contaminants.Contains(protein);
                values[1] = protein;
                values[2] = Description(best);
                values[3] = best?.GeneName ?? "";
                if (hasHvpData)
                    values[4] = hvpLookup.TryGetValue(protein, out double varStd) ? varStd : DBNull.Value;

                // Abundances; a run without a value is DBNull, not 0.
                var perRun = data.ProteinQuantMatrix[protein];
                for (int i = 0; i < runs.Count; i++)
                    values[firstRun + i] = perRun.TryGetValue(runs[i], out double abundance) ? abundance : DBNull.Value;

                table.LoadDataRow(values, fAcceptChanges: false);
            }
            table.EndLoadData();
            return table;
        }

        /// <summary>
        /// Puts <paramref name="table"/> in the grid, or clears the grid when it is null. Contaminants ticked since the
        /// table was built from <paramref name="contaminantsBuiltWith"/> (the draft then) are ticked in it first.
        /// </summary>
        private void InstallTable(DataTable table, HashSet<string> contaminantsBuiltWith)
        {
            if (table == null)
            {
                // Nothing to show (no run passes the filters, or no data): the rows and run columns of the data shown
                // before go too, so neither the grid nor an export can show runs the data no longer has.
                _fullDataTable = null;
                ProteinMatrixGrid.ItemsSource = null;
                ProteinMatrixGrid.Columns.Clear();
                StatusText.Text = "No data to display";
                ExportButton.IsEnabled = false;
                return;
            }

            if (!contaminantsBuiltWith.SetEquals(_draftContaminantIds))
                foreach (DataRow row in table.Rows)
                    row["Contaminant"] = _draftContaminantIds.Contains((string)row["Protein Group"]);

            _fullDataTable = table;

            // The search typed before the rebuild still applies to the new rows, in the grid and in an export.
            ApplySearchFilter();
            ProteinMatrixGrid.Columns.Clear();
            ProteinMatrixGrid.ItemsSource = _fullDataTable.DefaultView;

            UpdateContaminantStatusText();
            ExportButton.IsEnabled = true;
        }

        /// <summary>
        /// The binding path that reads the table column <paramref name="columnName"/> of a row whatever its characters:
        /// the row's indexer, with the characters the path syntax reserves inside an indexer escaped.
        /// </summary>
        internal static string RowIndexerPath(string columnName) =>
            "[" + columnName.Replace("^", "^^").Replace(",", "^,").Replace("[", "^[").Replace("]", "^]") + "]";

        private void ProteinMatrixGrid_AutoGeneratingColumn(object sender, DataGridAutoGeneratingColumnEventArgs e)
        {
            // A column is headed by a run or field name: shown through a TextBlock, so "Cell_01" keeps its underscore.
            e.Column.HeaderTemplate = SCPBrowser.Controls.LiteralText.PlainHeader;
            if (e.PropertyName == "Contaminant")
            {
                e.Cancel = true;

                var checkColumn = new DataGridCheckBoxColumn
                {
                    Header = "☣",
                    Binding = new System.Windows.Data.Binding("Contaminant") { UpdateSourceTrigger = System.Windows.Data.UpdateSourceTrigger.PropertyChanged },
                    Width = new DataGridLength(40, DataGridLengthUnitType.Pixel),
                    IsReadOnly = false
                };

                var headerStyle = new Style(typeof(DataGridColumnHeader));
                headerStyle.Setters.Add(new Setter(DataGridColumnHeader.HorizontalContentAlignmentProperty, HorizontalAlignment.Center));
                headerStyle.Setters.Add(new Setter(DataGridColumnHeader.ToolTipProperty, "Contaminant"));
                headerStyle.Setters.Add(new Setter(DataGridColumnHeader.BackgroundProperty,
                    new SolidColorBrush(Color.FromRgb(255, 237, 213))));
                headerStyle.Setters.Add(new Setter(DataGridColumnHeader.FontWeightProperty, FontWeights.SemiBold));
                headerStyle.Setters.Add(new Setter(DataGridColumnHeader.PaddingProperty, new Thickness(8, 5, 8, 5)));
                headerStyle.Setters.Add(new Setter(DataGridColumnHeader.BorderBrushProperty,
                    new SolidColorBrush(Color.FromRgb(203, 213, 225))));
                headerStyle.Setters.Add(new Setter(DataGridColumnHeader.BorderThicknessProperty, new Thickness(0, 0, 1, 1)));
                checkColumn.HeaderStyle = headerStyle;

                ProteinMatrixGrid.Columns.Insert(0, checkColumn);
            }
            else if (e.PropertyName == "Protein Group")
            {
                // Cancel auto-generation and create custom template column
                e.Cancel = true;

                var templateColumn = new DataGridTemplateColumn
                {
                    Header = "Protein Group",
                    Width = new DataGridLength(250, DataGridLengthUnitType.Pixel),
                    SortMemberPath = "Protein Group",
                    IsReadOnly = true
                };

                // Create the cell template - populate Inlines for bold sp entries whenever the cell gets its row: Loaded
                // alone misses a row the grid recycles for another group and a window that is never shown
                var template = new DataTemplate();
                var textBlockFactory = new FrameworkElementFactory(typeof(TextBlock));
                textBlockFactory.SetValue(TextBlock.PaddingProperty, new Thickness(8, 5, 8, 5));
                textBlockFactory.SetValue(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis);

                textBlockFactory.AddHandler(TextBlock.LoadedEvent, new RoutedEventHandler(ProteinCell_Loaded));
                textBlockFactory.SetBinding(TextBlock.TagProperty, new System.Windows.Data.Binding { NotifyOnTargetUpdated = true });
                textBlockFactory.AddHandler(System.Windows.Data.Binding.TargetUpdatedEvent, new EventHandler<System.Windows.Data.DataTransferEventArgs>(ProteinCell_Loaded));
                textBlockFactory.AddHandler(TextBlock.MouseEnterEvent, new MouseEventHandler(ProteinCell_MouseEnter));

                template.VisualTree = textBlockFactory;
                templateColumn.CellTemplate = template;

                // Insert at beginning
                ProteinMatrixGrid.Columns.Insert(0, templateColumn);
            }
            else if (e.PropertyName == "Description")
            {
                e.Column.IsReadOnly = true;
                e.Column.Width = new DataGridLength(300, DataGridLengthUnitType.Pixel);
            }
            else if (e.PropertyName == "Gene")
            {
                e.Column.IsReadOnly = true;
                e.Column.Width = new DataGridLength(100, DataGridLengthUnitType.Pixel);
            }
            else if (e.PropertyName == "Var_Std") // FIX: Matched new safe column name
            {
                e.Column.IsReadOnly = true;

                // HVP column - special formatting
                var textColumn = e.Column as DataGridTextColumn;
                if (textColumn != null)
                {
                    // Set the visual header back to "Var. Std." for the user
                    textColumn.Header = "Var. Std.";

                    textColumn.Width = new DataGridLength(80, DataGridLengthUnitType.Pixel);
                    if (textColumn.Binding is System.Windows.Data.Binding binding)
                    {
                        binding.StringFormat = "F3";
                    }

                    // Style the header with a distinct color
                    var headerStyle = new Style(typeof(DataGridColumnHeader));
                    headerStyle.Setters.Add(new Setter(DataGridColumnHeader.BackgroundProperty,
                        new SolidColorBrush(Color.FromRgb(254, 243, 199)))); // Amber-100
                    headerStyle.Setters.Add(new Setter(DataGridColumnHeader.FontWeightProperty, FontWeights.SemiBold));
                    headerStyle.Setters.Add(new Setter(DataGridColumnHeader.PaddingProperty, new Thickness(8, 5, 8, 5)));
                    headerStyle.Setters.Add(new Setter(DataGridColumnHeader.BorderBrushProperty,
                        new SolidColorBrush(Color.FromRgb(203, 213, 225))));
                    headerStyle.Setters.Add(new Setter(DataGridColumnHeader.BorderThicknessProperty, new Thickness(0, 0, 1, 1)));
                    e.Column.HeaderStyle = headerStyle;
                }
            }
            else
            {
                e.Column.IsReadOnly = true;

                // Raw file columns
                var textColumn = e.Column as DataGridTextColumn;
                if (textColumn != null)
                {
                    // Bound through the row's indexer: the generated path reads a dot in a run name as a step into a
                    // property and brackets as an indexer, so a run such as "HeLa_0.25ng_01" showed an empty column.
                    textColumn.Binding = new System.Windows.Data.Binding(RowIndexerPath(e.PropertyName)) { StringFormat = "N2" };

                    // Apply biological condition color to header if available
                    if (_currentData?.BiologicalConditionPerFile != null &&
                        _bioConditionHeaderColors != null &&
                        _currentData.BiologicalConditionPerFile.TryGetValue(e.PropertyName, out string bioCondition) &&
                        !string.IsNullOrEmpty(bioCondition) &&
                        _bioConditionHeaderColors.TryGetValue(bioCondition, out Color headerColor))
                    {
                        e.Column.HeaderStyle = ConditionHeaderStyle(bioCondition, headerColor);
                    }
                }
            }
        }

        // One header style per condition, shared by all of its run columns (a matrix of a thousand runs made a thousand
        // styles and brushes); cleared when new data brings new colours.
        private readonly Dictionary<string, Style> _conditionHeaderStyles = new(StringComparer.Ordinal);

        private static readonly Brush HeaderBorderBrush = Frozen(new SolidColorBrush(Color.FromRgb(203, 213, 225)));

        private static Brush Frozen(Brush brush)
        {
            brush.Freeze();
            return brush;
        }

        /// <summary>The sealed header style of <paramref name="condition"/>'s run columns, with frozen brushes.</summary>
        private Style ConditionHeaderStyle(string condition, Color colour)
        {
            if (_conditionHeaderStyles.TryGetValue(condition, out var style))
                return style;
            style = new Style(typeof(DataGridColumnHeader));
            style.Setters.Add(new Setter(DataGridColumnHeader.BackgroundProperty, Frozen(new SolidColorBrush(colour))));
            style.Setters.Add(new Setter(DataGridColumnHeader.FontWeightProperty, FontWeights.SemiBold));
            style.Setters.Add(new Setter(DataGridColumnHeader.PaddingProperty, new Thickness(8, 5, 8, 5)));
            style.Setters.Add(new Setter(DataGridColumnHeader.BorderBrushProperty, HeaderBorderBrush));
            style.Setters.Add(new Setter(DataGridColumnHeader.BorderThicknessProperty, new Thickness(0, 0, 1, 1)));
            style.Setters.Add(new Setter(DataGridColumnHeader.ToolTipProperty, condition));
            style.Seal();
            _conditionHeaderStyles[condition] = style;
            return style;
        }

        private void ProteinCell_Loaded(object sender, RoutedEventArgs e)
        {
            if (sender is TextBlock textBlock && textBlock.DataContext is System.Data.DataRowView rowView)
            {
                string proteinGroup = rowView["Protein Group"]?.ToString() ?? "";
                textBlock.Inlines.Clear();

                if (string.IsNullOrEmpty(proteinGroup) || _proteinAnnotations == null || _proteinAnnotations.Count == 0)
                {
                    textBlock.Inlines.Add(new System.Windows.Documents.Run(proteinGroup));
                    return;
                }

                var accessions = proteinGroup.Split(';');
                for (int i = 0; i < accessions.Length; i++)
                {
                    var acc = accessions[i].Trim();
                    if (string.IsNullOrEmpty(acc)) continue;

                    bool isSp = _proteinAnnotations.TryGetValue(acc, out var annotation) &&
                                string.Equals(annotation.Source, "sp", StringComparison.OrdinalIgnoreCase);

                    var run = new System.Windows.Documents.Run(acc);
                    if (isSp)
                        run.FontWeight = FontWeights.Bold;

                    textBlock.Inlines.Add(run);

                    if (i < accessions.Length - 1)
                        textBlock.Inlines.Add(new System.Windows.Documents.Run("; "));
                }
            }
        }

        private void ProteinCell_MouseEnter(object sender, MouseEventArgs e)
        {
            if (sender is TextBlock textBlock && textBlock.DataContext is System.Data.DataRowView rowView)
            {
                string proteinGroup = rowView["Protein Group"]?.ToString() ?? "";
                string tooltip = _proteinAnnotations != null && _proteinAnnotations.Count > 0
                    ? BuildProteinTooltip(proteinGroup)
                    : null;

                textBlock.ToolTip = !string.IsNullOrEmpty(tooltip) ? tooltip : proteinGroup;
            }
        }

        private string BuildProteinTooltip(string proteinGroup)
        {
            if (string.IsNullOrEmpty(proteinGroup) || _proteinAnnotations == null)
                return null;

            // Handle protein groups (semicolon-separated)
            var accessions = proteinGroup.Split(';').Select(a => a.Trim()).ToArray();
            var lines = new List<string>();

            foreach (var accession in accessions.Take(3)) // Limit to first 3 for long groups
            {
                if (_proteinAnnotations.TryGetValue(accession, out var annotation))
                {
                    var parts = new List<string>();

                    if (!string.IsNullOrEmpty(annotation.ProteinName))
                        parts.Add(annotation.ProteinName);

                    if (!string.IsNullOrEmpty(annotation.GeneName))
                        parts.Add($"Gene: {annotation.GeneName}");

                    if (!string.IsNullOrEmpty(annotation.Organism))
                        parts.Add($"Organism: {annotation.Organism}");

                    if (parts.Count > 0)
                    {
                        lines.Add($"[{accession}] {string.Join(" | ", parts)}");
                    }
                }
            }

            if (accessions.Length > 3)
            {
                lines.Add($"... and {accessions.Length - 3} more");
            }

            return lines.Count > 0 ? string.Join("\n", lines) : null;
        }

        private void SelectAllVisibleButton_Click(object sender, RoutedEventArgs e)
        {
            SetContaminantOnAllVisible(true);
        }

        private void DeselectAllVisibleButton_Click(object sender, RoutedEventArgs e)
        {
            SetContaminantOnAllVisible(false);
        }

        private void SetContaminantOnAllVisible(bool mark)
        {
            if (_fullDataTable == null) return;

            foreach (DataRowView rowView in _fullDataTable.DefaultView)
            {
                string proteinGroup = rowView["Protein Group"].ToString();
                rowView["Contaminant"] = mark;

                if (mark)
                    _draftContaminantIds.Add(proteinGroup);
                else
                    _draftContaminantIds.Remove(proteinGroup);
            }

            ProteinMatrixGrid.Items.Refresh();
            UpdateContaminantStatusText();
        }

        private async void ApplyContaminantsButton_Click(object sender, RoutedEventArgs e) => await ApplyContaminantsAsync();

        /// <summary>
        /// Applies the contaminants marked in the matrix (Apply Contaminants): saves them in the project, takes them out
        /// of the data and raises <see cref="ContaminantsUpdated"/>.
        /// </summary>
        public async Task ApplyContaminantsAsync()
        {
            if (!await ReadSavedContaminantsFirstAsync())
                return;

            // The set to apply is the draft: the contaminants in use with the ticks made since. A ticked row adds its
            // protein, an unticked row takes it out, and a contaminant with no row in the matrix stays. Building the set
            // from the rows alone lost every saved contaminant without a row.
            var toApply = new HashSet<string>(_draftContaminantIds, StringComparer.OrdinalIgnoreCase);
            if (_fullDataTable != null)
            {
                foreach (DataRow row in _fullDataTable.Rows)
                {
                    string proteinGroup = row["Protein Group"].ToString();
                    if (row["Contaminant"] is bool isContaminant && isContaminant)
                        toApply.Add(proteinGroup);
                    else
                        toApply.Remove(proteinGroup);
                }
            }

            _draftContaminantIds = toApply;
            string project = _projectDbPath;

            // Saved first. The matrix, the Explorer and the analyses take the set only once the project holds it: a save
            // that fails (its write rolled back) leaves them, and the next opening of the project, on the set saved
            // before. The draft is kept, ticked in the grid and counted as not applied, to apply again.
            if (!string.IsNullOrEmpty(_projectDbPath))
            {
                try
                {
                    await new ProjectDatabaseService(_projectDbPath).SaveContaminantsAsync(toApply);
                }
                catch (Exception ex)
                {
                    UpdateContaminantStatusText();
                    MessageBox.Show(
                        $"The contaminants could not be saved in the project:\n\n{ex.Message}\n\n" +
                        "Nothing was applied: the contaminants saved before are still the ones in use. " +
                        "Your changes are kept in the matrix, to apply again.",
                        "Apply Contaminants", MessageBoxButton.OK, MessageBoxImage.Error);
                    return;
                }
            }

            // Another project was opened while this one's set was saved: the saved set is not that project's.
            if (!string.Equals(project, _projectDbPath, StringComparison.OrdinalIgnoreCase))
                return;

            // In place: the set is read through ContaminantIds.
            _contaminantIds.Clear();
            _contaminantIds.UnionWith(toApply);
            _draftContaminantIds = new HashSet<string>(toApply, StringComparer.OrdinalIgnoreCase);

            // Propagate contaminant IDs to ProteomicsData so DataFilterService can exclude them
            if (_currentData != null)
            {
                _currentData.ContaminantIds = new HashSet<string>(_contaminantIds, StringComparer.OrdinalIgnoreCase);
            }

            SearchTextBox.Text = string.Empty;
            RefreshMatrix();
            ContaminantsUpdated?.Invoke(this, EventArgs.Empty);
        }

        private void MarkAsContaminant_Click(object sender, RoutedEventArgs e)
        {
            ToggleContaminantOnSelectedRows(true);
        }

        private void UnmarkAsContaminant_Click(object sender, RoutedEventArgs e)
        {
            ToggleContaminantOnSelectedRows(false);
        }

        private void ToggleContaminantOnSelectedRows(bool mark)
        {
            if (ProteinMatrixGrid.SelectedCells.Count == 0)
                return;

            var affectedRows = ProteinMatrixGrid.SelectedCells
                .Select(c => c.Item as DataRowView)
                .Where(rv => rv != null)
                .Distinct()
                .ToList();

            foreach (var rowView in affectedRows)
            {
                string proteinGroup = rowView["Protein Group"]?.ToString();
                if (string.IsNullOrEmpty(proteinGroup)) continue;

                rowView["Contaminant"] = mark;

                if (mark)
                    _draftContaminantIds.Add(proteinGroup);
                else
                    _draftContaminantIds.Remove(proteinGroup);
            }

            // Force row visual refresh
            ProteinMatrixGrid.Items.Refresh();
            UpdateContaminantStatusText();
        }

        private void MarkBundledContaminants_Click(object sender, RoutedEventArgs e)
        {
            // By accession, and for the list's human proteins by gene too: the search engine's genes and the FASTA's.
            MarkContaminants(row =>
            {
                string proteinGroup = row["Protein Group"].ToString();
                string engineGenes = _currentData?.ProteinToGeneMap.GetValueOrDefault(proteinGroup);
                return BundledContaminants.Matches(proteinGroup, new[] { engineGenes, row["Gene"]?.ToString() });
            }, "bundled cRAP subset");
        }

        private void LoadContaminantList_Click(object sender, RoutedEventArgs e)
        {
            var dialog = new OpenFileDialog
            {
                Filter = "Accession lists (*.txt;*.csv;*.tsv;*.fasta;*.fa)|*.txt;*.csv;*.tsv;*.fasta;*.fa|All files (*.*)|*.*",
                Title = "Load Contaminant Accession List"
            };

            if (!FilePicker.Show(dialog))
                return;

            HashSet<string> accessions;
            try
            {
                accessions = ParseAccessionList(File.ReadAllLines(dialog.FileName));
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Could not read the contaminant list: {ex.Message}", "Contaminant List",
                    MessageBoxButton.OK, MessageBoxImage.Error);
                return;
            }

            if (accessions.Count == 0)
            {
                MessageBox.Show("No accessions were found in that file.", "Contaminant List",
                    MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            string source = $"{accessions.Count} accessions from {Path.GetFileName(dialog.FileName)}";
            MarkContaminantsByAccession(accessions, source);
        }

        /// <summary>
        /// Reads accessions from a plain one-per-line list or from FASTA headers ('>sp|P02768|ALBU_HUMAN'),
        /// so a user can feed the official cRAP FASTA straight in.
        /// </summary>
        private static HashSet<string> ParseAccessionList(IEnumerable<string> fileLines)
        {
            var accessions = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var rawLine in fileLines)
            {
                var line = rawLine?.Trim();
                if (string.IsNullOrEmpty(line) || line.StartsWith('#'))
                    continue;

                if (line.StartsWith('>'))
                {
                    var header = line.Substring(1)
                        .Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries)
                        .FirstOrDefault();
                    if (string.IsNullOrEmpty(header))
                        continue;

                    var pipeParts = header.Split('|');
                    accessions.Add(pipeParts.Length >= 2 ? pipeParts[1] : pipeParts[0]);
                    continue;
                }

                var first = line.Split(new[] { ',', '\t', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries)
                    .FirstOrDefault();
                if (!string.IsNullOrEmpty(first))
                    accessions.Add(first);
            }

            return accessions;
        }

        /// <summary>
        /// Marks every protein group containing one of <paramref name="accessions"/>, after showing the user
        /// exactly what will be marked. Matching runs over the whole table, not just the filtered view.
        /// </summary>
        private void MarkContaminantsByAccession(HashSet<string> accessions, string sourceDescription)
        {
            MarkContaminants(row => BundledContaminants.AccessionTokens(row["Protein Group"].ToString()).Any(accessions.Contains),
                sourceDescription);
        }

        /// <summary>
        /// Marks every protein group whose row <paramref name="matches"/>, after showing the user exactly what will be
        /// marked. Matching runs over the whole table, not just the filtered view.
        /// </summary>
        private void MarkContaminants(Func<DataRow, bool> matches, string sourceDescription)
        {
            if (_fullDataTable == null)
            {
                MessageBox.Show("Load a protein matrix first.", "Mark Contaminants",
                    MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            var matched = new List<DataRow>();
            foreach (DataRow row in _fullDataTable.Rows)
            {
                if (row["Contaminant"] is bool alreadyMarked && alreadyMarked)
                    continue;

                string proteinGroup = row["Protein Group"]?.ToString();
                if (string.IsNullOrEmpty(proteinGroup))
                    continue;

                if (matches(row))
                    matched.Add(row);
            }

            if (matched.Count == 0)
            {
                MessageBox.Show($"No unmarked protein group in this matrix matches the {sourceDescription}.",
                    "Mark Contaminants", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            // Name what will be marked: a contaminant list that quietly removes a real protein is worse than
            // one that removes nothing.
            var previewLines = matched.Take(15).Select(matchedRow =>
            {
                string group = matchedRow["Protein Group"]?.ToString();
                string gene = matchedRow["Gene"]?.ToString();
                if (string.IsNullOrEmpty(gene))
                    gene = _currentData?.ProteinToGeneMap.GetValueOrDefault(group);   // the search engine's, without a FASTA
                return string.IsNullOrEmpty(gene) ? "  " + group : "  " + group + "  (" + gene + ")";
            }).ToList();
            if (matched.Count > 15)
                previewLines.Add("  ... and " + (matched.Count - 15) + " more");

            var answer = MessageBox.Show(
                $"Mark {CountText.Of(matched.Count, "protein group")} as {CountText.Noun(matched.Count, "a contaminant", "contaminants")}, from the {sourceDescription}?\n\n" +
                string.Join("\n", previewLines) +
                "\n\nNothing is excluded from the analysis until you press Apply Contaminants.",
                "Mark Contaminants", MessageBoxButton.YesNo, MessageBoxImage.Question);

            if (answer != MessageBoxResult.Yes)
                return;

            foreach (var row in matched)
            {
                row["Contaminant"] = true;
                _draftContaminantIds.Add(row["Protein Group"].ToString());
            }

            ProteinMatrixGrid.Items.Refresh();
            UpdateContaminantStatusText();
        }

        private void ProteinMatrixGrid_CellEditEnding(object sender, DataGridCellEditEndingEventArgs e)
        {
            if (e.Column.Header?.ToString() != "☣" || e.EditAction == DataGridEditAction.Cancel)
                return;

            if (e.Row.Item is DataRowView rowView)
            {
                string proteinGroup = rowView["Protein Group"]?.ToString();
                if (string.IsNullOrEmpty(proteinGroup)) return;

                // The checkbox value hasn't committed yet, so read the editing element
                bool isChecked = false;
                if (e.EditingElement is CheckBox cb)
                    isChecked = cb.IsChecked == true;

                if (isChecked)
                    _draftContaminantIds.Add(proteinGroup);
                else
                    _draftContaminantIds.Remove(proteinGroup);

                rowView["Contaminant"] = isChecked;   // the grid's row is the table's row

                // The status line says at once that a change is pending; the grid's commit and redraw wait until the edit
                // has ended.
                UpdateContaminantStatusText();

                // Defer visual refresh until after commit
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    ProteinMatrixGrid.CommitEdit(DataGridEditingUnit.Row, true);
                    ProteinMatrixGrid.Items.Refresh();
                    UpdateContaminantStatusText();
                }), System.Windows.Threading.DispatcherPriority.Background);
            }
        }

        /// <summary>The proteins ticked or unticked in the grid since the contaminants in use were saved.</summary>
        private int PendingContaminantChanges() =>
            _draftContaminantIds.Count(id => !_contaminantIds.Contains(id)) + _contaminantIds.Count(id => !_draftContaminantIds.Contains(id));

        private void UpdateContaminantStatusText()
        {
            int contaminantCount = _contaminantIds.Count;
            int hvpCount = _hvpResults?.Count(h => h.IsHighlyVariable) ?? 0;
            bool hasHvpData = _hvpLookup != null && _hvpLookup.Count > 0;
            string hvpInfo = hasHvpData ? $" | {hvpCount} HVPs" : "";
            // Zero marked contaminants is not a clean result: the contaminant ratio is then 0 for every run and
            // the ratio cutoff can never exclude anything. Say so, rather than letting an inactive QC step look
            // like a passed one.
            string contaminantInfo = ContaminantsNotReadNote is string notRead
                ? $" | {notRead} (File, Reload Project Data reads them again)"
                : contaminantCount > 0
                ? $" | {Counted(contaminantCount, "contaminant")} marked"
                : " | no contaminants marked - contaminant-ratio QC inactive (right-click a row to mark a list)";
            int pending = PendingContaminantChanges();
            if (pending > 0)
                contaminantInfo += $" | {pending} contaminant change{(pending == 1 ? "" : "s")} not applied (Apply Contaminants)";
            if (AnnotationsNotReadNote is string annotationsNotRead)
                contaminantInfo += $" | {annotationsNotRead}";
            // What the values are, when the reader says so (an Orion result); a DIA-NN report's line is as before.
            string values = ProteinValues.Caption(_currentData);
            string valuesInfo = values.Length > 0 ? $" | {values}" : "";
            // Without separators, as the line always wrote its numbers.
            static string Counted(int count, string noun) => $"{count} {CountText.Noun(count, noun)}";
            bool excelMatrix = _currentData?.IsGeneMatrix == true;
            string row = _currentData is { IsGeneMatrix: true, RowsAreProteinGroups: false } ? "gene" : "protein group";
            string column = excelMatrix ? "sample" : "run";
            StatusText.Text = $"Displaying {Counted(_fullDataTable?.DefaultView.Count ?? 0, row)} across {Counted(_currentData?.RawFileNames.Count ?? 0, column)}{valuesInfo}{hvpInfo}{contaminantInfo}";
            var methods = ProteinFilterText.LinesForRuns(_currentData);
            if (methods.Count > 0)
                StatusText.Text += Environment.NewLine + string.Join(Environment.NewLine, methods);
        }

        /// <summary>Filters the table's rows by the text in the search box (all rows when it is empty).</summary>
        private void ApplySearchFilter()
        {
            if (_fullDataTable == null)
                return;

            var searchText = SearchTextBox.Text.Trim();

            if (string.IsNullOrWhiteSpace(searchText))
            {
                _fullDataTable.DefaultView.RowFilter = "";
            }
            else
            {
                var pattern = LiteralLikeText(searchText);
                _fullDataTable.DefaultView.RowFilter =
                    $"[Protein Group] LIKE '%{pattern}%' OR [Description] LIKE '%{pattern}%' OR [Gene] LIKE '%{pattern}%'";
            }
        }

        /// <summary>
        /// The text as a DataColumn LIKE pattern that matches it literally: a quote is doubled, and the wildcards (* and %)
        /// and the brackets are each enclosed in brackets. Typed as it stands, a * or % inside the text, or an unbalanced
        /// bracket, makes the filter expression invalid.
        /// </summary>
        public static string LiteralLikeText(string text)
        {
            var pattern = new System.Text.StringBuilder(text.Length + 8);
            foreach (char c in text)
            {
                switch (c)
                {
                    case '\'':
                        pattern.Append("''");
                        break;
                    case '*':
                    case '%':
                    case '[':
                    case ']':
                        pattern.Append('[').Append(c).Append(']');
                        break;
                    default:
                        pattern.Append(c);
                        break;
                }
            }
            return pattern.ToString();
        }

        private void SearchTextBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (_fullDataTable == null)
                return;

            // Filtered when the typing pauses (see _searchTimer).
            _searchTimer.Stop();
            _searchTimer.Start();
            if (_searchApplied.Task.IsCompleted)
                _searchApplied = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        /// <summary>Filters the rows by the search box now and redraws the grid.</summary>
        private void ApplySearchNow()
        {
            _searchTimer.Stop();
            if (_fullDataTable != null)
            {
                ApplySearchFilter();

                // Force all rows to re-render so LoadingRow fires and contaminant highlighting is correct
                ProteinMatrixGrid.Items.Refresh();
                UpdateContaminantStatusText();
            }
            _searchApplied.TrySetResult();
        }

        private void ClearSearchButton_Click(object sender, RoutedEventArgs e)
        {
            SearchTextBox.Text = string.Empty;
            ApplySearchNow();
        }

        private async void ExportButton_Click(object sender, RoutedEventArgs e)
        {
            if (_fullDataTable == null || _fullDataTable.DefaultView.Count == 0)
            {
                MessageBox.Show("No data to export", "Export", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            var dialog = new SaveFileDialog
            {
                Filter = "CSV files (*.csv)|*.csv|All files (*.*)|*.*",
                Title = "Export Protein Matrix to CSV",
                FileName = SearchEngines.SuggestedFileName("protein_matrix.csv", await SearchEngines.DescribeForExportAsync(_projectDbPath))
            };

            if (!FilePicker.Show(dialog))
                return;

            try
            {
                string notes = WriteCsvWithNotes(dialog.FileName);
                MessageBox.Show($"Data exported successfully to:\n{dialog.FileName}\n\nWhat the table holds is described in:\n{Path.GetFileName(notes)}", "Export Complete",
                    MessageBoxButton.OK, MessageBoxImage.Information);
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Error exporting data: {ex.Message}", "Export Error",
                    MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        /// <summary>
        /// Writes the matrix (<see cref="WriteCsv"/>) and, beside it, a text file with what the screen says about it: the
        /// status line, the protein filters, the search that hides rows and the contaminant changes not applied. Returns
        /// the path of the text file.
        /// </summary>
        public string WriteCsvWithNotes(string path)
        {
            WriteCsv(path);
            string notes = Path.ChangeExtension(path, ".about.txt");
            File.WriteAllLines(notes, DescribeExport());
            return notes;
        }

        /// <summary>What the matrix written now holds, one line per fact.</summary>
        private IEnumerable<string> DescribeExport()
        {
            var inv = CultureInfo.InvariantCulture;
            int shown = _fullDataTable.DefaultView.Count, all = _fullDataTable.Rows.Count;
            yield return "SCPBrowser protein matrix";
            yield return $"Project: {(string.IsNullOrEmpty(_projectDbPath) ? "(not recorded)" : _projectDbPath)}";
            yield return $"Runs: {(_currentData?.RawFileNames.Count ?? 0).ToString(inv)}, those the filters keep";
            yield return shown == all
                ? $"Protein rows: {all.ToString(inv)}"
                : $"Protein rows: {shown.ToString(inv)} of {all.ToString(inv)}: only those that match the search \"{SearchTextBox.Text.Trim()}\"";
            string values = ProteinValues.Caption(_currentData);
            if (values.Length > 0)
                yield return values;
            if (!string.IsNullOrEmpty(_currentData?.IdentificationFilter))
                yield return $"Identification filter: {_currentData.IdentificationFilter}";
            foreach (string filters in ProteinFilterText.LinesForRuns(_currentData))
                yield return filters;
            yield return ContaminantsNotReadNote is string notRead
                ? notRead + "."
                : $"Contaminants left out of the analyses: {_contaminantIds.Count.ToString(inv)}, True in the column Contaminant";
            int pending = PendingContaminantChanges();
            if (pending > 0)
                yield return $"Contaminant changes ticked in the matrix but not applied: {pending.ToString(inv)}. The column Contaminant holds the set in use, not the ticks.";
        }

        /// <summary>
        /// Writes the rows the matrix shows (its search applied), every column, to a CSV file. The column Contaminant is the
        /// set the analyses leave out; a tick not applied yet changes nothing in them, nor here.
        /// </summary>
        public void WriteCsv(string path)
        {
            if (_fullDataTable == null)
                throw new InvalidOperationException("The Protein Matrix shows no data to export.");
            using var writer = new StreamWriter(path);
            var columnNames = _fullDataTable.Columns.Cast<DataColumn>()
                .Select(column => TextEscape.CsvField(column.ColumnName));
            writer.WriteLine(string.Join(",", columnNames));

            int tick = _fullDataTable.Columns.IndexOf("Contaminant"), group = _fullDataTable.Columns.IndexOf("Protein Group");
            foreach (DataRowView rowView in _fullDataTable.DefaultView)
            {
                object[] cells = rowView.Row.ItemArray;
                if (tick >= 0 && group >= 0)
                    cells[tick] = _contaminantIds.Contains(cells[group].ToString());
                var fields = cells.Select(field =>
                {
                    if (field == DBNull.Value)
                        return "";
                    // The quant columns and Var_Std are typeof(double), and this is a COMMA-separated
                    // file: on a comma-decimal locale a culture-formatted "1234,56" silently splits one
                    // cell into two fields and shifts every column right of it. "R" round-trips the
                    // stored value exactly, matching ClassifierEvaluationService.WritePerCellCsv.
                    if (field is double doubleValue)
                        return TextEscape.CsvField(doubleValue.ToString("R", CultureInfo.InvariantCulture));
                    return TextEscape.CsvField(field.ToString());
                });
                writer.WriteLine(string.Join(",", fields));
            }
        }

        private void ProteinMatrixGrid_LoadingRow(object sender, DataGridRowEventArgs e)
        {
            e.Row.Header = (e.Row.GetIndex() + 1).ToString();

            if (_draftContaminantIds.Count > 0 && e.Row.Item is DataRowView rowView)
            {
                string proteinGroup = rowView["Protein Group"]?.ToString() ?? "";
                bool isContaminant = _draftContaminantIds.Contains(proteinGroup);

                if (isContaminant)
                {
                    e.Row.Background = new SolidColorBrush(Color.FromRgb(255, 237, 213));
                    e.Row.BorderBrush = new SolidColorBrush(Color.FromRgb(251, 191, 36));
                    e.Row.BorderThickness = new Thickness(0, 0, 0, 1);
                }
                else
                {
                    e.Row.Background = e.Row.GetIndex() % 2 == 0
                        ? Brushes.White
                        : new SolidColorBrush(Color.FromRgb(249, 250, 251));
                    e.Row.BorderBrush = null;
                    e.Row.BorderThickness = new Thickness(0);
                }
            }
        }
    }
}
