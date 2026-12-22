// IdentificationsPanel.xaml.cs
// Identifications per run as a box plot, grouped by plate or by biological condition.
// Location: SCPBrowser/Controls/IdentificationsPanel.xaml.cs

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32;
using SCPBrowser.Controls;
using SCPBrowser.Models;
using SCPBrowser.Services;

namespace SCPBrowser
{
    public enum IdentificationGrouping
    {
        Plate,
        Condition
    }

    /// <summary>
    /// The negative-control view of the plot: which runs are blanks, which blanks are left out of the background
    /// estimate, and each run's counts after background removal.
    /// </summary>
    public sealed class NegativeControlOverlay
    {
        public IReadOnlySet<string> BlankRuns { get; init; } = new HashSet<string>();
        public IReadOnlySet<string> LeftOutBlanks { get; init; } = new HashSet<string>();

        /// <summary>Per-run counts after removal; null when no removal is set.</summary>
        public IReadOnlyDictionary<string, RunRemovalSummary>? Removal { get; init; }
    }

    public partial class IdentificationsPanel : UserControl
    {
        /// <summary>
        /// Colors for conditions the Explorer has no color for (it colors only conditions among the runs it shows).
        /// Starts with the colors of the owner's reference figure.
        /// </summary>
        private static readonly Color[] FallbackConditionPalette =
        {
            Color.FromRgb(0x3B, 0x7D, 0xD8), // blue
            Color.FromRgb(0xE0, 0x66, 0x3A), // orange-red
            Color.FromRgb(0x34, 0xA7, 0x7A), // green
            Color.FromRgb(0x8D, 0x6C, 0xC4), // violet
            Color.FromRgb(0xC9, 0x96, 0x1A), // ochre
            Color.FromRgb(0x2F, 0x9F, 0xB3), // teal
            Color.FromRgb(0xC8, 0x54, 0x7E), // rose
            Color.FromRgb(0x6F, 0x7E, 0x8E)  // slate
        };

        private IdentificationGrouping _grouping = IdentificationGrouping.Plate;
        private IReadOnlyList<RawFileInfo> _rawFiles = Array.Empty<RawFileInfo>();
        private IReadOnlyList<PlateInfo> _plates = Array.Empty<PlateInfo>();
        private ProteomicsData? _data;
        private IReadOnlySet<string> _excludedRuns = new HashSet<string>();
        private NegativeControlOverlay? _negativeControls;
        private List<ResolvedRun> _plottedRuns = new();
        private bool _isGeneMatrix;
        private int _lastNotLoaded, _lastNotShown;
        private string _lastNotShownReason = string.Empty;

        /// <summary>
        /// A database run with the value plotted for it. Raw is the count as loaded and Kept the count after background
        /// removal (null without removal); Value is the one plotted.
        /// </summary>
        private sealed record ResolvedRun(RawFileInfo File, int Value, bool IsExcluded, bool HasNoIdentifications,
            int Raw = 0, int? Kept = null, bool IsBlank = false, bool IsLeftOutBlank = false);

        public IdentificationsPanel()
        {
            InitializeComponent();
            Plot.CategoryClicked += (s, key) => CategoryClicked?.Invoke(this, key);
            Plot.RunClicked += (s, run) => RunClicked?.Invoke(this, run);
            Bars.BarClicked += (s, e) => BarClicked?.Invoke(this, e);
            Plot.ContextMenu = BuildSaveMenu();
            Bars.ContextMenu = BuildSaveMenu();
            Plot.Style = BoxPlotStyleStore.Current;
            // One style for both tabs: a change made in either popover redraws both plots. The store is static, so the
            // panel listens only while it is loaded: a closed window's panel is not kept alive by it.
            Loaded += Panel_Loaded;
            Unloaded += Panel_Unloaded;
            ApplyGrouping();
            SyncStyleControls();
        }

        /// <summary>
        /// Height inside the axes the plot never goes below: enough to read the boxes and to fit the y-axis title
        /// unabbreviated. A host shorter than that takes the room from its other panels, then scrolls.
        /// </summary>
        public const double MinimumPlotArea = 220;

        /// <summary>Panel height (toolbar, plot, footnote) that leaves the plot the given plot area at the current width.</summary>
        public double MinimumHeight(double plotArea = MinimumPlotArea) =>
            Toolbar.ActualHeight + Toolbar.Margin.Top + Toolbar.Margin.Bottom
            + Plot.HeightForPlotArea(plotArea)
            + CaptionText.ActualHeight + CaptionText.Margin.Top + CaptionText.Margin.Bottom;

        /// <summary>Raised with the category key (plate id, or condition name) when a box is clicked.</summary>
        public event EventHandler<string>? CategoryClicked;

        /// <summary>Raised with the run name when a dot is clicked.</summary>
        public event EventHandler<string>? RunClicked;

        /// <summary>Raised when a bar is clicked, with the part clicked (removed on top, or kept), to list its proteins.</summary>
        public event EventHandler<RunBarClickedEventArgs>? BarClicked;

        /// <summary>True while the panel shows a bar per run instead of the box plot.</summary>
        private bool ShowingBars => BarChartRadio.IsChecked == true;

        public IdentificationGrouping Grouping
        {
            get => _grouping;
            set
            {
                _grouping = value;
                ApplyGrouping();
                Rebuild();
            }
        }

        /// <summary>
        /// Plate colors by plate id, read at every rebuild. They must come from PlateFilterControl, the single source
        /// of plate colors (persisted as PlateColors); a plate missing from it gets that control's default for its
        /// position, which is what PlateFilterControl itself would assign.
        /// </summary>
        public Func<IReadOnlyDictionary<int, Color>?>? PlateColorSource { get; set; }

        /// <summary>Condition colors by name, from the Explorer's condition legend (persisted as BioConditionColors).</summary>
        public Func<IReadOnlyDictionary<string, Color>?>? ConditionColorSource { get; set; }

