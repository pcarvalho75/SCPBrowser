using PCANipals;
using SCPBrowser.GOTools;
using SCPBrowser.Models;
using SCPBrowser.Services;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using Microsoft.Win32;
using UMAP;
using BioTessera.Core.Generation;

namespace SCPBrowser
{
    /// <summary>
    /// Seeded random generator for UMAP reproducibility.
    /// </summary>
    internal sealed class SeededRandom : IProvideRandomValues
    {
        private readonly Random _rng;
        public SeededRandom(int seed) => _rng = new Random(seed);
        public SeededRandom() => _rng = new Random();
        public bool IsThreadSafe => false;
        public float NextFloat() => (float)_rng.NextDouble();
        public void NextFloats(Span<float> buffer)
        {
            for (int i = 0; i < buffer.Length; i++)
                buffer[i] = (float)_rng.NextDouble();
        }
        public int Next(int minValue, int maxValue) => _rng.Next(minValue, maxValue);
    }

    /// <summary>
    /// Inputs for one plot render. Every collection here is genuinely OPTIONAL — a caller supplies only the maps
    /// for the colouring mode it wants, and the render path null-checks each one — so they are annotated nullable.
    /// That is the accurate contract, not a suppression: declaring them non-nullable while every call site passes
    /// null for most of them is what produced the warnings.
    /// </summary>
    public class ScatterPlotOptions
    {
        // Plate coloring
        public bool UsePlateColoring { get; set; } = false;
        public Dictionary<string, string>? PlatePerFile { get; set; }
        public Dictionary<string, Color>? PlateColorMap { get; set; }
        public bool UsePcaView { get; set; } = false;
        public bool UseUmapView { get; set; } = false;
        public bool UseLogLog { get; set; } = true;
        public bool UseCellTypeColoring { get; set; } = false;
        public Dictionary<string, CellTypePredictionResult>? CellTypePredictions { get; set; }
        public Dictionary<string, Color>? CellTypeColorMap { get; set; }
        public Dictionary<string, RunGoEnrichmentResult>? GoEnrichmentResults { get; set; }
        public Dictionary<string, Color>? GoTermColorMap { get; set; }

        public bool UseBioConditionColoring { get; set; } = false;
        public Dictionary<string, string>? BioConditionPerFile { get; set; }
        public Dictionary<string, Color>? BioConditionColorMap { get; set; }

        // Checkbox filter sets for persistent selection
        public HashSet<string>? CheckedCellTypes { get; set; }
        public HashSet<string>? CheckedBioConditions { get; set; }
        public HashSet<string>? CheckedPlates { get; set; }

        // HVP for dimensionality reduction
        public List<HvpResult>? HvpResults { get; set; }

        /// <summary>
        /// Protein groups the detection-completeness floor must keep regardless of how sparsely they were
        /// quantified. Cell-type markers are exactly the proteins a coverage floor is most likely to delete -
        /// they are expressed by a minority of cells by definition - and removing them leaves an embedding with
        /// no marker of any lineage in it. Populated from the key-marker table.
        /// </summary>
        public HashSet<string>? AlwaysKeepProteins { get; set; }

        /// <summary>
        /// True when the Explorer is colouring by k-means cluster. Without this the renderer has no way to know,
        /// so it falls through to its default branch - the contaminant-ratio gradient - and any redraw that does
        /// not come from RefreshChart (a window resize, for instance) silently replaces the cluster colours with
        /// a gradient.
        /// </summary>
        public bool UseKMeansColoring { get; set; }

        // Batch effect correction
        public bool ApplyBatchCorrection { get; set; } = false;

        public Dictionary<string, int>? BatchLabelPerFile { get; set; }

        // Dimensionality reduction settings
        public DimensionReductionSettings? DimRedSettings { get; set; }

        // Runs excluded by contaminant ratio cutoff (greyed in Explorer, excluded from PCA/UMAP)
        public HashSet<string>? ContaminantRatioExcludedRuns { get; set; }
        public double ContaminantRatioCutoff { get; set; } = 1.0;
    }

    public class PlotSelectionChangedEventArgs : EventArgs
    {
        public List<DataPoint> SelectedPoints { get; set; } = new();
    }

    public class PointInteractionEventArgs : EventArgs
    {
        public DataPoint? DataPoint { get; set; }
    }

    public partial class ScatterPlotControl : UserControl
    {
        private ProteomicsData _currentData;
        private ScatterPlotOptions _currentOptions;
        private List<DataPoint> _dataPoints;
        private PlotRenderer _plotRenderer;
        private PcaResult _pcaResult;
        private List<string> _pcaProteinNames;
        private float[][] _umapResult;
        private double? _labelPurity;
        private List<string> _dimRedRawFiles;
        private SelectionManager _selectionManager;
        private bool _isRefreshing = false;
        private DimensionReductionSettings? _previousDimRedSettings;
        private const double HoverTolerance = 12;
        private bool _suppressSelectionEvents = false;
        private IReadOnlyDictionary<string, int> _lastRunToCluster;
        private IReadOnlyDictionary<int, Color> _lastClusterColors;
        private ILookup<string, ModuleScore>? _moduleScores;
        public double MaximumModuleShare { get; private set; }

        /// <summary>Forgets the cached k-means colouring; call when the cohort or the colour mode changes.</summary>
        public void ClearClusterColors()
        {
            _lastRunToCluster = null;
            _lastClusterColors = null;
        }

        // Generation counter for deferred SelectionChanged events.
        // Incremented at the start of each UpdatePlot call. Deferred closures capture
        // the current value; if _updateGeneration has changed by the time the deferred
        // call executes, it means a newer UpdatePlot superseded it and the stale call
        // is skipped. This prevents rapid resize from firing outdated events.
        private int _updateGeneration;

        public event EventHandler<PlotSelectionChangedEventArgs> SelectionChanged;
        public event EventHandler<PointInteractionEventArgs> PointHovered;
        public event EventHandler<PointInteractionEventArgs> PointClicked;
        public double? LabelPurity => _labelPurity;
        public IReadOnlyList<DataPoint> DataPoints => _dataPoints;
        public bool NeedsPcaCompute => _pcaResult == null;
        public bool NeedsUmapCompute => _umapResult == null;

        /// <summary>
        /// The data-to-screen transform of the view drawn last (its own ranges, margins and inset); null when nothing
        /// was plotted. The lasso and the hit test convert through it, never through another view's.
        /// </summary>
        private PlotTransform _viewTransform;

        /// <summary>The cells of the current lasso, by run name; null when there is no lasso.</summary>
        private HashSet<string> _lassoRunNames;
        /// <summary>The axes the lasso outline was drawn on (see <see cref="CurrentAxesKey"/>); shown only on them.</summary>
        private string _lassoAxesKey;

        /// <summary>The run names the current lasso selected, or null when there is no lasso.</summary>
        public IReadOnlyCollection<string> LassoRunNames => _lassoRunNames;

        /// <summary>The lasso outline in screen coordinates as last drawn (empty when hidden or absent).</summary>
        public IReadOnlyList<Point> LassoOutline => _selectionManager.PolygonPointsScreen;

        /// <summary>True when the outline of the current lasso is on screen (it is only on the axes it was drawn on).</summary>
        public bool IsLassoOutlineShown => _selectionManager.GetSelectionPolygon().Visibility == Visibility.Visible;

        /// <summary>
        /// Names the axes currently drawn: the Peptide/TIC view with its scale, or the one computed PCA or UMAP layout
        /// on screen (a recomputed layout is new axes). A lasso outline is valid only on the axes it was drawn on.
        /// </summary>
        private string CurrentAxesKey()
        {
            var o = _currentOptions;
            if (o == null) return "";
            if (o.UsePcaView) return "pca#" + PcaComputeCount;
            if (o.UseUmapView) return "umap#" + UmapComputeCount;
            return o.UseLogLog ? "qc-log" : "qc-linear";
        }

        /// <summary>
        /// Selects the cells inside a polygon given in screen coordinates of the current view, as drawing a lasso does.
        /// Fewer than three points clear the selection.
        /// </summary>
        public void SelectByLasso(IReadOnlyList<Point> screenPolygon)
        {
            _selectionManager.SetScreenPolygon(screenPolygon);
            if (_selectionManager.PolygonPointsScreen.Count < 3)
            {
                ClearSelection();
                return;
            }
            CompleteLasso();
        }

        /// <summary>Forgets the lasso (its cells and outline) without restyling the points: new data or a new project.</summary>
        public void ClearLasso()
        {
            _lassoRunNames = null;
            _lassoAxesKey = null;
            _selectionManager.ClearSelection();
        }

        /// <summary>
        /// Raised when the plot needs a full redraw that it must not do itself: a resize found the embedding of the
        /// current view missing, which only the host's refresh path may compute.
        /// </summary>
        public event EventHandler RedrawRequested;

        private int _pcaComputeCount;
        private int _umapComputeCount;
        /// <summary>How many times this control has started a PCA (a diagnostic for redundant work).</summary>
        public int PcaComputeCount => Volatile.Read(ref _pcaComputeCount);
        /// <summary>How many times this control has started a UMAP layout (a diagnostic for redundant work).</summary>
        public int UmapComputeCount => Volatile.Read(ref _umapComputeCount);
        public bool PreviousApplyBatchCorrection => _previousApplyBatchCorrection;
        public DimensionReductionSettings? PreviousDimRedSettings => _previousDimRedSettings;
        public ProteomicsData CurrentData => _currentData;

        /// <summary>
        /// Force-clears PCA/UMAP caches so the next UpdatePlot recomputes from scratch.
        /// </summary>
        public void InvalidateCaches() => ClearEmbedding();

        /// <summary>Drops the stored embedding and what was said about it (failure reasons, convergence).</summary>
        private void ClearEmbedding()
        {
            _pcaResult = null;
            _pcaProteinNames = null;
            _umapResult = null;
            _labelPurity = null;
            _dimRedRawFiles = null;
            _pcaFailure = null;
            _umapFailure = null;
            _pcaConvergenceWarning = null;
        }
        private bool _previousApplyBatchCorrection = false;
        private HashSet<string> _hvpProteinIds;

        /// <summary>
        /// Fraction of the last embedding's matrix that was NOT measured and had to be filled in. Surfaced so the
        /// user can see how much of the picture is imputed rather than observed - at 60% missingness the embedding
        /// is substantially a statement about detection, not abundance.
        /// </summary>
        private double _missingRate;
        public double LastMissingRate => _missingRate;

        /// <summary>Cells left out of the last embedding because their population was unchecked AND grey dots are hidden.</summary>
        private int _excludedByPopulationFilter;
        public int LastExcludedByPopulationFilter => _excludedByPopulationFilter;

        /// <summary>Signature of the cohort the last embedding was computed over; a change forces a recompute.</summary>
        private string _previousCohortKey;

        /// <summary>True when the last attempt had too few cells to embed (fewer than 3).</summary>
        private bool _cohortTooSmall;
        public bool LastCohortTooSmall => _cohortTooSmall;

        /// <summary>Why the last PCA gave no result (null when it gave one or was not attempted).</summary>
        private string _pcaFailure;
        /// <summary>Why the last UMAP gave no layout although its PCA did (null when it gave one or was not attempted).</summary>
        private string _umapFailure;
        /// <summary>Set when the last PCA kept components that did not converge; null when all converged.</summary>
        private string _pcaConvergenceWarning;

        /// <summary>Iteration limit of the NIPALS PCA behind the PCA and UMAP views.</summary>
        private const int PcaMaxIterations = 500;

        /// <summary>
        /// Why the embedding of the PCA view (or, with <paramref name="umapView"/>, the UMAP view) could not be computed,
        /// or null when it was. A UMAP whose PCA failed fails for the PCA's reason.
        /// </summary>
        public string EmbeddingFailure(bool umapView) => umapView ? (_pcaFailure ?? _umapFailure) : _pcaFailure;

        /// <summary>Names the PCA components that did not converge in the last PCA; null when all converged.</summary>
        public string PcaConvergenceWarning => _pcaConvergenceWarning;

        /// <summary>
        /// Header note for components that did not converge, e.g. "PCA: PC2 and PC4 did not converge within 500
        /// iterations"; null when every component converged.
        /// </summary>
        public static string PcaConvergenceNote(bool[] componentConverged, int maxIterations)
        {
            if (componentConverged == null) return null;
            var failed = new List<string>();
            for (int h = 0; h < componentConverged.Length; h++)
                if (!componentConverged[h]) failed.Add($"PC{h + 1}");
            if (failed.Count == 0) return null;
            string names = failed.Count == 1
                ? failed[0]
                : string.Join(", ", failed.Take(failed.Count - 1)) + " and " + failed[^1];
            return $"PCA: {names} did not converge within {maxIterations} iterations";
        }

        /// <summary>
        /// Identifies WHICH cells will enter the embedding.
        ///
        /// While grey dots are shown, unchecked populations are still on screen and still legitimately define the
        /// axes, so the cohort is simply "everything" and toggling a legend checkbox must NOT trigger an expensive
        /// recompute. Once grey dots are hidden those cells are gone from the figure, so the checked sets become
        /// part of the cohort's identity and any change to them has to invalidate the embedding.
        /// </summary>
        /// <summary>
        /// Whether these options would change the set of cells entering the embedding, and therefore force a
        /// recompute. The caller needs this BEFORE calling UpdatePlot so it can put the work on a background
        /// thread behind the wait screen - otherwise the recompute runs on the UI thread and the window freezes.
        /// </summary>
        public bool WillCohortChange(ScatterPlotOptions options)
            => !string.Equals(CohortKey(options), _previousCohortKey, StringComparison.Ordinal);

        private string CohortKey(ScatterPlotOptions options)
        {
            if (!_hideUnselected) return "ALL";

            string Join(HashSet<string> s) =>
                s == null || s.Count == 0 ? "-" : string.Join("", s.OrderBy(x => x, StringComparer.Ordinal));

            return "HIDE|" + Join(options?.CheckedCellTypes)
                 + "|" + Join(options?.CheckedBioConditions)
                 + "|" + Join(options?.CheckedPlates);
        }

