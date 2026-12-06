using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using SCPBrowser.Models;

namespace SCPBrowser
{
    public partial class PeptideTicControl
    {
        /// <summary>
        /// What the Explorer shows now: the runs whose points are drawn and visible, those drawn grey (outside the legend
        /// or lasso selection, excluded by hand or by the contaminant ratio), the runs selected, the runs of the data it
        /// holds (set "held"), the colours of the current Color by mode and each run's plate. Reads only; changes nothing.
        /// </summary>
        public ViewState DescribeState()
        {
            var state = new ViewState { View = "Explorer", HasData = _currentData != null };
            string colourMode = CurrentColoringMode();
            state.Facts["colourMode"] = colourMode;
            state.Facts["viewMode"] = (ViewModeComboBox?.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? string.Empty;
            state.Facts["predictions"] = (_cellTypePredictions?.Count ?? 0).ToString(System.Globalization.CultureInfo.InvariantCulture);
            // The method that made the labels shown (each name once, sorted), empty when there are none.
            state.Facts["classificationMethod"] = string.Join(",", (_cellTypePredictions?.Values ?? Enumerable.Empty<CellTypePredictionResult>())
                .Select(r => r.ScorerMethod).Where(m => !string.IsNullOrEmpty(m)).Distinct().OrderBy(m => m, StringComparer.Ordinal));
            int undetermined = 0;
            int unassigned = 0;
            int unlikeReference = 0;
            if (_currentData != null && _cellTypePredictions != null)
            {
                foreach (string run in _currentData.PeptideCountPerFile.Keys)
                {
                    if (!_cellTypePredictions.TryGetValue(run, out var prediction))
                        continue;
                    if (Services.ConfidenceThresholdView.IsMarked(prediction))
                        unlikeReference++;
                    if (prediction?.TopCellType == Services.ConfidenceThresholdView.Undetermined)
                        undetermined++;
                    else if (prediction?.TopCellType == CellTypePredictionResult.Unassigned)
                        unassigned++;
                }
            }
            state.Facts["undetermined"] = undetermined.ToString(System.Globalization.CultureInfo.InvariantCulture);
            state.Facts["unassigned"] = unassigned.ToString(System.Globalization.CultureInfo.InvariantCulture);
            // The cells the not-in-reference rank flags, counted under either setting, and how they are shown.
            state.Facts["unlikeReference"] = unlikeReference.ToString(System.Globalization.CultureInfo.InvariantCulture);
            state.Facts["showUnassigned"] = _thresholds.ShowUnassigned ? "1" : "0";
            state.Facts["confidenceThreshold"] = Services.PersistedNumber.Write(_thresholds.Share);
            state.Facts["percentileThreshold"] = Services.PersistedNumber.Write(_thresholds.Percentile);
            state.Facts["thresholdScale"] = !ConfidenceThresholdSlider.IsEnabled ? "none" : _sliderOnPercentile ? "percentile" : "share";
            state.Facts["project"] = ProjectPath ?? string.Empty;
            var counts = ExplorerCounts();
            state.Facts["files"] = counts.Files.ToString(System.Globalization.CultureInfo.InvariantCulture);
            state.Facts["withPredictions"] = counts.WithPredictions.ToString(System.Globalization.CultureInfo.InvariantCulture);
            state.RunSets["checkedConditions"] = ViewState.Sorted(_checkedBioConditions);
            state.RunSets["checkedCellTypes"] = ViewState.Sorted(_checkedCellTypes);
            state.RunSets["checkedPlates"] = ViewState.Sorted(_checkedPlates);
            if (_currentData == null)
                return state;

            // What is on screen: the points the plot drew and left visible (Hide Grey Dots collapses the grey ones; an
            // embedding that could not be computed draws none). Grey points are those outside the legend or lasso
            // selection, and those excluded by hand or by the contaminant ratio.
            var drawn = ScatterPlot.VisiblePoints.ToList();
            var shown = new HashSet<string>(drawn.Select(p => p.RunName), System.StringComparer.Ordinal);
            state.RunsShown = ViewState.Sorted(shown);
            state.RunsExcluded = ViewState.Sorted(drawn
                .Where(p => !p.IsSelected || _excludedRunNames.Contains(p.RunName) || _contaminantRatioExcludedRuns.Contains(p.RunName))
                .Select(p => p.RunName));
            state.RunsSelected = ViewState.Sorted(_currentSelectedPoints?.Select(p => p.RunName));
            state.RunSets["held"] = ViewState.Sorted(_currentData.RawFileNames);
            state.RunSets["excludedByHand"] = ViewState.Sorted(_excludedRunNames);
            state.RunSets["contaminantRatio"] = ViewState.Sorted(_contaminantRatioExcludedRuns);
            state.DataVersion = ViewState.Fingerprint(_currentData);

            IEnumerable<KeyValuePair<string, Color>>? colours = colourMode switch
            {
                "CellType" => _cellTypeColorMap,
                "BioCondition" => _bioConditionColorMap, // the generator would create and keep one; reading must not
                "Plate" => GeneratePlateColorMap(),
                _ => null,
            };
            state.ColourMapHash = ViewState.ColourHash(colours);

            foreach (var (run, plate) in GeneratePlatePerFile())
                if (shown.Contains(run))
                    state.PlateOfRun[run] = plate;
            return state;
        }
    }
}