        /// <summary>Plate id (Plate grouping) or condition name (Condition grouping) to highlight; null shows all alike.</summary>
        public string? HighlightedKey
        {
            get => Plot.HighlightedKey;
            set
            {
                Plot.HighlightedKey = value;
                Bars.HighlightedKey = value;
            }
        }

        /// <summary>
        /// Plots one dot per database run. Values come from the data as loaded for the Explorer, not from
        /// raw_files.protein_count/peptide_count, which are written once at import and can predate the FDR filter.
        /// </summary>
        /// <param name="rawFiles">Every run in the project database, with its plate and condition.</param>
        /// <param name="plates">The project's plates, in the order the plate list shows them.</param>
        /// <param name="data">The data as loaded for the Explorer; null while it is still loading.</param>
        /// <param name="excludedRuns">Runs the user excluded by hand (the excluded_runs table).</param>
        public void SetData(IReadOnlyList<RawFileInfo> rawFiles, IReadOnlyList<PlateInfo> plates, ProteomicsData? data,
            IReadOnlySet<string> excludedRuns)
        {
            _rawFiles = rawFiles ?? Array.Empty<RawFileInfo>();
            _plates = plates ?? Array.Empty<PlateInfo>();
            _data = data;
            _excludedRuns = excludedRuns ?? new HashSet<string>();

            // A gene matrix has no peptide dimension, so there is nothing to switch to.
            _isGeneMatrix = data?.IsGeneMatrix == true;
            MetricSwitch.Visibility = _isGeneMatrix ? Visibility.Collapsed : Visibility.Visible;
            Rebuild();
        }

        private bool UsePeptides => !_isGeneMatrix && PeptidesRadio.IsChecked == true;

        /// <summary>
        /// Marks the blank runs (hollow when left out of the background estimate) and gives each run its counts after
        /// background removal, shown with the Raw / After removal switch. Null clears the view.
        /// </summary>
        /// <param name="rebuild">False when the caller sets the data right after, which draws the plot once.</param>
        /// <param name="preferAfterRemoval">
        /// Open on the counts after removal (the removal is applied to the analyses), unless the user has picked a view.
        /// </param>
        public void SetNegativeControls(NegativeControlOverlay? overlay, bool rebuild = true, bool preferAfterRemoval = false)
        {
            _negativeControls = overlay;
            bool hasRemoval = overlay?.Removal != null;
            RemovalSwitch.Visibility = hasRemoval && !ShowingBars ? Visibility.Visible : Visibility.Collapsed;
            _settingRemovalView = true;
            try
            {
                if (!hasRemoval)
                    RawValuesRadio.IsChecked = true;
                else if (!_userPickedRemovalView)
                {
                    if (preferAfterRemoval)
                        AfterRemovalRadio.IsChecked = true;
                    else
                        RawValuesRadio.IsChecked = true;
                }
            }
            finally
            {
                _settingRemovalView = false;
            }
            if (rebuild)
                Rebuild();
        }

        // Set once the user clicks Raw or After removal; from then on the view is theirs, while the project is open.
        private bool _userPickedRemovalView;
        private bool _settingRemovalView;

        /// <summary>Forgets the user's Raw or After removal choice: the next project opens on the counts its analyses use.</summary>
        public void ResetForProjectSwitch() => _userPickedRemovalView = false;

        private bool ShowAfterRemoval => _negativeControls?.Removal != null && AfterRemovalRadio.IsChecked == true;

        private void RemovalRadio_Checked(object sender, RoutedEventArgs e)
        {
            if (_settingRemovalView)
                return;
            _userPickedRemovalView = true;
            Rebuild();
        }

        private void ChartKind_Checked(object sender, RoutedEventArgs e)
        {
            if (Plot == null || Bars == null)
                return;
            Plot.Visibility = ShowingBars ? Visibility.Collapsed : Visibility.Visible;
            Bars.Visibility = ShowingBars ? Visibility.Visible : Visibility.Collapsed;
            Rebuild();
        }

        private void ApplyGrouping()
        {
            if (SplitByPlateCheckBox == null)
                return;
            var conditionOnly = _grouping == IdentificationGrouping.Condition ? Visibility.Visible : Visibility.Collapsed;
            SplitByPlateCheckBox.Visibility = conditionOnly;
            PlateColorsCheckBox.Visibility = conditionOnly;
            ApplyStyle();
        }

        private void MetricRadio_Checked(object sender, RoutedEventArgs e)
        {
            Rebuild();
            SyncStyleControls(); // the y-axis label field edits the label of the metric now shown
        }

        private void PlotOption_Changed(object sender, RoutedEventArgs e)
        {
            // Split boxes are plate boxes, so they are always in plate colors.
            if (PlateColorsCheckBox != null && SplitByPlateCheckBox != null)
                PlateColorsCheckBox.IsEnabled = SplitByPlateCheckBox.IsChecked != true;
            Rebuild();
        }

        // ------------------------------------------------------------------------------------------------------------
        // Building the plot
        // ------------------------------------------------------------------------------------------------------------