        /// <summary>
        /// Whether a run survives the legend's checked-population filters, using EXACTLY the rule
        /// UpdateSelectionWithFilters applies when it decides what to grey: a run with no value for a category
        /// always passes that category; a run WITH a value passes only if that value is checked. Sharing the rule
        /// is the point - if the embedding dropped a different set than the display greys, the two would disagree.
        /// </summary>
        private bool PassesCheckedPopulationFilters(string rawFile, ProteomicsData data)
        {
            var o = _currentOptions;
            if (o == null) return true;

            // Cell type
            string cellType = null;
            if (o.CellTypePredictions != null && o.CellTypePredictions.TryGetValue(rawFile, out var pred))
                cellType = pred?.TopCellType;
            if (!string.IsNullOrEmpty(cellType))
            {
                if (o.CheckedCellTypes == null || o.CheckedCellTypes.Count == 0 || !o.CheckedCellTypes.Contains(cellType))
                    return false;
            }

            // Biological condition
            string condition = null;
            if (data?.BiologicalConditionPerFile != null)
                data.BiologicalConditionPerFile.TryGetValue(rawFile, out condition);
            if (!string.IsNullOrEmpty(condition))
            {
                if (o.CheckedBioConditions == null || o.CheckedBioConditions.Count == 0 || !o.CheckedBioConditions.Contains(condition))
                    return false;
            }

            // Plate
            string plate = null;
            if (o.PlatePerFile != null)
                o.PlatePerFile.TryGetValue(rawFile, out plate);
            if (!string.IsNullOrEmpty(plate))
            {
                if (o.CheckedPlates == null || o.CheckedPlates.Count == 0 || !o.CheckedPlates.Contains(plate))
                    return false;
            }

            return true;
        }
        private Dictionary<string, int> _plateMappingPerFile;

        // Selection styling constants
        private static readonly Color UnselectedGray = Color.FromRgb(210, 210, 210);
        private const double UnselectedOpacity = 0.5;

        public ScatterPlotControl()
        {
            InitializeComponent();

            _dataPoints = new List<DataPoint>();
            _plotRenderer = new PlotRenderer();
            _selectionManager = new SelectionManager();

            PlotCanvas.SizeChanged += PlotCanvas_SizeChanged;
        }

        /// <summary>
        /// Sets the plate mapping for batch effect correction (plate = batch)
        /// </summary>
        public void SetPlateMapping(Dictionary<string, int> plateMapping)
        {
            _plateMappingPerFile = plateMapping ?? new Dictionary<string, int>();
        }

        /// <summary>
        /// Applies selection styling to a data point.
        /// Selected points show their base color, unselected points are grayed out.
        /// </summary>
        private void ApplySelectionStyling(DataPoint point, bool isSelected)
        {
            if (point?.Visual == null) return;
            Color? moduleColor = ModuleColor(point);

            if (isSelected)
            {
                point.Visual.Fill = new SolidColorBrush(moduleColor ?? point.BaseColor);
                point.Visual.Stroke = new SolidColorBrush(Color.FromRgb(50, 50, 50));
                point.Visual.StrokeThickness = 1;
                point.Visual.Opacity = 1.0;
                point.Visual.Visibility = Visibility.Visible;
            }
            else
            {
                point.Visual.Fill = new SolidColorBrush(moduleColor ?? UnselectedGray);
                point.Visual.Stroke = new SolidColorBrush(UnselectedGray);
                point.Visual.StrokeThickness = 1;
                point.Visual.Opacity = UnselectedOpacity;
                point.Visual.Visibility = _hideUnselected ? Visibility.Collapsed : Visibility.Visible;
            }
        }

        public void ApplyModuleScores(IReadOnlyList<ModuleScore>? scores)
        {
            _moduleScores = scores is { Count: > 0 } ? scores.ToLookup(score => score.RunId, StringComparer.Ordinal) : null;
            MaximumModuleShare = scores?.Select(score => score.Share ?? 0)
                .Where(share => double.IsFinite(share) && share >= 0).DefaultIfEmpty().Max() ?? 0;
            foreach (var point in _dataPoints)
                ApplySelectionStyling(point, point.IsSelected);
        }

        private double? ModuleShare(DataPoint point)
        {
            if (_moduleScores == null || string.IsNullOrEmpty(point.RunName))
                return null;

            var byRun = _moduleScores[point.RunName];
            var score = byRun.FirstOrDefault(entry => entry.Condition == point.BiologicalCondition);
            if (score == null && byRun.Take(2).Count() == 1)
                score = byRun.First();
            double? share = score?.Share;
            return share is double value && double.IsFinite(value) && value >= 0 ? value : null;
        }

        public static Color GetModuleScaleColor(double fraction)
        {
            double band = Math.Round(Math.Clamp(fraction, 0, 1) * 4) / 4;
            return ColorMapper.GetViridisColor(0.02 + 0.98 * band);
        }

        private Color? ModuleColor(DataPoint point)
        {
            if (_moduleScores == null || _currentOptions?.UseUmapView != true)
                return null;

            double? share = ModuleShare(point);
            return share.HasValue
                ? GetModuleScaleColor(MaximumModuleShare > 0 ? share.Value / MaximumModuleShare : 0)
                : UnselectedGray;
        }

        /// <summary>
        /// Recolors the already-rendered points by k-means cluster. Because clustering is computed on the *displayed*
        /// coordinates, this runs AFTER UpdatePlot (when XData/YData and the per-point selection state already exist):
        /// it stamps each point's ClusterId/ClusterLabel and BaseColor, then re-applies the existing selection styling
        /// so excluded/greyed points stay grey while included points show their cluster colour.
        /// </summary>
        public void ApplyClusterColors(
            IReadOnlyDictionary<string, int> runToCluster,
            IReadOnlyDictionary<int, Color> clusterColors)
        {
            if (_dataPoints == null) return;

            // Cached so that a redraw which bypasses RefreshChart can restore these colours itself.
            _lastRunToCluster = runToCluster;
            _lastClusterColors = clusterColors;

            foreach (var point in _dataPoints)
            {
                if (point.RunName != null && runToCluster != null &&
                    runToCluster.TryGetValue(point.RunName, out int cid) && cid >= 0)
                {
                    point.ClusterId = cid;
                    point.ClusterLabel = "Cluster " + (cid + 1);
                    if (clusterColors != null && clusterColors.TryGetValue(cid, out var color))
                        point.BaseColor = color;
                }
                else
                {
                    point.ClusterId = -1;
                    point.ClusterLabel = null;
                }

                // Repaint with the new base colour, preserving the current include/grey state.
                ApplySelectionStyling(point, point.IsSelected);
            }
        }

        /// <summary>
        /// Centralized gate for firing the SelectionChanged event.
        /// All code paths that need to notify listeners about selection changes MUST
        /// go through this method instead of invoking SelectionChanged directly.
        /// This ensures that events are suppressed during UpdatePlot (when
        /// _suppressSelectionEvents is true), preventing the PeptideTicControl handler
        /// from receiving partial/unstable state mid-update.
        ///
        /// CODEMERGER NOTE: If you add a new code path that fires SelectionChanged,
        /// use RaiseSelectionChanged instead of SelectionChanged?.Invoke directly.
        /// </summary>
        private void RaiseSelectionChanged(List<DataPoint> selectedPoints)
        {
            if (_suppressSelectionEvents)
            {

                return;
            }


            SelectionChanged?.Invoke(this, new PlotSelectionChangedEventArgs { SelectedPoints = selectedPoints });
        }

        private bool _hideUnselected = false;

        /// <summary>
        /// Shows or hides unselected (grey) data points.
        /// </summary>
        public void SetHideUnselected(bool hide)
        {
            _hideUnselected = hide;
            foreach (var point in _dataPoints)
            {
                if (point?.Visual == null) continue;
                bool isSelected = point.IsSelected;
                if (!isSelected)
                {
                    point.Visual.Visibility = hide ? Visibility.Collapsed : Visibility.Visible;
                }
            }
        }

        /// <summary>
        /// Runs PCA/UMAP computation on a background thread so the UI stays responsive.
        /// Call this before UpdatePlot when heavy compute is expected.
        /// </summary>
        public async Task PrecomputeIfNeededAsync(ProteomicsData data, ScatterPlotOptions options)
        {
            if (data == null || data.PeptideCountPerFile.Count == 0)
                return;

            // Mirror the cache invalidation logic from UpdatePlot
            HashSet<string> newHvpIds = null;
            if (options?.HvpResults != null && options.HvpResults.Count > 0)
            {
                newHvpIds = new HashSet<string>(
                    options.HvpResults
                        .Where(h => h.IsHighlyVariable)
                        .Select(h => h.ProteinId));
            }

            bool hvpChanged = !HvpSetsEqual(_hvpProteinIds, newHvpIds);
            bool batchCorrectionChanged = (options?.ApplyBatchCorrection ?? false) != _previousApplyBatchCorrection;
            var currentDimRedSettings = options?.DimRedSettings;
            bool dimRedSettingsChanged = currentDimRedSettings != null &&
                (currentDimRedSettings.DiffersFrom(_previousDimRedSettings));

            // Cohort change = the SET OF CELLS entering the embedding changed (grey dots hidden with a different
            // set of populations checked). That invalidates the embedding just as surely as a settings change.
            string cohortKey = CohortKey(options);
            bool cohortChanged = !string.Equals(cohortKey, _previousCohortKey, StringComparison.Ordinal);

            if (_currentData != data || hvpChanged || batchCorrectionChanged || dimRedSettingsChanged || cohortChanged)
            {
                ClearEmbedding();
            }

            // Update tracking fields so UpdatePlot won't re-invalidate
            _hvpProteinIds = newHvpIds;
            _previousApplyBatchCorrection = options?.ApplyBatchCorrection ?? false;
            _previousDimRedSettings = currentDimRedSettings?.Clone();
            _previousCohortKey = cohortKey;
            _currentData = data;
            _currentOptions = options;

            bool needsPca = (options.UsePcaView || options.UseUmapView) && _pcaResult == null;
            bool needsUmap = options.UseUmapView && _umapResult == null;

            if (needsPca || needsUmap)
            {
                await Task.Run(() =>
                {
                    if (needsPca)
                        ComputePca(data);
                    if (needsUmap)
                        ComputeUmap(data);
                });
            }
        }

        public void UpdatePlot(ProteomicsData data, ScatterPlotOptions options)
        {
            if (_isRefreshing)
            {
                return;
            }

            // Extract HVP protein IDs from options
            HashSet<string> newHvpIds = null;
            if (options?.HvpResults != null && options.HvpResults.Count > 0)
            {
                newHvpIds = new HashSet<string>(
                    options.HvpResults
                        .Where(h => h.IsHighlyVariable)
                        .Select(h => h.ProteinId));
            }

            // Clear PCA/UMAP if data changed OR if HVP set changed OR if batch correction toggled OR if dim red settings changed
            bool hvpChanged = !HvpSetsEqual(_hvpProteinIds, newHvpIds);
            bool batchCorrectionChanged = (options?.ApplyBatchCorrection ?? false) != _previousApplyBatchCorrection;
            var currentDimRedSettings = options?.DimRedSettings;
            bool dimRedSettingsChanged = currentDimRedSettings != null && 
                (currentDimRedSettings.DiffersFrom(_previousDimRedSettings));

            string cohortKey = CohortKey(options);
            bool cohortChanged = !string.Equals(cohortKey, _previousCohortKey, StringComparison.Ordinal);

            if (_currentData != data || hvpChanged || batchCorrectionChanged || dimRedSettingsChanged || cohortChanged)
            {
                ClearEmbedding();
            }

            _hvpProteinIds = newHvpIds;
            _previousApplyBatchCorrection = options?.ApplyBatchCorrection ?? false;
            _previousDimRedSettings = currentDimRedSettings?.Clone();
            _previousCohortKey = cohortKey;

            _currentData = data;
            _currentOptions = options;

            if (data != null && data.PeptideCountPerFile.Count > 0)
            {
                // Compute PCA if needed
                if (options.UsePcaView && _pcaResult == null)
                {
                    ComputePca(data);
                }

                // Compute UMAP if needed
                if (options.UseUmapView && _umapResult == null)
                {
                    ComputeUmap(data);
                }
            }

            Redraw();
        }

        private int _redrawCount;
        /// <summary>Set when the last draw was skipped because the canvas had no size yet.</summary>
        private bool _drawSkippedForSize;
        /// <summary>How many times this control has redrawn its canvas (a diagnostic for redundant work).</summary>
        public int RedrawCount => _redrawCount;

        /// <summary>
        /// Draws the current data and options from the stored embedding and coordinates. It never computes an
        /// embedding: a view whose embedding is missing draws the frame that says why.
        /// </summary>
        private void Redraw()
        {
            if (_isRefreshing)
            {
                return;
            }

            _isRefreshing = true;
            _suppressSelectionEvents = true;
            _redrawCount++;
            _drawSkippedForSize = false;

            // Capture generation so deferred closures can detect staleness.
            // See _updateGeneration field comments for full explanation.
            int gen = ++_updateGeneration;
            var data = _currentData;
            var options = _currentOptions;

            try
            {
                bool hadSelection = _selectionManager.PolygonPointsData.Count > 0;
                var savedDataCoordinates = _selectionManager.PolygonPointsData.ToList();

                PlotCanvas.Children.Clear();
                _dataPoints.Clear();
                TooltipBorder.Visibility = Visibility.Collapsed;

                PlotCanvas.Children.Add(_selectionManager.GetDrawingPolyline());
                PlotCanvas.Children.Add(_selectionManager.GetSelectionPolygon());
                PlotCanvas.Children.Add(_selectionManager.GetStartPointIndicator());

                if (data == null || options == null || data.PeptideCountPerFile.Count == 0)
                {
                    return;
                }

                DrawChart(data, options);

                if (hadSelection && savedDataCoordinates.Count > 0)
                {
                    _selectionManager.SetPolygonPointsData(savedDataCoordinates);
                    if (string.Equals(_lassoAxesKey, CurrentAxesKey(), StringComparison.Ordinal))
                    {
                        RedrawSelectionFromDataCoordinates();
                    }
                    else
                    {
                        // Other axes: the outline means nothing here, the cells it selected stay selected.
                        _selectionManager.HideOutline();
                        UpdateSelectionVisuals();
                    }
                }

                // Apply checkbox filter styling synchronously (no flicker).
                // RaiseSelectionChanged is suppressed here (_suppressSelectionEvents = true),
                // so the PeptideTicControl handler won't receive partial state mid-update.

                if (options.CheckedCellTypes != null || options.CheckedBioConditions != null || options.CheckedPlates != null)
                {

                    UpdateSelectionWithFilters(
                        options.CheckedCellTypes ?? new HashSet<string>(),
                        options.CheckedBioConditions ?? new HashSet<string>(),
                        options.CheckedPlates ?? new HashSet<string>());
                    int greyCount = _dataPoints.Count(p => !p.IsSelected);

                }
                else
                {

                }

                // Restore k-means colours. UpdatePlot has just repainted every point from its base colour, so a
                // redraw triggered by anything other than RefreshChart (PlotCanvas_SizeChanged calls UpdatePlot
                // directly) would otherwise leave the points showing the default contaminant-ratio gradient.
                if (options?.UseKMeansColoring == true && _lastRunToCluster != null)
                    ApplyClusterColors(_lastRunToCluster, _lastClusterColors);
                if (options?.UseUmapView == true && _moduleScores != null)
                {
                    foreach (var point in _dataPoints)
                        ApplySelectionStyling(point, point.IsSelected);
                }

                // Schedule a deferred SelectionChanged event AFTER the finally block
                // has cleared _suppressSelectionEvents. This ensures every caller of
                // UpdatePlot (RefreshChart, SizeChanged, etc.) gets a single clean event
                // notification once WPF layout has settled.
                //
                // CODEMERGER NOTE: This deferred call is the ONLY place where
                // SelectionChanged fires after UpdatePlot. Do not add another
                // SelectionChanged trigger inside or after UpdatePlot; if you need
                // to change what fires, modify this block.
                if (_dataPoints.Count > 0)
                {
                    Dispatcher.BeginInvoke(new Action(() =>
                    {
                        // Stale guard: if another UpdatePlot started since we scheduled
                        // this, our snapshot is outdated; skip.
                        if (gen != _updateGeneration)
                        {

                            return;
                        }

                        var selected = _dataPoints.Where(p => p.IsSelected).ToList();

                        RaiseSelectionChanged(selected);
                    }), System.Windows.Threading.DispatcherPriority.Loaded);
                }
            }
            finally
            {
                _suppressSelectionEvents = false;
                _isRefreshing = false;
            }
        }

