using ScottPlot;
using SCPBrowser.Services;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace SCPBrowser.Controls
{
    public partial class ProteinHistogramControl : UserControl
    {
        private int _currentCutoff = 800;
        private int _currentUpperCutoff = DataFilterService.NoUpperProteinCutoff;

        // Tooltip and bar tracking data
        private double[] _barPositions;
        private string[] _barLabels;
        private double[] _barValues;
        private ToolTip _barToolTip;

        // Cached data for redraws
        private ProteomicsData _cachedData;
        private Dictionary<string, int> _cachedRawFileToPlateId;
        private Dictionary<int, string> _cachedPlateIdToName;
        private HashSet<string> _excludedRuns = new HashSet<string>();

        // Runs the contaminant-ratio cutoff takes out of the analyses, and that cutoff (1 = none).
        private HashSet<string> _contaminantExcludedRuns = new HashSet<string>();
        private double _contaminantCutoff = 1.0;

        /// <summary>Grey of a bar the analyses leave out because of a cutoff (protein count or contaminant ratio).</summary>
        public static readonly ScottPlot.Color CutoffExcludedGrey = ScottPlot.Color.FromHex("#9ca3af");

        /// <summary>The legend entry and colour of the runs on no plate, as the identification plots name and draw them.</summary>
        public const string NoPlateLabel = "No plate";
        public static readonly ScottPlot.Color NoPlateColour = new(PlotColors.NoPlate.R, PlotColors.NoPlate.G, PlotColors.NoPlate.B);

        // Events
        public event EventHandler<string> RunExcludeRequested;
        public event EventHandler<string> RunRestoreRequested;
        public event EventHandler ClearExclusionsRequested;

        // Plate color map from PlateFilterControl (plate ID -> WPF Color)
        private Dictionary<int, System.Windows.Media.Color> _plateColorMap;

        public ProteinHistogramControl()
        {
            InitializeComponent();

            _barToolTip = new ToolTip { IsOpen = false };
            ProteinChart.ToolTip = _barToolTip;
            ProteinChart.MouseMove += ProteinChart_MouseMove;
            ProteinChart.MouseLeave += ProteinChart_MouseLeave;
            ProteinChart.MouseRightButtonUp += ProteinChart_MouseRightButtonUp;
        }

        public void SetExcludedRuns(HashSet<string> excludedRuns)
        {
            _excludedRuns = excludedRuns ?? new HashSet<string>();
            ClearExclusionsButton.Visibility = _excludedRuns.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        /// <summary>
        /// The runs the contaminant-ratio cutoff takes out of the analyses, and the cutoff itself. Their bars are drawn
        /// grey and their tooltips give the run's ratio against the cutoff. The set is copied: the filter refills its own.
        /// Takes effect at the next <see cref="UpdateChart"/>.
        /// </summary>
        public void SetContaminantExclusions(IEnumerable<string> runs, double cutoff)
        {
            _contaminantExcludedRuns = runs == null ? new HashSet<string>() : new HashSet<string>(runs);
            _contaminantCutoff = cutoff;
        }

        /// <summary>
        /// Sets the plate color map from PlateFilterControl (single source of truth)
        /// </summary>
        public void SetPlateColorMap(Dictionary<int, System.Windows.Media.Color> colorMap)
        {
            _plateColorMap = colorMap;
        }

        /// <summary>
        /// What the per-run bar chart shows: one bar per run; grey (left out) when excluded by hand or outside the
        /// protein-group range; each run's plate as the legend names it; the plate colours. Reads only.
        /// </summary>
        public Models.ViewState DescribeState(string view)
        {
            var inv = System.Globalization.CultureInfo.InvariantCulture;
            var state = new Models.ViewState { View = view, HasData = _cachedData != null };
            state.Facts["proteinCutoff"] = _currentCutoff.ToString(inv);
            state.Facts["upperProteinCutoff"] = _currentUpperCutoff.ToString(inv);
            if (_cachedData == null)
                return state;

            var counts = _cachedData.ProteinCountPerFile;
            state.RunsShown = Models.ViewState.Sorted(counts.Keys);
            var outside = counts
                .Where(kv => kv.Value < _currentCutoff || (_currentUpperCutoff < DataFilterService.NoUpperProteinCutoff && kv.Value > _currentUpperCutoff))
                .Select(kv => kv.Key);
            state.RunSets["outsideProteinRange"] = Models.ViewState.Sorted(outside);
            state.RunSets["excludedByHand"] = Models.ViewState.Sorted(_excludedRuns);
            state.RunSets["contaminantRatio"] = Models.ViewState.Sorted(_contaminantExcludedRuns);
            // Every run drawn grey: outside the protein range, excluded by hand, or over the contaminant-ratio cutoff.
            state.RunsExcluded = Models.ViewState.Sorted(outside
                .Concat(_excludedRuns.Where(counts.ContainsKey))
                .Concat(_contaminantExcludedRuns.Where(counts.ContainsKey)));
            state.DataVersion = Models.ViewState.Fingerprint(_cachedData);
            state.ColourMapHash = Models.ViewState.ColourHash(_plateColorMap, _cachedPlateIdToName);

            if (_cachedRawFileToPlateId != null)
                foreach (string run in counts.Keys)
                    if (_cachedRawFileToPlateId.TryGetValue(run, out int plateId))
                        state.PlateOfRun[run] = _cachedPlateIdToName != null && _cachedPlateIdToName.TryGetValue(plateId, out string name)
                            ? name : $"Plate {plateId}";
            return state;
        }

        private ScottPlot.Color ToScottPlotColor(int plateId)
        {
            if (_plateColorMap != null && _plateColorMap.TryGetValue(plateId, out var c))
                return new ScottPlot.Color(c.R, c.G, c.B);
            return ScottPlot.Color.FromHex("#2563eb");
        }

        /// <summary>
        /// The bar the mouse is on, or null. The plot is drawn in device pixels and WPF gives the mouse position in units
        /// of 1/96 inch, which are the same only at a display scale of 100%: the chart's own conversion is used.
        /// </summary>
        private int? BarUnder(MouseEventArgs e)
        {
            if (_barPositions == null || _barLabels == null || _barValues == null)
                return null;

            Coordinates coords = ProteinChart.Plot.GetCoordinates(ProteinChart.GetPlotPixelPosition(e));
            int barIndex = (int)Math.Round(coords.X);
            return barIndex >= 0 && barIndex < _barLabels.Length && coords.Y >= 0 ? barIndex : null;
        }

        private void ProteinChart_MouseMove(object sender, MouseEventArgs e)
        {
            if (BarUnder(e) is int barIndex)
            {
                _barToolTip.Content = DescribeBar(barIndex);
                _barToolTip.IsOpen = true;
            }
            else
            {
                _barToolTip.IsOpen = false;
            }
        }

        /// <summary>The tooltip of a bar: the run, its protein count and, when the analyses leave it out, why.</summary>
        public string DescribeBar(int barIndex)
        {
            string run = _barLabels[barIndex];
            string status = "";
            if (_excludedRuns.Contains(run))
                status = " [EXCLUDED]";
            else if (_barValues[barIndex] < _currentCutoff)
                status = " [below min]";
            else if (_barValues[barIndex] > _currentUpperCutoff)
                status = " [above max]";

            string text = $"{run}\nProteins: {_barValues[barIndex]:N0}{status}";
            if (status.Length == 0 && _contaminantExcludedRuns.Contains(run))
            {
                double? ratio = _cachedData != null && _cachedData.TargetProteinRatioPerFile.TryGetValue(run, out double r) ? r : null;
                var (shownRatio, shownCutoff) = DistinguishablePair(ratio ?? double.NaN, _contaminantCutoff);
                text += ratio.HasValue
                    ? $"\nLeft out of the analyses: contaminant ratio {shownRatio} is above the cutoff {shownCutoff}"
                    : $"\nLeft out of the analyses by the contaminant ratio cutoff {shownCutoff}";
            }
            return text;
        }

        /// <summary>
        /// The ratio and the cutoff with as few decimals as keep them apart (2 to 6), so the text never reads as a ratio
        /// equal to or below the cutoff it exceeds.
        /// </summary>
        private static (string Ratio, string Cutoff) DistinguishablePair(double ratio, double cutoff)
        {
            var culture = System.Globalization.CultureInfo.CurrentCulture;
            for (int decimals = 2; decimals <= 6; decimals++)
            {
                string format = "0." + new string('0', decimals);
                if (double.IsNaN(ratio) || Math.Round(ratio, decimals) > Math.Round(cutoff, decimals))
                    return (ratio.ToString(format, culture), cutoff.ToString(format, culture));
            }
            return (ratio.ToString("R", culture), cutoff.ToString("R", culture));
        }

        private void ProteinChart_MouseLeave(object sender, MouseEventArgs e)
        {
            _barToolTip.IsOpen = false;
        }

        private void ProteinChart_MouseRightButtonUp(object sender, MouseButtonEventArgs e)
        {
            if (BarUnder(e) is not int barIndex)
                return;

            string rawFileName = _barLabels[barIndex];
            bool isExcluded = _excludedRuns.Contains(rawFileName);

            var menu = new ContextMenu();

            if (isExcluded)
            {
                var restoreItem = new MenuItem { Header = $"Restore \"{LiteralText.Escape(rawFileName)}\"" };
                restoreItem.Click += (s, args) => RunRestoreRequested?.Invoke(this, rawFileName);
                menu.Items.Add(restoreItem);
            }
            else
            {
                var excludeItem = new MenuItem { Header = $"Exclude \"{LiteralText.Escape(rawFileName)}\"" };
                excludeItem.Click += (s, args) => RunExcludeRequested?.Invoke(this, rawFileName);
                menu.Items.Add(excludeItem);
            }

            menu.IsOpen = true;
            e.Handled = true;
        }

        private void ResetViewButton_Click(object sender, RoutedEventArgs e)
        {
            ProteinChart.Plot.Axes.AutoScale();
            ProteinChart.Refresh();
        }

        private void ClearExclusionsButton_Click(object sender, RoutedEventArgs e)
        {
            // Excluding bad cells one at a time from this histogram is the QC step, so a mis-click here can cost an
            // hour of work. Nothing restores the individual exclusions afterwards.
            if (ClearExclusionsEventArgs.Ask(ExclusionReasons?.Invoke(), _excludedRuns.Count) is { } answer)
                ClearExclusionsRequested?.Invoke(this, answer);
        }

        /// <summary>The project's excluded runs with the reason recorded for each. Set by the host.</summary>
        public Func<IReadOnlyDictionary<string, string>?>? ExclusionReasons { get; set; }

        /// <summary>
        /// Bars up to this many get their run name as a tick label. Past it the rotated names overlap into a band no one
        /// can read, and laying them out is most of the cost of a redraw; the tooltip still names every bar.
        /// </summary>
        public const int MaxLabelledBars = 80;

        // The plot as last built. A cutoff move, or a new filter pass over the same runs and counts, updates these in
        // place (line positions, shaded areas, bar colours, legend) instead of building the plot again.
        private ScottPlot.Plottables.BarPlot _barPlot;
        private ScottPlot.Plottables.Rectangle _lowerOverlay;
        private ScottPlot.Plottables.Rectangle _upperOverlay;
        private ScottPlot.Plottables.HorizontalLine _lowerLine;
        private ScottPlot.Plottables.HorizontalLine _upperLine;
        private (ScottPlot.Color Color, float Width)[] _barOutlines;

        public void UpdateChart(ProteomicsData data, int cutoff = 800, Dictionary<string, int> rawFileToPlateId = null, Dictionary<int, string> plateIdToName = null, int upperCutoff = 99999)
        {
            bool inPlace = CanUpdateInPlace(data, rawFileToPlateId, plateIdToName, upperCutoff);

            _currentCutoff = cutoff;
            _currentUpperCutoff = upperCutoff;
            _cachedData = data;
            _cachedRawFileToPlateId = rawFileToPlateId;
            _cachedPlateIdToName = plateIdToName;

            if (inPlace)
            {
                _lowerOverlay.Y2 = cutoff;
                _lowerLine.Position = cutoff;
                if (_upperLine != null)
                {
                    _upperOverlay.Y1 = upperCutoff;
                    _upperLine.Position = upperCutoff;
                }
                ColourBars(rawFileToPlateId, cutoff, upperCutoff);
                BuildPlateLegend(rawFileToPlateId, plateIdToName);
                // Fit the axes again, as a full build does, so a cutoff moved beyond the drawn range stays in view.
                ProteinChart.Plot.Axes.Margins(bottom: 0);
                ProteinChart.Refresh();
                return;
            }

            EmptyPlot();
            _barPlot = null;
            _lowerOverlay = _upperOverlay = null;
            _lowerLine = _upperLine = null;

            if (data == null || data.ProteinCountPerFile.Count == 0)
            {
                _barPositions = null;
                _barLabels = null;
                _barValues = null;
                ProteinChart.Plot.Axes.Left.Label.Text = "Number of Protein Groups";
                ProteinChart.Plot.Axes.Bottom.Label.Text = "Raw File";
                ProteinChart.Refresh();
                return;
            }

            var sortedData = data.ProteinCountPerFile
                .OrderByDescending(kvp => kvp.Value)
                .ToList();

            _barPositions = Enumerable.Range(0, sortedData.Count).Select(i => (double)i).ToArray();
            _barValues = sortedData.Select(kvp => (double)kvp.Value).ToArray();
            _barLabels = sortedData.Select(kvp => kvp.Key).ToArray();

            // Draw bars
            double xMin = -0.5;
            double xMax = _barPositions.Length - 0.5;

            // Draw yellow overlay rectangle (below lower cutoff region)
            _lowerOverlay = ProteinChart.Plot.Add.Rectangle(xMin, xMax, 0, cutoff);
            _lowerOverlay.FillColor = ScottPlot.Color.FromHex("#fef9c3").WithAlpha(0.3);
            _lowerOverlay.LineWidth = 0;

            // Draw red overlay rectangle (above upper cutoff region)
            if (upperCutoff < DataFilterService.NoUpperProteinCutoff)
            {
                double maxValue = _barValues.Max();
                _upperOverlay = ProteinChart.Plot.Add.Rectangle(xMin, xMax, upperCutoff, maxValue * 1.1);
                _upperOverlay.FillColor = ScottPlot.Color.FromHex("#fee2e2").WithAlpha(0.3);
                _upperOverlay.LineWidth = 0;
            }

            _barPlot = ProteinChart.Plot.Add.Bars(_barPositions, _barValues);
            _barOutlines = _barPlot.Bars.Select(b => (b.LineColor, b.LineWidth)).ToArray();
            ColourBars(rawFileToPlateId, cutoff, upperCutoff);

            // Draw lower cutoff line (dashed, amber)
            _lowerLine = ProteinChart.Plot.Add.HorizontalLine(cutoff);
            _lowerLine.Color = ScottPlot.Color.FromHex("#b45309");
            _lowerLine.LineWidth = 2;
            _lowerLine.LinePattern = LinePattern.Dashed;

            // Draw upper cutoff line (dashed, red)
            if (upperCutoff < DataFilterService.NoUpperProteinCutoff)
            {
                _upperLine = ProteinChart.Plot.Add.HorizontalLine(upperCutoff);
                _upperLine.Color = ScottPlot.Color.FromHex("#dc2626");
                _upperLine.LineWidth = 2;
                _upperLine.LinePattern = LinePattern.Dashed;
            }

            BuildPlateLegend(rawFileToPlateId, plateIdToName);

            // Configure axes: run names under the bars only while they can be read (see MaxLabelledBars).
            bool labelled = _barPositions.Length <= MaxLabelledBars;
            ProteinChart.Plot.Axes.Bottom.TickGenerator = new ScottPlot.TickGenerators.NumericManual(labelled
                ? _barPositions.Select((pos, idx) => new Tick(pos, _barLabels[idx])).ToArray()
                : Array.Empty<Tick>());

            ProteinChart.Plot.Axes.Bottom.TickLabelStyle.Rotation = 45;
            ProteinChart.Plot.Axes.Bottom.TickLabelStyle.Alignment = Alignment.MiddleLeft;

            ProteinChart.Plot.Axes.Left.Label.Text = "Number of Protein Groups";
            ProteinChart.Plot.Axes.Bottom.Label.Text = labelled
                ? "Raw File"
                : $"Raw File ({_barPositions.Length} runs; hover a bar for its name)";

            ProteinChart.Plot.Axes.Margins(bottom: 0);

            ProteinChart.Refresh();
        }

        /// <summary>
        /// True when the plot already shows these bars: the same runs with the same protein counts, the same plate maps,
        /// and an upper cutoff line when one is asked for. Then only the cutoffs, colours and legend need updating.
        /// </summary>
        private bool CanUpdateInPlace(ProteomicsData data, Dictionary<string, int> rawFileToPlateId,
            Dictionary<int, string> plateIdToName, int upperCutoff)
        {
            if (_barPlot == null || data == null || _barLabels == null
                || !ReferenceEquals(rawFileToPlateId, _cachedRawFileToPlateId)
                || !ReferenceEquals(plateIdToName, _cachedPlateIdToName)
                || (upperCutoff < DataFilterService.NoUpperProteinCutoff) != (_upperLine != null)
                || data.ProteinCountPerFile.Count != _barLabels.Length)
                return false;
            for (int i = 0; i < _barLabels.Length; i++)
                if (!data.ProteinCountPerFile.TryGetValue(_barLabels[i], out int count) || count != _barValues[i])
                    return false;
            return true;
        }

        /// <summary>The plates of the bars drawn: the data is already filtered by the plate bar, so an unticked plate has no bar and no legend entry.</summary>
        private void BuildPlateLegend(Dictionary<string, int> rawFileToPlateId, Dictionary<int, string> plateIdToName)
        {
            var uniquePlateIds = new HashSet<int>();
            bool runsWithoutPlate = false;
            if (rawFileToPlateId != null)
            {
                foreach (var run in _barLabels)
                {
                    if (rawFileToPlateId.TryGetValue(run, out int id))
                        uniquePlateIds.Add(id);
                    else
                        runsWithoutPlate = true;
                }
            }

            ProteinChart.Plot.Legend.ManualItems.Clear();
            if (plateIdToName == null || (uniquePlateIds.Count == 0 && !runsWithoutPlate))
                return;

            foreach (var plateId in uniquePlateIds.OrderBy(id => id))
            {
                string plateName = plateIdToName.TryGetValue(plateId, out string name) ? name : $"Plate {plateId}";

                ProteinChart.Plot.Legend.ManualItems.Add(new LegendItem
                {
                    LabelText = plateName,
                    FillColor = ToScottPlotColor(plateId)
                });
            }
            if (runsWithoutPlate)
                ProteinChart.Plot.Legend.ManualItems.Add(new LegendItem { LabelText = NoPlateLabel, FillColor = NoPlateColour });

            ProteinChart.Plot.Legend.IsVisible = true;
            ProteinChart.Plot.Legend.Alignment = Alignment.UpperRight;
        }

        private void ColourBars(Dictionary<string, int> rawFileToPlateId, int cutoff, int upperCutoff)
        {
            var barPlot = _barPlot;

            for (int i = 0; i < barPlot.Bars.Count; i++)
            {
                string rawFileName = _barLabels[i];
                barPlot.Bars[i].LineColor = _barOutlines[i].Color;
                barPlot.Bars[i].LineWidth = _barOutlines[i].Width;

                if (_excludedRuns.Contains(rawFileName))
                {
                    // Manually excluded: dark gray with low opacity
                    barPlot.Bars[i].FillColor = ScottPlot.Color.FromHex("#6b7280").WithAlpha(0.4);
                    barPlot.Bars[i].LineColor = ScottPlot.Color.FromHex("#374151");
                    barPlot.Bars[i].LineWidth = 1.5f;
                }
                else if (_barValues[i] < cutoff)
                {
                    barPlot.Bars[i].FillColor = CutoffExcludedGrey;
                }
                else if (_barValues[i] > upperCutoff)
                {
                    barPlot.Bars[i].FillColor = ScottPlot.Color.FromHex("#f87171");
                }
                else if (_contaminantExcludedRuns.Contains(rawFileName))
                {
                    // Left out by the contaminant-ratio cutoff, as the Explorer greys it.
                    barPlot.Bars[i].FillColor = CutoffExcludedGrey;
                }
                else
                {
                    barPlot.Bars[i].FillColor = rawFileToPlateId == null ? ScottPlot.Color.FromHex("#2563eb")
                        : rawFileToPlateId.TryGetValue(rawFileName, out int plateId) ? ToScottPlotColor(plateId)
                        : NoPlateColour;
                }
            }
        }

        public void Clear()
        {
            _barPositions = null;
            _barLabels = null;
            _barValues = null;
            _cachedData = null;
            _cachedRawFileToPlateId = null;
            _cachedPlateIdToName = null;
            _barPlot = null;
            _lowerOverlay = _upperOverlay = null;
            _lowerLine = _upperLine = null;
            _excludedRuns = new HashSet<string>();
            _contaminantExcludedRuns = new HashSet<string>();
            _contaminantCutoff = 1.0;
            ClearExclusionsButton.Visibility = Visibility.Collapsed;
            EmptyPlot();
            ProteinChart.Refresh();
        }

        /// <summary>Takes everything drawn from the data off the plot: the bars and lines, and the plate and run names Plot.Clear leaves.</summary>
        private void EmptyPlot()
        {
            ProteinChart.Plot.Clear();
            ProteinChart.Plot.Legend.ManualItems.Clear();
            ProteinChart.Plot.Legend.IsVisible = false;
            ProteinChart.Plot.Axes.Bottom.TickGenerator = new ScottPlot.TickGenerators.NumericManual(Array.Empty<Tick>());
        }

        /// <summary>Whether the analyses leave this run out, as its bar shows: excluded, outside the protein cutoffs, or over the contaminant-ratio cutoff.</summary>
        public bool IsLeftOut(string run, int proteinGroups) =>
            _excludedRuns.Contains(run) || proteinGroups < _currentCutoff || proteinGroups > _currentUpperCutoff || _contaminantExcludedRuns.Contains(run);
    }
}