        private void Rebuild()
        {
            if (Plot == null)
                return;

            ApplyStyle();
            Plot.ValueUnit = _isGeneMatrix ? "genes" : UsePeptides ? "peptides" : "protein groups";

            if (_data == null)
            {
                _plottedRuns = new List<ResolvedRun>();
                Plot.EmptyMessage = "Identifications per run appear when the project data is loaded.";
                Plot.Legend = Array.Empty<BoxPlotLegendEntry>();
                Plot.Categories = Array.Empty<BoxPlotCategory>();
                Bars.EmptyMessage = Plot.EmptyMessage;
                Bars.Groups = Array.Empty<RunBarGroup>();
                CaptionText.Text = string.Empty;
                return;
            }

            var (runs, notLoaded) = ResolveRuns(_data, UsePeptides);
            var plateIndex = _plates.Select((p, i) => (p.PlateId, i)).ToDictionary(t => t.PlateId, t => t.i);
            var plateNames = _plates.ToDictionary(p => p.PlateId, p => p.PlateName);
            var plateColors = PlateColorSource?.Invoke();

            Color PlateColor(int plateId)
            {
                if (plateColors != null && plateColors.TryGetValue(plateId, out var chosen))
                    return PlotColors.Ink(chosen);
                int i = plateIndex.TryGetValue(plateId, out var index) ? index : 0;
                return PlotColors.Ink(PlateFilterControl.PlateColorPalette[i % PlateFilterControl.PlateColorPalette.Length]);
            }

            string PlateName(int? plateId) =>
                plateId.HasValue && plateNames.TryGetValue(plateId.Value, out var name) ? name : "No plate";

            BoxPlotRun ToDot(ResolvedRun run, Color color, string detail, bool leftOutOfBox = false) => new()
            {
                RunName = run.File.RawFileName,
                Value = run.Value,
                Color = color,
                IsExcluded = run.IsExcluded,
                Detail = detail,
                IsHollow = run.IsLeftOutBlank,
                IsLeftOutOfBox = leftOutOfBox,
                ValueText = run.Kept.HasValue
                    ? $"{run.Kept.Value.ToString("N0", CultureInfo.CurrentCulture)} / {run.Raw.ToString("N0", CultureInfo.CurrentCulture)}"
                    : null,
                Note = run.IsLeftOutBlank ? "blank left out of the estimate (click to use it)"
                    : run.IsBlank ? "blank used for the estimate (click to leave it out)"
                    : null
            };

            var categories = new List<BoxPlotCategory>();
            var legend = new List<BoxPlotLegendEntry>();
            int notShown;
            string notShownReason;

            if (_grouping == IdentificationGrouping.Plate)
            {
                var placed = runs.Where(r => r.File.PlateId.HasValue && plateIndex.ContainsKey(r.File.PlateId.Value)).ToList();
                notShown = runs.Count - placed.Count;
                notShownReason = "without a plate";
                _plottedRuns = placed;

                foreach (var plate in _plates)
                {
                    var color = PlateColor(plate.PlateId);
                    // A plate's box describes its cells: its blank runs are drawn but kept out of the box and n.
                    var plateRuns = placed.Where(r => r.File.PlateId == plate.PlateId)
                        .Select(r => ToDot(r, color, r.File.BiologicalCondition ?? string.Empty, leftOutOfBox: r.IsBlank))
                        .ToList();
                    categories.Add(new BoxPlotCategory
                    {
                        Key = plate.PlateId.ToString(CultureInfo.InvariantCulture),
                        Label = plate.PlateName,
                        Boxes = new[] { new BoxPlotBox { Label = plate.PlateName, Color = color, Runs = plateRuns } }
                    });
                }
            }
            else
            {
                var labelled = runs.Where(r => !string.IsNullOrEmpty(r.File.BiologicalCondition)).ToList();
                notShown = runs.Count - labelled.Count;
                notShownReason = "without a biological condition";
                _plottedRuns = labelled;

                var conditionColors = ConditionColorSource?.Invoke();
                var conditions = labelled.Select(r => r.File.BiologicalCondition!)
                    .Distinct()
                    .OrderBy(c => c, StringComparer.OrdinalIgnoreCase)
                    .ToList();
                // With every run on one plate, plate colors and a split by plate say nothing, so the options go away
                // and the conditions keep their own colors.
                var platesShown = labelled.Select(r => r.File.PlateId).Distinct().ToList();
                bool severalPlates = platesShown.Count > 1;
                var plateOptions = severalPlates ? Visibility.Visible : Visibility.Collapsed;
                PlateColorsCheckBox.Visibility = plateOptions;
                SplitByPlateCheckBox.Visibility = plateOptions;
                bool split = severalPlates && SplitByPlateCheckBox.IsChecked == true;
                // One color system per view: with runs in plate colors the condition boxes are neutral, because a
                // condition color next to plate-colored dots reads as a plate (a red box of Plate 10 runs when red
                // is Plate 8). Without plate colors, box and dots take the condition's Explorer color.
                bool plateColored = severalPlates && (split || PlateColorsCheckBox.IsChecked == true);

                for (int i = 0; i < conditions.Count; i++)
                {
                    string condition = conditions[i];
                    var conditionRuns = labelled.Where(r => r.File.BiologicalCondition == condition).ToList();

                    // In plate-list order, so split boxes and the legend follow the plate list.
                    var byPlate = conditionRuns
                        .GroupBy(r => r.File.PlateId)
                        .OrderBy(g => g.Key.HasValue && plateIndex.TryGetValue(g.Key.Value, out var pi) ? pi : int.MaxValue)
                        .ToList();

                    IReadOnlyList<BoxPlotBox> boxes;
                    if (split)
                    {
                        boxes = byPlate.Select(g =>
                        {
                            var color = g.Key.HasValue ? PlateColor(g.Key.Value) : PlotColors.NoPlate;
                            return new BoxPlotBox
                            {
                                Label = PlateName(g.Key),
                                Color = color,
                                Runs = g.Select(r => ToDot(r, color, PlateName(g.Key))).ToList()
                            };
                        }).ToList();
                    }
                    else
                    {
                        var conditionColor = conditionColors != null && conditionColors.TryGetValue(condition, out var chosen)
                            ? PlotColors.Ink(chosen)
                            : FallbackConditionPalette[i % FallbackConditionPalette.Length];
                        boxes = new[]
                        {
                            new BoxPlotBox
                            {
                                Label = condition,
                                Color = plateColored ? PlotColors.NeutralBox : conditionColor,
                                FillScale = plateColored ? 0.55 : 1.0,
                                Runs = byPlate.SelectMany(g =>
                                {
                                    var color = !plateColored ? conditionColor
                                        : g.Key.HasValue ? PlateColor(g.Key.Value) : PlotColors.NoPlate;
                                    return g.Select(r => ToDot(r, color, PlateName(g.Key)));
                                }).ToList()
                            }
                        };
                    }

                    categories.Add(new BoxPlotCategory { Key = condition, Label = condition, Boxes = boxes });
                }

                // The legend names the plates whose runs are on the plot, in plate-list order.
                if (plateColored)
                {
                    foreach (var plate in _plates.Where(p => platesShown.Contains(p.PlateId)))
                        legend.Add(new BoxPlotLegendEntry { Label = plate.PlateName, Color = PlateColor(plate.PlateId) });
                    if (platesShown.Contains(null))
                        legend.Add(new BoxPlotLegendEntry { Label = "No plate", Color = PlotColors.NoPlate });
                }
            }

            int excluded = _plottedRuns.Count(r => r.IsExcluded);
            if (excluded > 0)
                legend.Add(new BoxPlotLegendEntry { Label = "Excluded", IsRing = true });
            if (_plottedRuns.Any(r => r.IsLeftOutBlank))
                legend.Add(new BoxPlotLegendEntry { Label = "Blank left out", IsHollow = true, Color = PlotColors.NeutralBox });

            Plot.EmptyMessage = _grouping == IdentificationGrouping.Plate
                ? "No plates with runs in this project yet."
                : "No runs with a biological condition in this project yet.";
            Plot.Legend = legend;
            Plot.Categories = categories.Count > 0 && _plottedRuns.Count > 0 ? categories : Array.Empty<BoxPlotCategory>();

            // The same runs as bars, in the same groups and colors: the full bar is the count as loaded, the solid part
            // what background removal keeps.
            RemovalSwitch.Visibility = _negativeControls?.Removal != null && !ShowingBars ? Visibility.Visible : Visibility.Collapsed;
            var byName = _plottedRuns.GroupBy(r => r.File.RawFileName).ToDictionary(g => g.Key, g => g.First());
            Bars.EmptyMessage = Plot.EmptyMessage;
            Bars.Groups = Plot.Categories.Select(c => new RunBarGroup
            {
                Key = c.Key,
                Label = c.Label,
                Bars = c.Boxes.SelectMany(b => b.Runs).Select(dot =>
                {
                    var run = byName[dot.RunName];
                    return new RunBar
                    {
                        RunName = dot.RunName,
                        Total = run.Raw,
                        Kept = Math.Min(run.Raw, run.Kept ?? run.Raw),
                        Color = dot.Color,
                        IsExcluded = run.IsExcluded,
                        IsBlank = run.IsBlank,
                        IsLeftOutBlank = run.IsLeftOutBlank,
                        InStatistics = dot.InStatistics,
                        Detail = dot.Detail
                    };
                }).ToList()
            }).ToList();
            (_lastNotLoaded, _lastNotShown, _lastNotShownReason) = (notLoaded, notShown, notShownReason);
            CaptionText.Text = BuildCaption(notLoaded, notShown, notShownReason);
        }