        private bool HvpSetsEqual(HashSet<string> a, HashSet<string> b)
        {
            if (a == null && b == null) return true;
            if (a == null || b == null) return false;
            if (a.Count != b.Count) return false;
            return a.SetEquals(b);
        }

        /// <summary>
        /// Gets PCA loadings data for display. Returns null if PCA hasn't been computed.
        /// </summary>
        public (List<string> ProteinNames, double[,] Loadings, double[] VarianceExplained)? GetPcaLoadings()
        {
            if (_pcaResult == null || _pcaProteinNames == null)
                return null;

                return (_pcaProteinNames, _pcaResult.Loadings, _pcaResult.VarianceExplained);
            }

            private string _batchCorrectionWarning;
            private int _coverageFloorDropped;
            private int _markersRescued;
            private int _embeddingCohortSize;
            private int _embeddingProteinCount;
            private string _umapEngineUsed;
            private string _umapEngineWarning;
            private string _coverageFloorWarning;
            private bool _depthRegressed;
            private int _smoothingApplied;
            private double _depthPcCorrelation = double.NaN;

            /// <summary>Proteins removed by the detection-completeness floor in the last embedding.</summary>
            public int CoverageFloorDropped => _coverageFloorDropped;
            /// <summary>Set when the floor was ignored because it left too few proteins.</summary>
            public string CoverageFloorWarning => _coverageFloorWarning;
            /// <summary>Marker proteins kept despite falling below the detection floor.</summary>
            public int MarkersRescued => _markersRescued;
            /// <summary>
            /// Number of cells the last embedding was actually computed on. This is not always the number of
            /// points highlighted in the grid: population filters and Hide Grey Dots change the cohort the
            /// axes are built from, and two embeddings on different cohorts are not comparable.
            /// </summary>
            public int EmbeddingCohortSize => _embeddingCohortSize;

            /// <summary>Proteins that actually entered the last embedding, after HVP selection and the detection floor.</summary>
            public int EmbeddingProteinCount => _embeddingProteinCount;

            /// <summary>Human-readable UMAP engine actually used for the last layout (after any fallback).</summary>
            public string UmapEngineUsed => _umapEngineUsed;

            /// <summary>Set when uwot was requested but could not run, and the legacy engine was used instead.</summary>
            public string UmapEngineWarning => _umapEngineWarning;
            /// <summary>True when sequencing depth was regressed out of the last embedding.</summary>
            public bool DepthRegressed => _depthRegressed;
            /// <summary>k actually used for kNN smoothing in the last embedding (0 = not smoothed).</summary>
            public int SmoothingApplied => _smoothingApplied;
            /// <summary>
            /// Largest |Spearman| between any of the leading principal components and the per-cell count of
            /// quantified proteins. This is the number that says whether the picture is a proteome or a map of
            /// how deeply each cell was measured; above roughly 0.5 the embedding should not be trusted as
            /// biology. NaN until an embedding has been computed.
            /// </summary>
            public double DepthPcCorrelation => _depthPcCorrelation;
            /// <summary>Non-null after the last preprocessing when batch correction was skipped, fell back to
            /// plate-only, or failed — surfaced to the user by the host control. Null = clean correction (or none).</summary>
            public string BatchCorrectionWarning => _batchCorrectionWarning;

            /// <summary>Maps each run's biological condition to an integer covariate for ComBat to preserve, or null if
            /// conditions are unavailable, incomplete, or single-valued (nothing to protect → fall back to plate-only).</summary>
            private List<int> BuildConditionCovariate(List<string> rawFiles)
            {
                var perFile = _currentOptions?.BioConditionPerFile;
                if (perFile == null) return null;

                var conds = new List<string>(rawFiles.Count);
                foreach (var rf in rawFiles)
                {
                    if (!perFile.TryGetValue(rf, out var c) || string.IsNullOrEmpty(c))
                        return null; // incomplete labels → don't risk a partial covariate
                    conds.Add(c);
                }

                var distinct = conds.Distinct().ToList();
                if (distinct.Count < 2) return null; // only one condition → nothing to protect

                var idx = new Dictionary<string, int>();
                for (int i = 0; i < distinct.Count; i++) idx[distinct[i]] = i;
                return conds.Select(c => idx[c]).ToList();
            }

            /// <summary>
            /// Builds the preprocessed matrix for dimensionality reduction.
            /// Pipeline: select proteins (HVP or all) → log2 transform → ComBat → z-score scaling → clip.
            /// </summary>
            private double[,] BuildPreprocessedMatrix(
                ProteomicsData data,
                DimensionReductionSettings settings,
                out List<string> proteins,
                out List<string> rawFiles)
            {
                    _batchCorrectionWarning = null; // cleared each run; set below if correction is skipped/falls back/fails
                    rawFiles = data.RawFileNames.ToList();

                    // Exclude contaminant-ratio-cutoff runs from dimensionality reduction
                    var excluded = _currentOptions?.ContaminantRatioExcludedRuns;
                    if (excluded != null && excluded.Count > 0)
                    {
                        rawFiles = rawFiles.Where(rf => !excluded.Contains(rf)).ToList();

                    }

                    // "Hide Grey Dots" means the unchecked populations are GONE, not merely dimmed - so they must
                    // not shape the embedding either. While they are only greyed they remain part of the dataset
                    // being displayed, and leaving them in the matrix is the honest choice: the axes are defined
                    // by everything on screen. Once the user hides them, continuing to let them define the
                    // variance structure, the HVP ranking, the per-protein z-scores and the UMAP neighbour graph
                    // would place the surviving cells in a space partly built from data the user has removed.
                    _excludedByPopulationFilter = 0;
                    if (_hideUnselected)
                    {
                        int beforeChecked = rawFiles.Count;
                        rawFiles = rawFiles.Where(rf => PassesCheckedPopulationFilters(rf, data)).ToList();
                        _excludedByPopulationFilter = beforeChecked - rawFiles.Count;
                    }

                    // Determine which proteins to use - HVPs if available, otherwise all
                if (_hvpProteinIds != null && _hvpProteinIds.Count > 0)
                {
                    proteins = data.ProteinQuantMatrix.Keys
                        .Where(p => _hvpProteinIds.Contains(p))
                        .ToList();

                }
                else
                {
                    proteins = data.ProteinQuantMatrix.Keys.ToList();

                }

                // Detection-completeness floor. Applied HERE, on the protein list this embedding uses, rather
                // than in DataFilterService.ComputeHvpResults - those HVP results are shared with the protein
                // matrix tab, and classification must stay untouched. A protein quantified in only a handful of
                // cells contributes mostly imputed values, so its column encodes which cells detected it (their
                // depth) instead of how much protein they held.
                _coverageFloorDropped = 0;
                _coverageFloorWarning = null;
                if (settings != null && settings.MinDetectionRate > 0 && rawFiles.Count > 0)
                {
                    var fileSet = new HashSet<string>(rawFiles);
                    int need = (int)Math.Ceiling(settings.MinDetectionRate * rawFiles.Count);
                    var keepAlways = _currentOptions?.AlwaysKeepProteins;
                    _markersRescued = 0;
                    var surviving = proteins.Where(pr =>
                    {
                        if (!data.ProteinQuantMatrix.TryGetValue(pr, out var perFile)) return false;
                        int seen = 0;
                        foreach (var kv in perFile)
                            if (kv.Value > 0 && fileSet.Contains(kv.Key)) seen++;
                        if (seen >= need) return true;
                        // Below the floor, but a declared marker: keep it and count it, so the header can say so.
                        if (seen > 0 && keepAlways != null && keepAlways.Contains(pr)) { _markersRescued++; return true; }
                        return false;
                    }).ToList();

                    // Never hand PCA a near-empty matrix because the floor was set too high; fall back to the
                    // unfiltered list and say so rather than silently producing a meaningless embedding.
                    if (surviving.Count >= 20)
                    {
                        _coverageFloorDropped = proteins.Count - surviving.Count;
                        proteins = surviving;
                    }
                    else
                    {
                        _coverageFloorWarning = "Detection floor " + settings.MinDetectionRate.ToString("P0") +
                            " left only " + surviving.Count + " proteins - floor ignored for this view.";
                    }
                }

                int nSamples = rawFiles.Count;
                int nProteins = proteins.Count;
                _embeddingCohortSize = nSamples;
                _embeddingProteinCount = nProteins;

                // Build matrix: rows = samples, columns = proteins (log2 transformed).
                // `observed` tracks which entries are real measurements, because in log2 space a written 0 is
                // indistinguishable from a genuine abundance and must not be treated as one.
                double[,] matrix = new double[nSamples, nProteins];
                bool[,] observed = new bool[nSamples, nProteins];

                // Optional per-cell scaling BEFORE the log: equalises how much material each cell contributed, so
                // that input amount / cell size / depth does not masquerade as biology in the embedding.
                var cellScale = new double[nSamples];
                for (int i = 0; i < nSamples; i++) cellScale[i] = 1.0;
                if (settings?.Normalization == Models.CellNormalization.TotalIntensity)
                {
                    var totals = new double[nSamples];
                    for (int i = 0; i < nSamples; i++)
                        for (int j = 0; j < nProteins; j++)
                            if (data.ProteinQuantMatrix[proteins[j]].TryGetValue(rawFiles[i], out double v) && v > 0)
                                totals[i] += v;
                    var positive = totals.Where(t => t > 0).ToList();
                    double reference = positive.Count > 0 ? positive.Average() : 0;
                    for (int i = 0; i < nSamples; i++)
                        cellScale[i] = (totals[i] > 0 && reference > 0) ? reference / totals[i] : 1.0;
                }

                for (int i = 0; i < nSamples; i++)
                {
                    string rawFile = rawFiles[i];
                    for (int j = 0; j < nProteins; j++)
                    {
                        string protein = proteins[j];
                        if (data.ProteinQuantMatrix[protein].TryGetValue(rawFile, out double value) && value > 0)
                        {
                            matrix[i, j] = Math.Log2(value * cellScale[i] + 1);
                            observed[i, j] = true;
                        }
                        else
                        {
                            matrix[i, j] = 0;      // provisional; replaced below unless MissingValues == Zero
                        }
                    }
                }

                // Median-centre each cell over its OBSERVED proteins. Robust to missingness, and the standard
                // single-cell choice: it removes the per-cell offset without letting undetected proteins vote.
                if (settings?.Normalization == Models.CellNormalization.MedianCentre)
                {
                    for (int i = 0; i < nSamples; i++)
                    {
                        var vals = new List<double>(nProteins);
                        for (int j = 0; j < nProteins; j++) if (observed[i, j]) vals.Add(matrix[i, j]);
                        if (vals.Count == 0) continue;
                        vals.Sort();
                        double median = vals.Count % 2 == 1
                            ? vals[vals.Count / 2]
                            : (vals[vals.Count / 2 - 1] + vals[vals.Count / 2]) / 2.0;
                        for (int j = 0; j < nProteins; j++) if (observed[i, j]) matrix[i, j] -= median;
                    }
                }

                // Fill unobserved entries. Writing 0 makes "not measured" look like a measured low abundance, which
                // with 40-70% missingness drags each protein's centre down and inflates its variance - so the
                // default substitutes the protein's mean over the cells where it WAS seen, leaving that centre
                // unchanged. Zero remains available to reproduce analyses made before this option existed.
                _missingRate = 0;
                int missingCount = 0;
                for (int i = 0; i < nSamples; i++)
                    for (int j = 0; j < nProteins; j++)
                        if (!observed[i, j]) missingCount++;
                if (nSamples > 0 && nProteins > 0)
                    _missingRate = (double)missingCount / (nSamples * nProteins);

                if (settings?.MissingValues == Models.MissingValueMode.ProteinMean)
                {
                    for (int j = 0; j < nProteins; j++)
                    {
                        double sum = 0; int n = 0;
                        for (int i = 0; i < nSamples; i++) if (observed[i, j]) { sum += matrix[i, j]; n++; }
                        if (n == 0) continue;                    // never observed: leave at 0 for every cell
                        double mean = sum / n;
                        for (int i = 0; i < nSamples; i++) if (!observed[i, j]) matrix[i, j] = mean;
                    }
                }

                // Regress out sequencing depth (proteins quantified per cell). Depth is the dominant nuisance
                // axis in single-cell proteomics: it routinely lands in the leading principal components, and
                // when it also differs between experimental groups it produces a "difference" that is really a
                // difference in how deeply each group was measured. Removing it linearly is the conservative
                // standard fix, and costs almost nothing when depth carries no biology.
                _depthRegressed = false;
                if (settings != null && settings.RegressDepth && nSamples > 2 && nProteins > 0)
                {
                    // Depth is the cell's WHOLE-proteome protein count. Counting only within this embedding's
                    // own protein list is nearly constant once a detection floor is on (every surviving protein is
                    // seen in most cells), so it would regress out almost nothing while claiming to remove depth.
                    var depth = new double[nSamples];
                    for (int i = 0; i < nSamples; i++)
                        depth[i] = CellDepth(data, rawFiles[i]);

                    // When batch correction will run, regress only the WITHIN-plate part of depth. Plates usually
                    // differ in depth, so one global slope also absorbs part of the plate effect; ComBat then removes
                    // the plate means again and the two corrections fight, re-creating a depth axis. Centring depth
                    // inside each plate leaves between-plate differences to ComBat, which is built for them.
                    var plateOf = _currentOptions?.BatchLabelPerFile;
                    if (_currentOptions?.ApplyBatchCorrection == true && plateOf != null)
                    {
                        var labels = rawFiles.Select(rf => plateOf.TryGetValue(rf, out int pid) ? pid : 0).ToArray();
                        if (labels.Distinct().Count() >= 2)
                        {
                            foreach (var grp in Enumerable.Range(0, nSamples).GroupBy(i => labels[i]))
                            {
                                double m = grp.Average(i => depth[i]);
                                foreach (int i in grp) depth[i] -= m;
                            }
                        }
                    }
                    double dMean = depth.Average();
                    double dSs = 0;
                    for (int i = 0; i < nSamples; i++) dSs += (depth[i] - dMean) * (depth[i] - dMean);
                    if (dSs > 1e-12)
                    {
                        var x = new double[nSamples];
                        for (int i = 0; i < nSamples; i++) x[i] = depth[i] - dMean;
                        for (int j = 0; j < nProteins; j++)
                        {
                            double dot = 0;
                            for (int i = 0; i < nSamples; i++) dot += x[i] * matrix[i, j];
                            double beta = dot / dSs;
                            for (int i = 0; i < nSamples; i++) matrix[i, j] -= beta * x[i];
                        }
                        _depthRegressed = true;
                    }
                }

                // Apply batch correction if enabled. ComBat removes plate (batch) effects; we pass the biological
                // condition as a covariate so real condition differences are preserved, and fall back to plate-only
                // (with a warning) when condition can't be separated from plate.
                if (_currentOptions?.ApplyBatchCorrection == true && _currentOptions.BatchLabelPerFile != null)
                {
                    var batchLabels = rawFiles
                        .Select(rf => _currentOptions.BatchLabelPerFile.TryGetValue(rf, out int plateId) ? plateId : 0)
                        .ToList();

                    if (batchLabels.Distinct().Count() >= 2)
                    {
                        var combat = new ComBatService();
                        var covariate = BuildConditionCovariate(rawFiles); // biological condition, or null if unusable

                        var result = covariate != null
                            ? combat.Apply(matrix, batchLabels, covariate)
                            : combat.Apply(matrix, batchLabels);

                        if (result.Success)
                        {
                            matrix = result.CorrectedData;
                            if (covariate == null)
                                _batchCorrectionWarning = "Batch correction: no biological condition set — corrected for plate only (biology not protected).";
                        }
                        else if (covariate != null)
                        {
                            // Condition is confounded with plate (singular design) → still remove plate effects, but warn.
                            var batchOnly = combat.Apply(matrix, batchLabels);
                            if (batchOnly.Success)
                            {
                                matrix = batchOnly.CorrectedData;
                                _batchCorrectionWarning = "Batch correction: biological condition is confounded with plate — corrected for plate only; condition differences that align with plates may be removed.";
                            }
                            else
                            {
                                _batchCorrectionWarning = "Batch correction failed (" + batchOnly.ErrorMessage + ") — showing uncorrected data.";
                            }
                        }
                        else
                        {
                            _batchCorrectionWarning = "Batch correction failed (" + result.ErrorMessage + ") — showing uncorrected data.";
                        }
                    }
                }

                // Optional kNN-graph smoothing (MAGIC-style diffusion), placed after batch correction so that
                // neighbours are found in corrected space. Each cell becomes a distance-weighted average of
                // itself and its k nearest neighbours, which suppresses per-cell sampling noise. It also makes
                // clusters look more discrete than the underlying data supports, which is why it defaults to off
                // and is surfaced in the plot header: a figure that used it has to say so.
                _smoothingApplied = 0;
                if (settings != null && settings.SmoothingNeighbors > 0 && nSamples > 3 && nProteins > 0)
                {
                    int k = Math.Min(settings.SmoothingNeighbors, nSamples - 1);
                    int steps = Math.Max(1, settings.SmoothingSteps);

                    // Neighbours are taken in the current feature space. With a few hundred cells the direct
                    // O(n^2) distance computation is cheaper than building an index.
                    var dist = new double[nSamples, nSamples];
                    for (int i = 0; i < nSamples; i++)
                        for (int j = i + 1; j < nSamples; j++)
                        {
                            double s2 = 0;
                            for (int c = 0; c < nProteins; c++)
                            {
                                double d = matrix[i, c] - matrix[j, c];
                                s2 += d * d;
                            }
                            double dd = Math.Sqrt(s2);
                            dist[i, j] = dd; dist[j, i] = dd;
                        }

                    var w = new double[nSamples, nSamples];
                    for (int i = 0; i < nSamples; i++)
                    {
                        var order = Enumerable.Range(0, nSamples).Where(j => j != i)
                            .OrderBy(j => dist[i, j]).Take(k).ToList();
                        double sigma = Math.Max(dist[i, order[order.Count - 1]], 1e-9);
                        double sum = 1.0;               // the cell keeps weight 1 on itself
                        w[i, i] = 1.0;
                        foreach (int j in order)
                        {
                            double ww = Math.Exp(-Math.Pow(dist[i, j] / sigma, 2));
                            w[i, j] = ww; sum += ww;
                        }
                        for (int j = 0; j < nSamples; j++) w[i, j] /= sum;
                    }

                    for (int s = 0; s < steps; s++)
                    {
                        var next = new double[nSamples, nProteins];
                        for (int i = 0; i < nSamples; i++)
                            for (int j = 0; j < nSamples; j++)
                            {
                                double wij = w[i, j];
                                if (wij == 0) continue;
                                for (int c = 0; c < nProteins; c++) next[i, c] += wij * matrix[j, c];
                            }
                        matrix = next;
                    }
                    _smoothingApplied = k;
                }

                // Z-score scaling per protein column (if enabled)
                if (settings != null && settings.ZScoreScale)
                {
                    double clipMax = settings.ClipMaxValue;
                    for (int j = 0; j < nProteins; j++)
                    {
                        // Compute mean
                        double sum = 0;
                        for (int i = 0; i < nSamples; i++)
                            sum += matrix[i, j];
                        double mean = sum / nSamples;

                        // Compute std dev
                        double sumSq = 0;
                        for (int i = 0; i < nSamples; i++)
                        {
                            double diff = matrix[i, j] - mean;
                            sumSq += diff * diff;
                        }
                        double std = Math.Sqrt(sumSq / nSamples);

                        // Scale and clip
                        if (std > 1e-12)
                        {
                            for (int i = 0; i < nSamples; i++)
                            {
                                double scaled = (matrix[i, j] - mean) / std;
                                matrix[i, j] = Math.Clamp(scaled, -clipMax, clipMax);
                            }
                        }
                        else
                        {
                            // Zero variance — set to 0
                            for (int i = 0; i < nSamples; i++)
                                matrix[i, j] = 0;
                        }
                    }

                }

                return matrix;
            }

