using System.Collections.Generic;
using System.Linq;
using System.Windows.Controls;
using System.Windows.Media;
using SCPBrowser.Models;

namespace SCPBrowser
{
    public partial class PeptideTicControl
    {
        /// <summary>
        /// What the Explorer shows now: the runs it plots, those it greys out (excluded by hand or by the contaminant
        /// ratio), the runs selected, the data it holds, the colours of the current Color by mode and each run's plate.
        /// Reads only; changes nothing.
        /// </summary>
        public ViewState DescribeState()
        {
            var state = new ViewState { View = "Explorer", HasData = _currentData != null };
            string colourMode = CurrentColoringMode();
            state.Facts["colourMode"] = colourMode;
            state.Facts["viewMode"] = (ViewModeComboBox?.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? string.Empty;
            state.Facts["predictions"] = (_cellTypePredictions?.Count ?? 0).ToString(System.Globalization.CultureInfo.InvariantCulture);
            state.RunSets["checkedConditions"] = ViewState.Sorted(_checkedBioConditions);
            state.RunSets["checkedCellTypes"] = ViewState.Sorted(_checkedCellTypes);
            state.RunSets["checkedPlates"] = ViewState.Sorted(_checkedPlates);
            if (_currentData == null)
                return state;

            var shown = new HashSet<string>(_currentData.RawFileNames, System.StringComparer.Ordinal);
            state.RunsShown = ViewState.Sorted(shown);
            state.RunsExcluded = ViewState.Sorted(_excludedRunNames.Concat(_contaminantRatioExcludedRuns).Where(shown.Contains));
            state.RunsSelected = ViewState.Sorted(_currentSelectedPoints?.Select(p => p.RunName));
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