        /// <summary>
        /// Every database run with its value in the loaded data. A run absent from the loaded data while other runs of
        /// its import are present had no identification pass the filters, so it is plotted at 0 and counted in n. A
        /// run whose whole import is absent was not loaded at all (for example its file was not found), so it is left
        /// out rather than shown as an empty run.
        /// </summary>
        private (List<ResolvedRun> Runs, int NotLoaded) ResolveRuns(ProteomicsData data, bool peptides)
        {
            var counts = peptides ? data.PeptideCountPerFile : data.ProteinCountPerFile;
            var loadedImports = _rawFiles
                .Where(rf => data.ProteinCountPerFile.ContainsKey(rf.RawFileName))
                .Select(rf => rf.ImportId)
                .ToHashSet();
            var nc = _negativeControls;
            bool after = ShowAfterRemoval;

            var runs = new List<ResolvedRun>(_rawFiles.Count);
            int notLoaded = 0;
            foreach (var rf in _rawFiles)
            {
                bool excluded = _excludedRuns.Contains(rf.RawFileName);
                bool isBlank = nc != null && nc.BlankRuns.Contains(rf.RawFileName);
                bool leftOut = isBlank && nc!.LeftOutBlanks.Contains(rf.RawFileName);
                if (counts.TryGetValue(rf.RawFileName, out int value))
                {
                    int? kept = null;
                    if (nc?.Removal != null && nc.Removal.TryGetValue(rf.RawFileName, out var summary))
                        kept = peptides ? summary.KeptPeptides : summary.KeptProteins;
                    // Blanks keep their value as loaded in the After view: they lose their own background, and a blank box
                    // near zero reads as a fault. The hover label still shows what removal leaves of them.
                    runs.Add(new ResolvedRun(rf, after && kept.HasValue && !isBlank ? kept.Value : value, excluded, HasNoIdentifications: false,
                        Raw: value, Kept: kept, IsBlank: isBlank, IsLeftOutBlank: leftOut));
                }
                else if (loadedImports.Contains(rf.ImportId))
                    runs.Add(new ResolvedRun(rf, 0, excluded, HasNoIdentifications: true, IsBlank: isBlank, IsLeftOutBlank: leftOut));
                else
                    notLoaded++;
            }
            return (runs, notLoaded);
        }

        /// <summary>
        /// Which runs and identifications the plot counts: every run of the project in the data as loaded, with the
        /// reader's identification filter, whatever the plate bar and the Explorer's cutoffs select.
        /// </summary>
        internal static string CohortSentence(ProteomicsData? data, string unit) =>
            $"Counts are from the data as loaded ({data?.DescribeIdentifications() ?? "not loaded"}), every {unit} of the project; "
            + "the plate bar and the Explorer's cutoffs do not apply here.";