            /// <summary>
            /// Lays out the UMAP input with uwot, using its default (HNSW) neighbour search, which is deterministic for
            /// a fixed seed. Do NOT set forceExactKnn: in UMAPuwotSharp 3.42.3 the exact path collapses the layout (220
            /// cells landed on 15 distinct points), and it bought no reproducibility the default path lacks.
            /// </summary>
            private static float[][] RunUwot(float[][] x, int nNeighbors, DimensionReductionSettings s, out string label)
            {
                int n = x.Length, d = x[0].Length;
                var input = new float[n, d];
                for (int i = 0; i < n; i++)
                    for (int j = 0; j < d; j++) input[i, j] = x[i][j];

                float spread = (float)Math.Clamp(s.UmapSpread, 0.1, 10.0);
                // min_dist above spread leaves the layout curve undefined; keep it just below.
                float minDist = (float)Math.Clamp(s.UmapMinDist, 0.0, spread * 0.99);

                using var model = new UMAPuwotSharp.UMapModel();
                var e = model.Fit(input, embeddingDimension: 2, nNeighbors: nNeighbors,
                                  minDist: minDist, spread: spread, nEpochs: 500,
                                  metric: UMAPuwotSharp.DistanceMetric.Euclidean,
                                  randomSeed: s.UmapSeed > 0 ? s.UmapSeed : -1);

                var outp = new float[n][];
                for (int i = 0; i < n; i++) outp[i] = new[] { e[i, 0], e[i, 1] };
                label = string.Format(System.Globalization.CultureInfo.InvariantCulture,
                    "uwot, min_dist {0:0.###}, spread {1:0.###}", minDist, spread);
                return outp;
            }

            private void ComputeUmap(ProteomicsData data)
            {
                Interlocked.Increment(ref _umapComputeCount);
                _umapFailure = null;
                if (data == null || data.ProteinQuantMatrix.Count == 0)
                {
                    _umapFailure = "UMAP has no protein quantities to work on";
                    _umapResult = null;
                    return;
                }

                try
                {
                    var settings = _currentOptions?.DimRedSettings ?? DimensionReductionSettings.CreateDefaults();

                    // Ensure PCA is computed first — UMAP runs on PCA coordinates
                    if (_pcaResult == null)
                    {

                        ComputePca(data);
                    }

                    if (_pcaResult == null)
                    {

                        _umapResult = null;
                        return;
                    }

                    using var perf = PerfLog.Stage("umap", $"runs={_pcaResult.Scores.GetLength(0)}");
                    _umapEngineUsed = null;
                    _umapEngineWarning = null;

                    int nSamples = _pcaResult.Scores.GetLength(0);
                    int availablePCs = _pcaResult.Scores.GetLength(1);
                    int nPcsToUse = Math.Min(settings.NumPcsForUmap, availablePCs);

                    if (nSamples < 15)
                    {
                        _umapFailure = $"UMAP needs 15 cells ({nSamples} in the embedding)";
                        _umapResult = null;
                        return;
                    }



                    // Build UMAP input from PCA scores
                    int nDimensions = nPcsToUse;

                    // Guided embedding: append weighted one-hot cell type columns
                    List<string> cellTypeLabels = null;
                    string[] uniqueTypes = null;
                    if (settings.UseGuidedEmbedding &&
                        _currentOptions?.CellTypePredictions != null &&
                        _currentOptions.CellTypePredictions.Count > 0)
                    {
                        var rawFiles = _dimRedRawFiles ?? data.RawFileNames.ToList();
                        cellTypeLabels = new List<string>(nSamples);
                        for (int i = 0; i < nSamples; i++)
                        {
                            string label = null;
                            if (_currentOptions.CellTypePredictions.TryGetValue(rawFiles[i], out var pred))
                                label = pred.TopCellType;
                            cellTypeLabels.Add(label);
                        }

                        uniqueTypes = cellTypeLabels
                            .Where(l => !string.IsNullOrEmpty(l))
                            .Distinct()
                            .OrderBy(t => t)
                            .ToArray();

                        if (uniqueTypes.Length >= 2)
                        {
                            nDimensions += uniqueTypes.Length;

                        }
                        else
                        {
                            cellTypeLabels = null;

                        }
                    }

                    // Build float[][] matrix: PCA scores + optional one-hot
                    float[][] umapMatrix = new float[nSamples][];
                    for (int i = 0; i < nSamples; i++)
                    {
                        umapMatrix[i] = new float[nDimensions];

                        // PCA scores
                        for (int j = 0; j < nPcsToUse; j++)
                            umapMatrix[i][j] = (float)_pcaResult.Scores[i, j];

                        // Weighted one-hot cell type columns
                        if (cellTypeLabels != null && uniqueTypes != null)
                        {
                            string label = cellTypeLabels[i];
                            if (!string.IsNullOrEmpty(label))
                            {
                                int typeIdx = Array.IndexOf(uniqueTypes, label);
                                if (typeIdx >= 0)
                                    umapMatrix[i][nPcsToUse + typeIdx] = (float)settings.GuidedWeight;
                            }
                            // Unlabeled samples get zeros (neutral)
                        }
                    }

                    // Run UMAP
                    int neighbors = Math.Min(settings.UmapNeighbors, nSamples - 1);
                    float[][] layout = null;

                    if (settings.UmapEngine == UmapEngineKind.Uwot)
                    {
                        try
                        {
                            layout = RunUwot(umapMatrix, neighbors, settings, out string usedLabel);
                            _umapEngineUsed = usedLabel;
                        }
                        catch (Exception ex)
                        {
                            // uwot is a native library. On a machine where it cannot load (a non-x64 runtime, a
                            // missing C++ runtime) fall back rather than leave the user with no plot - and say so,
                            // because the two engines do not produce the same picture.
                            _umapEngineWarning = "uwot UMAP could not run here (" + ex.GetBaseException().Message +
                                                 "); the legacy UMAP engine was used instead.";
                            layout = null;
                        }
                    }

                    if (layout == null)
                    {
                        var umap = new Umap(
                            distance: Umap.DistanceFunctions.Euclidean,
                            dimensions: 2,
                            numberOfNeighbors: neighbors,
                            random: settings.UmapSeed > 0 ? new SeededRandom(settings.UmapSeed) : new SeededRandom()
                        );

                        int epochs = umap.InitializeFit(umapMatrix);
                        for (int i = 0; i < epochs; i++)
                            umap.Step();

                        layout = umap.GetEmbedding();
                        _umapEngineUsed = "legacy engine";
                    }

                        _umapResult = layout;

                            // Compute label purity in unsupervised PCA space
                            _labelPurity = null;
                            if (_currentOptions?.CellTypePredictions != null && _currentOptions.CellTypePredictions.Count > 0)
                            {
                                var rawFiles = _dimRedRawFiles ?? data.RawFileNames.ToList();
                                _labelPurity = ComputeLabelPurity(rawFiles, nPcsToUse, neighbors);
                            }
                        }
                        catch (Exception ex)
                        {
                            _umapFailure = "UMAP failed: " + ex.GetBaseException().Message;
                            _umapResult = null;
                            _labelPurity = null;
                        }
                        }

