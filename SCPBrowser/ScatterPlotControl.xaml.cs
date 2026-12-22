using PCANipals;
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
    /// Inputs for one plot render. Every collection here is optional. A caller supplies only the maps
    /// for the colouring mode it wants, and the render path checks each one for null.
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

        // Runs left out of the analyses by hand (greyed in Explorer, excluded from PCA/UMAP, kept in the selection so
        // the Selected Points grid can tick them back)
        public HashSet<string>? ExcludedByHandRuns { get; set; }

        /// <summary>The reason the project holds for each of those runs (empty or missing: by hand, before reasons were recorded).</summary>
        public IReadOnlyDictionary<string, string>? ExclusionReasons { get; set; }
    }

    public class PlotSelectionChangedEventArgs : EventArgs
    {
        public List<DataPoint> SelectedPoints { get; set; } = new();

        /// <summary>
        /// True when the user cleared the selection on purpose (a click on blank plot area). An empty selection that
        /// the legend's choices merely produce (an intersection with no runs) is not a clear.
        /// </summary>
        public bool ClearedByUser { get; set; }
    }

    /// <summary>What an exported figure carries besides the plot: the header lines and the legend shown beside it.</summary>
    public sealed class PlotExportInfo
    {
        public IReadOnlyList<string> HeaderLines { get; init; } = Array.Empty<string>();
        public string LegendTitle { get; init; }
        public IReadOnlyList<PlotLegendEntry> Legend { get; init; } = Array.Empty<PlotLegendEntry>();
    }

    /// <summary>One legend line of an exported figure; an entry not shown on the plot is marked as hidden.</summary>
    public sealed record PlotLegendEntry(string Label, Color Colour, bool Shown);

    public class PointInteractionEventArgs : EventArgs
    {
        public DataPoint? DataPoint { get; set; }
    }

    public partial class ScatterPlotControl : UserControl
    {
        private ProteomicsData _currentData;
        private ScatterPlotOptions _currentOptions;
        private List<DataPoint> _dataPoints;
        /// <summary>Draws every point of the view as one visual; the points carry their drawing state.</summary>
        private readonly PointLayer _pointLayer = new();

        /// <summary>
        /// Drawn above the points and everything else on the canvas: the lasso, as it is drawn and as it is kept, and
        /// the ring around the point under the mouse. It takes no mouse input.
        /// </summary>
        private readonly Canvas _overlay = new() { IsHitTestVisible = false };
        private const double HoverRingDiameter = 16;
        private readonly Ellipse _hoverRing = new()
        {
            Width = HoverRingDiameter,
            Height = HoverRingDiameter,
            Stroke = new SolidColorBrush(Color.FromRgb(30, 30, 30)),
            StrokeThickness = 1.5,
            Visibility = Visibility.Collapsed,
        };

        /// <summary>The drawn points by screen position, for finding the one under the mouse; built with each draw.</summary>
        private PointGrid _pointGrid;

        /// <summary>
        /// The runs ringed by <see cref="HighlightPoints"/>, and the ring of each drawn point of theirs on the overlay,
        /// shown exactly while its point is (see <see cref="SyncHighlightRing"/>).
        /// </summary>
        private readonly List<string> _highlightedRuns = new();
        private readonly Dictionary<DataPoint, Ellipse> _highlightRingOf = new();
        private const double HighlightRingDiameter = 18;
        private static readonly SolidColorBrush HighlightBrush = ColorMapper.FrozenBrush(Color.FromRgb(232, 89, 12));

        /// <summary>
        /// The points on screen now: those the point layer draws, while it is on the canvas. Hidden points (grey dots
        /// with Hide Grey Dots on) are not among them, and a view drawn as a message frame (an embedding that could not
        /// be computed) has none. Reads only.
        /// </summary>
        public IReadOnlyList<DataPoint> VisiblePoints =>
            ReferenceEquals(_pointLayer.Parent, PlotCanvas) ? _pointLayer.DrawnPoints : Array.Empty<DataPoint>();
        private PlotRenderer _plotRenderer;
        /// <summary>
        /// The embedding on screen: a finished computation, adopted on the UI thread and not changed afterwards, so the
        /// drawing code reads it without locks. Null when none is stored (not computed yet, or dropped because its
        /// inputs changed).
        /// </summary>
        private EmbeddingEngine _embedding;
        /// <summary>
        /// Bumped when the stored embedding is dropped and when a computation starts. A computation adopts its result
        /// only if its number is still the current one when it finishes, on the UI thread.
        /// </summary>
        private int _embeddingGeneration;
        private PcaResult StoredPca => _embedding?.PcaResult;
        private float[][] StoredUmap => _embedding?.UmapResult;
        private List<string> StoredRawFiles => _embedding?.DimRedRawFiles;
        private SelectionManager _selectionManager;
        private bool _isRefreshing = false;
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
        public event EventHandler<PointInteractionEventArgs> PointClicked;
        /// <summary>The label purity of the layout on screen for the labels on screen (see EmbeddingEngine.LabelPurityFor).</summary>
        public double? LabelPurity => _embedding?.LabelPurityFor(_currentOptions?.CellTypePredictions);
        public IReadOnlyList<DataPoint> DataPoints => _dataPoints;
        public bool NeedsPcaCompute => StoredPca == null;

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
        /// on screen (a recomputed layout is new axes, a cached one is the same). A lasso outline is valid only on the
        /// axes it was drawn on.
        /// </summary>
        private string CurrentAxesKey()
        {
            var o = _currentOptions;
            if (o == null) return "";
            if (o.UsePcaView) return "pca#" + LayoutId(StoredPca);
            if (o.UseUmapView) return "umap#" + LayoutId(StoredUmap);
            return o.UseLogLog ? "qc-log" : "qc-linear";
        }

        // A number for each computed layout object (a PCA result, a UMAP layout), given the first time it is drawn. A
        // layout taken back from the embedding cache keeps its number, so a lasso outline matches exactly the layout it
        // was drawn on, whatever was computed in between.
        private readonly System.Runtime.CompilerServices.ConditionalWeakTable<object, System.Runtime.CompilerServices.StrongBox<int>> _layoutIds = new();
        private int _nextLayoutId;

        private int LayoutId(object layout) =>
            layout == null ? 0 : _layoutIds.GetValue(layout, _ => new System.Runtime.CompilerServices.StrongBox<int>(++_nextLayoutId)).Value;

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
        public ProteomicsData CurrentData => _currentData;

        /// <summary>
        /// Forgets every stored embedding and what was read of the data, so the next draw computes afresh from the data's
        /// current values (the settings dialog's Apply). A data object is otherwise taken as fixed once drawn: a caller
        /// that changes one in place calls this before drawing it again.
        /// </summary>
        public void InvalidateCaches()
        {
            _embeddingCache.Clear();
            EmbeddingEngine.ForgetContentKeys();
            ClearEmbedding();
        }

        /// <summary>Drops the stored embedding and what was said about it (failure reasons, convergence).</summary>
        private void ClearEmbedding()
        {
            _embedding = null;
            _embeddingKey = null;
            _embeddingGeneration++;
        }

        /// <summary>Content key of the stored embedding (see EmbeddingEngine.ContentKey); null when none is stored.</summary>
        private string _embeddingKey;

        /// <summary>The finished embeddings of the last few inputs, most recent first, so going back to one is free.</summary>
        private readonly List<(string Key, EmbeddingEngine Engine)> _embeddingCache = new();
        private const int EmbeddingCacheSize = 3;

        private EmbeddingEngine CachedEmbedding(string key) =>
            _embeddingCache.FirstOrDefault(c => string.Equals(c.Key, key, StringComparison.Ordinal)).Engine;

        private void RememberEmbedding(string key, EmbeddingEngine engine)
        {
            _embeddingCache.RemoveAll(c => string.Equals(c.Key, key, StringComparison.Ordinal));
            _embeddingCache.Insert(0, (key, engine));
            if (_embeddingCache.Count > EmbeddingCacheSize)
                _embeddingCache.RemoveRange(EmbeddingCacheSize, _embeddingCache.Count - EmbeddingCacheSize);
        }

        /// <summary>
        /// Takes the inputs of a draw and makes the stored embedding the one they call for: the one already stored, a
        /// cached one with the same content, or none yet (to be computed). The Peptide/TIC view needs no embedding and
        /// leaves the stored one and the cache alone, so going back to PCA or UMAP finds them.
        /// </summary>
        private void SelectEmbeddingFor(ProteomicsData data, ScatterPlotOptions options)
        {
            _hvpProteinIds = HvpIdsOf(options);
            if (!ReferenceEquals(data, _currentData))
                _highlightedRuns.Clear();
            _currentData = data;
            _currentOptions = options;
            if (data == null || options == null || !(options.UsePcaView || options.UseUmapView))
                return;

            string key = EmbeddingEngine.ContentKey(data, options, _hvpProteinIds, _hideUnselected);
            if (_embedding != null && string.Equals(key, _embeddingKey, StringComparison.Ordinal))
                return;

            var cached = CachedEmbedding(key);
            ClearEmbedding();
            _embeddingKey = key;
            if (cached != null)
            {
                _embedding = cached;
                RememberEmbedding(key, cached);
            }
        }

        private static HashSet<string> HvpIdsOf(ScatterPlotOptions options) =>
            options?.HvpResults != null && options.HvpResults.Count > 0
                ? new HashSet<string>(options.HvpResults.Where(h => h.IsHighlyVariable).Select(h => h.ProteinId))
                : null;

        /// <summary>
        /// True when the embedding the view needs for these inputs is stored or cached already, so drawing them computes
        /// nothing (the host shows its wait screen otherwise).
        /// </summary>
        public bool HasEmbeddingFor(ProteomicsData data, ScatterPlotOptions options)
        {
            if (data == null || options == null || !(options.UsePcaView || options.UseUmapView))
                return true;
            string key = EmbeddingEngine.ContentKey(data, options, HvpIdsOf(options), _hideUnselected);
            var engine = string.Equals(key, _embeddingKey, StringComparison.Ordinal) && _embedding != null
                ? _embedding
                : CachedEmbedding(key);
            if (engine == null)
                return false;
            return options.UseUmapView ? engine.UmapResult != null : engine.PcaResult != null;
        }

        /// <summary>
        /// Starts a computation from a snapshot of the current inputs: a new PCA (and UMAP), or a UMAP that reuses the
        /// stored PCA. The snapshot is copied, so later changes to the shared legend sets or settings cannot reach it.
        /// </summary>
        private EmbeddingEngine StartEmbedding(ScatterPlotOptions options, bool freshPca, out int generation, out string key)
        {
            generation = ++_embeddingGeneration;
            key = _embeddingKey;
            return freshPca || _embedding == null
                ? new EmbeddingEngine(options, _hvpProteinIds, _hideUnselected, CountPcaStarted, CountUmapStarted)
                : EmbeddingEngine.ContinueFrom(_embedding, options, CountUmapStarted);
        }

        private static void RunEmbedding(EmbeddingEngine engine, ProteomicsData data, bool computePca, bool computeUmap)
        {
            if (computePca)
                engine.ComputePca(data);
            if (computeUmap)
                engine.ComputeUmap(data);
        }

        /// <summary>
        /// Keeps a finished computation if nothing dropped or replaced the embedding since it started, and remembers it
        /// under its content key.
        /// </summary>
        private void AdoptEmbedding(EmbeddingEngine engine, int generation, string key)
        {
            if (generation != _embeddingGeneration)
                return;
            _embedding = engine;
            _embeddingKey = key;
            if (key != null)
                RememberEmbedding(key, engine);
        }

        private void CountPcaStarted() => Interlocked.Increment(ref _pcaComputeCount);
        private void CountUmapStarted() => Interlocked.Increment(ref _umapComputeCount);
        private HashSet<string> _hvpProteinIds;

        /// <summary>Fraction of the stored embedding's matrix that was imputed rather than measured.</summary>
        public double LastMissingRate => _embedding?.LastMissingRate ?? 0;

        /// <summary>Cells left out of the stored embedding because their population was unchecked AND grey dots are hidden.</summary>
        public int LastExcludedByPopulationFilter => _embedding?.LastExcludedByPopulationFilter ?? 0;


        /// <summary>True when the stored attempt had too few cells to embed (fewer than 3).</summary>
        public bool LastCohortTooSmall => _embedding?.LastCohortTooSmall ?? false;

        /// <summary>
        /// Why the embedding of the PCA view (or, with <paramref name="umapView"/>, the UMAP view) could not be computed,
        /// or null when it was or was not attempted. A UMAP whose PCA failed fails for the PCA's reason.
        /// </summary>
        public string EmbeddingFailure(bool umapView) => _embedding?.EmbeddingFailure(umapView);

        /// <summary>Names the PCA components that did not converge in the stored PCA; null when all converged.</summary>
        public string PcaConvergenceWarning => _embedding?.PcaConvergenceWarning;

        /// <summary>See <see cref="EmbeddingEngine.PcaConvergenceNote"/>.</summary>
        public static string PcaConvergenceNote(bool[] componentConverged, int maxIterations) =>
            EmbeddingEngine.PcaConvergenceNote(componentConverged, maxIterations);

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
        /// Applies selection styling to a data point.
        /// Selected points show their base color, unselected points are grayed out.
        /// </summary>
        private void ApplySelectionStyling(DataPoint point, bool isSelected)
        {
            if (point == null) return;
            Color? moduleColor = ModuleColor(point);

            if (!IsGrey(point, isSelected))
            {
                point.FillColor = moduleColor ?? point.BaseColor;
                point.StrokeColor = PointLayer.Outline;
                point.Opacity = 1.0;
                point.IsHidden = false;
            }
            else
            {
                point.FillColor = moduleColor ?? UnselectedGray;
                point.StrokeColor = UnselectedGray;
                point.Opacity = UnselectedOpacity;
                point.IsHidden = _hideUnselected;
            }
            _pointLayer.InvalidateVisual();
            SyncHighlightRing(point);
        }

        /// <summary>Whether a point is drawn grey, and so follows Hide Grey Dots: not selected, or excluded by hand.</summary>
        private bool IsGrey(DataPoint point, bool isSelected) =>
            !isSelected || _currentOptions?.ExcludedByHandRuns?.Contains(point.RunName) == true;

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

        /// <summary>The colour of a cell without a score for the module shown.</summary>
        public static Color NoModuleScoreColour => UnselectedGray;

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
        private void RaiseSelectionChanged(List<DataPoint> selectedPoints, bool clearedByUser = false)
        {
            if (_suppressSelectionEvents)
            {

                return;
            }


            _toldRuns = selectedPoints.Count > 0;
            SelectionChanged?.Invoke(this, new PlotSelectionChangedEventArgs
            {
                SelectedPoints = selectedPoints,
                ClearedByUser = clearedByUser,
            });
        }

        /// <summary>True when the last selection this control told its listeners named at least one point.</summary>
        private bool _toldRuns;

        private bool _hideUnselected = false;

        /// <summary>
        /// Shows or hides unselected (grey) data points.
        /// </summary>
        public void SetHideUnselected(bool hide)
        {
            _hideUnselected = hide;
            foreach (var point in _dataPoints)
            {
                if (point != null && IsGrey(point, point.IsSelected))
                    point.IsHidden = hide;
            }
            _pointLayer.InvalidateVisual();
            foreach (var point in _highlightRingOf.Keys)
                SyncHighlightRing(point);
        }

        /// <summary>
        /// Runs PCA/UMAP computation on a background thread so the UI stays responsive.
        /// Call this before UpdatePlot when heavy compute is expected.
        /// </summary>
        public async Task PrecomputeIfNeededAsync(ProteomicsData data, ScatterPlotOptions options)
        {
            if (data == null || data.PeptideCountPerFile.Count == 0)
                return;

            SelectEmbeddingFor(data, options);

            bool needsPca = (options.UsePcaView || options.UseUmapView) && StoredPca == null;
            bool needsUmap = options.UseUmapView && StoredUmap == null;

            if (needsPca || needsUmap)
            {
                // A pure computation on a pool thread over a snapshot of the inputs; the result is adopted back here, on
                // the UI thread, only if nothing dropped the embedding meanwhile.
                var engine = StartEmbedding(options, freshPca: needsPca, out int generation, out string key);
                await Task.Run(() => RunEmbedding(engine, data, needsPca, needsUmap));
                AdoptEmbedding(engine, generation, key);
            }
        }

        /// <summary>
        /// When the label purity of the UMAP layout these inputs call for is not known yet for their labels (a layout
        /// reused under new labels), computes it on a worker thread, so drawing does not.
        /// </summary>
        public Task PrepareLabelPurityAsync(ProteomicsData data, ScatterPlotOptions options)
        {
            SelectEmbeddingFor(data, options);
            var engine = _embedding;
            if (options?.UseUmapView != true || engine?.UmapResult == null)
                return Task.CompletedTask;
            var labels = options.CellTypePredictions?.ToDictionary(
                kv => kv.Key, kv => new CellTypePredictionResult { TopCellType = kv.Value?.TopCellType });
            return Task.Run(() => engine.LabelPurityFor(labels));
        }

        public void UpdatePlot(ProteomicsData data, ScatterPlotOptions options)
        {
            if (_isRefreshing)
            {
                return;
            }

            SelectEmbeddingFor(data, options);

            if (data != null && data.PeptideCountPerFile.Count > 0)
            {
                // Compute here, on the UI thread, only what the refresh path did not compute ahead.
                bool needsPca = options.UsePcaView && StoredPca == null;
                bool needsUmap = options.UseUmapView && StoredUmap == null;
                if (needsPca || needsUmap)
                {
                    var engine = StartEmbedding(options, freshPca: StoredPca == null, out int generation, out string key);
                    RunEmbedding(engine, data, needsPca, needsUmap);
                    AdoptEmbedding(engine, generation, key);
                }
            }

            Redraw();
        }

        private int _redrawCount;
        /// <summary>Set when the last draw was skipped because the canvas had no size yet.</summary>
        private bool _drawSkippedForSize;
        /// <summary>The canvas size of the last redraw; a resize redraws once the size has moved away from it.</summary>
        private Size _drawnSize;
        /// <summary>How many times this control has redrawn its canvas (a diagnostic for redundant work).</summary>
        public int RedrawCount => _redrawCount;

        /// <summary>
        /// Runs of the last Peptide/TIC draw left out because their total intensity is not a finite number (they have
        /// no position on its axes); 0 after any other draw.
        /// </summary>
        public int RunsWithoutFiniteTotalIntensity { get; private set; }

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
            _drawnSize = new Size(PlotCanvas.ActualWidth, PlotCanvas.ActualHeight);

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
                _pointLayer.Show(_dataPoints);
                RunsWithoutFiniteTotalIntensity = 0;
                _pointGrid = null;
                TooltipBorder.Visibility = Visibility.Collapsed;

                if (_overlay.Children.Count == 0)
                {
                    _overlay.Children.Add(_selectionManager.GetDrawingPolyline());
                    _overlay.Children.Add(_selectionManager.GetSelectionPolygon());
                    _overlay.Children.Add(_selectionManager.GetStartPointIndicator());
                    _overlay.Children.Add(_hoverRing);
                    Panel.SetZIndex(_overlay, 1);
                }
                _hoverRing.Visibility = Visibility.Collapsed;
                PlaceHighlightRings();
                PlotCanvas.Children.Add(_overlay);

                if (data == null || options == null || data.PeptideCountPerFile.Count == 0)
                {
                    TellSelectionAfterRedraw(gen);
                    return;
                }

                DrawChart(data, options);

                if (hadSelection && savedDataCoordinates.Count > 0)
                {
                    // On other axes the outline stays hidden and the cells it selected stay selected.
                    _selectionManager.SetPolygonPointsData(savedDataCoordinates);
                    RedrawLassoOutline();
                }

                // Apply the ticks, the cutoff and the lasso synchronously (no flicker).
                // RaiseSelectionChanged is suppressed here (_suppressSelectionEvents = true),
                // so the PeptideTicControl handler won't receive partial state mid-update.
                UpdateSelectionWithFilters(options.CheckedCellTypes, options.CheckedBioConditions, options.CheckedPlates);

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

                TellSelectionAfterRedraw(gen);
            }
            finally
            {
                _suppressSelectionEvents = false;
                _isRefreshing = false;
            }
        }

        /// <summary>
        /// Tells the selection after a redraw, deferred until the redraw's finally block has cleared
        /// _suppressSelectionEvents and WPF layout has settled, so every caller of UpdatePlot (RefreshChart, SizeChanged,
        /// etc.) gets one clean notice; it stands down when another redraw started since (gen). A redraw with points tells
        /// the points selected. One that leaves none tells an empty selection when data was available to draw or the
        /// last notice named runs. A completed draw can produce no points, for example when PCA has too few runs, and
        /// listeners must then keep the empty selection instead of treating it as a view that has not drawn yet.
        /// A draw skipped for lack of size tells nothing until the redraw after the resize.
        ///
        /// CODEMERGER NOTE: This deferred call is the ONLY place where SelectionChanged fires after UpdatePlot. Do not add
        /// another SelectionChanged trigger inside or after UpdatePlot; if you need to change what fires, modify this
        /// method.
        /// </summary>
        private void TellSelectionAfterRedraw(int gen)
        {
            bool hasDataToDraw = _currentData != null && _currentData.PeptideCountPerFile.Count > 0;
            if (_drawSkippedForSize || (!hasDataToDraw && !_toldRuns))
                return;
            Dispatcher.BeginInvoke(new Action(() =>
            {
                // Stale guard: if another UpdatePlot started since we scheduled this, our snapshot is outdated; skip.
                if (gen != _updateGeneration)
                    return;
                RaiseSelectionChanged(_dataPoints.Where(p => p.IsSelected).ToList());
            }), System.Windows.Threading.DispatcherPriority.Loaded);
        }

        /// <summary>
        /// Gets PCA loadings data for display. Returns null if PCA hasn't been computed.
        /// </summary>
        public (List<string> ProteinNames, double[,] Loadings, double[] VarianceExplained)? GetPcaLoadings()
        {
            if (StoredPca == null || _embedding?.PcaProteinNames == null)
                return null;

                return (_embedding?.PcaProteinNames, StoredPca.Loadings, StoredPca.VarianceExplained);
            }

            /// <summary>Proteins removed by the detection-completeness floor in the stored embedding.</summary>
            public int CoverageFloorDropped => _embedding?.CoverageFloorDropped ?? 0;
            /// <summary>Set when the floor was ignored because it left too few proteins.</summary>
            public string CoverageFloorWarning => _embedding?.CoverageFloorWarning;
            /// <summary>Marker proteins kept despite falling below the detection floor.</summary>
            public int MarkersRescued => _embedding?.MarkersRescued ?? 0;
            /// <summary>Number of cells the stored embedding was computed on.</summary>
            public int EmbeddingCohortSize => _embedding?.EmbeddingCohortSize ?? 0;
            /// <summary>Proteins that entered the stored embedding, after HVP selection and the detection floor.</summary>
            public int EmbeddingProteinCount => _embedding?.EmbeddingProteinCount ?? 0;
            /// <summary>UMAP engine actually used for the stored layout (after any fallback).</summary>
            public string UmapEngineUsed => _embedding?.UmapEngineUsed;
            /// <summary>Set when uwot was requested but could not run, and the legacy engine was used instead.</summary>
            public string UmapEngineWarning => _embedding?.UmapEngineWarning;
            /// <summary>True when sequencing depth was regressed out of the stored embedding.</summary>
            public bool DepthRegressed => _embedding?.DepthRegressed ?? false;
            /// <summary>k used for kNN smoothing in the stored embedding (0 = not smoothed).</summary>
            public int SmoothingApplied => _embedding?.SmoothingApplied ?? 0;
            /// <summary>Largest |Spearman| between a leading component and cell depth; NaN until an embedding exists.</summary>
            public double DepthPcCorrelation => _embedding?.DepthPcCorrelation ?? double.NaN;
            /// <summary>Set when batch correction was skipped, fell back to plate-only, or failed in the stored embedding.</summary>
            public string BatchCorrectionWarning => _embedding?.BatchCorrectionWarning;
            /// <summary>The plates whose offsets were removed from the stored embedding; 0 when batch correction did nothing.</summary>
            public int BatchesCorrected => _embedding?.BatchesCorrected ?? 0;
            /// <summary>The cell types the stored UMAP layout was guided by; none when it was not guided.</summary>
            public IReadOnlyList<string> GuidedClasses => _embedding?.GuidedClasses ?? Array.Empty<string>();
            /// <summary>Set when a guided layout was asked for and the stored one had nothing to guide it by.</summary>
            public string GuidanceWarning => _embedding?.GuidanceWarning;
            /// <summary>Cells the HVP ranking of the stored embedding was computed on; 0 without the HVP filter.</summary>
            public int HvpRankedOnCells => _embedding?.HvpRankedOnCells ?? 0;

            /// <inheritdoc cref="EmbeddingEngine.NormalizedOver"/>
            public int NormalizedOver => _embedding?.NormalizedOver ?? 0;

        private void DrawUmapChart(ProteomicsData data, ScatterPlotOptions options, List<string> rawFiles, double canvasWidth, double canvasHeight)
        {
            var umap1 = new List<double>();
            var umap2 = new List<double>();
            for (int i = 0; i < rawFiles.Count; i++)
            {
                umap1.Add(StoredUmap[i][0]);
                umap2.Add(StoredUmap[i][1]);
            }

            DrawEmbeddingChart(data, options, rawFiles, canvasWidth, canvasHeight, umap1, umap2,
                new EmbeddingAxisLabel("UMAP 1", null, 25), new EmbeddingAxisLabel("UMAP 2", null, 25));
        }

        /// <summary>
        /// A label of an embedding chart's axis: the text on screen, the text an export writes in its place (null: the
        /// screen text), and how far the label is set back from the middle of its axis so that it sits centred.
        /// </summary>
        private readonly record struct EmbeddingAxisLabel(string Text, string ExportText, double CentreOffset);

        /// <summary>
        /// Draws a PCA or UMAP view: the two axes on fixed margins, their labels, and one point per run of
        /// <paramref name="rawFiles"/> at (<paramref name="xs"/>[i], <paramref name="ys"/>[i]), on the coordinates' range
        /// padded by a tenth on each side. A range under 0.001 is taken as 1, so that coordinates that barely differ are
        /// drawn on a line across the middle, not spread over the whole axis by rounding noise.
        /// </summary>
        private void DrawEmbeddingChart(ProteomicsData data, ScatterPlotOptions options, List<string> rawFiles,
            double canvasWidth, double canvasHeight, IReadOnlyList<double> xs, IReadOnlyList<double> ys,
            EmbeddingAxisLabel xAxisLabel, EmbeddingAxisLabel yAxisLabel)
        {
            const double MarginLeft = 60;
            const double MarginRight = 20;
            const double MarginTop = 20;
            const double MarginBottom = 50;

            double plotWidth = canvasWidth - MarginLeft - MarginRight;
            double plotHeight = canvasHeight - MarginTop - MarginBottom;

            // Calculate ranges with padding
            double xMin = xs.Min();
            double xMax = xs.Max();
            double yMin = ys.Min();
            double yMax = ys.Max();

            double xRange = xMax - xMin;
            double yRange = yMax - yMin;

            if (xRange < 0.001) xRange = 1;
            if (yRange < 0.001) yRange = 1;

            xMin -= xRange * 0.1;
            xMax += xRange * 0.1;
            yMin -= yRange * 0.1;
            yMax += yRange * 0.1;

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
                Text = xAxisLabel.Text,
                FontSize = 12,
                FontWeight = FontWeights.SemiBold,
                Foreground = new SolidColorBrush(Colors.Black)
            };
            if (xAxisLabel.ExportText != null)
                ExportLabel.Set(xLabel, xAxisLabel.ExportText, ExportLabel.LeftAligned);
            Canvas.SetLeft(xLabel, MarginLeft + plotWidth / 2 - xAxisLabel.CentreOffset);
            Canvas.SetTop(xLabel, canvasHeight - 25);
            PlotCanvas.Children.Add(xLabel);

            var yLabel = new TextBlock
            {
                Text = yAxisLabel.Text,
                FontSize = 12,
                FontWeight = FontWeights.SemiBold,
                Foreground = new SolidColorBrush(Colors.Black),
                RenderTransform = new RotateTransform(-90)
            };
            if (yAxisLabel.ExportText != null)
                ExportLabel.Set(yLabel, yAxisLabel.ExportText, ExportLabel.LeftAligned);
            Canvas.SetLeft(yLabel, 15);
            Canvas.SetTop(yLabel, MarginTop + plotHeight / 2 + yAxisLabel.CentreOffset);
            PlotCanvas.Children.Add(yLabel);

            // Inset the data area by half a marker so the extreme points sit fully INSIDE the axes frame.
            // Mapping the data range onto the full rectangle puts the outermost marker's centre exactly on
            // the frame line, leaving half the marker hanging outside it on the right and at the top.
            var transform = new PlotTransform(xMin, xMax, yMin, yMax, logScale: false,
                MarginLeft, MarginRight, MarginTop, MarginBottom, inset: PointDiameter / 2.0 + 1, canvasWidth, canvasHeight);
            _viewTransform = transform;

            _dataPoints = DrawPoints(rawFiles.Select((run, i) => new PlacedRun(run, xs[i], ys[i], transform.DataToScreen(xs[i], ys[i]))),
                PointView.Embedding, data, options, ContaminantScaleMaximum = MaxContaminantRatio(rawFiles, data));
        }

        /// <summary>
        /// The one rule for which cells are selected: those with a ticked cell type, condition and plate, inside the lasso
        /// when there is one, and not over the contaminant cutoff. A cell without a label of a category passes that
        /// category. A run excluded by hand stays selected, so that the grid can tick it back, and is drawn grey. Every
        /// path that changes the selection ends here (a legend tick, a lasso, Select All, a redraw), so none can select
        /// a cell another leaves out; only a clear selects nothing whatever the ticks say.
        /// </summary>
        /// <param name="checkedCellTypes">Set of checked cell types</param>
        /// <param name="checkedBioConditions">Set of checked biological conditions</param>
        /// <param name="userInteraction">If true, always apply filters even if all are empty</param>
        public void UpdateSelectionWithFilters(HashSet<string> checkedCellTypes, HashSet<string> checkedBioConditions, HashSet<string> checkedPlates = null, bool userInteraction = false)
        {
            if (_dataPoints == null || _dataPoints.Count == 0)
                return;

            // A legend set holds the ticked values of its category: an empty set means none is ticked, and a null set
            // means the category is not filtered. With no filter of any kind and no user action, keep all selected.
            bool hasContaminantExclusions = (_currentOptions?.ContaminantRatioExcludedRuns != null &&
                _currentOptions.ContaminantRatioExcludedRuns.Count > 0) || _currentOptions?.ExcludedByHandRuns?.Count > 0;

            bool hasNoFilters = checkedCellTypes == null &&
                               checkedBioConditions == null &&
                               checkedPlates == null &&
                               _lassoRunNames == null &&
                               !hasContaminantExclusions;



            if (hasNoFilters && !userInteraction)
            {

                return;
            }

            var selectedPoints = new List<DataPoint>();
            // The lasso is kept as the run names it selected, so it means the same cells in every view.
            bool hasPolygonSelection = _lassoRunNames != null;
            double cutoff = _currentOptions?.ContaminantRatioCutoff ?? 1.0;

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
                    details.Add(ContaminantExclusionText(point.ContaminantRatio, cutoff));
                }
                bool isExcludedByHand = _currentOptions?.ExcludedByHandRuns?.Contains(point.RunName) == true;
                if (isExcludedByHand)
                {
                    point.ExclusionReasons |= ExclusionReason.ExcludedByHand;
                    string reason = _currentOptions.ExclusionReasons?.GetValueOrDefault(point.RunName);
                    details.Add(string.IsNullOrWhiteSpace(reason) || reason == DataFilterService.ExcludedByHandReason
                        ? "Excluded by hand" : "Excluded: " + reason);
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
                bool passesCellTypeFilter = !hasCellTypeData || checkedCellTypes == null ||
                    checkedCellTypes.Contains(point.PredictedCellType);
                if (!passesCellTypeFilter)
                {
                    point.ExclusionReasons |= ExclusionReason.UncheckedCellType;
                    details.Add($"Unchecked cell type: {point.PredictedCellType}");
                }

                // Bio condition check
                bool hasBioConditionData = !string.IsNullOrEmpty(point.BiologicalCondition);
                bool passesBioConditionFilter = !hasBioConditionData || checkedBioConditions == null ||
                    checkedBioConditions.Contains(point.BiologicalCondition);
                if (!passesBioConditionFilter)
                {
                    point.ExclusionReasons |= ExclusionReason.UncheckedBioCondition;
                    details.Add($"Unchecked condition: {point.BiologicalCondition}");
                }

                // Plate check
                bool hasPlateData = !string.IsNullOrEmpty(point.PlateName);
                bool passesPlateFilter = !hasPlateData || checkedPlates == null || checkedPlates.Contains(point.PlateName);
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

        /// <summary>
        /// Why a run over the contaminant cutoff is left out: the cutoff as it is set, and the ratio with as many decimals
        /// (one at least) as keep it above the cutoff it exceeds.
        /// </summary>
        private static string ContaminantExclusionText(double ratio, double cutoff)
        {
            decimal over = Percent(ratio), limit = Percent(cutoff);
            int decimals = 1;
            while (decimals < 8 && (Math.Round(limit, decimals) != limit || Math.Round(over, decimals) <= limit))
                decimals++;
            return $"Contaminant ratio {over.ToString("F" + decimals)}% > {limit:0.########}% cutoff";

            // Eight decimals: past the last one a stored ratio means anything in, before the noise of a double.
            static decimal Percent(double share) => Math.Round((decimal)(double.IsFinite(share) ? Math.Clamp(share, 0, 1000) : 0) * 100, 8);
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

            RaiseSelectionChanged(new List<DataPoint>(), clearedByUser: true);
        }

        /// <summary>
        /// Drops the lasso and selects by the ticks alone; the host ticks every legend value first. Runs over the
        /// contaminant cutoff stay out.
        /// </summary>
        public void SelectAll()
        {
            ClearLasso();
            ApplySelection();
        }

        /// <summary>Selects by the ticked sets of the view on screen (see <see cref="UpdateSelectionWithFilters"/>).</summary>
        private void ApplySelection() => UpdateSelectionWithFilters(_currentOptions?.CheckedCellTypes, _currentOptions?.CheckedBioConditions,
            _currentOptions?.CheckedPlates, userInteraction: true);

        /// <summary>
        /// Rings the points of <paramref name="runNames"/> on the overlay (a row clicked in the Selected Points grid);
        /// null or empty takes the rings away. No point changes colour, size or selection. The rings follow their runs
        /// through a redraw, show only while their point is shown (a point hidden in place, by Hide Grey Dots or a legend
        /// untick, loses its ring until it is shown again), and go when other data is drawn.
        /// </summary>
        public void HighlightPoints(List<string> runNames)
        {
            _highlightedRuns.Clear();
            if (runNames != null)
                _highlightedRuns.AddRange(runNames.Where(run => !string.IsNullOrEmpty(run)));
            PlaceHighlightRings();
        }

        /// <summary>The runs ringed now.</summary>
        public IReadOnlyList<string> HighlightedRuns => _highlightedRuns;

        private void PlaceHighlightRings()
        {
            foreach (var ring in _highlightRingOf.Values)
                _overlay.Children.Remove(ring);
            _highlightRingOf.Clear();
            if (_highlightedRuns.Count == 0)
                return;

            var wanted = new HashSet<string>(_highlightedRuns, StringComparer.Ordinal);
            foreach (var point in _dataPoints.Where(p => p.RunName != null && wanted.Contains(p.RunName)))
            {
                var ring = new Ellipse
                {
                    Width = HighlightRingDiameter,
                    Height = HighlightRingDiameter,
                    Stroke = HighlightBrush,
                    StrokeThickness = 2,
                };
                Canvas.SetLeft(ring, point.XScreen - HighlightRingDiameter / 2);
                Canvas.SetTop(ring, point.YScreen - HighlightRingDiameter / 2);
                _overlay.Children.Add(ring);
                _highlightRingOf[point] = ring;
                SyncHighlightRing(point);
            }
        }

        /// <summary>Shows the ring of <paramref name="point"/>, if it has one, exactly while the point itself is shown.</summary>
        private void SyncHighlightRing(DataPoint point)
        {
            if (_highlightRingOf.TryGetValue(point, out var ring))
                ring.Visibility = point.IsHidden ? Visibility.Collapsed : Visibility.Visible;
        }

        private void DrawChart(ProteomicsData data, ScatterPlotOptions options)
        {
            double canvasWidth = PlotCanvas.ActualWidth;
            double canvasHeight = PlotCanvas.ActualHeight;

            if (canvasWidth <= 100 || canvasHeight < 100) // the axes' margins alone take 100 pixels of width
            {
                // Not laid out yet (the Explorer tab has not been shown): nothing is drawn, so nothing that works on
                // the drawn points (k-means, the counts read from them) has run either. See RedrawAfterResize.
                _drawSkippedForSize = true;
                return;
            }
            using var perf = PerfLog.Stage("redraw", $"view={(options.UseUmapView ? "umap" : options.UsePcaView ? "pca" : "qc")} runs={data.PeptideCountPerFile.Count}");
            _viewTransform = null;

            var rawFiles = data.PeptideCountPerFile.Keys.ToList();

            // PCA mode: PC1 against PC2, so only a PCA with two components (else the frame below says why).
            if (options.UsePcaView && EmbeddingEngine.ComponentCount(StoredPca) >= 2)
            {
                var pcaRawFiles = StoredRawFiles ?? rawFiles;
                DrawPcaChart(data, options, pcaRawFiles, canvasWidth, canvasHeight);
                ShowPoints();
                return;
            }

            // UMAP mode
            if (options.UseUmapView && StoredUmap != null)
            {
                var umapRawFiles = StoredRawFiles ?? rawFiles;
                DrawUmapChart(data, options, umapRawFiles, canvasWidth, canvasHeight);
                ShowPoints();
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

            // A run whose total intensity is not a finite number (the reader accepts a NaN quantity) has no position on
            // these axes: it is left out of this view, as a run whose TIC is zero or less is, it does not shape the
            // axes, and it is counted so that the header can say so.
            RunsWithoutFiniteTotalIntensity = ticValues.Count(v => !double.IsFinite(v));
            var drawn = Enumerable.Range(0, rawFiles.Count).Where(i => double.IsFinite(ticValues[i]) && ticValues[i] > 0).ToList();

            // No run to place (no total intensity above zero): an empty frame that says why, with no point, so the
            // selection told after it is empty.
            if (drawn.Count == 0)
            {
                _plotRenderer.DrawMessageFrame(PlotCanvas, canvasWidth, canvasHeight, "No run has a total intensity above zero to place on these axes");
                return;
            }

            _plotRenderer.IsGeneMatrix = data.IsGeneMatrix;
            _plotRenderer.CalculateAxisRanges(drawn.Select(i => peptideCounts[i]).ToList(), drawn.Select(i => ticValues[i]).ToList(), options.UseLogLog);
            _viewTransform = _plotRenderer.CreateTransform(canvasWidth, canvasHeight);
            _plotRenderer.DrawAxesAndGrid(PlotCanvas, canvasWidth, canvasHeight);

            var placed = drawn.Select(i => new PlacedRun(rawFiles[i], 0, 0, _viewTransform.DataToScreen(peptideCounts[i], ticValues[i])));
            _dataPoints = DrawPoints(placed, PointView.PeptideTic, data, options, ContaminantScaleMaximum = MaxContaminantRatio(rawFiles, data));
            ShowPoints();
        }


        /// <summary>
        /// Puts the point layer on the canvas above what the view has drawn, sized to the canvas, drawing the current
        /// points: where the point shapes used to go, one element instead of one per point.
        /// </summary>
        private void ShowPoints()
        {
            _pointLayer.Width = PlotCanvas.ActualWidth;
            _pointLayer.Height = PlotCanvas.ActualHeight;
            PlotCanvas.Children.Remove(_pointLayer);
            PlotCanvas.Children.Add(_pointLayer);
            _pointLayer.Show(_dataPoints);
            _pointGrid = new PointGrid(_dataPoints, HoverTolerance);
            PlaceHighlightRings();
        }

        /// <summary>Which kind of view a point is drawn in: the Peptide/TIC scatter or an embedding (PCA, UMAP).</summary>
        private enum PointView { PeptideTic, Embedding }

        /// <summary>A run placed in a view: its data coordinates (an embedding's; zero on the Peptide/TIC axes) and its screen position.</summary>
        private readonly record struct PlacedRun(string Run, double XData, double YData, Point Screen);

        /// <summary>A run's point: its colour, and the labels the selection filters by and the tooltip shows.</summary>
        private sealed class PointStyle
        {
            public Color Colour;
            public string CellType;
            public CellTypeScore Score;
            public string Condition;
            public string Plate;
            public CellTypePredictionResult Prediction;
        }

        private const double PointDiameter = 10;
        private static readonly Color UnassignedPeptideTicColour = Color.FromRgb(200, 200, 200);
        private static readonly Color UnassignedEmbeddingColour = Color.FromRgb(100, 149, 237);
        private static readonly Color KMeansPendingColour = Color.FromRgb(150, 150, 160);

        /// <summary>
        /// The ratio at the top of the contaminant colour scale of the points on screen, for the legend beside them: it
        /// depends on the runs the view draws, so nothing else computes it. 0 before the first draw.
        /// </summary>
        public double ContaminantScaleMaximum { get; private set; }

        /// <summary>The top of the contaminant colour scale: the largest ratio among <paramref name="runs"/>, or 5% when all are below 1%.</summary>
        private static double MaxContaminantRatio(IEnumerable<string> runs, ProteomicsData data)
        {
            double max = runs.Select(run => data.TargetProteinRatioPerFile.TryGetValue(run, out double r) ? r : 0).DefaultIfEmpty(0).Max();
            return max < 0.01 ? 0.05 : max;
        }

        private static Color ContaminantColour(string run, ProteomicsData data, double maxContaminantRatio) =>
            ColorMapper.GetViridisColor((data.TargetProteinRatioPerFile.TryGetValue(run, out double r) ? r : 0) / maxContaminantRatio);

        /// <summary>
        /// The one point-style resolver: the colour of <paramref name="run"/>'s point in the colour mode of
        /// <paramref name="options"/>, and its condition, plate and cell type. The labels do not depend on the view or
        /// the mode: the selection filters by them (<see cref="UpdateSelectionWithFilters"/>), so a point without one
        /// would pass a filter that leaves it out under another colour. Only the colour a run gets when its mode has none
        /// for it differs: cornflower blue in an embedding, light grey in the Peptide/TIC view and for a cell without a
        /// call, which a blue would pass for one of a class. K-means is neutral until
        /// the clusters are stamped, and stays so for a run without one.
        /// </summary>
        private static PointStyle ResolvePointStyle(string run, PointView view, ScatterPlotOptions options, ProteomicsData data, double maxContaminantRatio)
        {
            bool embedding = view == PointView.Embedding;
            var prediction = options.CellTypePredictions?.GetValueOrDefault(run);
            var style = new PointStyle
            {
                Condition = options.BioConditionPerFile?.GetValueOrDefault(run),
                Plate = options.PlatePerFile?.GetValueOrDefault(run),
                CellType = prediction?.TopCellType,
                Score = prediction?.TopScore,
                Prediction = prediction,
            };

            Color ColourOf(string label, Dictionary<string, Color> colours) =>
                !string.IsNullOrEmpty(label) && colours != null && colours.TryGetValue(label, out var colour) ? colour
                : embedding && !options.UseCellTypeColoring ? UnassignedEmbeddingColour : UnassignedPeptideTicColour;

            if (options.UseCellTypeColoring && options.CellTypePredictions != null)
                style.Colour = ColourOf(style.CellType, options.CellTypeColorMap);
            else if (options.UseBioConditionColoring && options.BioConditionPerFile != null)
                style.Colour = ColourOf(style.Condition, options.BioConditionColorMap);
            else if (options.UsePlateColoring && options.PlatePerFile != null)
                style.Colour = ColourOf(style.Plate, options.PlateColorMap);
            else if (options.UseKMeansColoring)
                // Neutral until ApplyClusterColors stamps the cluster colours. Painting the contaminant
                // gradient here showed k-means points in the wrong colour scheme until clustering finished.
                style.Colour = KMeansPendingColour;
            else
                style.Colour = ContaminantColour(run, data, maxContaminantRatio);
            return style;
        }

        /// <summary>
        /// The one point builder of the three views: a point for each placed run, styled by
        /// <see cref="ResolvePointStyle"/>, with the run's numbers. Every point starts in its colour, as included: a plot
        /// that is given no filter shows all of them, in every view, and the selection greys the others.
        /// </summary>
        private static List<DataPoint> DrawPoints(IEnumerable<PlacedRun> runs, PointView view, ProteomicsData data, ScatterPlotOptions options, double maxContaminantRatio)
        {
            var points = new List<DataPoint>();
            foreach (var placed in runs)
            {
                var style = ResolvePointStyle(placed.Run, view, options, data, maxContaminantRatio);
                data.PeptideCountPerFile.TryGetValue(placed.Run, out int peptideCount);
                data.TotalIonCurrentPerFile.TryGetValue(placed.Run, out double ticValue);
                data.ProteinCountPerFile.TryGetValue(placed.Run, out int proteinCount);
                data.TargetProteinRatioPerFile.TryGetValue(placed.Run, out double contaminantRatio);
                points.Add(new DataPoint
                {
                    RunName = placed.Run,
                    XScreen = placed.Screen.X,
                    YScreen = placed.Screen.Y,
                    XData = placed.XData,
                    YData = placed.YData,
                    PeptideCount = peptideCount,
                    TicValue = ticValue,
                    ProteinCount = proteinCount,
                    ContaminantRatio = contaminantRatio,
                    FillColor = style.Colour,
                    StrokeColor = PointLayer.Outline,
                    Opacity = 1.0,
                    Diameter = PointDiameter,
                    BaseColor = style.Colour,
                    IsSelected = true,
                    PredictedCellType = style.CellType,
                    PredictionScore = style.Score,
                    BiologicalCondition = style.Condition,
                    PlateName = style.Plate,
                    FullPrediction = style.Prediction,
                });
            }
            return points;
        }

        private void DrawPcaChart(ProteomicsData data, ScatterPlotOptions options, List<string> rawFiles, double canvasWidth, double canvasHeight)
        {
            var pc1Scores = new List<double>();
            var pc2Scores = new List<double>();
            for (int i = 0; i < rawFiles.Count; i++)
            {
                pc1Scores.Add(StoredPca.Scores[i, 0]);
                pc2Scores.Add(StoredPca.Scores[i, 1]);
            }

            // The axes carry the variance each component explains; an export writes it in invariant digits.
            static EmbeddingAxisLabel Axis(string axis, double share) => new(
                $"{axis} ({share:P1})",
                axis + " (" + (share * 100).ToString("F1", System.Globalization.CultureInfo.InvariantCulture) + "%)",
                40);

            DrawEmbeddingChart(data, options, rawFiles, canvasWidth, canvasHeight, pc1Scores, pc2Scores,
                Axis("PC1", StoredPca.VarianceExplained[0]), Axis("PC2", StoredPca.VarianceExplained[1]));
        }

        /// <summary>
        /// Puts the lasso outline back on screen from its data coordinates, but only on the axes it was drawn on; on
        /// any other axes it stays hidden (its cells stay selected). Every path that restores the outline (a redraw, a
        /// click on a point) comes through here, so none can show it on the wrong axes.
        /// </summary>
        private void RedrawLassoOutline()
        {
            if (_selectionManager.PolygonPointsData.Count < 3)
                return;

            if (!string.Equals(_lassoAxesKey, CurrentAxesKey(), StringComparison.Ordinal))
            {
                _selectionManager.HideOutline();
                return;
            }

            double canvasWidth = PlotCanvas.ActualWidth;
            double canvasHeight = PlotCanvas.ActualHeight;

            // The outline is kept in axis units (see CompleteLasso), mapped back without the clamp of the data rule.
            var transform = _viewTransform ?? _plotRenderer.CreateTransform(canvasWidth, canvasHeight);
            _selectionManager.RedrawSelectionFromDataCoordinates(transform.AxisToScreen);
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
            // Finished before the mouse is given back: losing it while drawing breaks the lasso off.
            _selectionManager.FinishDrawing();
            PlotCanvas.ReleaseMouseCapture();

            if (_selectionManager.PolygonPointsScreen.Count < 3)
            {
                if (!shortClick || !TryActivatePoint(position))
                    ClearSelection();
                return;
            }

            CompleteLasso();
        }

        /// <summary>
        /// The mouse went to another window or a dialog in the middle of a lasso: nobody will finish it, so nothing of it
        /// stays, and the outline of the lasso before it, still in force, comes back.
        /// </summary>
        private void PlotCanvas_LostMouseCapture(object sender, MouseEventArgs e)
        {
            if (_selectionManager.IsDrawing)
                BreakOffLasso();
        }

        private void BreakOffLasso()
        {
            _selectionManager.CancelDrawing();
            RedrawLassoOutline();
        }

        /// <summary>
        /// A finished outline on screen becomes the lasso: its data coordinates (to redraw it on these axes), the run
        /// names of the dots shown inside it (what it selects in every view; a dot hidden by Hide Grey Dots is not one the
        /// user drew round), and the axes it was drawn on.
        /// </summary>
        private void CompleteLasso()
        {
            double canvasWidth = PlotCanvas.ActualWidth;
            double canvasHeight = PlotCanvas.ActualHeight;

            // Kept in axis units (log10 in log-log): a vertex dragged outside the plot or below 1 maps back to where it
            // was drawn, which the data rule (values below 1 drawn at 1) would not do.
            var transform = _viewTransform ?? _plotRenderer.CreateTransform(canvasWidth, canvasHeight);
            var dataCoordinates = _selectionManager.PolygonPointsScreen
                .Select(transform.ScreenToAxis)
                .ToList();

            _selectionManager.SetPolygonPointsData(dataCoordinates);
            _lassoRunNames = new HashSet<string>(
                _dataPoints.Where(p => !p.IsHidden && _selectionManager.IsPointInSelection(new Point(p.XScreen, p.YScreen)))
                           .Select(p => p.RunName),
                StringComparer.Ordinal);
            _lassoAxesKey = CurrentAxesKey();

            ApplySelection();
        }

        private void PlotCanvas_MouseMove(object sender, MouseEventArgs e)
        {
            HoverAt(e.GetPosition(PlotCanvas));
        }

        // The point the tooltip on screen describes.
        private DataPoint _describedPoint;

        /// <summary>
        /// What the mouse at <paramref name="mousePos"/> does: draws the lasso on, or marks and describes the point under
        /// it. The point is looked for once, and its description is written when the mouse comes to it, not at each move.
        /// </summary>
        private void HoverAt(Point mousePos)
        {
            if (_selectionManager.IsDrawing)
            {
                _selectionManager.UpdateDrawing(mousePos);
                return;
            }

            var under = PointAt(mousePos);
            UpdatePointCursor(under, mousePos);
            if (under is { } closest)
            {
                if (!ReferenceEquals(closest, _describedPoint) || TooltipBorder.Visibility != Visibility.Visible)
                    ShowHoverEffectAndTooltip(closest, mousePos);
                _describedPoint = closest;
            }
            else
            {
                ClearHoverEffect();
                TooltipBorder.Visibility = Visibility.Collapsed;
            }
        }

        /// <summary>
        /// As the point shapes did: a hand over a drawn point of the PCA and UMAP views (within its outline), the
        /// default cursor elsewhere and over the Peptide/TIC points.
        /// </summary>
        private void UpdatePointCursor(DataPoint under, Point position)
        {
            bool embedding = _currentOptions?.UsePcaView == true || _currentOptions?.UseUmapView == true;
            bool overPoint = false;
            if (embedding && under is { } nearest)
            {
                double dx = nearest.XScreen - position.X, dy = nearest.YScreen - position.Y, r = nearest.Diameter / 2;
                overPoint = dx * dx + dy * dy <= r * r;
            }
            PlotCanvas.Cursor = overPoint ? Cursors.Hand : null;
        }

        private bool TryActivatePoint(Point position)
        {
            if (PointAt(position) is not { } point)
                return false;

            RedrawLassoOutline();
            PointClicked?.Invoke(this, new PointInteractionEventArgs { DataPoint = point });
            return true;
        }

        /// <summary>
        /// The point the mouse at <paramref name="position"/> is on: the nearest drawn point within the hover tolerance,
        /// the earlier one in drawing order on a tie. A hidden point (a grey dot with Hide Grey Dots on) cannot be hit,
        /// so it shows no tooltip and takes no click.
        /// </summary>
        public DataPoint? PointAt(Point position) =>
            (_pointGrid ??= new PointGrid(_dataPoints, HoverTolerance)).Nearest(position, HoverTolerance);


        private void ShowHoverEffectAndTooltip(DataPoint point, Point mousePos)
        {
            // A ring around the point under the mouse, on the overlay: no point changes size or colour.
            Canvas.SetLeft(_hoverRing, point.XScreen - HoverRingDiameter / 2);
            Canvas.SetTop(_hoverRing, point.YScreen - HoverRingDiameter / 2);
            _hoverRing.Visibility = Visibility.Visible;

            // A gene matrix has no peptide/precursor dimension: PeptideCount is a substitute for the detected-gene
            // count and TIC is a summed-intensity proxy, so label them honestly (and drop the redundant duplicate).
            string tooltipText = (_currentData?.IsGeneMatrix == true)
                ? $"{point.RunName}\n" +
                  $"Proteins: {point.ProteinCount:N0}\n" +
                  $"{SummedSignal.GeneMatrixName}: {point.TicValue:E2}\n" +
                  $"Contaminant Ratio: {point.ContaminantRatio * 100:F2}%"
                : $"{point.RunName}\n" +
                  $"Peptides: {point.PeptideCount:N0}\n" +
                  $"{SummedSignal.PrecursorName}: {point.TicValue:E2}\n" +
                  $"Protein Groups: {point.ProteinCount:N0}\n" +
                  $"Contaminant Ratio: {point.ContaminantRatio * 100:F2}%";

            if (!string.IsNullOrEmpty(point.BiologicalCondition))
            {
                tooltipText += $"\nCondition: {point.BiologicalCondition}";
            }

            if (!string.IsNullOrEmpty(point.PredictedCellType))
            {
                string confidenceStr = point.FullPrediction != null 
                    ? $", {ClassifierMethods.DescribeConfidence(point.FullPrediction)}" 
                    : "";
                tooltipText += $"\nCell Type: {point.PredictedCellType}{confidenceStr}";
                tooltipText += EvidenceLedger.Describe(point.FullPrediction);
                tooltipText += EvidenceLedger.DescribeNotInReference(point.FullPrediction);
                tooltipText += MarkerPanel.Describe(point.FullPrediction);
                
                // Show scores and marker details for all cell types if available
                if (point.FullPrediction?.Scores != null)
                {
                    tooltipText += "\n\n─── Classification Scores ───";
                    foreach (var kvp in point.FullPrediction.Scores.OrderByDescending(s => s.Value.CompositeScore))
                    {
                        var score = kvp.Value;
                        string indicator = kvp.Key == point.PredictedCellType ? "★" : "○";
                        
                        // Show composite score with marker and prior adjustments. NaN is a value the method does not
                        // compute, as it is read back from the project, and is not shown.
                        string markerAdj = score.KeyMarkerAdjustment is not (0 or double.NaN)
                            ? ClassifierMethods.DescribeMarkerAdjustment(point.FullPrediction.ScorerMethod, score.KeyMarkerAdjustment)
                            : "";
                        string priorAdj = score.PriorAdjustment is not (0 or double.NaN)
                            ? $" (prior: {score.PriorAdjustment:+0.0;-0.0})"
                            : "";
                        tooltipText += $"\n{indicator} {kvp.Key}: {score.CompositeScore:F2}{markerAdj}{priorAdj}";

                        // Per-metric components are specific to the Standard 4-metric scorer. The Quantitative
                        // redesign has no specificity/hypergeometric/coverage analogue, so show only its Spearman
                        // rather than fake 0.00 / -0.0 for the others.
                        if (!ClassifierMethods.HasStandardMetrics(point.FullPrediction.ScorerMethod))
                        {
                            if (!double.IsNaN(score.SpearmanCorrelation)
                                && CellTypeClassificationService.ComputedBy(point.FullPrediction.ScorerMethod).HasFlag(CellTypeClassificationService.StoredValues.Spearman))
                                tooltipText += $"\n   Spearman: {score.SpearmanCorrelation:F3}";
                        }
                        else
                            tooltipText += $"\n   Spearman: {score.SpearmanCorrelation:F3}, Spec: {score.SpecificityScore:F2}, -log(p): {score.MinusLog10PValue:F1}, Cov: {score.MarkerCoverage:F3}";
                        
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
                string prefix = point.ExclusionDetail.StartsWith("Excluded", StringComparison.Ordinal) ? "" : "Excluded: ";
                tooltipText += $"\n\n⚠ {prefix}{point.ExclusionDetail}";
            }

            if (_moduleScores != null && _currentOptions?.UseUmapView == true)
                tooltipText += $"\nModule share: {ModuleShare(point)?.ToString("P2") ?? "No score"}";

            TooltipText.Text = tooltipText;

            // Shown before it is measured, as a collapsed element measures as nothing, and measured afresh: without that it
            // keeps the size of the text it held before.
            TooltipBorder.Visibility = Visibility.Visible;
            TooltipBorder.InvalidateMeasure();
            TooltipBorder.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));

            // Beside the point, on its right or else on its left, and slid along it to stay inside the plot; one larger than
            // the plot starts at its top left corner.
            Size size = TooltipBorder.DesiredSize;
            double tooltipX = point.XScreen + 15;
            if (tooltipX + size.Width > PlotCanvas.ActualWidth)
                tooltipX = point.XScreen - size.Width - 15;
            Canvas.SetLeft(TooltipBorder, Math.Max(0, Math.Min(tooltipX, PlotCanvas.ActualWidth - size.Width)));
            Canvas.SetTop(TooltipBorder, Math.Max(0, Math.Min(point.YScreen - 15, PlotCanvas.ActualHeight - size.Height)));
        }

        private void ClearHoverEffect()
        {
            _hoverRing.Visibility = Visibility.Collapsed;
        }

        private void PlotCanvas_MouseLeave(object sender, MouseEventArgs e)
        {
            if (_selectionManager.IsDrawing)
            {
                BreakOffLasso();
                PlotCanvas.ReleaseMouseCapture();
            }

            ClearHoverEffect();
            TooltipBorder.Visibility = Visibility.Collapsed;
        }

        /// <summary>
        /// Supplies the header lines and the legend of an exported figure; set by the host that shows them on screen.
        /// </summary>
        public Func<PlotExportInfo> ExportInfoProvider { get; set; }

        private const int ExportScale = 3;

        /// <summary>
        /// The figure the image export writes: the header lines above (what the figure was computed on, such as the
        /// cells in the embedding), the plot as drawn, and the legend beside it. Laid out and ready to render; null when
        /// the plot has no size.
        /// </summary>
        public FrameworkElement BuildExportFigure() => BuildExportFigure(drawPlot: true);

        /// <summary>
        /// As <see cref="BuildExportFigure()"/>. Without <paramref name="drawPlot"/> the plot's place is left empty, in its
        /// size: the SVG draws it there from the canvas itself, so no large picture is made to be thrown away.
        /// </summary>
        private FrameworkElement BuildExportFigure(bool drawPlot)
        {
            DrawAtTheSizeShown();
            int width = (int)PlotCanvas.ActualWidth;
            int height = (int)PlotCanvas.ActualHeight;
            if (width <= 0 || height <= 0)
                return null;

            var info = ExportInfoProvider?.Invoke() ?? new PlotExportInfo();

            ImageSource plotPicture = drawPlot
                ? DrawPlotForExport(width, height)
                : new DrawingImage(new GeometryDrawing(Brushes.Transparent, null, new RectangleGeometry(new Rect(0, 0, width, height))));

            var legend = new StackPanel { Margin = new Thickness(12, 8, 12, 8), MinWidth = 120 };
            if (!string.IsNullOrWhiteSpace(info.LegendTitle))
                legend.Children.Add(new TextBlock { Text = info.LegendTitle, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 6) });
            foreach (var entry in info.Legend)
            {
                var line = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 3) };
                line.Children.Add(new Rectangle
                {
                    Width = 12,
                    Height = 12,
                    Fill = new SolidColorBrush(entry.Shown ? entry.Colour : UnselectedGray),
                    Stroke = Brushes.Black,
                    StrokeThickness = 1,
                    Margin = new Thickness(0, 0, 6, 0),
                    VerticalAlignment = VerticalAlignment.Center
                });
                line.Children.Add(new TextBlock
                {
                    Text = entry.Shown ? entry.Label : entry.Label + " (hidden)",
                    Foreground = entry.Shown ? Brushes.Black : Brushes.Gray,
                    VerticalAlignment = VerticalAlignment.Center
                });
                legend.Children.Add(line);
            }

            var header = new StackPanel { Margin = new Thickness(8, 6, 8, 2) };
            foreach (var text in info.HeaderLines.Where(t => !string.IsNullOrWhiteSpace(t)))
                header.Children.Add(new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, FontWeight = FontWeights.SemiBold });

            var figure = new Grid { Background = Brushes.White };
            figure.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            figure.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            figure.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            figure.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var plotImage = new Image { Source = plotPicture, Width = width, Height = height };
            Grid.SetRow(header, 0);
            Grid.SetColumnSpan(header, 2);
            Grid.SetRow(plotImage, 1);
            Grid.SetRow(legend, 1);
            Grid.SetColumn(legend, 1);
            figure.Children.Add(header);
            figure.Children.Add(plotImage);
            figure.Children.Add(legend);

            // The header wraps within the figure's width rather than widening it.
            legend.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            header.MaxWidth = width + legend.DesiredSize.Width;
            figure.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            figure.Arrange(new Rect(figure.DesiredSize));
            figure.UpdateLayout();
            return figure;
        }

        /// <summary>
        /// The plot as drawn, at the export resolution, without the hover tooltip and ring, its numbers written the same on
        /// every machine; the screen keeps its own number format.
        /// </summary>
        private RenderTargetBitmap DrawPlotForExport(int width, int height)
        {
            var bitmap = new RenderTargetBitmap(
                width * ExportScale, height * ExportScale, 96 * ExportScale, 96 * ExportScale, PixelFormats.Pbgra32);
            return WithExportLabels(() => { bitmap.Render(PlotCanvas); return bitmap; });
        }

        /// <summary>Runs <paramref name="write"/> while the canvas shows its labels in their exported form and no tooltip or hover ring.</summary>
        private T WithExportLabels<T>(Func<T> write)
        {
            var previousVisibility = TooltipBorder.Visibility;
            var previousRing = _hoverRing.Visibility;
            TooltipBorder.Visibility = Visibility.Collapsed;
            _hoverRing.Visibility = Visibility.Collapsed;
            var exportedLabels = new List<string>();
            var restoreLabels = ExportLabel.Apply(PlotCanvas, exportedLabels);
            LastExportLabels = exportedLabels;
            try
            {
                return write();
            }
            finally
            {
                restoreLabels();
                TooltipBorder.Visibility = previousVisibility;
                _hoverRing.Visibility = previousRing;
            }
        }

        /// <summary>The numeric labels of the plot as the last exported figure wrote them (for checking what a saved image says).</summary>
        public IReadOnlyList<string> LastExportLabels { get; private set; } = Array.Empty<string>();

        /// <summary>
        /// The image Save Image writes and Copy Image puts on the clipboard: the export figure rendered at the export
        /// resolution. Null when the plot has no size.
        /// </summary>
        public BitmapSource RenderExportImage()
        {
            var figure = BuildExportFigure();
            if (figure == null)
                return null;
            var image = new RenderTargetBitmap(
                (int)Math.Ceiling(figure.ActualWidth * ExportScale), (int)Math.Ceiling(figure.ActualHeight * ExportScale),
                96 * ExportScale, 96 * ExportScale, PixelFormats.Pbgra32);
            image.Render(figure);
            image.Freeze();
            return image;
        }

        /// <summary>
        /// The export figure as SVG: the same header, plot and legend Save Image writes, with the plot drawn as vectors
        /// from the canvas's own elements (numbers in their exported form, without the hover ring). Null when the plot
        /// has no size.
        /// </summary>
        public string BuildExportSvg()
        {
            var figure = BuildExportFigure(drawPlot: false);
            if (figure == null)
                return null;
            var plotImage = ((Panel)figure).Children.OfType<Image>().Single();
            return WithExportLabels(() => PlotSvg.Write(figure, plotImage, PlotCanvas));
        }

        private void MenuSavePlotSvg_Click(object sender, RoutedEventArgs e)
        {
            if (PlotCanvas.ActualWidth <= 0 || PlotCanvas.ActualHeight <= 0)
                return;

            var dlg = new SaveFileDialog
            {
                Filter = "SVG Image|*.svg",
                DefaultExt = ".svg",
                FileName = "plot"
            };
            if (!FilePicker.Show(dlg))
                return;

            try
            {
                var svg = BuildExportSvg();
                if (svg != null)
                    File.WriteAllText(dlg.FileName, svg, new System.Text.UTF8Encoding(false));
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Failed to save the SVG: {ex.Message}", "Save Error",
                    MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private void MenuCopyPlotImage_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var image = RenderExportImage();
                if (image != null)
                    Clipboard.SetImage(image);
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Could not copy the image:\n\n{ex.Message}", "Copy Image",
                    MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private void MenuSavePlotImage_Click(object sender, RoutedEventArgs e)
        {
            if (PlotCanvas.ActualWidth <= 0 || PlotCanvas.ActualHeight <= 0)
                return;

            var dlg = new SaveFileDialog
            {
                Filter = "PNG Image|*.png",
                DefaultExt = ".png",
                FileName = "plot"
            };

            if (!FilePicker.Show(dlg))
                return;

            try
            {
                var image = RenderExportImage();
                if (image == null)
                    return;

                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(image));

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
            // No early return while a redraw runs: the settled size is checked by the timer below, whose redraw has its
            // own guard, so no size change is ever dropped.
            if (_currentData == null)
                return;

            // Determine if this is an initialization resize (from 0x0)
            bool isInitialization = (e.PreviousSize.Width == 0 || e.PreviousSize.Height == 0);

            if (isInitialization && !_isRefreshing)
            {
                _resizeDebounce?.Stop();
                RedrawAfterResize();
                return;
            }

            // Dragging a window edge raises this many times a second, often a pixel at a time: wait until the size has
            // settled, then compare it with the size last drawn (not with the previous event), so many small steps add
            // up to a redraw.
            if (_resizeDebounce == null)
            {
                _resizeDebounce = new System.Windows.Threading.DispatcherTimer(
                    System.Windows.Threading.DispatcherPriority.Normal, Dispatcher)
                {
                    Interval = TimeSpan.FromMilliseconds(100)
                };
                _resizeDebounce.Tick += (_, _) => EndResizeWait();
            }
            _resizeDebounce.Stop();
            _resizeDebounce.Start();
        }

        /// <summary>Ends the wait for a settled size: the plot is drawn again when it was drawn for another size.</summary>
        private void EndResizeWait()
        {
            _resizeDebounce.Stop();
            bool sameAsDrawn = Math.Abs(PlotCanvas.ActualWidth - _drawnSize.Width) <= 2.0
                            && Math.Abs(PlotCanvas.ActualHeight - _drawnSize.Height) <= 2.0;
            if (!sameAsDrawn || _drawSkippedForSize)
                RedrawAfterResize();
        }

        /// <summary>
        /// Before a picture is made of the plot: a change of size still to be laid out, or still in the wait of
        /// <see cref="PlotCanvas_SizeChanged"/>, is drawn now. The picture is cut at the size of the canvas, so a plot
        /// drawn for a wider one would lose its right end, the last tick of the axis first.
        /// </summary>
        private void DrawAtTheSizeShown()
        {
            PlotCanvas.UpdateLayout();
            if (_resizeDebounce?.IsEnabled == true)
                EndResizeWait();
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
            bool embeddingMissing = (_currentOptions.UsePcaView && StoredPca == null) || (umapView && StoredUmap == null);
            if (embeddingMissing && EmbeddingFailure(umapView) == null && RedrawRequested != null)
            {
                RedrawRequested(this, EventArgs.Empty);
                return;
            }
            Redraw();
        }
    }
}