        private string BuildCaption(int notLoaded, int notShown, string notShownReason)
        {
            string unit = _isGeneMatrix ? "sample" : "run";
            var points = BoxPlotStyleStore.Current.Points;
            string dots = points switch
            {
                PlotPoints.All => $"Each dot is a {unit}. ",
                PlotPoints.OutliersOnly => $"Dots are {unit}s beyond the whiskers. ",
                _ => string.Empty
            };
            var parts = ShowingBars
                ? new List<string> { $"Each bar is a {unit}" + (_negativeControls?.Removal != null
                    ? ": the solid part is kept after background removal, the light part on top was removed. Click a bar to list its proteins."
                    : ". Click a bar to list its proteins.") }
                : new List<string> { $"{dots}Box: median and interquartile range; whiskers: 1.5 × IQR." };
            parts.Add(CohortSentence(_data, unit));

            int empty = _plottedRuns.Count(r => r.HasNoIdentifications);
            if (empty > 0)
                parts.Add($"{Plural(empty, unit)} with no identification left after filtering {(empty == 1 ? "is" : "are")} plotted at 0.");
            int excluded = _plottedRuns.Count(r => r.IsExcluded);
            if (excluded > 0)
                parts.Add(points == PlotPoints.All
                    ? $"{Plural(excluded, "manually excluded " + unit)} {(excluded == 1 ? "is" : "are")} drawn as {(excluded == 1 ? "a ring" : "rings")} and left out of the boxes and n."
                    : $"{Plural(excluded, "manually excluded " + unit)} {(excluded == 1 ? "is" : "are")} left out of the boxes and n.");
            int blanksOutOfBoxes = _grouping == IdentificationGrouping.Plate ? _plottedRuns.Count(r => r.IsBlank) : 0;
            if (blanksOutOfBoxes > 0)
                parts.Add($"{Plural(blanksOutOfBoxes, "blank " + unit)} of the negative controls {(blanksOutOfBoxes == 1 ? "is" : "are")} "
                          + (ShowingBars ? "drawn but not counted in n." : "left out of the plate boxes and n."));
            if (ShowAfterRemoval && !ShowingBars)
                parts.Add("Values after negative-control background removal (blanks as loaded); the hover label shows kept / identified.");
            int leftOut = _plottedRuns.Count(r => r.IsLeftOutBlank);
            if (leftOut > 0 && ShowingBars)
                parts.Add($"Blanks are marked B; {Plural(leftOut, "blank")} left out of the background estimate {(leftOut == 1 ? "is" : "are")} drawn hollow.");
            else if (leftOut > 0 && points == PlotPoints.All)
                parts.Add($"{Plural(leftOut, "blank " + unit)} left out of the background estimate {(leftOut == 1 ? "is" : "are")} drawn hollow and left out of the box and n; click a blank to leave it out or use it.");
            if (notShown > 0)
                parts.Add($"{Plural(notShown, unit)} {notShownReason} {(notShown == 1 ? "is" : "are")} not shown.");
            if (notLoaded > 0)
                parts.Add($"{Plural(notLoaded, unit)} from imports that are not loaded {(notLoaded == 1 ? "is" : "are")} not shown.");
            return string.Join(" ", parts);

            static string Plural(int n, string noun) => n == 1 ? $"1 {noun}" : $"{n:N0} {noun}s";
        }

        // ------------------------------------------------------------------------------------------------------------
        // Style (the Customize popover)
        // ------------------------------------------------------------------------------------------------------------

        private string TitleKey => _grouping == IdentificationGrouping.Plate ? "title.plate" : "title.condition";

        private string YLabelKey => _isGeneMatrix ? "y.genes" : UsePeptides ? "y.peptides" : "y.proteins";

        private string AutomaticTitle => _grouping == IdentificationGrouping.Plate ? "Plates" : "Biological conditions";

        // A saved figure carries no caption, so the axis itself says when its counts are those left after background removal.
        private string AutomaticYLabel => (_isGeneMatrix ? "Genes per sample" : UsePeptides ? "Peptides per run" : "Protein groups per run")
            + (ShowsAfterRemoval ? ", after background removal" : "");

        private bool ShowsAfterRemoval => ShowAfterRemoval && !ShowingBars;

        private bool _syncingStyle;

        /// <summary>Gives the plot the saved style and the header and axis texts it implies.</summary>
        private void Panel_Loaded(object sender, RoutedEventArgs e)
        {
            BoxPlotStyleStore.Changed -= BoxPlotStyle_Changed;
            BoxPlotStyleStore.Changed += BoxPlotStyle_Changed;
            // A change made while this panel was away (the other tab's popover) is drawn now.
            ApplyStyle();
        }

        private void Panel_Unloaded(object sender, RoutedEventArgs e) => BoxPlotStyleStore.Changed -= BoxPlotStyle_Changed;

        private void BoxPlotStyle_Changed(object? sender, EventArgs e) => ApplyStyle();

        private void ApplyStyle()
        {
            if (Plot == null)
                return;
            var style = BoxPlotStyleStore.Current;
            Plot.GroupTitle = style.Text(TitleKey) ?? AutomaticTitle;
            Plot.YAxisTitle = style.Text(YLabelKey) ?? AutomaticYLabel;
            Plot.Style = style;
            Plot.InvalidateVisual();
            if (Bars != null)
            {
                Bars.GroupTitle = Plot.GroupTitle;
                Bars.YAxisTitle = Plot.YAxisTitle;
                Bars.ValueUnit = _isGeneMatrix ? "genes" : UsePeptides ? "peptides" : "protein groups";
                Bars.Style = style;
            }
            if (!_syncingStyle)
                SyncStyleControls();
            if (_data != null && CaptionText != null)
                CaptionText.Text = BuildCaption(_lastNotLoaded, _lastNotShown, _lastNotShownReason);
        }