                    /// <summary>
                    /// Computes kNN label purity in unsupervised PCA space.
                    /// For each labeled sample, checks how many of its k nearest neighbors (in PCA space)
                    /// share the same cell type label. Returns average purity [0..1].
                    /// This measures whether labels are consistent with data structure, independent of UMAP.
                    /// </summary>
                    private double? ComputeLabelPurity(List<string> rawFiles, int nPcs, int k)
                    {
                        try
                        {
                            if (_pcaResult == null || _currentOptions?.CellTypePredictions == null)
                                return null;

                            int nSamples = _pcaResult.Scores.GetLength(0);
                            int availablePCs = _pcaResult.Scores.GetLength(1);
                            int nPcsToUse = Math.Min(nPcs, availablePCs);

                            // Build label array
                            string[] labels = new string[nSamples];
                            int labeledCount = 0;
                            for (int i = 0; i < nSamples; i++)
                            {
                                if (_currentOptions.CellTypePredictions.TryGetValue(rawFiles[i], out var pred)
                                    && !string.IsNullOrEmpty(pred.TopCellType))
                                {
                                    labels[i] = pred.TopCellType;
                                    labeledCount++;
                                }
                            }

                            if (labeledCount < k + 1)
                            {

                                return null;
                            }

                            // Compute pairwise squared Euclidean distances in PCA space
                            int kActual = Math.Min(k, labeledCount - 1);
                            double totalPurity = 0;
                            int evaluated = 0;

                            for (int i = 0; i < nSamples; i++)
                            {
                                if (labels[i] == null) continue;

                                // Compute distances from i to all other labeled samples
                                var distances = new List<(int idx, double dist)>();
                                for (int j = 0; j < nSamples; j++)
                                {
                                    if (i == j || labels[j] == null) continue;
                                    double dist = 0;
                                    for (int p = 0; p < nPcsToUse; p++)
                                    {
                                        double d = _pcaResult.Scores[i, p] - _pcaResult.Scores[j, p];
                                        dist += d * d;
                                    }
                                    distances.Add((j, dist));
                                }

                                // Get k nearest neighbors
                                var neighbors = distances.OrderBy(d => d.dist).Take(kActual).ToList();
                                int sameLabel = neighbors.Count(n => labels[n.idx] == labels[i]);
                                totalPurity += (double)sameLabel / kActual;
                                evaluated++;
                            }

                            double purity = evaluated > 0 ? totalPurity / evaluated : 0;

                            return purity;
                        }
                        catch (Exception)
                        {

                            return null;
                        }
                    }

                    private void DrawUmapChart(ProteomicsData data, ScatterPlotOptions options, List<string> rawFiles, double canvasWidth, double canvasHeight)
        {
            const double MarginLeft = 60;
            const double MarginRight = 20;
            const double MarginTop = 20;
            const double MarginBottom = 50;

            double plotWidth = canvasWidth - MarginLeft - MarginRight;
            double plotHeight = canvasHeight - MarginTop - MarginBottom;

            // Get UMAP coordinates
            var umap1 = new List<double>();
            var umap2 = new List<double>();

            for (int i = 0; i < rawFiles.Count; i++)
            {
                umap1.Add(_umapResult[i][0]);
                umap2.Add(_umapResult[i][1]);
            }

            // Calculate ranges with padding
            double umap1Min = umap1.Min();
            double umap1Max = umap1.Max();
            double umap2Min = umap2.Min();
            double umap2Max = umap2.Max();

            double umap1Range = umap1Max - umap1Min;
            double umap2Range = umap2Max - umap2Min;

            if (umap1Range < 0.001) umap1Range = 1;
            if (umap2Range < 0.001) umap2Range = 1;

            umap1Min -= umap1Range * 0.1;
            umap1Max += umap1Range * 0.1;
            umap2Min -= umap2Range * 0.1;
            umap2Max += umap2Range * 0.1;

            // Draw axes
            var axisColor = new SolidColorBrush(Color.FromRgb(100, 100, 100));

            var xAxis = new Line
            {
                X1 = MarginLeft,
                Y1 = canvasHeight - MarginBottom,
                X2 = canvasWidth - MarginRight,
                Y2 = canvasHeight - MarginBottom,
                Stroke = axisColor,
                StrokeThickness = 1
            };
            PlotCanvas.Children.Add(xAxis);

            var yAxis = new Line
            {
                X1 = MarginLeft,
                Y1 = MarginTop,
                X2 = MarginLeft,
                Y2 = canvasHeight - MarginBottom,
                Stroke = axisColor,
                StrokeThickness = 1
            };
            PlotCanvas.Children.Add(yAxis);

            // Axis labels
            var xLabel = new TextBlock
            {
                Text = "UMAP 1",
                FontSize = 12,
                FontWeight = FontWeights.SemiBold,
                Foreground = new SolidColorBrush(Colors.Black)
            };
            Canvas.SetLeft(xLabel, MarginLeft + plotWidth / 2 - 25);
            Canvas.SetTop(xLabel, canvasHeight - 25);
            PlotCanvas.Children.Add(xLabel);

            var yLabel = new TextBlock
            {
                Text = "UMAP 2",
                FontSize = 12,
                FontWeight = FontWeights.SemiBold,
                Foreground = new SolidColorBrush(Colors.Black),
                RenderTransform = new RotateTransform(-90)
            };
            Canvas.SetLeft(yLabel, 15);
            Canvas.SetTop(yLabel, MarginTop + plotHeight / 2 + 25);
            PlotCanvas.Children.Add(yLabel);

            // Pre-compute max contaminant ratio for Viridis gradient (default coloring)
            double maxContaminantRatio = rawFiles
                .Select(rf => data.TargetProteinRatioPerFile.TryGetValue(rf, out double r) ? r : 0)
                .DefaultIfEmpty(0)
                .Max();
            if (maxContaminantRatio < 0.01) maxContaminantRatio = 0.05;

            // Draw data points
            _dataPoints = new List<DataPoint>();
            const double MarkerSize = 10;

            // Inset the data area by half a marker so the extreme points sit fully INSIDE the axes frame.
            // Mapping the data range onto the full rectangle puts the outermost marker's centre exactly on
            // the frame line, leaving half the marker hanging outside it on the right and at the top.
            var transform = new PlotTransform(umap1Min, umap1Max, umap2Min, umap2Max, logScale: false,
                MarginLeft, MarginRight, MarginTop, MarginBottom, inset: MarkerSize / 2.0 + 1, canvasWidth, canvasHeight);
            _viewTransform = transform;

            for (int i = 0; i < rawFiles.Count; i++)
            {
                Point screen = transform.DataToScreen(umap1[i], umap2[i]);
                double screenX = screen.X;
                double screenY = screen.Y;

                // Determine color
                Color markerColor = Color.FromRgb(100, 149, 237); // Default: cornflower blue
                string cellType = null;
                string bioCondition = null;
                string plateName = null;
                CellTypeScore predictionScore = null;

                if (options.UseCellTypeColoring && options.CellTypePredictions != null)
                {
                    if (options.CellTypePredictions.TryGetValue(rawFiles[i], out var prediction) && prediction.TopCellType != null)
                    {
                        cellType = prediction.TopCellType;
                        predictionScore = prediction.TopScore;
                        if (options.CellTypeColorMap != null && options.CellTypeColorMap.TryGetValue(cellType, out var color))
                        {
                            markerColor = color;
                        }
                    }
                }
                else if (options.UseBioConditionColoring && options.BioConditionPerFile != null)
                {
                    if (options.BioConditionPerFile.TryGetValue(rawFiles[i], out var condition) && !string.IsNullOrEmpty(condition))
                    {
                        bioCondition = condition;
                        if (options.BioConditionColorMap != null && options.BioConditionColorMap.TryGetValue(condition, out var color))
                        {
                            markerColor = color;
                        }
                    }
                }
                else if (options.UsePlateColoring && options.PlatePerFile != null)
                {
                    if (options.PlatePerFile.TryGetValue(rawFiles[i], out var plate) && !string.IsNullOrEmpty(plate))
                    {
                        plateName = plate;
                        if (options.PlateColorMap != null && options.PlateColorMap.TryGetValue(plate, out var color))
                        {
                            markerColor = color;
                        }
                    }
                }
                else if (options.UseKMeansColoring)
                {
                    // Neutral until ApplyClusterColors stamps the cluster colours. Painting the contaminant
                    // gradient here showed k-means points in the wrong colour scheme until clustering finished.
                    markerColor = Color.FromRgb(150, 150, 160);
                }
                else
                {
                    // Default: Color by Contaminant Ratio (Viridis gradient)
                    double ratio = data.TargetProteinRatioPerFile.TryGetValue(rawFiles[i], out double r) ? r : 0;
                    double normalizedRatio = ratio / maxContaminantRatio;
                    markerColor = ColorMapper.GetViridisColor(normalizedRatio);
                }

                var ellipse = new Ellipse
                {
                    Width = MarkerSize,
                    Height = MarkerSize,
                    Fill = new SolidColorBrush(UnselectedGray),
                    Stroke = new SolidColorBrush(UnselectedGray),
                    StrokeThickness = 1,
                    Cursor = Cursors.Hand,
                    Opacity = UnselectedOpacity
                };

                Canvas.SetLeft(ellipse, screenX - MarkerSize / 2);
                Canvas.SetTop(ellipse, screenY - MarkerSize / 2);
                PlotCanvas.Children.Add(ellipse);

                // Get additional data for DataPoint
                data.PeptideCountPerFile.TryGetValue(rawFiles[i], out int peptideCount);
                data.TotalIonCurrentPerFile.TryGetValue(rawFiles[i], out double ticValue);
                data.ProteinCountPerFile.TryGetValue(rawFiles[i], out int proteinCount);
                data.TargetProteinRatioPerFile.TryGetValue(rawFiles[i], out double contaminantRatio);

                // Get bio condition for tooltip if not coloring by it
                if (bioCondition == null && options.BioConditionPerFile != null)
                {
                    options.BioConditionPerFile.TryGetValue(rawFiles[i], out bioCondition);
                }

                // Get cell type for tooltip if not coloring by it
                if (cellType == null && options.CellTypePredictions != null)
                {
                    if (options.CellTypePredictions.TryGetValue(rawFiles[i], out var prediction))
                    {
                        cellType = prediction.TopCellType;
                        predictionScore = prediction.TopScore;
                    }
                }

                // Get plate name for tooltip if not coloring by it
                if (plateName == null && options.PlatePerFile != null)
                {
                    options.PlatePerFile.TryGetValue(rawFiles[i], out plateName);
                }

                var dataPoint = new DataPoint
                {
                    RunName = rawFiles[i],
                    XScreen = screenX,
                    YScreen = screenY,
                    XData = umap1[i],
                    YData = umap2[i],
                    PeptideCount = peptideCount,
                    TicValue = ticValue,
                    ProteinCount = proteinCount,
                    ContaminantRatio = contaminantRatio,
                    Visual = ellipse,
                    BaseColor = markerColor,
                    PredictedCellType = cellType,
                    PredictionScore = predictionScore,
                    BiologicalCondition = bioCondition,
                    PlateName = plateName,
                    FullPrediction = options.CellTypePredictions?.GetValueOrDefault(rawFiles[i])
                };

                _dataPoints.Add(dataPoint);
            }
        }

        /// <summary>
        /// A cell's sequencing depth: the number of proteins quantified in it across the whole dataset. Uses the
        /// count the Explorer filters and displays when available, so the header and the protein-count cutoff agree.
        /// </summary>
        private static double CellDepth(ProteomicsData data, string rawFile)
        {
            if (data?.ProteinCountPerFile != null && data.ProteinCountPerFile.TryGetValue(rawFile, out int c) && c > 0)
                return c;
            int seen = 0;
            if (data?.ProteinQuantMatrix != null)
                foreach (var kv in data.ProteinQuantMatrix)
                    if (kv.Value.TryGetValue(rawFile, out double v) && v > 0) seen++;
            return seen;
        }

        /// <summary>
        /// Spearman rank correlation. Rank-based rather than Pearson because the relationship between a
        /// principal component and sequencing depth is reliably monotonic but rarely linear.
        /// </summary>
        private static double SpearmanAbs(double[] a, double[] b)
        {
            int n = a.Length;
            if (n < 3 || b.Length != n) return 0;
            double[] ra = RankOf(a), rb = RankOf(b);
            double ma = ra.Average(), mb = rb.Average();
            double num = 0, da = 0, db = 0;
            for (int i = 0; i < n; i++)
            {
                double x = ra[i] - ma, y = rb[i] - mb;
                num += x * y; da += x * x; db += y * y;
            }
            return (da <= 1e-12 || db <= 1e-12) ? 0 : num / Math.Sqrt(da * db);
        }

        /// <summary>Fractional ranks with ties averaged, as Spearman requires.</summary>
        private static double[] RankOf(double[] v)
        {
            int n = v.Length;
            var idx = Enumerable.Range(0, n).OrderBy(i => v[i]).ToArray();
            var r = new double[n];
            int i0 = 0;
            while (i0 < n)
            {
                int i1 = i0;
                while (i1 + 1 < n && v[idx[i1 + 1]] == v[idx[i0]]) i1++;
                double avg = (i0 + i1) / 2.0 + 1;
                for (int k = i0; k <= i1; k++) r[idx[k]] = avg;
                i0 = i1 + 1;
            }
            return r;
        }

        private void ComputePca(ProteomicsData data)
        {
            Interlocked.Increment(ref _pcaComputeCount);
            _pcaFailure = null;
            _pcaConvergenceWarning = null;
            if (data == null || data.ProteinQuantMatrix.Count == 0)
            {
                _pcaFailure = "PCA has no protein quantities to work on";
                _pcaResult = null;
                _pcaProteinNames = null;
                return;
            }
            using var perf = PerfLog.Stage("pca", $"runs={data.RawFileNames.Count} proteins={data.ProteinQuantMatrix.Count}");

            try
            {
                var settings = _currentOptions?.DimRedSettings ?? DimensionReductionSettings.CreateDefaults();
                var matrix = BuildPreprocessedMatrix(data, settings, out var proteins, out var rawFiles);

                _dimRedRawFiles = rawFiles;
                int nSamples = rawFiles.Count;
                int nProteins = proteins.Count;

                if (nSamples < 3 || nProteins < 2)
                {
                    // Too little left to embed. Record why so the header can say so - returning silently here
                    // leaves the previous picture on screen and the user cannot tell the difference between
                    // "nothing changed" and "this could not be computed".
                    _cohortTooSmall = nSamples < 3;
                    _pcaFailure = nSamples < 3
                        ? $"PCA needs at least 3 cells ({nSamples} in the embedding)"
                        : $"PCA needs at least 2 proteins ({nProteins} left after filtering)";
                    _pcaResult = null;
                    _pcaProteinNames = null;
                    return;
                }
                _cohortTooSmall = false;

                // Run NIPALS PCA - compute N components (capped by matrix dimensions)
                int maxComponents = Math.Min(settings.NumPcaComponents, Math.Min(nSamples - 1, nProteins - 1));


                _pcaResult = NipalsAlgorithm.Compute(
                    matrix,
                    nComponents: maxComponents,
                    maxIterations: PcaMaxIterations,
                    tolerance: 1e-9,
                    center: true,
                    scale: false);

                _pcaProteinNames = proteins;
                _pcaConvergenceWarning = PcaConvergenceNote(_pcaResult?.ComponentConverged, PcaMaxIterations);

                // Depth diagnostic. The single most useful check on a single-cell embedding is whether its
                // leading axes track how many proteins each cell yielded. When they do, the picture is a map of
                // measurement depth wearing the clothes of biology, and no amount of colouring will fix it.
                // Computed here because the scores are already in hand; surfaced in the plot header.
                _depthPcCorrelation = double.NaN;
                if (_pcaResult?.Scores != null)
                {
                    // Same definition of depth as the regression: the whole-proteome count, so the number in the
                    // header measures what a reader means by sequencing depth even when a detection floor is on.
                    var depth = new double[nSamples];
                    for (int i = 0; i < nSamples; i++)
                        depth[i] = CellDepth(data, rawFiles[i]);
                    int pcs = Math.Min(5, _pcaResult.Scores.GetLength(1));
                    double worst = 0;
                    for (int c = 0; c < pcs; c++)
                    {
                        var score = new double[nSamples];
                        for (int i = 0; i < nSamples; i++) score[i] = _pcaResult.Scores[i, c];
                        double rho = Math.Abs(SpearmanAbs(depth, score));
                        if (rho > worst) worst = rho;
                    }
                    _depthPcCorrelation = worst;
                }
            }
            catch (Exception ex)
            {
                _pcaFailure = "PCA failed: " + ex.GetBaseException().Message;
                _pcaResult = null;
                _pcaProteinNames = null;
            }
        }

