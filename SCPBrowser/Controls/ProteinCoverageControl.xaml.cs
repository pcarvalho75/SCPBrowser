using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using Microsoft.Win32;
using SCPBrowser.Services;

namespace SCPBrowser.Controls
{
    public partial class ProteinCoverageControl : UserControl
    {
        /// <summary>
        /// Sets the message shown when no coverage can be displayed (e.g. no FASTA loaded). A public entry point
        /// so callers do not have to reach through the XAML-generated field of another control, which silently
        /// breaks if that element is renamed or made private.
        /// </summary>
        public void SetPlaceholderMessage(string message)
        {
            if (PlaceholderText == null) return;
            PlaceholderText.Text = message ?? string.Empty;
            PlaceholderText.Visibility = Visibility.Visible;
            if (CoveragePanel != null) CoveragePanel.Visibility = Visibility.Collapsed;
        }

        private ProteinCoverageService _coverageService;

        /// <summary>How a coverage is computed (FASTA, parquet files, protein group, accession, runs); a test replaces it on its own control to hold a computation.</summary>
        private Func<string, List<string>, string, string, HashSet<string>, Task<ProteinCoverageResult>> _computeCoverage;
        private UniProtService _uniProtService;
        private ProteinCoverageResult _currentResult;
        private List<ProteinFeature> _currentFeatures;
        private Dictionary<string, FastaParserService.ProteinAnnotation> _annotations;
        private bool _isLoading;

        // What the drawing shows: the protein group it was computed for and the cells it was computed from. Copy and
        // Export PNG name these, whatever the protein box holds now; choosing another protein marks the drawing stale.
        private string _loadedProteinGroup;
        private int? _loadedCellCount;
        // The cells the drawn coverage was computed from; null when they are not known (no data: all cells of the files).
        private HashSet<string> _loadedRuns;

        // The view follows the open project's session: when the data or the Explorer's selection change, its protein list
        // is read again and the drawn coverage says whether it is out of date, at once if the view is shown, otherwise
        // when it is next shown.
        private readonly SessionViewSync _sessionSync;

        /// <summary>
        /// Follows <paramref name="session"/> (null: none): after a change of its data or of the Explorer's selection the
        /// protein list is read again and the drawn coverage says when it is out of date, now if the view is shown,
        /// otherwise when it is next shown.
        /// </summary>
        public void FollowSession(ProjectSession session)
        {
            _sessionSync.Follow(session);
            _sessionSync.SyncIfShown();
        }

        /// <summary>True when the session followed changed since the view last read it.</summary>
        public bool IsBehindSession => _sessionSync.IsBehind;

        /// <summary>
        /// Forgets the open project: stops following its session and drops its inputs and drawing, so that neither the
        /// screen, Copy nor a saved PNG can show its coverage in the next project (also one without a FASTA, whose open
        /// never initialises this view), and a computation still running for it is not published when it ends.
        /// </summary>
        public void ResetForProjectSwitch()
        {
            FollowSession(null);
            Initialize(null, null, null, null, null);
            ProteinInfoText.Text = string.Empty;
            StatsText.Text = string.Empty;
            CopyStatsButton.Visibility = Visibility.Collapsed;
        }

        private string _loadedAnnotation = string.Empty;

        // Counts the drawings: a UniProt feature response is kept only if no other protein was loaded (and no new data
        // set) since it was requested.
        private int _loadGeneration;

        /// <summary>
        /// Where the domain features of an accession come from: UniProt, unless replaced (a test answers instead of the
        /// network). Null or an empty list means none.
        /// </summary>
        public Func<string, Task<List<ProteinFeature>>> FeatureSource { get; set; }

        // Zoom/pan state
        private int _viewStart;
        private int _viewEnd;
        private bool _isPanning;
        private Point _panStartPoint;
        private int _panStartViewStart;
        private int _panStartViewEnd;

        // Data sources (set by parent)
        private string _fastaPath;
        private List<string> _parquetPaths;
        private Func<HashSet<string>> _getSelectedRuns;
        private ProteomicsData _proteomicsData;

        // Colors
        private static readonly Color CoveredColor = Color.FromRgb(21, 101, 192);     // #1565C0
        private static readonly Color UncoveredColor = Color.FromRgb(226, 232, 240);   // #E2E8F0
        private static readonly Color IntensityFill = Color.FromRgb(21, 101, 192);
        private static readonly Color IntensityStroke = Color.FromRgb(13, 71, 161);

        // Domain type colors
        private static readonly Dictionary<string, Color> DomainColors = new()
        {
            { "Domain", Color.FromRgb(239, 68, 68) },
            { "Region", Color.FromRgb(249, 115, 22) },
            { "Transmembrane", Color.FromRgb(234, 179, 8) },
            { "Signal peptide", Color.FromRgb(34, 197, 94) },
            { "Transit peptide", Color.FromRgb(16, 185, 129) },
            { "Active site", Color.FromRgb(168, 85, 247) },
            { "Binding site", Color.FromRgb(236, 72, 153) },
            { "Disulfide bond", Color.FromRgb(244, 63, 94) },
            { "Modified residue", Color.FromRgb(99, 102, 241) },
            { "Chain", Color.FromRgb(107, 114, 128) },
            { "Propeptide", Color.FromRgb(156, 163, 175) },
            { "Repeat", Color.FromRgb(245, 158, 11) },
            { "Motif", Color.FromRgb(14, 165, 233) },
            { "Compositional bias", Color.FromRgb(139, 92, 246) },
            { "Topological domain", Color.FromRgb(20, 184, 166) },
            { "Site", Color.FromRgb(251, 146, 60) }
        };

        // Cached brushes for sequence text rendering
        private static readonly SolidColorBrush CoveredFgBrush = new SolidColorBrush(Colors.White);
        private static readonly SolidColorBrush CoveredBgBrush = new SolidColorBrush(CoveredColor);
        private static readonly SolidColorBrush UncoveredFgBrush = new SolidColorBrush(Color.FromRgb(148, 163, 184));
        private static readonly SolidColorBrush LineNumberBrush = new SolidColorBrush(Color.FromRgb(148, 163, 184));

        static ProteinCoverageControl()
        {
            CoveredFgBrush.Freeze();
            CoveredBgBrush.Freeze();
            UncoveredFgBrush.Freeze();
            LineNumberBrush.Freeze();
        }

        public ProteinCoverageControl()
        {
            InitializeComponent();
            _coverageService = new ProteinCoverageService();
            _computeCoverage = (fasta, parquet, group, accession, runs) =>
                Task.Run(() => _coverageService.ComputeCoverageAsync(fasta, parquet, group, accession, runs));
            _uniProtService = new UniProtService();
            FeatureSource = async accession => (await _uniProtService.GetProteinInfoAsync(accession))?.Features;
            _sessionSync = new SessionViewSync(this, SessionChange.Data | SessionChange.Selection, RefreshForSelection);

            SizeChanged += (s, e) =>
            {
                if (_currentResult != null && ActualWidth > 0)
                    RedrawAll();
            };

            // Wire zoom/pan handlers on all synced canvases
            foreach (var canvas in new[] { CoverageBarCanvas, PeptideBarCanvas, IntensityCanvas, DomainCanvas })
            {
                canvas.MouseWheel += SyncedCanvas_MouseWheel;
                canvas.MouseLeftButtonDown += SyncedCanvas_MouseLeftButtonDown;
                canvas.MouseLeftButtonUp += SyncedCanvas_MouseLeftButtonUp;
                canvas.MouseMove += SyncedCanvas_MouseMove;
                canvas.Background = new SolidColorBrush(Color.FromRgb(248, 250, 252)); // ensure hit-testable
                canvas.Cursor = Cursors.Hand;
            }
        }