        /// <summary>Shows the saved style in the popover's controls without writing it back.</summary>
        private void SyncStyleControls()
        {
            if (WhiteBackgroundRadio == null)
                return;
            _syncingStyle = true;
            try
            {
                var style = BoxPlotStyleStore.Current;
                WhiteBackgroundRadio.IsChecked = style.Background == PlotBackground.White;
                WarmBackgroundRadio.IsChecked = style.Background == PlotBackground.Warm;
                TransparentBackgroundRadio.IsChecked = style.Background == PlotBackground.Transparent;
                AllPointsRadio.IsChecked = style.Points == PlotPoints.All;
                OutlierPointsRadio.IsChecked = style.Points == PlotPoints.OutliersOnly;
                NoPointsRadio.IsChecked = style.Points == PlotPoints.None;
                PointSizeSlider.Value = style.PointSize;
                PointOpacitySlider.Value = Math.Round(style.PointOpacity * 100);
                BoxFillSlider.Value = Math.Round(style.BoxFillOpacity * 100);
                FitAxisRadio.IsChecked = !style.YFromZero;
                ZeroAxisRadio.IsChecked = style.YFromZero;
                CountsCheckBox.IsChecked = style.ShowCounts;
                GridlinesCheckBox.IsChecked = style.ShowGridlines;
                SetIfDifferent(TitleTextBox, style.RawText(TitleKey));
                SetIfDifferent(YLabelTextBox, style.RawText(YLabelKey));
                UpdateStyleLabels();
            }
            finally
            {
                _syncingStyle = false;
            }

            static void SetIfDifferent(TextBox box, string text)
            {
                if (box.Text != text)
                    box.Text = text;
            }
        }

        private void UpdateStyleLabels()
        {
            PointSizeValue.Text = PointSizeSlider.Value <= 0 ? "Auto" : $"{PointSizeSlider.Value:0} px";
            PointOpacityValue.Text = PointOpacitySlider.Value <= 0 ? "Auto" : $"{PointOpacitySlider.Value:0}%";
            BoxFillValue.Text = $"{BoxFillSlider.Value:0}%";
            TitleWatermark.Text = TitleTextBox.Text.Length == 0 ? AutomaticTitle : string.Empty;
            YLabelWatermark.Text = YLabelTextBox.Text.Length == 0 ? AutomaticYLabel : string.Empty;
            // Point size and opacity mean nothing when no point is drawn.
            bool points = NoPointsRadio.IsChecked != true;
            PointSizeSlider.IsEnabled = points;
            PointOpacitySlider.IsEnabled = points;
        }

        private void CustomizeButton_Click(object sender, RoutedEventArgs e)
        {
            SyncStyleControls();
            // Right-align the card with the button, so it opens into the pane instead of off its right edge.
            CustomizePopup.HorizontalOffset = CustomizeButton.ActualWidth - (CustomizeCard.Width + CustomizeCard.Margin.Left + CustomizeCard.Margin.Right) + 10;
            CustomizePopup.IsOpen = !CustomizePopup.IsOpen;
        }

        private void CustomizePopup_Closed(object? sender, EventArgs e) => BoxPlotStyleStore.Flush();

        private void ResetStyle_Click(object sender, RoutedEventArgs e) => BoxPlotStyleStore.Reset();

        private void StyleControl_Changed(object sender, RoutedEventArgs e)
        {
            if (_syncingStyle || WhiteBackgroundRadio == null)
                return;
            BoxPlotStyleStore.Update(style =>
            {
                if (WhiteBackgroundRadio.IsChecked == true) style.Background = PlotBackground.White;
                else if (WarmBackgroundRadio.IsChecked == true) style.Background = PlotBackground.Warm;
                else if (TransparentBackgroundRadio.IsChecked == true) style.Background = PlotBackground.Transparent;
                if (AllPointsRadio.IsChecked == true) style.Points = PlotPoints.All;
                else if (OutlierPointsRadio.IsChecked == true) style.Points = PlotPoints.OutliersOnly;
                else if (NoPointsRadio.IsChecked == true) style.Points = PlotPoints.None;
                style.YFromZero = ZeroAxisRadio.IsChecked == true;
                style.ShowCounts = CountsCheckBox.IsChecked == true;
                style.ShowGridlines = GridlinesCheckBox.IsChecked == true;
            });
        }

        private void StyleSlider_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (_syncingStyle || BoxFillSlider == null || PointOpacitySlider == null || PointSizeSlider == null)
                return;
            // A value between automatic (0) and the smallest one is not kept (see BoxPlotStyle.Clamp): moved down to one,
            // the slider goes on to automatic, or the arrow keys would never get there.
            double Kept(Slider slider, double smallest) => ReferenceEquals(slider, sender) && e.NewValue < e.OldValue && slider.Value < smallest ? 0 : slider.Value;
            BoxPlotStyleStore.Update(style =>
            {
                style.PointSize = Kept(PointSizeSlider, BoxPlotStyle.SmallestPoint);
                style.PointOpacity = Kept(PointOpacitySlider, 100 * BoxPlotStyle.LowestOpacity) / 100.0;
                style.BoxFillOpacity = BoxFillSlider.Value / 100.0;
            });
        }

        private void StyleText_Changed(object sender, TextChangedEventArgs e)
        {
            if (_syncingStyle || TitleTextBox == null || YLabelTextBox == null)
                return;
            BoxPlotStyleStore.Update(style =>
            {
                Put(TitleKey, TitleTextBox.Text);
                Put(YLabelKey, YLabelTextBox.Text);

                void Put(string key, string text)
                {
                    if (string.IsNullOrWhiteSpace(text)) style.Texts.Remove(key);
                    else style.Texts[key] = text; // as typed; trimming here would move the caret while typing
                }
            });
        }

        // ------------------------------------------------------------------------------------------------------------
        // Copy and export
        // ------------------------------------------------------------------------------------------------------------