        /// <summary>
        /// Updates point selection based on checkbox filters combined with existing polygon selection.
        /// </summary>
        /// <param name="checkedCellTypes">Set of checked cell types</param>
        /// <param name="checkedBioConditions">Set of checked biological conditions</param>
        /// <param name="userInteraction">If true, always apply filters even if all are empty</param>
        public void UpdateSelectionWithFilters(HashSet<string> checkedCellTypes, HashSet<string> checkedBioConditions, HashSet<string> checkedPlates = null, bool userInteraction = false)
        {
            if (_dataPoints == null || _dataPoints.Count == 0)
                return;

            // If all filter sets are empty and this isn't a user interaction, keep all points selected
            bool hasContaminantExclusions = _currentOptions?.ContaminantRatioExcludedRuns != null &&
                _currentOptions.ContaminantRatioExcludedRuns.Count > 0;

            bool hasNoFilters = (checkedCellTypes == null || checkedCellTypes.Count == 0) &&
                               (checkedBioConditions == null || checkedBioConditions.Count == 0) &&
                               (checkedPlates == null || checkedPlates.Count == 0) &&
                               _lassoRunNames == null &&
                               !hasContaminantExclusions;



            if (hasNoFilters && !userInteraction)
            {

                return;
            }

            var selectedPoints = new List<DataPoint>();
            // The lasso is kept as the run names it selected, so it means the same cells in every view.
            bool hasPolygonSelection = _lassoRunNames != null;
            double cutoffPercent = (_currentOptions?.ContaminantRatioCutoff ?? 1.0) * 100;

            foreach (var point in _dataPoints)
            {
                // Reset exclusion state
                point.ExclusionReasons = ExclusionReason.None;
                var details = new List<string>();

                // Contaminant ratio check
                bool isContaminantExcluded = _currentOptions?.ContaminantRatioExcludedRuns != null &&
                    _currentOptions.ContaminantRatioExcludedRuns.Contains(point.RunName);
                if (isContaminantExcluded)
                {
                    point.ExclusionReasons |= ExclusionReason.ContaminantRatio;
                    details.Add($"Contaminant ratio {point.ContaminantRatio * 100:F1}% > {cutoffPercent:F0}% cutoff");
                }

                // Lasso check
                bool isInPolygon = false;
                if (hasPolygonSelection)
                {
                    isInPolygon = _lassoRunNames.Contains(point.RunName);
                    if (!isInPolygon)
                    {
                        point.ExclusionReasons |= ExclusionReason.LassoExcluded;
                        details.Add("Outside lasso selection");
                    }
                }

                // Cell type check
                bool hasCellTypeData = !string.IsNullOrEmpty(point.PredictedCellType);
                bool matchesCellType = checkedCellTypes != null && checkedCellTypes.Count > 0 &&
                    hasCellTypeData && checkedCellTypes.Contains(point.PredictedCellType);
                bool passesCellTypeFilter = !hasCellTypeData || matchesCellType;
                if (!passesCellTypeFilter)
                {
                    point.ExclusionReasons |= ExclusionReason.UncheckedCellType;
                    details.Add($"Unchecked cell type: {point.PredictedCellType}");
                }

                // Bio condition check
                bool hasBioConditionData = !string.IsNullOrEmpty(point.BiologicalCondition);
                bool matchesBioCondition = checkedBioConditions != null && checkedBioConditions.Count > 0 &&
                    hasBioConditionData && checkedBioConditions.Contains(point.BiologicalCondition);
                bool passesBioConditionFilter = !hasBioConditionData || matchesBioCondition;
                if (!passesBioConditionFilter)
                {
                    point.ExclusionReasons |= ExclusionReason.UncheckedBioCondition;
                    details.Add($"Unchecked condition: {point.BiologicalCondition}");
                }

                // Plate check
                bool hasPlateData = !string.IsNullOrEmpty(point.PlateName);
                bool matchesPlate = checkedPlates != null && checkedPlates.Count > 0 &&
                    hasPlateData && checkedPlates.Contains(point.PlateName);
                bool passesPlateFilter = !hasPlateData || matchesPlate;
                if (!passesPlateFilter)
                {
                    point.ExclusionReasons |= ExclusionReason.UncheckedPlate;
                    details.Add($"Unchecked plate: {point.PlateName}");
                }

                // Build detail string
                point.ExclusionDetail = details.Count > 0 ? string.Join("; ", details) : null;

                // Determine selection: contaminant-excluded always unselected; otherwise AND all filters
                bool passesAllFilters = passesCellTypeFilter && passesBioConditionFilter && passesPlateFilter;
                bool shouldBeSelected = isContaminantExcluded ? false :
                    (hasPolygonSelection ? (isInPolygon && passesAllFilters) : passesAllFilters);

                point.IsSelected = shouldBeSelected;

                if (shouldBeSelected)
                {
                    selectedPoints.Add(point);
                }

                ApplySelectionStyling(point, shouldBeSelected);
            }

            // Use centralized gate so events are suppressed during UpdatePlot
            RaiseSelectionChanged(selectedPoints);
        }

        public void ClearSelection()
        {
            _lassoRunNames = null;
            _lassoAxesKey = null;
            _selectionManager.ClearSelection();

            foreach (var point in _dataPoints)
            {
                point.IsSelected = false;
                ApplySelectionStyling(point, false);
            }

            RaiseSelectionChanged(new List<DataPoint>());
        }

        public void SelectAll()
        {
            _lassoRunNames = null;
            _lassoAxesKey = null;
            _selectionManager.ClearSelection();

            foreach (var point in _dataPoints)
            {
                point.IsSelected = true;
                point.ExclusionReasons = ExclusionReason.None;
                point.ExclusionDetail = null;
                ApplySelectionStyling(point, true);
            }

            RaiseSelectionChanged(_dataPoints.ToList());
        }

        public void HighlightPoints(List<string> runNames)
        {
            if (runNames == null || runNames.Count == 0)
            {
                ClearHoverEffect();
                return;
            }

            foreach (var point in _dataPoints)
            {
                bool isHighlighted = runNames.Contains(point.RunName);
                ApplySelectionStyling(point, isHighlighted);
            }
        }

        private void DrawChart(ProteomicsData data, ScatterPlotOptions options)
        {
            double canvasWidth = PlotCanvas.ActualWidth;
            double canvasHeight = PlotCanvas.ActualHeight;

            if (canvasWidth < 100 || canvasHeight < 100)
            {
                // Not laid out yet (the Explorer tab has not been shown): nothing is drawn, so nothing that works on
                // the drawn points (k-means, the counts read from them) has run either. See RedrawAfterResize.
                _drawSkippedForSize = true;
                return;
            }
            using var perf = PerfLog.Stage("redraw", $"view={(options.UseUmapView ? "umap" : options.UsePcaView ? "pca" : "qc")} runs={data.PeptideCountPerFile.Count}");
            _viewTransform = null;

            var rawFiles = data.PeptideCountPerFile.Keys.ToList();

            // PCA mode
            if (options.UsePcaView && _pcaResult != null)
            {
                var pcaRawFiles = _dimRedRawFiles ?? rawFiles;
                DrawPcaChart(data, options, pcaRawFiles, canvasWidth, canvasHeight);
                return;
            }

            // UMAP mode
            if (options.UseUmapView && _umapResult != null)
            {
                var umapRawFiles = _dimRedRawFiles ?? rawFiles;
                DrawUmapChart(data, options, umapRawFiles, canvasWidth, canvasHeight);
                return;
            }

            // The embedding could not be computed: an empty frame that says why, never the Peptide/TIC scatter under
            // a PCA or UMAP header.
            if (options.UsePcaView || options.UseUmapView)
            {
                string reason = EmbeddingFailure(options.UseUmapView)
                    ?? (options.UseUmapView ? "UMAP" : "PCA") + " could not be computed";
                _plotRenderer.DrawMessageFrame(PlotCanvas, canvasWidth, canvasHeight, reason);
                return;
            }

            var peptideCounts = rawFiles.Select(rf => data.PeptideCountPerFile[rf]).ToList();
            var ticValues = rawFiles.Select(rf => data.TotalIonCurrentPerFile.ContainsKey(rf) ?
                data.TotalIonCurrentPerFile[rf] : 0).ToList();
            var proteinCounts = rawFiles.Select(rf => data.ProteinCountPerFile.ContainsKey(rf) ?
                data.ProteinCountPerFile[rf] : 0).ToList();
            var contaminantRatios = rawFiles.Select(rf => data.TargetProteinRatioPerFile.ContainsKey(rf) ?
                data.TargetProteinRatioPerFile[rf] : 0).ToList();

            _plotRenderer.IsGeneMatrix = data.IsGeneMatrix;
            _plotRenderer.CalculateAxisRanges(peptideCounts, ticValues, options.UseLogLog);
            _viewTransform = _plotRenderer.CreateTransform(canvasWidth, canvasHeight);
            _plotRenderer.DrawAxesAndGrid(PlotCanvas, canvasWidth, canvasHeight);

            if (options.UseCellTypeColoring && options.CellTypePredictions != null)
            {
                _dataPoints = DrawDataPointsWithCellTypes(PlotCanvas, rawFiles, peptideCounts, ticValues,
                    proteinCounts, contaminantRatios, canvasWidth, canvasHeight, options.CellTypePredictions,
                    options.CellTypeColorMap, options.BioConditionPerFile);
            }
            else if (options.UseBioConditionColoring && options.BioConditionPerFile != null)
            {
                _dataPoints = DrawDataPointsWithBioConditions(PlotCanvas, rawFiles, peptideCounts, ticValues,
                    proteinCounts, contaminantRatios, canvasWidth, canvasHeight, options.BioConditionPerFile,
                    options.BioConditionColorMap, options.CellTypePredictions);
            }
            else if (options.UsePlateColoring && options.PlatePerFile != null)
            {
                _dataPoints = DrawDataPointsWithPlates(PlotCanvas, rawFiles, peptideCounts, ticValues,
                    proteinCounts, contaminantRatios, canvasWidth, canvasHeight, options.PlatePerFile,
                    options.PlateColorMap, options.CellTypePredictions, options.BioConditionPerFile);
            }
            else // Default: Color by Contaminant Ratio
            {
                _dataPoints = _plotRenderer.DrawDataPoints(PlotCanvas, rawFiles, peptideCounts, ticValues,
                    proteinCounts, contaminantRatios, canvasWidth, canvasHeight);
            }

            if (_selectionManager.PolygonPointsData.Count > 0 &&
                string.Equals(_lassoAxesKey, CurrentAxesKey(), StringComparison.Ordinal))
            {
                RedrawSelectionFromDataCoordinates();
            }
        }


