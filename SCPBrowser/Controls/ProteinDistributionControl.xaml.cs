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
    public partial class ProteinDistributionControl : UserControl
    {
        private int _binSize = 100;

        // Cached data for redraws
        private ProteomicsData _cachedData;
        private Dictionary<string, int> _cachedRawFileToPlateId;
        private Dictionary<int, string> _cachedPlateIdToName;

        // Plate color map from PlateFilterControl (plate ID -> WPF Color)
        private Dictionary<int, System.Windows.Media.Color> _plateColorMap;

        /// <summary>
        /// Whether the analyses leave a run with this many protein groups out (a cutoff, or an exclusion). Set by the host,
        /// from the per-run chart, so the two views leave out the same runs. Null: none is.
        /// </summary>
        public Func<string, int, bool>? IsLeftOut { get; set; }

        /// <summary>The colour of the curve of the runs left out: the grey their bars have in the per-run chart.</summary>
        private static readonly ScottPlot.Color LeftOutColour = ProteinHistogramControl.CutoffExcludedGrey;

        /// <summary>The legend's name of that curve.</summary>
        public const string LeftOutName = "Left out of the analyses";

        public ProteinDistributionControl()
        {
            InitializeComponent();
        }

        /// <summary>
        /// Sets the plate color map from PlateFilterControl (single source of truth)
        /// </summary>
        public void SetPlateColorMap(Dictionary<int, System.Windows.Media.Color> colorMap)
        {
            _plateColorMap = colorMap;
        }

        private ScottPlot.Color ToScottPlotColor(int plateId)
        {
            if (_plateColorMap != null && _plateColorMap.TryGetValue(plateId, out var c))
                return new ScottPlot.Color(c.R, c.G, c.B);
            return ScottPlot.Color.FromHex("#2563eb");
        }

        public void UpdateChart(ProteomicsData data, Dictionary<string, int> rawFileToPlateId = null, Dictionary<int, string> plateIdToName = null)
        {
            _cachedData = data;
            _cachedRawFileToPlateId = rawFileToPlateId;
            _cachedPlateIdToName = plateIdToName;

            DistributionChart.Plot.Clear();
            DistributionChart.Plot.Legend.ManualItems.Clear();
            DistributionChart.Plot.Legend.IsVisible = false;

            if (data == null || data.ProteinCountPerFile.Count == 0)
            {
                DistributionChart.Refresh();
                return;
            }

            // The runs the analyses leave out have a curve of their own: among the others, the empty wells below the cutoff
            // read as a population of cells.
            var allRuns = data.ProteinCountPerFile;
            var leftOut = allRuns.Where(run => IsLeftOut?.Invoke(run.Key, run.Value) == true).Select(run => run.Value).ToList();
            if (leftOut.Count > 0)
                data = new ProteomicsData { ProteinCountPerFile = allRuns.Where(run => IsLeftOut?.Invoke(run.Key, run.Value) != true).ToDictionary(run => run.Key, run => run.Value) };

            // The runs of each plate in plate order, then those on no plate (null), which are a curve of their own and not
            // part of a plate that happens to have the number 0. Without a plate map all runs are one unnamed curve.
            var plateData = data.ProteinCountPerFile
                .GroupBy(run => rawFileToPlateId != null && rawFileToPlateId.TryGetValue(run.Key, out int id) ? id : (int?)null, run => run.Value)
                .OrderBy(plate => plate.Key ?? int.MaxValue)
                .Select(plate => (PlateId: plate.Key, Counts: plate.ToList(),
                    Colour: plate.Key is int id ? ToScottPlotColor(id)
                        : rawFileToPlateId == null ? ScottPlot.Color.FromHex("#2563eb") : ProteinHistogramControl.NoPlateColour))
                .ToList();

            // Compute global bin range
            int globalMin = allRuns.Values.Min();
            int globalMax = allRuns.Values.Max();
            int binStart = (globalMin / _binSize) * _binSize;
            int binEnd = ((globalMax / _binSize) + 1) * _binSize;
            int binCount = (binEnd - binStart) / _binSize;

            double[] binCenters = new double[binCount];
            for (int i = 0; i < binCount; i++)
                binCenters[i] = binStart + i * _binSize + _binSize / 2.0;

            // A curve starts and ends on the axis, at the outer edges of the bins: runs that all fall in one bin are one
            // point, and one point draws no line.
            double[] curveX = [binStart, .. binCenters, binEnd];
            double[] Curve(double[] perBin) => [0, .. perBin, 0];

            if (leftOut.Count > 0)
            {
                var perBin = new double[binCount];
                foreach (int count in leftOut)
                    perBin[(count - binStart) / _binSize]++;
                var line = DistributionChart.Plot.Add.ScatterLine(curveX, Curve(perBin));
                line.Color = LeftOutColour;
                line.LineWidth = 2;
                line.LinePattern = LinePattern.Dashed;
            }

            // Draw one curve per plate
            foreach (var (_, counts, color) in plateData)
            {
                double[] histogram = new double[binCount];
                foreach (var count in counts)
                {
                    int binIndex = (count - binStart) / _binSize;
                    if (binIndex >= 0 && binIndex < binCount)
                        histogram[binIndex]++;
                }

                var scatter = DistributionChart.Plot.Add.ScatterLine(curveX, Curve(histogram));
                scatter.Color = color;
                scatter.LineWidth = 2;

                // Fill under the curve with transparency
                var fill = DistributionChart.Plot.Add.FillY(curveX, Curve(histogram), new double[curveX.Length]);
                fill.FillColor = color.WithAlpha(0.15);
                fill.LineWidth = 0;
            }

            // The legend names the curves drawn, as the per-run chart names its bars.
            DistributionChart.Plot.Legend.ManualItems.Clear();
            if (plateIdToName != null && rawFileToPlateId != null)
            {
                foreach (var (plateId, _, colour) in plateData)
                {
                    DistributionChart.Plot.Legend.ManualItems.Add(new LegendItem
                    {
                        LabelText = plateId is not int id ? ProteinHistogramControl.NoPlateLabel : plateIdToName.TryGetValue(id, out string name) ? name : $"Plate {id}",
                        FillColor = colour
                    });
                }

                DistributionChart.Plot.Legend.IsVisible = true;
                DistributionChart.Plot.Legend.Alignment = Alignment.UpperRight;
            }

            if (leftOut.Count > 0)
            {
                DistributionChart.Plot.Legend.ManualItems.Add(new LegendItem { LabelText = $"{LeftOutName} ({leftOut.Count})", FillColor = LeftOutColour });
                DistributionChart.Plot.Legend.IsVisible = true;
                DistributionChart.Plot.Legend.Alignment = Alignment.UpperRight;
            }

            DistributionChart.Plot.Axes.Left.Label.Text = "Number of Runs";
            DistributionChart.Plot.Axes.Bottom.Label.Text = "Protein Groups per Run";
            DistributionChart.Plot.Axes.Margins(bottom: 0);

            DistributionChart.Refresh();
        }

        private void BinSizeTextBox_LostFocus(object sender, RoutedEventArgs e)
        {
            ApplyBinSize();
        }

        private void BinSizeTextBox_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter)
            {
                ApplyBinSize();
                e.Handled = true;
            }
        }

        private void ApplyBinSize()
        {
            if (int.TryParse(BinSizeTextBox.Text, out int newBin) && newBin > 0)
            {
                _binSize = newBin;
                if (_cachedData != null)
                    UpdateChart(_cachedData, _cachedRawFileToPlateId, _cachedPlateIdToName);
            }
            else
            {
                BinSizeTextBox.Text = _binSize.ToString();
            }
        }

        private void ResetViewButton_Click(object sender, RoutedEventArgs e)
        {
            DistributionChart.Plot.Axes.AutoScale();
            DistributionChart.Refresh();
        }

        public void Clear()
        {
            _cachedData = null;
            _cachedRawFileToPlateId = null;
            _cachedPlateIdToName = null;
            DistributionChart.Plot.Clear();
            DistributionChart.Plot.Legend.ManualItems.Clear();   // Clear takes the curves only
            DistributionChart.Plot.Legend.IsVisible = false;
            DistributionChart.Refresh();
        }
    }
}