        private string MetricSlug => _isGeneMatrix ? "genes_per_sample" : UsePeptides ? "peptides_per_run" : "protein_groups_per_run";

        private bool HasPlot => ShowingBars ? Bars.Groups.Count > 0 : Plot.Categories.Count > 0;

        /// <summary>The save and copy menu, shown on right-click over the plot and by the Save button.</summary>
        private ContextMenu BuildSaveMenu()
        {
            var menu = new ContextMenu();
            MenuItem Item(string header, RoutedEventHandler click, object? tag = null)
            {
                var item = new MenuItem { Header = header, Tag = tag };
                item.Click += click;
                menu.Items.Add(item);
                return item;
            }
            var items = new List<MenuItem>
            {
                Item("Save as PNG (300 DPI)...", SavePng_Click, 300),
                Item("Save as PNG (600 DPI)...", SavePng_Click, 600),
                Item("Save as SVG (vector)...", SaveSvg_Click)
            };
            menu.Items.Add(new Separator());
            items.Add(Item("Copy image", CopyImage_Click));
            items.Add(Item("Copy values (tab-separated)", CopyValues_Click));

            // Nothing to save while the plot shows only its empty-state message.
            menu.Opened += (s, e) =>
            {
                foreach (var item in items)
                    item.IsEnabled = HasPlot;
            };
            return menu;
        }

        private void SaveButton_Click(object sender, RoutedEventArgs e)
        {
            var menu = BuildSaveMenu();
            menu.PlacementTarget = SaveButton;
            menu.Placement = PlacementMode.Bottom;
            menu.IsOpen = true;
        }

        private string DefaultFileName(string suffix) =>
            $"{MetricSlug}_by_{(_grouping == IdentificationGrouping.Plate ? "plate" : "condition")}{(ShowingBars ? "_bars" : "")}{(ShowsAfterRemoval ? "_after_removal" : "")}{suffix}";

        /// <summary>Writes the figure as a PNG of the given DPI (the menu's handler, without the file dialog).</summary>
        internal void SavePng(string path, int dpi) =>
            ChartPngExporter.Save(ShowingBars ? Bars.RenderToBitmap(dpi) : Plot.RenderToBitmap(dpi), path);

        /// <summary>Writes the figure as SVG (the menu's handler, without the file dialog).</summary>
        internal void SaveSvg(string path) => File.WriteAllText(path, ShowingBars ? Bars.RenderToSvg() : Plot.RenderToSvg(), new UTF8Encoding(false));

        /// <summary>Puts the figure on the clipboard as a 300 DPI bitmap (see <see cref="ClipboardImage"/>).</summary>
        internal void CopyImage() => Clipboard.SetImage(ClipboardImage());

        /// <summary>
        /// The figure as Copy image puts it on the clipboard: 300 DPI, composited onto white. The clipboard's bitmap
        /// formats drop transparency, so a figure in the Transparent style would paste onto black in Paint or Office.
        /// Saved PNG and SVG files keep the transparent background.
        /// </summary>
        public BitmapSource ClipboardImage() => OntoWhite(ShowingBars ? Bars.RenderToBitmap(300) : Plot.RenderToBitmap(300));

        private static BitmapSource OntoWhite(BitmapSource image)
        {
            var visual = new DrawingVisual();
            var area = new Rect(0, 0, image.Width, image.Height);
            using (var dc = visual.RenderOpen())
            {
                dc.DrawRectangle(Brushes.White, null, area);
                dc.DrawImage(image, area);
            }
            var composite = new RenderTargetBitmap(image.PixelWidth, image.PixelHeight, image.DpiX, image.DpiY, PixelFormats.Pbgra32);
            composite.Render(visual);
            composite.Freeze();
            return composite;
        }

        private void SavePng_Click(object sender, RoutedEventArgs e)
        {
            int dpi = sender is MenuItem { Tag: int tag } ? tag : ChartPngExporter.DefaultDpi;
            ChartPngExporter.SaveWithDialog(this, HasPlot, DefaultFileName($"_{dpi}dpi.png"), "Save Identifications Plot",
                path => SavePng(path, dpi));
        }

        private void SaveSvg_Click(object sender, RoutedEventArgs e) =>
            SaveWithDialog(DefaultFileName(".svg"), "SVG vector image|*.svg", SaveSvg);