        private void DrawPcaChart(ProteomicsData data, ScatterPlotOptions options, List<string> rawFiles, double canvasWidth, double canvasHeight)
        {
            const double MarginLeft = 60;
            const double MarginRight = 20;
            const double MarginTop = 20;
            const double MarginBottom = 50;

            double plotWidth = canvasWidth - MarginLeft - MarginRight;
            double plotHeight = canvasHeight - MarginTop - MarginBottom;

            // Get PC scores
            var pc1Scores = new List<double>();
            var pc2Scores = new List<double>();

            for (int i = 0; i < rawFiles.Count; i++)
            {
                pc1Scores.Add(_pcaResult.Scores[i, 0]);
                pc2Scores.Add(_pcaResult.Scores[i, 1]);
            }

            // Calculate ranges with padding
            double pc1Min = pc1Scores.Min();
            double pc1Max = pc1Scores.Max();
            double pc2Min = pc2Scores.Min();
            double pc2Max = pc2Scores.Max();

            double pc1Range = pc1Max - pc1Min;
            double pc2Range = pc2Max - pc2Min;

            pc1Min -= pc1Range * 0.1;
            pc1Max += pc1Range * 0.1;
            pc2Min -= pc2Range * 0.1;
            pc2Max += pc2Range * 0.1;

            // Draw axes
            var axisColor = new SolidColorBrush(Color.FromRgb(100, 100, 100));

            // X axis
            var xAxis = new Line
            {
                X1 = MarginLeft,
                Y1 = canvasHeight - MarginBottom,
                X2 = canvasWidth - MarginRight,
                Y2 = canvasHeight - MarginBottom,
                Stroke = axisColor,
                StrokeThickness = 1
            };
            PlotCanvas.Children.Add(xAxis);

            // Y axis
            var yAxis = new Line
            {
                X1 = MarginLeft,
                Y1 = MarginTop,
                X2 = MarginLeft,
                Y2 = canvasHeight - MarginBottom,
                Stroke = axisColor,
                StrokeThickness = 1
            };
            PlotCanvas.Children.Add(yAxis);

            // Axis labels with variance explained
            string pc1Label = $"PC1 ({_pcaResult.VarianceExplained[0]:P1})";
            string pc2Label = $"PC2 ({_pcaResult.VarianceExplained[1]:P1})";

            var xLabel = new TextBlock
            {
                Text = pc1Label,
                FontSize = 12,
                FontWeight = FontWeights.SemiBold,
                Foreground = new SolidColorBrush(Colors.Black)
            };
            Canvas.SetLeft(xLabel, MarginLeft + plotWidth / 2 - 40);
            Canvas.SetTop(xLabel, canvasHeight - 25);
            PlotCanvas.Children.Add(xLabel);

            var yLabel = new TextBlock
            {
                Text = pc2Label,
                FontSize = 12,
                FontWeight = FontWeights.SemiBold,
                Foreground = new SolidColorBrush(Colors.Black),
                RenderTransform = new RotateTransform(-90)
            };
            Canvas.SetLeft(yLabel, 15);
            Canvas.SetTop(yLabel, MarginTop + plotHeight / 2 + 40);
            PlotCanvas.Children.Add(yLabel);

            // Pre-compute max contaminant ratio for Viridis gradient (default coloring)
            double maxContaminantRatio = rawFiles
                .Select(rf => data.TargetProteinRatioPerFile.TryGetValue(rf, out double r) ? r : 0)
                .DefaultIfEmpty(0)
                .Max();
            if (maxContaminantRatio < 0.01) maxContaminantRatio = 0.05;

            // Draw data points
            _dataPoints = new List<DataPoint>();
            const double MarkerSize = 10;

            // Inset the data area by half a marker so the extreme points sit fully INSIDE the axes frame.
            // Mapping the data range onto the full rectangle puts the outermost marker's centre exactly on
            // the frame line, leaving half the marker hanging outside it on the right and at the top.
            var transform = new PlotTransform(pc1Min, pc1Max, pc2Min, pc2Max, logScale: false,
                MarginLeft, MarginRight, MarginTop, MarginBottom, inset: MarkerSize / 2.0 + 1, canvasWidth, canvasHeight);
            _viewTransform = transform;

            for (int i = 0; i < rawFiles.Count; i++)
            {
                Point screen = transform.DataToScreen(pc1Scores[i], pc2Scores[i]);
                double screenX = screen.X;
                double screenY = screen.Y;

                // Determine color
                Color markerColor = Color.FromRgb(100, 149, 237); // Default: cornflower blue
                string cellType = null;
                string bioCondition = null;
                string plateName = null;
                CellTypeScore predictionScore = null;

                if (options.UseCellTypeColoring && options.CellTypePredictions != null)
                {
                    if (options.CellTypePredictions.TryGetValue(rawFiles[i], out var prediction) && prediction.TopCellType != null)
                    {
                        cellType = prediction.TopCellType;
                        predictionScore = prediction.TopScore;
                        if (options.CellTypeColorMap != null && options.CellTypeColorMap.TryGetValue(cellType, out var color))
                        {
                            markerColor = color;
                        }
                    }
                }
                else if (options.UseBioConditionColoring && options.BioConditionPerFile != null)
                {
                    if (options.BioConditionPerFile.TryGetValue(rawFiles[i], out var condition) && !string.IsNullOrEmpty(condition))
                    {
                        bioCondition = condition;
                        if (options.BioConditionColorMap != null && options.BioConditionColorMap.TryGetValue(condition, out var color))
                        {
                            markerColor = color;
                        }
                    }
                }
                else if (options.UsePlateColoring && options.PlatePerFile != null)
                {
                    if (options.PlatePerFile.TryGetValue(rawFiles[i], out var plate) && !string.IsNullOrEmpty(plate))
                    {
                        plateName = plate;
                        if (options.PlateColorMap != null && options.PlateColorMap.TryGetValue(plate, out var color))
                        {
                            markerColor = color;
                        }
                    }
                }
                else if (options.UseKMeansColoring)
                {
                    // Neutral until ApplyClusterColors stamps the cluster colours. Painting the contaminant
                    // gradient here showed k-means points in the wrong colour scheme until clustering finished.
                    markerColor = Color.FromRgb(150, 150, 160);
                }
                else
                {
                    // Default: Color by Contaminant Ratio (Viridis gradient)
                    double ratio = data.TargetProteinRatioPerFile.TryGetValue(rawFiles[i], out double r) ? r : 0;
                    double normalizedRatio = ratio / maxContaminantRatio;
                    markerColor = ColorMapper.GetViridisColor(normalizedRatio);
                }

                var ellipse = new Ellipse
                {
                    Width = MarkerSize,
                    Height = MarkerSize,
                    Fill = new SolidColorBrush(UnselectedGray),
                    Stroke = new SolidColorBrush(UnselectedGray),
                    StrokeThickness = 1,
                    Cursor = Cursors.Hand,
                    Opacity = UnselectedOpacity
                };

                Canvas.SetLeft(ellipse, screenX - MarkerSize / 2);
                Canvas.SetTop(ellipse, screenY - MarkerSize / 2);
                PlotCanvas.Children.Add(ellipse);

                // Get additional data for DataPoint
                data.PeptideCountPerFile.TryGetValue(rawFiles[i], out int peptideCount);
                data.TotalIonCurrentPerFile.TryGetValue(rawFiles[i], out double ticValue);
                data.ProteinCountPerFile.TryGetValue(rawFiles[i], out int proteinCount);
                data.TargetProteinRatioPerFile.TryGetValue(rawFiles[i], out double contaminantRatio);

                // Get bio condition for tooltip if not coloring by it
                if (bioCondition == null && options.BioConditionPerFile != null)
                {
                    options.BioConditionPerFile.TryGetValue(rawFiles[i], out bioCondition);
                }

                // Get cell type for tooltip if not coloring by it
                if (cellType == null && options.CellTypePredictions != null)
                {
                    if (options.CellTypePredictions.TryGetValue(rawFiles[i], out var prediction))
                    {
                        cellType = prediction.TopCellType;
                        predictionScore = prediction.TopScore;
                    }
                }

                // Get plate name for tooltip if not coloring by it
                if (plateName == null && options.PlatePerFile != null)
                {
                    options.PlatePerFile.TryGetValue(rawFiles[i], out plateName);
                }

                var dataPoint = new DataPoint
                {
                    RunName = rawFiles[i],
                    XScreen = screenX,
                    YScreen = screenY,
                    XData = pc1Scores[i],
                    YData = pc2Scores[i],
                    PeptideCount = peptideCount,
                    TicValue = ticValue,
                    ProteinCount = proteinCount,
                    ContaminantRatio = contaminantRatio,
                    Visual = ellipse,
                    BaseColor = markerColor,
                    PredictedCellType = cellType,
                    PredictionScore = predictionScore,
                    BiologicalCondition = bioCondition,
                    PlateName = plateName,
                    FullPrediction = options.CellTypePredictions?.GetValueOrDefault(rawFiles[i])
                };

                _dataPoints.Add(dataPoint);
            }
        }



        private List<DataPoint> DrawDataPointsWithCellTypes(Canvas canvas, List<string> rawFiles, List<int> peptideCounts,
      List<double> ticValues, List<int> proteinCounts, List<double> contaminantRatios,
      double canvasWidth, double canvasHeight, Dictionary<string, CellTypePredictionResult> predictions,
      Dictionary<string, Color> colorMap, Dictionary<string, string> bioConditions)
        {
            var dataPoints = new List<DataPoint>();
            const double MarkerSize = 10;

            for (int i = 0; i < rawFiles.Count; i++)
            {
                if (ticValues[i] <= 0)
                    continue;

                Point screenPos = _plotRenderer.DataToScreen(peptideCounts[i], ticValues[i], canvasWidth, canvasHeight);

                Color markerColor = Color.FromRgb(200, 200, 200);
                string cellType = null;
                CellTypeScore predictionScore = null;

                if (predictions != null && predictions.ContainsKey(rawFiles[i]))
                {
                    var prediction = predictions[rawFiles[i]];
                    cellType = prediction.TopCellType;
                    predictionScore = prediction.TopScore;

                    if (!string.IsNullOrEmpty(cellType) && colorMap != null && colorMap.ContainsKey(cellType))
                    {
                        markerColor = colorMap[cellType];
                    }
                }

                string condition = null;
                if (bioConditions != null && bioConditions.TryGetValue(rawFiles[i], out var cond))
                {
                    condition = cond;
                }

                var ellipse = new System.Windows.Shapes.Ellipse
                {
                    Width = MarkerSize,
                    Height = MarkerSize,
                    Fill = new SolidColorBrush(markerColor),
                    Stroke = new SolidColorBrush(Color.FromRgb(50, 50, 50)),
                    StrokeThickness = 1,
                    Opacity = 1.0
                };

                Canvas.SetLeft(ellipse, screenPos.X - MarkerSize / 2);
                Canvas.SetTop(ellipse, screenPos.Y - MarkerSize / 2);
                canvas.Children.Add(ellipse);

                dataPoints.Add(new DataPoint
                {
                    RunName = rawFiles[i],
                    PeptideCount = peptideCounts[i],
                    TicValue = ticValues[i],
                    ProteinCount = proteinCounts[i],
                    ContaminantRatio = contaminantRatios[i],
                    XScreen = screenPos.X,
                    YScreen = screenPos.Y,
                    Visual = ellipse,
                    BaseColor = markerColor,
                    IsSelected = true,
                    PredictedCellType = cellType,
                    PredictionScore = predictionScore,
                    BiologicalCondition = condition,
                    FullPrediction = predictions?.GetValueOrDefault(rawFiles[i])
                });
            }

            return dataPoints;
        }

        private List<DataPoint> DrawDataPointsWithPlates(Canvas canvas, List<string> rawFiles, List<int> peptideCounts,
    List<double> ticValues, List<int> proteinCounts, List<double> contaminantRatios,
    double canvasWidth, double canvasHeight, Dictionary<string, string> platePerFile,
    Dictionary<string, Color> colorMap, Dictionary<string, CellTypePredictionResult> predictions,
    Dictionary<string, string> bioConditions)
        {
            var dataPoints = new List<DataPoint>();
            const double MarkerSize = 10;
            var unassignedColor = Color.FromRgb(200, 200, 200);

            for (int i = 0; i < rawFiles.Count; i++)
            {
                if (ticValues[i] <= 0)
                    continue;

                Point screenPos = _plotRenderer.DataToScreen(peptideCounts[i], ticValues[i], canvasWidth, canvasHeight);

                Color markerColor = unassignedColor;
                string plateName = null;

                if (platePerFile != null && platePerFile.TryGetValue(rawFiles[i], out plateName) && !string.IsNullOrEmpty(plateName))
                {
                    if (colorMap != null && colorMap.TryGetValue(plateName, out var color))
                    {
                        markerColor = color;
                    }
                }

                // Get cell type and bio condition for tooltip
                string cellType = null;
                CellTypeScore predictionScore = null;
                if (predictions != null && predictions.TryGetValue(rawFiles[i], out var prediction))
                {
                    cellType = prediction.TopCellType;
                    predictionScore = prediction.TopScore;
                }

                string bioCondition = null;
                if (bioConditions != null && bioConditions.TryGetValue(rawFiles[i], out var condition))
                {
                    bioCondition = condition;
                }

                var ellipse = new Ellipse
                {
                    Width = MarkerSize,
                    Height = MarkerSize,
                    Fill = new SolidColorBrush(markerColor),
                    Stroke = new SolidColorBrush(Color.FromRgb(50, 50, 50)),
                    StrokeThickness = 1,
                    Opacity = 1.0
                };

                Canvas.SetLeft(ellipse, screenPos.X - MarkerSize / 2);
                Canvas.SetTop(ellipse, screenPos.Y - MarkerSize / 2);
                canvas.Children.Add(ellipse);

                dataPoints.Add(new DataPoint
                {
                    RunName = rawFiles[i],
                    PeptideCount = peptideCounts[i],
                    TicValue = ticValues[i],
                    ProteinCount = proteinCounts[i],
                    ContaminantRatio = contaminantRatios[i],
                    XScreen = screenPos.X,
                    YScreen = screenPos.Y,
                    Visual = ellipse,
                    BaseColor = markerColor,
                    IsSelected = true,
                    PredictedCellType = cellType,
                    PredictionScore = predictionScore,
                    BiologicalCondition = bioCondition,
                    PlateName = plateName,
                    FullPrediction = predictions?.GetValueOrDefault(rawFiles[i])
                });
            }

            return dataPoints;
        }
    

        private List<DataPoint> DrawDataPointsWithBioConditions(Canvas canvas, List<string> rawFiles, List<int> peptideCounts,
            List<double> ticValues, List<int> proteinCounts, List<double> contaminantRatios,
            double canvasWidth, double canvasHeight, Dictionary<string, string> bioConditions,
            Dictionary<string, Color> colorMap, Dictionary<string, CellTypePredictionResult> predictions)
        {
            var dataPoints = new List<DataPoint>();
            const double MarkerSize = 10;
            var unassignedColor = Color.FromRgb(200, 200, 200);

            for (int i = 0; i < rawFiles.Count; i++)
            {
                if (ticValues[i] <= 0)
                    continue;

                Point screenPos = _plotRenderer.DataToScreen(peptideCounts[i], ticValues[i], canvasWidth, canvasHeight);

                Color markerColor = unassignedColor;
                string condition = null;

                if (bioConditions != null && bioConditions.TryGetValue(rawFiles[i], out condition) && !string.IsNullOrEmpty(condition))
                {
                    if (colorMap != null && colorMap.ContainsKey(condition))
                    {
                        markerColor = colorMap[condition];
                    }
                }

                string cellType = null;
                CellTypeScore predictionScore = null;
                if (predictions != null && predictions.ContainsKey(rawFiles[i]))
                {
                    var prediction = predictions[rawFiles[i]];
                    cellType = prediction.TopCellType;
                    predictionScore = prediction.TopScore;
                }

                var ellipse = new System.Windows.Shapes.Ellipse
                {
                    Width = MarkerSize,
                    Height = MarkerSize,
                    Fill = new SolidColorBrush(markerColor),
                    Stroke = new SolidColorBrush(Color.FromRgb(50, 50, 50)),
                    StrokeThickness = 1,
                    Opacity = 1.0
                };

                Canvas.SetLeft(ellipse, screenPos.X - MarkerSize / 2);
                Canvas.SetTop(ellipse, screenPos.Y - MarkerSize / 2);
                canvas.Children.Add(ellipse);

                dataPoints.Add(new DataPoint
                {
                    RunName = rawFiles[i],
                    PeptideCount = peptideCounts[i],
                    TicValue = ticValues[i],
                    ProteinCount = proteinCounts[i],
                    ContaminantRatio = contaminantRatios[i],
                    XScreen = screenPos.X,
                    YScreen = screenPos.Y,
                    Visual = ellipse,
                    BaseColor = markerColor,
                    IsSelected = true,
                    PredictedCellType = cellType,
                    PredictionScore = predictionScore,
                    BiologicalCondition = condition,
                    FullPrediction = predictions?.GetValueOrDefault(rawFiles[i])
                });
            }

            return dataPoints;
        }