        /// <summary>
        /// Initializes the control with data sources needed for coverage computation.
        /// </summary>
        public void Initialize(
            string fastaPath,
            List<string> parquetPaths,
            ProteomicsData proteomicsData,
            Dictionary<string, FastaParserService.ProteinAnnotation> annotations,
            Func<HashSet<string>> getSelectedRuns,
            string? projectDbPath = null)
        {
            _coverageService.ProjectDatabasePath = projectDbPath;   // an Orion result is read with its import's options
            _fastaPath = fastaPath;
            _parquetPaths = parquetPaths;
            _proteomicsData = proteomicsData;
            _annotations = annotations;
            _getSelectedRuns = getSelectedRuns;

            // A coverage drawn from the previous data (before a reload or a negative-control re-apply) must not stay up.
            _currentResult = null;
            _loadedProteinGroup = null;
            _loadedCellCount = null;
            _loadedRuns = null;
            _loadedAnnotation = string.Empty;
            _loadGeneration++;
            _coverageService.ForgetIndexes();
            if (CoveragePanel != null) CoveragePanel.Visibility = Visibility.Collapsed;
            UpdateStaleNote();

            PopulateProteinList();
        }

        /// <summary>The first protein group of the list with each gene name, as the list shows them.</summary>
        private readonly Dictionary<string, string> _groupOfGene = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// Populates the protein combo box with proteins present in the selected runs.
        /// </summary>
        public void PopulateProteinList()
        {
            ProteinComboBox.Items.Clear();
            _groupOfGene.Clear();

            if (_proteomicsData?.ProteinQuantMatrix == null)
                return;

            var selectedRuns = _getSelectedRuns?.Invoke();

            var proteins = _proteomicsData.ProteinQuantMatrix.Keys
                .Where(pg =>
                {
                    if (selectedRuns == null || selectedRuns.Count == 0)
                        return true;

                    var runAbundances = _proteomicsData.ProteinQuantMatrix[pg];
                    return selectedRuns.Any(r => runAbundances.ContainsKey(r) && runAbundances[r] > 0);
                })
                .OrderBy(pg => pg)
                .ToList();

            foreach (var protein in proteins)
            {
                string display = protein;
                if (_annotations != null)
                {
                    var acc = _coverageService.GetBestAccession(protein, _annotations);
                    if (acc != null && _annotations.TryGetValue(acc, out var ann))
                    {
                        string gene = !string.IsNullOrEmpty(ann.GeneName) ? $" [{ann.GeneName}]" : "";
                        if (gene.Length > 0)
                            _groupOfGene.TryAdd(ann.GeneName, protein);
                        string name = !string.IsNullOrEmpty(ann.ProteinName) 
                            ? (ann.ProteinName.Length > 40 ? ann.ProteinName.Substring(0, 37) + "..." : ann.ProteinName) 
                            : "";
                        display = $"{protein}{gene} {name}".Trim();
                    }
                }

                var item = new ComboBoxItem { Content = display, Tag = protein };
                ProteinComboBox.Items.Add(item);
            }

            // The available choices go on the protein box; the stats line belongs to the drawing while there is one, and
            // the drawn protein stays chosen when the new list still offers it.
            string available = $"{proteins.Count} proteins available";
            ProteinComboBox.ToolTip = available;
            if (_currentResult != null && _loadedProteinGroup != null)
            {
                var drawn = ProteinComboBox.Items.Cast<ComboBoxItem>().FirstOrDefault(i => (string)i.Tag == _loadedProteinGroup);
                if (drawn != null)
                    ProteinComboBox.SelectedItem = drawn;
                StatsText.Text = StatsLine(_loadedProteinGroup, _currentResult, _loadedCellCount, System.Globalization.CultureInfo.CurrentCulture);
                UpdateStaleNote();
            }
            else
            {
                StatsText.Text = available;
            }
        }

        /// <summary>
        /// Refreshes the protein list when selection changes in the Explorer.
        /// </summary>
        public void RefreshForSelection()
        {
            PopulateProteinList();
        }

        /// <summary>
        /// Updates the proteomics data reference when filters change.
        /// </summary>
        public void UpdateProteomicsData(ProteomicsData data)
        {
            if (data != null)
                _proteomicsData = data;
        }

        private void ProteinComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            // No auto-load on selection change, user clicks Load; until then the drawing is of the loaded protein.
            UpdateStaleNote();
        }

        private void ProteinComboBox_TextChanged(object sender, TextChangedEventArgs e) => UpdateStaleNote();