        private void SaveWithDialog(string fileName, string filter, Action<string> save)
        {
            var dialog = new SaveFileDialog { FileName = fileName, Filter = filter, Title = "Save Identifications Plot" };
            if (!FilePicker.Show(dialog, Window.GetWindow(this)))
                return;
            try
            {
                save(dialog.FileName);
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Could not save the image:\n\n{ex.Message}", "Save Plot", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private void CopyImage_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                CopyImage();
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Could not copy the image:\n\n{ex.Message}", "Copy Image", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private void CopyValues_Click(object sender, RoutedEventArgs e)
        {
            if (_plottedRuns.Count == 0)
                return;

            AppClipboard.TrySetText(BuildValuesText(), "Copy Values");
        }

        /// <summary>
        /// The plotted runs as Copy values puts them on the clipboard: tab-separated, one run per line, with a header. Every
        /// run drawn is there, and "Counted in n" says which of them the box, its median and its n use: not a run excluded
        /// by hand, a blank in a plate's box, or a blank left out of the background estimate.
        /// </summary>
        internal string BuildValuesText()
        {
            var countedInN = Plot.Categories.SelectMany(c => c.Boxes).SelectMany(b => b.Runs).Where(r => r.InStatistics)
                .Select(r => r.RunName).ToHashSet(StringComparer.Ordinal);
            var plateNames = _plates.ToDictionary(p => p.PlateId, p => p.PlateName);
            string metric = _isGeneMatrix ? "Genes" : UsePeptides ? "Peptides" : "Protein groups";
            bool removal = _negativeControls?.Removal != null;
            var text = new StringBuilder();
            text.AppendLine($"Run\tPlate\tBiological condition\t{metric}" + (removal ? $"\t{metric} after removal\tRemoved" : "") + "\tExcluded\tBlank\tCounted in n");
            foreach (var run in _plottedRuns.OrderBy(r => r.File.RawFileName, StringComparer.Ordinal))
            {
                string plate = run.File.PlateId.HasValue && plateNames.TryGetValue(run.File.PlateId.Value, out var name) ? name : string.Empty;
                var cells = new List<string> { run.File.RawFileName, plate, run.File.BiologicalCondition ?? string.Empty, run.Raw.ToString(CultureInfo.InvariantCulture) };
                if (removal)
                {
                    int kept = run.Kept ?? run.Raw;
                    cells.Add(kept.ToString(CultureInfo.InvariantCulture));
                    cells.Add((run.Raw - kept).ToString(CultureInfo.InvariantCulture));
                }
                cells.Add(run.IsExcluded ? "yes" : "no");
                cells.Add(run.IsBlank ? "yes" : "no");
                cells.Add(countedInN.Contains(run.File.RawFileName) ? "yes" : "no");
                text.AppendLine(string.Join("\t", cells));
            }
            return text.ToString();
        }
    }

    /// <summary>
    /// Keeps a tab's right-hand pane at least as tall as its parts need (the plot's minimum plot area, the panel below it
    /// at its own minimum, headers and buttons at their size) by giving the pane's content that height inside a
    /// ScrollViewer: when the window is taller the content simply fills it, and when it is shorter the pane scrolls
    /// instead of squeezing the plot or clipping the bottom. (Fixed row minimums alone made WPF arrange the content taller
    /// than the window and clip the axis labels, the footnote and the raw-file grid away.)
    /// </summary>
    internal static class ScrollingPaneLayout
    {
        public static void Attach(ScrollViewer scroller, FrameworkElement content, Func<double> requiredHeight)
        {
            void Update()
            {
                double viewport = scroller.ActualHeight;
                if (viewport <= 0)
                    return;
                double height = Math.Max(viewport, Math.Ceiling(requiredHeight()));
                if (double.IsNaN(content.Height) || Math.Abs(content.Height - height) > 0.5)
                    content.Height = height;
            }
            scroller.SizeChanged += (s, e) => Update();
            content.LayoutUpdated += (s, e) => Update();
        }

        public static double OuterHeight(FrameworkElement element) =>
            element.Visibility == Visibility.Collapsed ? 0 : element.ActualHeight + element.Margin.Top + element.Margin.Bottom;
    }

    /// <summary>Colors as drawn on the plot's off-white card.</summary>
    internal static class PlotColors
    {
        public static readonly Color NoPlate = Color.FromRgb(0x8A, 0x8F, 0x98);

        /// <summary>Box color when the runs inside carry the colors (plate-colored runs of a condition).</summary>
        public static readonly Color NeutralBox = Color.FromRgb(0x5F, 0x66, 0x72);

        /// <summary>
        /// The same hue, deepened when the color is too light to read on the off-white card. The default plate colors
        /// are pastels chosen for buttons; drawn as 7 px dots or a 1.5 px outline on #F7F6F3 they nearly vanish, so a
        /// color lighter than the reference figure's (relative luminance above 0.30) has its lightness lowered until it
        /// matches, and its saturation capped so the result is not neon. Darker colors are returned unchanged.
        /// </summary>
        public static Color Ink(Color color)
        {
            const double MaxLuminance = 0.30, TargetLuminance = 0.27, MaxSaturation = 0.78;
            if (RelativeLuminance(color) <= MaxLuminance)
                return color;

            RgbToHsl(color, out double h, out double s, out double l);
            s = Math.Min(s, MaxSaturation);
            double lo = 0.12, hi = l;
            for (int i = 0; i < 24; i++)
            {
                double mid = (lo + hi) / 2;
                if (RelativeLuminance(HslToRgb(h, s, mid)) > TargetLuminance) hi = mid; else lo = mid;
            }
            return HslToRgb(h, s, lo);
        }

        private static double RelativeLuminance(Color c)
        {
            static double Linear(byte v)
            {
                double x = v / 255.0;
                return x <= 0.04045 ? x / 12.92 : Math.Pow((x + 0.055) / 1.055, 2.4);
            }
            return 0.2126 * Linear(c.R) + 0.7152 * Linear(c.G) + 0.0722 * Linear(c.B);
        }

        private static void RgbToHsl(Color c, out double h, out double s, out double l)
        {
            double r = c.R / 255.0, g = c.G / 255.0, b = c.B / 255.0;
            double max = Math.Max(r, Math.Max(g, b)), min = Math.Min(r, Math.Min(g, b));
            l = (max + min) / 2;
            double d = max - min;
            if (d < 1e-9)
            {
                h = 0;
                s = 0;
                return;
            }
            s = d / (1 - Math.Abs(2 * l - 1));
            if (max == r) h = 60 * (((g - b) / d) % 6);
            else if (max == g) h = 60 * ((b - r) / d + 2);
            else h = 60 * ((r - g) / d + 4);
            if (h < 0) h += 360;
        }

        private static Color HslToRgb(double h, double s, double l)
        {
            double c = (1 - Math.Abs(2 * l - 1)) * s;
            double x = c * (1 - Math.Abs((h / 60) % 2 - 1));
            double m = l - c / 2;
            (double r, double g, double b) = h switch
            {
                < 60 => (c, x, 0.0),
                < 120 => (x, c, 0.0),
                < 180 => (0.0, c, x),
                < 240 => (0.0, x, c),
                < 300 => (x, 0.0, c),
                _ => (c, 0.0, x)
            };
            static byte ToByte(double v) => (byte)Math.Round(Math.Clamp(v, 0, 1) * 255);
            return Color.FromRgb(ToByte(r + m), ToByte(g + m), ToByte(b + m));
        }
    }
}