        private void RedrawSelectionFromDataCoordinates(bool updateSelection = true)
        {
            if (_selectionManager.PolygonPointsData.Count < 3)
            {

                return;
            }

            double canvasWidth = PlotCanvas.ActualWidth;
            double canvasHeight = PlotCanvas.ActualHeight;

            var transform = _viewTransform ?? _plotRenderer.CreateTransform(canvasWidth, canvasHeight);
            _selectionManager.RedrawSelectionFromDataCoordinates(dataPoint => transform.DataToScreen(dataPoint.X, dataPoint.Y));


            if (updateSelection)
                UpdateSelectionVisuals();
        }

        private void UpdateSelectionVisuals()
        {
            var selectedPoints = new List<DataPoint>();

            foreach (var point in _dataPoints)
            {
                bool isSelected = _lassoRunNames != null
                    ? _lassoRunNames.Contains(point.RunName)
                    : _selectionManager.IsPointInSelection(new Point(point.XScreen, point.YScreen));

                point.IsSelected = isSelected;
                if (isSelected)
                {
                    selectedPoints.Add(point);
                }

                ApplySelectionStyling(point, isSelected);
            }

            // Centralized gate handles suppression check internally
            RaiseSelectionChanged(selectedPoints);
        }

        private void PlotCanvas_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            var mousePos = e.GetPosition(PlotCanvas);

            // The plot rectangle of the view on screen: PCA and UMAP have their own margins.
            if (_viewTransform == null || !_viewTransform.IsInPlotArea(mousePos))
                return;

            _selectionManager.StartDrawing(mousePos);

            var startIndicator = _selectionManager.GetStartPointIndicator();
            Canvas.SetLeft(startIndicator, mousePos.X - 5);
            Canvas.SetTop(startIndicator, mousePos.Y - 5);

            PlotCanvas.CaptureMouse();
            TooltipBorder.Visibility = Visibility.Collapsed;
        }

        private void PlotCanvas_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
        {
            if (!_selectionManager.IsDrawing)
                return;

            Point position = e.GetPosition(PlotCanvas);
            var path = _selectionManager.PolygonPointsScreen;
            bool shortClick = path.Count == 1 && (path[0] - position).Length <= 3;
            PlotCanvas.ReleaseMouseCapture();
            _selectionManager.FinishDrawing();

            if (_selectionManager.PolygonPointsScreen.Count < 3)
            {
                if (!shortClick || !TryActivatePoint(position))
                    ClearSelection();
                return;
            }

            CompleteLasso();
        }

        /// <summary>
        /// A finished outline on screen becomes the lasso: its data coordinates (to redraw it on these axes), the run
        /// names inside it (what it selects in every view), and the axes it was drawn on.
        /// </summary>
        private void CompleteLasso()
        {
            double canvasWidth = PlotCanvas.ActualWidth;
            double canvasHeight = PlotCanvas.ActualHeight;

            var transform = _viewTransform ?? _plotRenderer.CreateTransform(canvasWidth, canvasHeight);
            var dataCoordinates = _selectionManager.PolygonPointsScreen
                .Select(transform.ScreenToData)
                .ToList();

            _selectionManager.StoreDataCoordinates(dataCoordinates);
            _lassoRunNames = new HashSet<string>(
                _dataPoints.Where(p => _selectionManager.IsPointInSelection(new Point(p.XScreen, p.YScreen)))
                           .Select(p => p.RunName),
                StringComparer.Ordinal);
            _lassoAxesKey = CurrentAxesKey();

            UpdateSelectionVisuals();
        }

        private void PlotCanvas_MouseMove(object sender, MouseEventArgs e)
        {
            var mousePos = e.GetPosition(PlotCanvas);

            if (_selectionManager.IsDrawing)
            {
                _selectionManager.UpdateDrawing(mousePos);
                return;
            }

            if (FindPointAt(mousePos) is { } closest)
            {
                ShowHoverEffectAndTooltip(closest, mousePos);
                PointHovered?.Invoke(this, new PointInteractionEventArgs { DataPoint = closest });
            }
            else
            {
                ClearHoverEffect();
                TooltipBorder.Visibility = Visibility.Collapsed;
            }
        }

        private bool TryActivatePoint(Point position)
        {
            if (FindPointAt(position) is not { } point)
                return false;

            RedrawSelectionFromDataCoordinates(updateSelection: false);
            PointClicked?.Invoke(this, new PointInteractionEventArgs { DataPoint = point });
            return true;
        }

        private DataPoint? FindPointAt(Point position)
        {
            DataPoint? closest = null;
            double bestDistanceSquared = HoverTolerance * HoverTolerance;
            foreach (var point in _dataPoints)
            {
                double dx = point.XScreen - position.X;
                double dy = point.YScreen - position.Y;
                double distanceSquared = dx * dx + dy * dy;
                if (distanceSquared < bestDistanceSquared || (closest == null && distanceSquared == bestDistanceSquared))
                {
                    bestDistanceSquared = distanceSquared;
                    closest = point;
                }
            }
            return closest;
        }


        private void ShowHoverEffectAndTooltip(DataPoint point, Point mousePos)
        {
            // Reset all points to normal size (don't change fills - preserve selection styling)
            foreach (var p in _dataPoints)
            {
                p.Visual.Width = 8;
                p.Visual.Height = 8;
                Canvas.SetLeft(p.Visual, p.XScreen - 4);
                Canvas.SetTop(p.Visual, p.YScreen - 4);
            }

            // Enlarge hovered point (don't change fill - preserve selection styling)
            point.Visual.Width = 10.4;
            point.Visual.Height = 10.4;
            Canvas.SetLeft(point.Visual, point.XScreen - 5.2);
            Canvas.SetTop(point.Visual, point.YScreen - 5.2);

            // A gene matrix has no peptide/precursor dimension: PeptideCount is a substitute for the detected-gene
            // count and TIC is a summed-intensity proxy, so label them honestly (and drop the redundant duplicate).
            string tooltipText = (_currentData?.IsGeneMatrix == true)
                ? $"{point.RunName}\n" +
                  $"Proteins: {point.ProteinCount:N0}\n" +
                  $"Total Intensity: {point.TicValue:E2}\n" +
                  $"Contaminant Ratio: {point.ContaminantRatio * 100:F2}%"
                : $"{point.RunName}\n" +
                  $"Peptides: {point.PeptideCount:N0}\n" +
                  $"TIC: {point.TicValue:E2}\n" +
                  $"Protein Groups: {point.ProteinCount:N0}\n" +
                  $"Contaminant Ratio: {point.ContaminantRatio * 100:F2}%";

            if (!string.IsNullOrEmpty(point.BiologicalCondition))
            {
                tooltipText += $"\nCondition: {point.BiologicalCondition}";
            }

            if (!string.IsNullOrEmpty(point.PredictedCellType))
            {
                string confidenceStr = point.FullPrediction != null 
                    ? $" — {point.FullPrediction.Confidence:P1} confidence" 
                    : "";
                tooltipText += $"\nCell Type: {point.PredictedCellType}{confidenceStr}";
                
                // Show scores and marker details for all cell types if available
                if (point.FullPrediction?.Scores != null)
                {
                    tooltipText += "\n\n─── Classification Scores ───";
                    foreach (var kvp in point.FullPrediction.Scores.OrderByDescending(s => s.Value.CompositeScore))
                    {
                        var score = kvp.Value;
                        string indicator = kvp.Key == point.PredictedCellType ? "★" : "○";
                        
                        // Show composite score with marker and prior adjustments
                        string markerAdj = score.KeyMarkerAdjustment != 0 
                            ? $" (marker: {score.KeyMarkerAdjustment:+0.0;-0.0})" 
                            : "";
                        string priorAdj = score.PriorAdjustment != 0
                            ? $" (prior: {score.PriorAdjustment:+0.0;-0.0})"
                            : "";
                        tooltipText += $"\n{indicator} {kvp.Key}: {score.CompositeScore:F2}{markerAdj}{priorAdj}";

                        // Per-metric components are specific to the Standard 4-metric scorer. The Quantitative
                        // redesign has no specificity/hypergeometric/coverage analogue, so show only its Spearman
                        // rather than fake 0.00 / -0.0 for the others.
                        if (point.FullPrediction.ScorerMethod == "Quantitative")
                            tooltipText += $"\n   Spearman: {score.SpearmanCorrelation:F3}";
                        else
                            tooltipText += $"\n   Spearman: {score.SpearmanCorrelation:F3}, Spec: {score.SpecificityScore:F2}, -log(p): {-Math.Log10(Math.Max(score.HypergeometricPValue, 1e-300)):F1}, Cov: {score.MarkerCoverage:F3}";
                        
                        // Show markers if defined for this cell type
                        if (score.MarkersFound.Count > 0 || score.MarkersMissing.Count > 0)
                        {
                            tooltipText += "\n   ";
                            if (score.MarkersFound.Count > 0)
                            {
                                var foundList = string.Join(", ", score.MarkersFound.Keys);
                                tooltipText += $"✓{foundList} ";
                            }
                            if (score.MarkersMissing.Count > 0)
                            {
                                var missingList = string.Join(", ", score.MarkersMissing);
                                tooltipText += $"✗{missingList}";
                            }
                        }
                    }
                }
            }

            if (!string.IsNullOrEmpty(point.PlateName))
            {
                tooltipText += $"\nPlate: {point.PlateName}";
            }

            if (!string.IsNullOrEmpty(point.ExclusionDetail))
            {
                tooltipText += $"\n\n⚠ Excluded: {point.ExclusionDetail}";
            }

            if (_moduleScores != null && _currentOptions?.UseUmapView == true)
                tooltipText += $"\nModule share: {ModuleShare(point)?.ToString("P2") ?? "No score"}";

            TooltipText.Text = tooltipText;

            TooltipBorder.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));

            double tooltipX = point.XScreen + 15;
            double tooltipY = point.YScreen - 15;

            if (tooltipX + TooltipBorder.DesiredSize.Width > PlotCanvas.ActualWidth)
                tooltipX = point.XScreen - TooltipBorder.DesiredSize.Width - 15;

            if (tooltipY < 0)
                tooltipY = point.YScreen + 15;

            Canvas.SetLeft(TooltipBorder, tooltipX);
            Canvas.SetTop(TooltipBorder, tooltipY);
            TooltipBorder.Visibility = Visibility.Visible;
        }

        private void ClearHoverEffect()
        {
            // Reset sizes only (don't change fills - preserve selection styling)
            foreach (var point in _dataPoints)
            {
                point.Visual.Width = 10;
                point.Visual.Height = 10;
                Canvas.SetLeft(point.Visual, point.XScreen - 5);
                Canvas.SetTop(point.Visual, point.YScreen - 5);
            }
        }

        private void PlotCanvas_MouseLeave(object sender, MouseEventArgs e)
        {
            if (_selectionManager.IsDrawing)
            {
                PlotCanvas.ReleaseMouseCapture();
                _selectionManager.CancelDrawing();
            }

            ClearHoverEffect();
            TooltipBorder.Visibility = Visibility.Collapsed;
        }

        private void MenuSavePlotImage_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new SaveFileDialog
            {
                Filter = "PNG Image|*.png",
                DefaultExt = ".png",
                FileName = "plot"
            };

            if (dlg.ShowDialog() != true)
                return;

            const int scale = 3;
            int width = (int)PlotCanvas.ActualWidth;
            int height = (int)PlotCanvas.ActualHeight;

            if (width <= 0 || height <= 0)
                return;

            // Hide tooltip so it doesn't render in the saved image
            var previousVisibility = TooltipBorder.Visibility;
            TooltipBorder.Visibility = Visibility.Collapsed;

            try
            {
                var rtb = new RenderTargetBitmap(
                    width * scale, height * scale, 96 * scale, 96 * scale, PixelFormats.Pbgra32);
                rtb.Render(PlotCanvas);

                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(rtb));

                using (var stream = File.Create(dlg.FileName))
                {
                    encoder.Save(stream);
                }
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Failed to save image: {ex.Message}", "Save Error",
                    MessageBoxButton.OK, MessageBoxImage.Error);
            }
            finally
            {
                TooltipBorder.Visibility = previousVisibility;
            }
        }

        /// <summary>
        /// Returns true if there is an active polygon (lasso) selection
        /// </summary>
        public bool HasPolygonSelection()
        {
            return _lassoRunNames != null;
        }

        private System.Windows.Threading.DispatcherTimer _resizeDebounce;

        private void PlotCanvas_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            if (_currentData == null || _isRefreshing)
                return;

            // Determine if this is an initialization resize (from 0x0)
            bool isInitialization = (e.PreviousSize.Width == 0 || e.PreviousSize.Height == 0);

            // Check if size actually changed meaningfully
            double widthChange = Math.Abs(e.NewSize.Width - e.PreviousSize.Width);
            double heightChange = Math.Abs(e.NewSize.Height - e.PreviousSize.Height);

            if (isInitialization)
            {
                _resizeDebounce?.Stop();
                RedrawAfterResize();
                return;
            }
            if (widthChange <= 2.0 && heightChange <= 2.0)
                return;

            // Dragging a window edge raises this many times a second: redraw once the size has settled.
            if (_resizeDebounce == null)
            {
                _resizeDebounce = new System.Windows.Threading.DispatcherTimer(
                    System.Windows.Threading.DispatcherPriority.Normal, Dispatcher)
                {
                    Interval = TimeSpan.FromMilliseconds(100)
                };
                _resizeDebounce.Tick += (_, _) =>
                {
                    _resizeDebounce.Stop();
                    RedrawAfterResize();
                };
            }
            _resizeDebounce.Stop();
            _resizeDebounce.Start();
        }

        /// <summary>
        /// A resize only re-projects: it redraws the stored coordinates at the new size and never computes an
        /// embedding, whatever changed in the shared legend sets meanwhile. When the embedding of the current view is
        /// missing without a known failure (a compute is still running, or it was invalidated), computing it is the
        /// host's refresh path's job, which runs one compute at a time; the host is asked for a pass instead.
        /// </summary>
        private void RedrawAfterResize()
        {
            if (_currentData == null || _currentOptions == null || _isRefreshing)
                return;

            // The first layout after a draw that was skipped for want of size (a project opened while the Explorer
            // tab was hidden): the host's pass draws and then runs what works on the drawn points (k-means, header).
            if (_drawSkippedForSize && RedrawRequested != null)
            {
                RedrawRequested(this, EventArgs.Empty);
                return;
            }

            bool umapView = _currentOptions.UseUmapView;
            bool embeddingMissing = (_currentOptions.UsePcaView && _pcaResult == null) || (umapView && _umapResult == null);
            if (embeddingMissing && EmbeddingFailure(umapView) == null && RedrawRequested != null)
            {
                RedrawRequested(this, EventArgs.Empty);
                return;
            }
            Redraw();
        }
    }
}