        /// <summary>
        /// Says, above the drawing, when the protein box names another protein than the one drawn: the drawing, Copy and
        /// Export PNG stay with the drawn protein until Load is pressed.
        /// </summary>
        private void UpdateStaleNote()
        {
            if (StaleText == null || ProteinComboBox == null)
                return;
            string chosen = _currentResult == null ? null : GetSelectedProteinGroup();
            bool otherProtein = _loadedProteinGroup != null && !string.IsNullOrEmpty(ProteinComboBox.Text)
                         && !string.Equals(chosen, _loadedProteinGroup, StringComparison.Ordinal);
            string note = otherProtein
                ? $"Showing {_loadedProteinGroup}. Press Load to show {(chosen ?? ProteinComboBox.Text.Trim())}."
                : OutOfDateLine(System.Globalization.CultureInfo.CurrentCulture) is { } outOfDate
                    ? outOfDate + " Press Load to compute it again."
                    : string.Empty;
            StaleText.Text = note;
            StaleText.Visibility = note.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        /// <summary>
        /// The cells a coverage of <paramref name="proteinGroup"/> is computed from with <paramref name="selectedRuns"/>:
        /// the selected cells (all analysed cells when the Explorer names none) where the analyses keep the protein, less
        /// blanks left out and runs filtered out of the data. With no data, the selection as it is (null: every cell of
        /// the files).
        /// </summary>
        private HashSet<string> RunsForCoverage(string proteinGroup, HashSet<string> selectedRuns)
        {
            if (_proteomicsData == null)
                return selectedRuns == null ? null : new HashSet<string>(selectedRuns, StringComparer.Ordinal);
            return (selectedRuns ?? (IEnumerable<string>)_proteomicsData.RawFileNames)
                // A selected run this snapshot does not know (filters changed since) is kept rather than dropped.
                .Where(run => !_proteomicsData.ProteinsPerFile.TryGetValue(run, out var proteins) || Array.IndexOf(proteins, proteinGroup) >= 0)
                .ToHashSet(StringComparer.Ordinal);
        }

        /// <summary>
        /// When the drawn coverage was computed from other cells than the Explorer's selection gives now, a line that says
        /// so with both counts; null when it is current or nothing is drawn.
        /// </summary>
        private string OutOfDateLine(IFormatProvider culture)
        {
            if (_currentResult == null || _loadedProteinGroup == null || _loadedRuns == null)
                return null;
            var selected = _getSelectedRuns?.Invoke();
            var now = selected is { Count: 0 } ? new HashSet<string>() : RunsForCoverage(_loadedProteinGroup, selected);
            if (now == null || now.SetEquals(_loadedRuns))
                return null;
            return $"This coverage is out of date: computed from {_loadedRuns.Count.ToString(culture)} cells, and the selection now gives {now.Count.ToString(culture)} cells.";
        }

        /// <summary>The stats line of the drawn coverage: the protein, its coverage and the cells it was computed from.</summary>
        private static string StatsLine(string proteinGroup, ProteinCoverageResult result, int? cellCount, IFormatProvider culture)
        {
            string cells = cellCount.HasValue ? $" from {cellCount.Value.ToString(culture)} cells" : " from all cells";
            return $"{proteinGroup}: {result.CoveragePercent.ToString("F1", culture)}% coverage | "
                 + $"{result.UniquePeptideCount.ToString(culture)} peptides | {result.SequenceLength.ToString(culture)} aa{cells}";
        }

        /// <summary>
        /// What Copy puts on the clipboard: the drawn protein, its annotation and its stats line. Null when nothing is
        /// drawn.
        /// </summary>
        public string CopyText()
        {
            if (_currentResult == null)
                return null;
            var culture = System.Globalization.CultureInfo.CurrentCulture;
            string text = $"{_loadedProteinGroup}\n{_loadedAnnotation}\n{StatsLine(_loadedProteinGroup, _currentResult, _loadedCellCount, culture)}";
            return OutOfDateLine(culture) is { } outOfDate ? $"{text}\n{outOfDate}" : text;
        }

        /// <summary>The caption written above the coverage in a saved PNG, with invariant numbers. Null when nothing is drawn.</summary>
        public string ExportCaption()
        {
            if (_currentResult == null)
                return null;
            var culture = System.Globalization.CultureInfo.InvariantCulture;
            string stats = StatsLine(_loadedProteinGroup, _currentResult, _loadedCellCount, culture);
            string caption = _loadedAnnotation.Length > 0 ? $"{stats}\n{_loadedAnnotation}" : stats;
            // A coverage of other cells than the ones selected now says so in the file.
            return OutOfDateLine(culture) is { } outOfDate ? $"{caption}\n{outOfDate}" : caption;
        }

        /// <summary>The file name Export PNG proposes: the drawn protein and the DPI.</summary>
        public string ExportFileName(int dpi)
        {
            string proteinName = _loadedProteinGroup ?? "protein";
            foreach (char c in System.IO.Path.GetInvalidFileNameChars())
                proteinName = proteinName.Replace(c, '_');
            return $"{proteinName}_coverage_{dpi}dpi.png";
        }

        private async void ProteinComboBox_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter)
                await LoadCoverage();
        }

        private async void LoadButton_Click(object sender, RoutedEventArgs e) => await LoadCoverage();

        /// <summary>
        /// Draws the coverage of the protein in the box; the task ends once it is drawn or the failure shown. (Tests reach it
        /// by this name.)
        /// </summary>
        private async Task LoadCoverage()
        {
            if (_isLoading)
                return;

            string proteinGroup = GetSelectedProteinGroup();
            if (string.IsNullOrEmpty(proteinGroup))
            {
                string typed = ProteinComboBox.Text?.Trim();
                ProteinInfoText.Text = string.IsNullOrEmpty(typed)
                    ? "Choose a protein in the list, or type its accession or gene name, then press Load."
                    : $"No protein or gene in the list matches \"{typed}\".";
                return;
            }

            if (string.IsNullOrEmpty(_fastaPath) || _parquetPaths == null || _parquetPaths.Count == 0)
            {
                ProteinInfoText.Text = "FASTA or search result files not available.";
                return;
            }

            string accession = _coverageService.GetBestAccession(proteinGroup, _annotations);
            if (string.IsNullOrEmpty(accession))
            {
                ProteinInfoText.Text = "Could not resolve accession for this protein group.";
                return;
            }

            // An empty selection means no cell is selected (null means the Explorer has drawn none yet: all cells).
            if (_getSelectedRuns?.Invoke() is { Count: 0 })
            {
                ProteinInfoText.Text = "No cell is selected in the Explorer, so there is no coverage to compute. Tick a class in its legend, then press Load.";
                return;
            }

            int requestGeneration = ++_loadGeneration;
            string fastaPath = _fastaPath;
            var parquetPaths = _parquetPaths.ToList();
            _isLoading = true;
            LoadButton.IsEnabled = false;
            ShowLoading("Computing coverage...");

            try
            {
                var selectedRuns = _getSelectedRuns?.Invoke();

                // The service re-reads every run of the parquet files, so it is handed the runs where the analyses keep
                // this protein: the selection (or all analysed runs) less those where it was removed as negative-control
                // background, blanks left out of the analyses, and runs filtered out of the data.
                var runsForCoverage = RunsForCoverage(proteinGroup, selectedRuns);

                var result = await _computeCoverage(fastaPath, parquetPaths, proteinGroup, accession, runsForCoverage);

                if (requestGeneration != _loadGeneration)
                    return;
                if (result == null)
                {
                    ProteinInfoText.Text = "Protein sequence not found in FASTA.";
                    return;
                }

                _currentResult = result;
                _currentFeatures = null;
                DomainCanvas.Children.Clear();
                DomainLegendPanel.Children.Clear();
                _loadedProteinGroup = proteinGroup;
                _loadedCellCount = runsForCoverage?.Count;
                _loadedRuns = runsForCoverage;
                _viewStart = 0;
                _viewEnd = result.SequenceLength;
                UpdateZoomInfo();

                // Update info text
                string annInfo = "";
                if (_annotations != null && _annotations.TryGetValue(accession, out var ann))
                {
                    var parts = new List<string>();
                    if (!string.IsNullOrEmpty(ann.ProteinName)) parts.Add(ann.ProteinName);
                    if (!string.IsNullOrEmpty(ann.GeneName)) parts.Add($"GN={ann.GeneName}");
                    if (!string.IsNullOrEmpty(ann.Organism)) parts.Add(ann.Organism);
                    annInfo = string.Join(" | ", parts);
                }
                ProteinInfoText.Text = annInfo;
                _loadedAnnotation = annInfo;

                StatsText.Text = StatsLine(proteinGroup, result, _loadedCellCount, System.Globalization.CultureInfo.CurrentCulture);
                CopyStatsButton.Visibility = Visibility.Visible;
                UpdateStaleNote();

                // Draw everything
                PlaceholderText.Visibility = Visibility.Collapsed;
                // (placeholder hidden — coverage is being shown)
                CoveragePanel.Visibility = Visibility.Visible;
                RedrawAll();

                // Fetch UniProt features in background
                _ = FetchDomainFeaturesAsync(accession, result);
            }
            catch (Exception ex)
            {
                if (requestGeneration == _loadGeneration)
                    ProteinInfoText.Text = $"Error: {ex.Message}";
            }
            finally
            {
                HideLoading();
                LoadButton.IsEnabled = true;
                _isLoading = false;
            }
        }

        private string GetSelectedProteinGroup()
        {
            if (ProteinComboBox.SelectedItem is ComboBoxItem item)
                return item.Tag?.ToString();

            // If user typed text, try to match
            string text = ProteinComboBox.Text?.Trim();
            if (string.IsNullOrEmpty(text))
                return null;

            // The accession as it is, then a gene name, then the beginning of an entry.
            foreach (ComboBoxItem ci in ProteinComboBox.Items)
            {
                string pg = ci.Tag?.ToString();
                if (string.Equals(pg, text, StringComparison.OrdinalIgnoreCase))
                    return pg;
            }
            if (_groupOfGene.TryGetValue(text, out string withGene))
                return withGene;
            foreach (ComboBoxItem ci in ProteinComboBox.Items)
            {
                string pg = ci.Tag?.ToString();
                if (ci.Content?.ToString()?.StartsWith(text, StringComparison.OrdinalIgnoreCase) == true)
                    return pg;
            }

            // Try the text directly as a protein group
            if (_proteomicsData?.ProteinQuantMatrix?.ContainsKey(text) == true)
                return text;

            return null;
        }

        /// <summary>
        /// Fetches the features of the drawn protein and draws them. A response for an earlier <paramref name="drawing"/>
        /// (another protein was drawn, or the data replaced, while it was on its way) is dropped, so features are never
        /// shown or exported under another protein. A load that fails draws nothing, so the features still belong to the
        /// protein on screen.
        /// </summary>
        private async Task FetchDomainFeaturesAsync(string accession, ProteinCoverageResult drawing)
        {
            try
            {
                Dispatcher.Invoke(() =>
                {
                    DomainPanel.Visibility = Visibility.Visible;
                    DomainStatusText.Text = "(loading from UniProt...)";
                });

                var features = FeatureSource == null ? null : await FeatureSource(accession);
                if (!ReferenceEquals(drawing, _currentResult))
                    return;

                if (features != null && features.Count > 0)
                {
                    _currentFeatures = features;
                    Dispatcher.Invoke(() =>
                    {
                        DomainStatusText.Text = $"({_currentFeatures.Count} features)";
                        DrawDomains();
                    });
                }
                else
                {
                    Dispatcher.Invoke(() =>
                    {
                        DomainStatusText.Text = "(no features found)";
                        DomainCanvas.Children.Clear();
                    });
                }
            }
            catch
            {
                if (!ReferenceEquals(drawing, _currentResult))
                    return;
                Dispatcher.Invoke(() =>
                {
                    DomainStatusText.Text = "(fetch failed)";
                });
            }
        }

        private void RedrawAll()
        {
            if (_currentResult == null || _currentResult.SequenceLength == 0)
                return;

            RedrawView();
            DrawSequenceText();
        }

        /// <summary>
        /// Draws what follows the view range: the coverage bar, the peptide bars, the intensity profile and the domains.
        /// The sequence text shows the whole sequence whatever the range, so panning and zooming leave it as it is.
        /// </summary>
        private void RedrawView()
        {
            if (_currentResult == null || _currentResult.SequenceLength == 0)
                return;

            DrawCoverageBar();
            DrawPeptideBars();
            DrawIntensityProfile();

            if (_currentFeatures != null)
                DrawDomains();
        }

        // ==================== DRAWING METHODS ====================

        private const double AxisLabelHeight = 16;

        /// <summary>
        /// The margin left of the sequence in every track: the intensity profile needs it for its axis, and a residue must be
        /// at the same place in all four, so that a peptide can be followed down to its intensity.
        /// </summary>
        private const double TrackMargin = 50;

        /// <summary>The width of a residue in the view, in a canvas <paramref name="canvasWidth"/> wide; 0 when there is nothing to draw on.</summary>
        private double ResidueWidth(double canvasWidth) =>
            _viewEnd > _viewStart && canvasWidth > TrackMargin ? (canvasWidth - TrackMargin) / (_viewEnd - _viewStart) : 0;

        /// <summary>
        /// Where the residues from <paramref name="start"/> up to, not including, <paramref name="end"/> (counted from 0) are
        /// drawn: the part of them in the view, at least <paramref name="least"/> wide.
        /// </summary>
        private (double X, double Width) Span(int start, int end, double residueWidth, double least)
        {
            double x = TrackMargin + (Math.Max(start, _viewStart) - _viewStart) * residueWidth;
            return (x, Math.Max(least, (Math.Min(end, _viewEnd) - Math.Max(start, _viewStart)) * residueWidth));
        }

        private void DrawXAxisLabels(Canvas canvas, double labelY)
        {
            const double leftOffset = TrackMargin;
            double pixelsPerResidue = ResidueWidth(canvas.ActualWidth);
            if (pixelsPerResidue <= 0 || _currentResult == null) return;

            int viewRange = _viewEnd - _viewStart;
            double plotWidth = canvas.ActualWidth - leftOffset;

            // Decide tick interval based on visible range
            int interval;
            if (viewRange <= 200) interval = 50;
            else if (viewRange <= 500) interval = 100;
            else if (viewRange <= 2000) interval = 200;
            else interval = 500;

            var labelBrush = new SolidColorBrush(Color.FromRgb(148, 163, 184));
            var tickBrush = new SolidColorBrush(Color.FromRgb(203, 213, 225));

            // Draw start label
            int startPos = _viewStart + 1;
            var startLabel = new TextBlock { Text = startPos.ToString(), FontSize = 8, Foreground = labelBrush };
            Canvas.SetLeft(startLabel, leftOffset);
            Canvas.SetTop(startLabel, labelY);
            canvas.Children.Add(startLabel);

            // Find first tick aligned to interval
            int firstTick = ((_viewStart / interval) + 1) * interval;
            for (int pos = firstTick; pos < _viewEnd; pos += interval)
            {
                double x = leftOffset + (pos - _viewStart) * pixelsPerResidue;

                var tick = new Line
                {
                    X1 = x, Y1 = labelY - 2,
                    X2 = x, Y2 = labelY + 2,
                    Stroke = tickBrush,
                    StrokeThickness = 0.5
                };
                canvas.Children.Add(tick);

                var label = new TextBlock { Text = pos.ToString(), FontSize = 8, Foreground = labelBrush };
                Canvas.SetLeft(label, x - (pos.ToString().Length * 2.5));
                Canvas.SetTop(label, labelY);
                canvas.Children.Add(label);
            }

            // Draw end label
            double endX = leftOffset + plotWidth;
            var endLabel = new TextBlock { Text = _viewEnd.ToString(), FontSize = 8, Foreground = labelBrush };
            Canvas.SetLeft(endLabel, endX - (_viewEnd.ToString().Length * 5) - 2);
            Canvas.SetTop(endLabel, labelY);
            canvas.Children.Add(endLabel);
        }

        private void DrawCoverageBar()
        {
            CoverageBarCanvas.Children.Clear();
            var result = _currentResult;
            if (result == null) return;

            double canvasWidth = CoverageBarCanvas.ActualWidth;
            double canvasHeight = CoverageBarCanvas.ActualHeight;
            double pixelsPerResidue = ResidueWidth(canvasWidth);
            if (pixelsPerResidue <= 0) return;

            double barHeight = canvasHeight - AxisLabelHeight;

            // Draw uncovered background
            var bgRect = new Rectangle
            {
                Width = canvasWidth - TrackMargin,
                Height = barHeight - 4,
                Fill = new SolidColorBrush(UncoveredColor),
                RadiusX = 2,
                RadiusY = 2
            };
            Canvas.SetLeft(bgRect, TrackMargin);
            Canvas.SetTop(bgRect, 2);
            CoverageBarCanvas.Children.Add(bgRect);

            // Draw covered regions within visible range
            int i = _viewStart;
            while (i < _viewEnd)
            {
                if (result.CoveragePerResidue[i] > 0)
                {
                    int start = i;
                    int maxDepth = 0;
                    while (i < _viewEnd && result.CoveragePerResidue[i] > 0)
                    {
                        if (result.CoveragePerResidue[i] > maxDepth)
                            maxDepth = result.CoveragePerResidue[i];
                        i++;
                    }

                    var (x, w) = Span(start, i, pixelsPerResidue, least: 1);
                    double opacity = Math.Min(1.0, 0.4 + maxDepth * 0.15);

                    var rect = new Rectangle
                    {
                        Width = w,
                        Height = barHeight - 4,
                        Fill = new SolidColorBrush(CoveredColor) { Opacity = opacity }
                    };
                    Canvas.SetLeft(rect, x);
                    Canvas.SetTop(rect, 2);
                    CoverageBarCanvas.Children.Add(rect);
                }
                else
                {
                    i++;
                }
            }

            // Axis labels
            DrawXAxisLabels(CoverageBarCanvas, barHeight);
        }

        private void DrawPeptideBars()
        {
            PeptideBarCanvas.Children.Clear();
            var result = _currentResult;
            if (result == null || result.MappedPeptides.Count == 0) return;

            double pixelsPerResidue = ResidueWidth(PeptideBarCanvas.ActualWidth);
            if (pixelsPerResidue <= 0) return;

            // Filter peptides to those overlapping the visible range
            var visiblePeptides = result.MappedPeptides
                .Where(p => p.EndPosition >= _viewStart && p.StartPosition < _viewEnd)
                .ToList();

            if (visiblePeptides.Count == 0)
            {
                DrawXAxisLabels(PeptideBarCanvas, 10);
                return;
            }

            // Compute max intensity for color scaling (from all peptides for consistent colors)
            double maxIntensity = result.MappedPeptides.Max(p => p.SummedIntensity);
            if (maxIntensity <= 0) maxIntensity = 1;
            double logMax = Math.Log10(maxIntensity + 1);

            var rows = LayoutPeptideRows(visiblePeptides);

            double barHeight = 10;
            double rowSpacing = 2;
            double totalHeight = rows.Count * (barHeight + rowSpacing);

            PeptideBarCanvas.Height = Math.Max(60, Math.Min(300, totalHeight + 10 + AxisLabelHeight));

            for (int rowIdx = 0; rowIdx < rows.Count; rowIdx++)
            {
                double y = rowIdx * (barHeight + rowSpacing) + 2;

                foreach (var peptide in rows[rowIdx])
                {
                    var (x, w) = Span(peptide.StartPosition, peptide.EndPosition + 1, pixelsPerResidue, least: 2);

                    double logInt = Math.Log10(peptide.SummedIntensity + 1);
                    double fraction = logMax > 0 ? logInt / logMax : 0.5;
                    byte alpha = (byte)(100 + (int)(155 * fraction));

                    var rect = new Rectangle
                    {
                        Width = w,
                        Height = barHeight,
                        Fill = new SolidColorBrush(Color.FromArgb(alpha, CoveredColor.R, CoveredColor.G, CoveredColor.B)),
                        Stroke = new SolidColorBrush(IntensityStroke) { Opacity = 0.3 },
                        StrokeThickness = 0.5,
                        RadiusX = 1,
                        RadiusY = 1,
                        ToolTip = $"{peptide.Sequence}\nPos: {peptide.StartPosition + 1}-{peptide.EndPosition + 1}\nIntensity: {peptide.SummedIntensity:E2}\nCells: {peptide.CellCount}"
                    };
                    Canvas.SetLeft(rect, x);
                    Canvas.SetTop(rect, y);
                    PeptideBarCanvas.Children.Add(rect);
                }
            }

            DrawXAxisLabels(PeptideBarCanvas, totalHeight + 10);
        }

        private List<List<MappedPeptide>> LayoutPeptideRows(List<MappedPeptide> peptides)
        {
            var rows = new List<List<MappedPeptide>>();
            var rowEnds = new List<int>(); // Track rightmost end position per row

            foreach (var pep in peptides.OrderBy(p => p.StartPosition))
            {
                bool placed = false;
                for (int r = 0; r < rows.Count; r++)
                {
                    if (pep.StartPosition > rowEnds[r] + 1)
                    {
                        rows[r].Add(pep);
                        rowEnds[r] = pep.EndPosition;
                        placed = true;
                        break;
                    }
                }

                if (!placed)
                {
                    rows.Add(new List<MappedPeptide> { pep });
                    rowEnds.Add(pep.EndPosition);
                }
            }

            return rows;
        }

        private void DrawIntensityProfile()
        {
            IntensityCanvas.Children.Clear();
            var result = _currentResult;
            if (result == null) return;

            double canvasWidth = IntensityCanvas.ActualWidth;
            double canvasHeight = IntensityCanvas.ActualHeight;
            double pixelsPerResidue = ResidueWidth(canvasWidth);
            if (pixelsPerResidue <= 0 || canvasHeight <= 0) return;

            double plotLeft = TrackMargin;
            double plotWidth = canvasWidth - plotLeft;

            // Max intensity within visible range for Y-axis scaling
            double maxIntensity = 0;
            for (int idx = _viewStart; idx < _viewEnd; idx++)
            {
                if (result.IntensityPerResidue[idx] > maxIntensity)
                    maxIntensity = result.IntensityPerResidue[idx];
            }
            if (maxIntensity <= 0)
            {
                double plotBottomEmpty = canvasHeight - AxisLabelHeight;
                DrawXAxisLabels(IntensityCanvas, plotBottomEmpty);
                return;
            }

            double logMax = Math.Log10(maxIntensity + 1);
            double margin = 4;
            double plotBottom = canvasHeight - AxisLabelHeight;
            double plotHeight = plotBottom - margin * 2;

            // Build path geometry for filled area
            var geometry = new StreamGeometry();
            using (var ctx = geometry.Open())
            {
                ctx.BeginFigure(new Point(plotLeft, plotBottom - margin), true, true);

                for (int i = _viewStart; i < _viewEnd; i++)
                {
                    double x = plotLeft + (i - _viewStart) * pixelsPerResidue;
                    double intensity = result.IntensityPerResidue[i];
                    double logVal = intensity > 0 ? Math.Log10(intensity + 1) : 0;
                    double y = plotBottom - margin - (logVal / logMax * plotHeight);

                    ctx.LineTo(new Point(x, y), true, true);
                }

                ctx.LineTo(new Point(plotLeft + plotWidth, plotBottom - margin), true, true);
            }
            geometry.Freeze();

            var path = new System.Windows.Shapes.Path
            {
                Data = geometry,
                Fill = new SolidColorBrush(IntensityFill) { Opacity = 0.3 },
                Stroke = new SolidColorBrush(IntensityStroke),
                StrokeThickness = 1
            };
            IntensityCanvas.Children.Add(path);

            // Y-axis tick labels (log scale)
            var axisBrush = new SolidColorBrush(Color.FromRgb(148, 163, 184));
            var gridBrush = new SolidColorBrush(Color.FromRgb(226, 232, 240));

            // Determine tick values: powers of 10 within range
            int minExp = 0;
            int maxExp = (int)Math.Floor(Math.Log10(maxIntensity));
            int step = Math.Max(1, (maxExp - minExp) / 5);

            for (int exp = minExp; exp <= maxExp; exp += step)
            {
                double val = Math.Pow(10, exp);
                double logVal = Math.Log10(val + 1);
                double y = plotBottom - margin - (logVal / logMax * plotHeight);

                if (y < margin || y > plotBottom - margin)
                    continue;

                // Grid line
                var gridLine = new Line
                {
                    X1 = plotLeft, Y1 = y,
                    X2 = canvasWidth, Y2 = y,
                    Stroke = gridBrush,
                    StrokeThickness = 0.5,
                    StrokeDashArray = new DoubleCollection { 4, 4 }
                };
                IntensityCanvas.Children.Add(gridLine);

                // Tick label
                string tickText = exp < 3 ? val.ToString("F0") : $"1e{exp}";
                var tickLabel = new TextBlock
                {
                    Text = tickText,
                    FontSize = 8,
                    Foreground = axisBrush
                };
                Canvas.SetLeft(tickLabel, 2);
                Canvas.SetTop(tickLabel, y - 6);
                IntensityCanvas.Children.Add(tickLabel);
            }

            DrawXAxisLabels(IntensityCanvas, plotBottom);
        }

        private void DrawDomains()
        {
            DomainCanvas.Children.Clear();
            if (_currentResult == null || _currentFeatures == null || _currentFeatures.Count == 0)
                return;

            double pixelsPerResidue = ResidueWidth(DomainCanvas.ActualWidth);
            if (pixelsPerResidue <= 0) return;

            // Filter features overlapping visible range
            var rangeFeatures = _currentFeatures
                .Where(f => f.IsRange && (f.End ?? 0) > _viewStart && (f.Start ?? 0) <= _viewEnd)
                .ToList();
            var pointFeatures = _currentFeatures
                .Where(f => !f.IsRange && (f.Start ?? 0) > _viewStart && (f.Start ?? 0) <= _viewEnd)
                .ToList();

            // Layout range features in rows
            double barHeight = 14;
            double rowSpacing = 2;
            var rows = LayoutDomainRows(rangeFeatures);

            double totalHeight = rows.Count * (barHeight + rowSpacing) + (pointFeatures.Count > 0 ? 16 : 0);
            DomainCanvas.Height = Math.Max(30, totalHeight + 4);

            for (int rowIdx = 0; rowIdx < rows.Count; rowIdx++)
            {
                double y = rowIdx * (barHeight + rowSpacing) + 2;

                foreach (var feature in rows[rowIdx])
                {
                    int start = (feature.Start ?? 1) - 1;
                    int end = (feature.End ?? 1) - 1;

                    var (x, w) = Span(start, end + 1, pixelsPerResidue, least: 4);

                    Color color = DomainColors.TryGetValue(feature.Type, out var c) ? c : Color.FromRgb(156, 163, 175);

                    var rect = new Rectangle
                    {
                        Width = w,
                        Height = barHeight,
                        Fill = new SolidColorBrush(color) { Opacity = 0.6 },
                        Stroke = new SolidColorBrush(color),
                        StrokeThickness = 1,
                        RadiusX = 2,
                        RadiusY = 2,
                        ToolTip = $"{feature.Type}: {feature.Description}\n{feature.Start}-{feature.End} ({feature.Length} aa)"
                    };
                    Canvas.SetLeft(rect, x);
                    Canvas.SetTop(rect, y);
                    DomainCanvas.Children.Add(rect);

                    // Label if wide enough
                    if (w > 30)
                    {
                        int maxChars = Math.Max(3, (int)(w / 6) - 2);
                        string label = !string.IsNullOrEmpty(feature.Description)
                            ? (feature.Description.Length > maxChars ? feature.Description.Substring(0, maxChars) + ".." : feature.Description)
                            : feature.Type;

                        var text = new TextBlock
                        {
                            Text = label,
                            FontSize = 8,
                            Foreground = Brushes.White,
                            FontWeight = FontWeights.SemiBold,
                            IsHitTestVisible = false
                        };
                        Canvas.SetLeft(text, x + 3);
                        Canvas.SetTop(text, y + 1);
                        DomainCanvas.Children.Add(text);
                    }
                }
            }

            // Draw point features as diamonds/markers
            double pointY = rows.Count * (barHeight + rowSpacing) + 4;
            foreach (var feature in pointFeatures)
            {
                int pos = (feature.Start ?? 1) - 1;
                var (x, _) = Span(pos, pos + 1, pixelsPerResidue, least: 0);
                Color color = DomainColors.TryGetValue(feature.Type, out var c) ? c : Color.FromRgb(156, 163, 175);

                var marker = new Ellipse
                {
                    Width = 6,
                    Height = 6,
                    Fill = new SolidColorBrush(color),
                    ToolTip = $"{feature.Type}: {feature.Description}\nPosition: {feature.Start}"
                };
                Canvas.SetLeft(marker, x - 3);
                Canvas.SetTop(marker, pointY);
                DomainCanvas.Children.Add(marker);
            }

            DrawDomainLegend();
        }

        private void DrawDomainLegend()
        {
            DomainLegendPanel.Children.Clear();
            if (_currentFeatures == null || _currentFeatures.Count == 0)
                return;

            // Only show types for features overlapping the current view
            var visibleTypes = _currentFeatures
                .Where(f =>
                {
                    if (f.IsRange)
                        return (f.End ?? 0) > _viewStart && (f.Start ?? 0) <= _viewEnd;
                    else
                        return (f.Start ?? 0) > _viewStart && (f.Start ?? 0) <= _viewEnd;
                })
                .Select(f => f.Type)
                .Where(t => !string.IsNullOrEmpty(t))
                .Distinct()
                .OrderBy(t => t)
                .ToList();

            foreach (var type in visibleTypes)
            {
                Color color = DomainColors.TryGetValue(type, out var c) ? c : Color.FromRgb(156, 163, 175);

                var swatch = new Rectangle
                {
                    Width = 10,
                    Height = 10,
                    Fill = new SolidColorBrush(color) { Opacity = 0.6 },
                    Stroke = new SolidColorBrush(color),
                    StrokeThickness = 1,
                    RadiusX = 2,
                    RadiusY = 2,
                    VerticalAlignment = VerticalAlignment.Center
                };

                var label = new TextBlock
                {
                    Text = type,
                    FontSize = 9,
                    Foreground = new SolidColorBrush(Color.FromRgb(100, 116, 139)),
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(3, 0, 10, 0)
                };

                var item = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 2, 0, 2) };
                item.Children.Add(swatch);
                item.Children.Add(label);
                DomainLegendPanel.Children.Add(item);
            }
        }

        private List<List<ProteinFeature>> LayoutDomainRows(List<ProteinFeature> features)
        {
            var rows = new List<List<ProteinFeature>>();
            var rowEnds = new List<int>();

            foreach (var f in features.OrderBy(f => f.Start))
            {
                bool placed = false;
                for (int r = 0; r < rows.Count; r++)
                {
                    if ((f.Start ?? 0) > rowEnds[r] + 2)
                    {
                        rows[r].Add(f);
                        rowEnds[r] = f.End ?? 0;
                        placed = true;
                        break;
                    }
                }

                if (!placed)
                {
                    rows.Add(new List<ProteinFeature> { f });
                    rowEnds.Add(f.End ?? 0);
                }
            }

            return rows;
        }

        private void DrawSequenceText()
        {
            SequenceTextBlock.Inlines.Clear();
            var result = _currentResult;
            if (result == null) return;

            // Batch approach: group consecutive same-state residues into single Runs
            // This handles proteins up to ~10000 AA efficiently
            if (result.SequenceLength > 10000)
            {
                SequenceTextBlock.Inlines.Add(new Run($"Sequence too long to display ({result.SequenceLength} aa). See coverage bar above.")
                {
                    Foreground = UncoveredFgBrush
                });
                return;
            }

            string seq = result.ProteinSequence;
            int charsPerBlock = 10;
            int charsPerLine = 50;

            int i = 0;
            while (i < seq.Length)
            {
                // Determine how far we can batch (same coverage state, within same block of 10)
                bool covered = result.CoveragePerResidue[i] > 0;
                int blockEnd = Math.Min(seq.Length, ((i / charsPerBlock) + 1) * charsPerBlock);
                int batchEnd = i + 1;

                while (batchEnd < blockEnd && (result.CoveragePerResidue[batchEnd] > 0) == covered)
                    batchEnd++;

                var run = new Run(seq.Substring(i, batchEnd - i))
                {
                    Foreground = covered ? CoveredFgBrush : UncoveredFgBrush,
                    Background = covered ? CoveredBgBrush : Brushes.Transparent
                };
                SequenceTextBlock.Inlines.Add(run);

                i = batchEnd;

                // Add space every 10 residues
                if (i % charsPerBlock == 0 && i < seq.Length)
                {
                    SequenceTextBlock.Inlines.Add(new Run(" "));

                    // Add line number every 50 residues
                    if (i % charsPerLine == 0)
                    {
                        SequenceTextBlock.Inlines.Add(new Run($" {i}\n")
                        {
                            Foreground = LineNumberBrush,
                            FontSize = 9
                        });
                    }
                }
            }

            // Final position number
            SequenceTextBlock.Inlines.Add(new Run($"  [{seq.Length}]")
            {
                Foreground = LineNumberBrush,
                FontSize = 9
            });
        }

        // ==================== ZOOM / PAN ====================

        private void CopyStatsButton_Click(object sender, RoutedEventArgs e)
        {
            if (_currentResult == null) return;

            if (!AppClipboard.TrySetText(CopyText(), "Copy Coverage"))
                return;

            // Brief visual feedback
            CopyStatsButton.Content = "Copied!";
            var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(1.5) };
            timer.Tick += (s, args) => { CopyStatsButton.Content = "Copy"; timer.Stop(); };
            timer.Start();
        }

        private void ExportButton_Click(object sender, RoutedEventArgs e)
        {
            if (_currentResult == null) return;

            int dpi = 300;
            if (DpiComboBox.SelectedItem is ComboBoxItem dpiItem && int.TryParse(dpiItem.Content?.ToString(), out int parsed))
                dpi = parsed;

            var dlg = new SaveFileDialog
            {
                FileName = ExportFileName(dpi),
                Filter = "PNG Image|*.png",
                Title = "Export Coverage Image"
            };

            if (!FilePicker.Show(dlg))
                return;

            try
            {
                ExportPanelToPng(dlg.FileName, dpi);
                ExportButton.Content = "Saved!";
                var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(1.5) };
                timer.Tick += (s, args) => { ExportButton.Content = "Export PNG"; timer.Stop(); };
                timer.Start();
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Export failed: {ex.Message}", "Export Error", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private void ExportPanelToPng(string filePath, int dpi)
        {
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(RenderExportImage(dpi)));
            using var fs = new FileStream(filePath, FileMode.Create);
            encoder.Save(fs);
        }

        /// <summary>
        /// The coverage as Export PNG saves it: drawn again with its panel 1200 units wide (the drawings are placed by the
        /// width they are drawn at, so the screen's drawing would be cut or stop short), on white, under a caption naming
        /// the drawn protein and its stats. It is drawn on an off-screen copy of this control: the panel on screen sits in
        /// a scroll viewer that lays it out at the window's width again, whatever width it is given. The screen is not
        /// touched.
        /// </summary>
        public BitmapSource RenderExportImage(int dpi)
        {
            const double panelWidth = 1200;
            var copy = new ProteinCoverageControl
            {
                _currentResult = _currentResult,
                _currentFeatures = _currentFeatures,
                _viewStart = _viewStart,
                _viewEnd = _viewEnd,
                _loadedProteinGroup = _loadedProteinGroup,
                _loadedCellCount = _loadedCellCount,
                _loadedAnnotation = _loadedAnnotation,
            };
            var panel = copy.CoveragePanel;
            copy.PlaceholderText.Visibility = Visibility.Collapsed;
            panel.Visibility = Visibility.Visible;
            copy.DomainPanel.Visibility = DomainPanel.Visibility;
            if (copy.ZoomInfoText.Parent is FrameworkElement zoomBar && zoomBar.Parent is Border zoomBorder)
                zoomBorder.Visibility = Visibility.Collapsed;   // zoom controls are for the screen only

            // The copy is a root element, so the width it is laid out at is kept: widen it until its panel is panelWidth.
            double width = panelWidth;
            void LayOut()
            {
                copy.Measure(new Size(width, double.PositiveInfinity));
                copy.Arrange(new Rect(0, 0, width, copy.DesiredSize.Height));
                copy.UpdateLayout();
            }
            LayOut();
            width += panelWidth - panel.ActualWidth;
            LayOut();
            copy.RedrawAll();
            LayOut();

            double scale = dpi / 96.0;
            var whole = new RenderTargetBitmap((int)Math.Ceiling(width * scale), (int)Math.Ceiling(copy.ActualHeight * scale),
                dpi, dpi, PixelFormats.Pbgra32);
            whole.Render(copy);
            Rect bounds = panel.TransformToAncestor(copy).TransformBounds(new Rect(panel.RenderSize));
            var panelPixels = new Int32Rect(
                (int)Math.Round(bounds.X * scale), (int)Math.Round(bounds.Y * scale),
                (int)Math.Round(bounds.Width * scale), (int)Math.Round(bounds.Height * scale));
            panelPixels.Width = Math.Min(panelPixels.Width, whole.PixelWidth - panelPixels.X);
            panelPixels.Height = Math.Min(panelPixels.Height, whole.PixelHeight - panelPixels.Y);
            var panelImage = new CroppedBitmap(whole, panelPixels);

            var caption = new FormattedText(ExportCaption() ?? string.Empty, System.Globalization.CultureInfo.InvariantCulture,
                FlowDirection.LeftToRight, new Typeface("Segoe UI"), 12, new SolidColorBrush(Color.FromRgb(51, 65, 85)), 1.0)
            {
                MaxTextWidth = panelWidth - 16
            };
            double captionHeight = caption.Height + 12;
            double panelHeight = panelPixels.Height / scale;
            double totalHeight = captionHeight + panelHeight;

            // White background, the caption, then the panel below it.
            var dv = new DrawingVisual();
            using (var dc = dv.RenderOpen())
            {
                dc.DrawRectangle(Brushes.White, null, new Rect(0, 0, panelWidth, totalHeight));
                dc.DrawText(caption, new Point(8, 6));
                dc.DrawImage(panelImage, new Rect(0, captionHeight, panelPixels.Width / scale, panelHeight));
            }
            var image = new RenderTargetBitmap((int)Math.Ceiling(panelWidth * scale), (int)Math.Ceiling(totalHeight * scale),
                dpi, dpi, PixelFormats.Pbgra32);
            image.Render(dv);
            image.Freeze();
            return image;
        }

        private void ResetZoomButton_Click(object sender, RoutedEventArgs e)
        {
            if (_currentResult == null) return;
            _viewStart = 0;
            _viewEnd = _currentResult.SequenceLength;
            UpdateZoomInfo();
            RedrawView();
        }

        private void SyncedCanvas_MouseWheel(object sender, MouseWheelEventArgs e)
        {
            if (_currentResult == null) return;
            var canvas = sender as Canvas;
            if (canvas == null) return;

            ZoomAt(e.GetPosition(canvas).X, canvas.ActualWidth, e.Delta);
            e.Handled = true;
        }

        /// <summary>One step of the wheel over a track <paramref name="canvasWidth"/> wide: the residue under the mouse stays under it.</summary>
        private void ZoomAt(double mouseX, double canvasWidth, int delta)
        {
            if (canvasWidth <= TrackMargin) return;

            // Fraction of visible range where mouse is
            double fraction = Math.Max(0, Math.Min(1, (mouseX - TrackMargin) / (canvasWidth - TrackMargin)));
            int viewRange = _viewEnd - _viewStart;

            // Zoom factor
            double zoomFactor = delta > 0 ? 0.8 : 1.25;
            int newRange = Math.Max(20, (int)(viewRange * zoomFactor));
            newRange = Math.Min(newRange, _currentResult.SequenceLength);

            // Keep mouse position anchored
            int anchor = _viewStart + (int)(fraction * viewRange);
            int newStart = anchor - (int)(fraction * newRange);
            int newEnd = newStart + newRange;

            // Clamp
            if (newStart < 0) { newEnd -= newStart; newStart = 0; }
            if (newEnd > _currentResult.SequenceLength) { newStart -= (newEnd - _currentResult.SequenceLength); newEnd = _currentResult.SequenceLength; }
            newStart = Math.Max(0, newStart);

            _viewStart = newStart;
            _viewEnd = newEnd;
            UpdateZoomInfo();
            RedrawView();
        }

        private void SyncedCanvas_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (_currentResult == null) return;
            var canvas = sender as Canvas;
            if (canvas == null) return;

            _isPanning = true;
            _panStartPoint = e.GetPosition(canvas);
            _panStartViewStart = _viewStart;
            _panStartViewEnd = _viewEnd;
            canvas.CaptureMouse();
            canvas.Cursor = Cursors.ScrollAll;
            e.Handled = true;
        }

        private void SyncedCanvas_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
        {
            if (!_isPanning) return;
            _isPanning = false;
            var canvas = sender as Canvas;
            if (canvas != null)
            {
                canvas.ReleaseMouseCapture();
                canvas.Cursor = Cursors.Hand;
            }
            e.Handled = true;
        }

        private void SyncedCanvas_MouseMove(object sender, MouseEventArgs e)
        {
            if (!_isPanning || _currentResult == null) return;
            var canvas = sender as Canvas;
            if (canvas == null) return;

            double sequenceWidth = canvas.ActualWidth - TrackMargin;
            if (sequenceWidth <= 0) return;

            double deltaX = e.GetPosition(canvas).X - _panStartPoint.X;
            int viewRange = _panStartViewEnd - _panStartViewStart;
            double residuesPerPixel = viewRange / sequenceWidth;
            int shift = (int)(-deltaX * residuesPerPixel);

            int newStart = _panStartViewStart + shift;
            int newEnd = _panStartViewEnd + shift;

            // Clamp
            if (newStart < 0) { newEnd -= newStart; newStart = 0; }
            if (newEnd > _currentResult.SequenceLength) { newStart -= (newEnd - _currentResult.SequenceLength); newEnd = _currentResult.SequenceLength; }
            newStart = Math.Max(0, newStart);

            _viewStart = newStart;
            _viewEnd = newEnd;
            UpdateZoomInfo();
            RedrawView();
        }

        private void UpdateZoomInfo()
        {
            if (_currentResult == null) return;
            bool isFullView = _viewStart == 0 && _viewEnd == _currentResult.SequenceLength;
            ZoomInfoText.Text = isFullView
                ? "Full sequence"
                : $"Viewing residues {_viewStart + 1} - {_viewEnd} of {_currentResult.SequenceLength}";
            ResetZoomButton.Visibility = isFullView ? Visibility.Collapsed : Visibility.Visible;
        }

        private void ShowLoading(string message)
        {
            LoadingText.Text = message;
            LoadingBorder.Visibility = Visibility.Visible;
        }

        private void HideLoading()
        {
            LoadingBorder.Visibility = Visibility.Collapsed;
        }
    }
}
