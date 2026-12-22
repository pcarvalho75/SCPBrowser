// PlateFilterControl.xaml.cs
// Global plate filter control - manages plate selection for filtering data
// Location: SCPBrowser/Controls/PlateFilterControl.xaml.cs

using SCPBrowser.Models;
using SCPBrowser.Services;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;

namespace SCPBrowser
{

    public class PlateSelectionChangedEventArgs : EventArgs
    {
        public List<int> SelectedPlateIds { get; set; }
    }

    public class PlateColorChangedEventArgs : EventArgs
    {
        public Dictionary<string, Color> FullColorMap { get; set; }
    }

    public partial class PlateFilterControl : UserControl
    {
        private PlateService _plateService;
        private ParquetDataService _parquetService;
        private ObservableCollection<PlateFilterItem> _plateItems;
        private bool _isInitializing = false;

        /// <summary>The project database whose plates are shown; a reload of the same one keeps ticks and colours.</summary>
        private string _loadedDatabasePath;

        public event EventHandler<PlateSelectionChangedEventArgs> PlateSelectionChanged;
        public event EventHandler<PlateColorChangedEventArgs> PlateColorChanged;

        public static readonly Color[] PlateColorPalette = new[]
        {
                Color.FromRgb(147, 197, 253),  // Baby blue
                Color.FromRgb(134, 239, 172),  // Baby green
                Color.FromRgb(253, 186, 116),  // Baby orange / peach
                Color.FromRgb(196, 181, 253),  // Baby purple / lavender
                Color.FromRgb(249, 168, 212),  // Baby pink
                Color.FromRgb(153, 246, 228),  // Baby teal / mint
                Color.FromRgb(253, 224, 71),   // Baby yellow
                Color.FromRgb(165, 180, 252),  // Baby indigo / periwinkle
                Color.FromRgb(167, 243, 208),  // Baby emerald / seafoam
                Color.FromRgb(252, 165, 165)   // Baby red / salmon
        };

        /// <summary>
        /// Returns a color map for plates (plate name -> color) for use in scatter plots.
        /// Projects made before a repeated plate name was refused can hold two plates of one name; they share one
        /// entry, the colour of the plate with the lowest id, so the map never fails and the result does not depend
        /// on the order the plates were read in.
        /// </summary>
        public Dictionary<string, Color> GetPlateColorMap()
        {
            var map = new Dictionary<string, Color>();
            foreach (var item in _plateItems.OrderBy(p => p.PlateId))
                map.TryAdd(item.PlateName, item.PlateColor.Color);
            return map;
        }

        /// <summary>The names of the plates shown, in the order of the bar.</summary>
        public IReadOnlyList<string> PlateNames => _plateItems.Select(p => p.PlateName).ToList();

        /// <summary>
        /// Returns a color map keyed by plate ID for use in histogram/distribution controls
        /// </summary>
        public Dictionary<int, Color> GetPlateColorMapById()
        {
            return _plateItems.ToDictionary(
                p => p.PlateId,
                p => ((SolidColorBrush)p.PlateColor).Color
            );
        }

        /// <summary>
        /// Updates a plate's color and raises PlateColorChanged
        /// </summary>
        public void UpdatePlateColor(int plateId, Color newColor)
        {
            var item = _plateItems.FirstOrDefault(p => p.PlateId == plateId);
            if (item == null) return;

            item.PlateColor = new SolidColorBrush(newColor);

            PlateColorChanged?.Invoke(this, new PlateColorChangedEventArgs
            {
                FullColorMap = GetPlateColorMap()
            });
        }

        /// <summary>
        /// Restores plate colors from a saved color map (plate name -> color).
        /// Called on project load to sync with persisted colors.
        /// </summary>
        public void RestorePlateColors(Dictionary<string, Color> colorMap)
        {
            if (colorMap == null || colorMap.Count == 0) return;

            foreach (var item in _plateItems)
            {
                if (colorMap.TryGetValue(item.PlateName, out var color))
                {
                    item.PlateColor = new SolidColorBrush(color);
                }
            }
        }

        public PlateFilterControl()
        {
            InitializeComponent();
            _plateItems = new ObservableCollection<PlateFilterItem>();
            PlateButtonsControl.ItemsSource = _plateItems;

        }

        /// <summary>
        /// Loads plates from the database and initializes the control.
        /// When the plates of the project already shown are loaded again (after a plate is registered or runs are
        /// imported), every plate that was in the bar keeps its tick and its colour, matched by plate id: plates are
        /// listed by name, so a new plate can sort before an old one and must not shift the others. A new plate starts
        /// ticked and takes the first palette colour no plate is using.
        /// A first load, a load of another project, or <paramref name="opening"/> set when a project is opened, starts
        /// from scratch: every plate ticked and coloured from the palette in name order.
        /// </summary>
        public async Task LoadPlatesAsync(string databasePath, bool opening = false)
        {
            try
            {
                _isInitializing = true;

                bool sameProject = !opening && _loadedDatabasePath != null && SameFile(_loadedDatabasePath, databasePath);
                var previous = new Dictionary<int, PlateFilterItem>();
                if (sameProject)
                {
                    foreach (var item in _plateItems)
                        previous.TryAdd(item.PlateId, item);
                }

                _plateService = new PlateService(databasePath);
                _parquetService = new ParquetDataService(databasePath);

                // Get all plates
                var plates = await _plateService.GetPlatesAsync();

                // Get raw file counts per plate
                var allRawFiles = await _parquetService.GetRawFilesAsync();
                var fileCounts = allRawFiles
                    .Where(rf => rf.PlateId.HasValue)
                    .GroupBy(rf => rf.PlateId.Value)
                    .ToDictionary(g => g.Key, g => g.Count());

                // Colours already taken by the plates that stay, so a new plate does not repeat one of them.
                var coloursInUse = new HashSet<Color>(plates
                    .Where(p => previous.ContainsKey(p.PlateId))
                    .Select(p => previous[p.PlateId].PlateColor.Color));

                _plateItems.Clear();
                int colorIndex = 0;
                foreach (var plate in plates)
                {
                    int fileCount = fileCounts.ContainsKey(plate.PlateId) ? fileCounts[plate.PlateId] : 0;
                    Color paletteColour = PlateColorPalette[colorIndex % PlateColorPalette.Length];

                    bool known = previous.TryGetValue(plate.PlateId, out var before);
                    Color colour = known ? before.PlateColor.Color
                        : sameProject ? PlateColorPalette.FirstOrDefault(c => !coloursInUse.Contains(c), paletteColour)
                        : paletteColour;
                    coloursInUse.Add(colour);

                    _plateItems.Add(new PlateFilterItem
                    {
                        PlateId = plate.PlateId,
                        PlateName = plate.PlateName,
                        FileCount = fileCount,
                        IsSelected = known ? before.IsSelected : true,
                        PlateInfo = plate,
                        PlateColor = new SolidColorBrush(colour)
                    });
                    colorIndex++;
                }

                _loadedDatabasePath = databasePath;
                UpdateSummaryText();
                _isInitializing = false;


            }
            catch (Exception)
            {

                _isInitializing = false;
                throw;
            }
        }

        private static bool SameFile(string a, string b) =>
            string.Equals(System.IO.Path.GetFullPath(a), System.IO.Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// Called when any plate button is checked or unchecked
        /// </summary>
        private void PlateButton_CheckedChanged(object sender, RoutedEventArgs e)
        {
            if (_isInitializing)
                return;

            // Get the toggle button and update the corresponding item's IsSelected
            if (sender is ToggleButton button && button.DataContext is PlateFilterItem item)
            {
                item.IsSelected = button.IsChecked == true;

            }

            UpdateSummaryText();
            RaisePlateSelectionChanged();
        }

        /// <summary>
        /// Right-click on a plate button to open a color swatch picker
        /// </summary>
        private void PlateButton_RightClick(object sender, MouseButtonEventArgs e)
        {
            if (sender is not ToggleButton button || button.DataContext is not PlateFilterItem item)
                return;

            e.Handled = true;

            var contextMenu = SCPBrowser.Controls.ColourSwatches.Menu(item.PlateName, item.PlateColor?.Color, color => UpdatePlateColor(item.PlateId, color));
            button.ContextMenu = contextMenu;
            contextMenu.IsOpen = true;
        }

        /// <summary>
        /// Updates the summary text showing how many plates are selected
        /// </summary>
        private void UpdateSummaryText()
        {
            int selectedCount = _plateItems.Count(p => p.IsSelected);
            int totalCount = _plateItems.Count;

            bool none = selectedCount == 0 && totalCount > 0;
            SummaryText.Text = none ? "No plates selected"
                : selectedCount == totalCount ? "All plates selected"
                : $"{selectedCount} of {totalCount} plates selected";
            SummaryText.Foreground = new SolidColorBrush(none ? Color.FromRgb(220, 38, 38) : Color.FromRgb(100, 116, 139)); // red as a warning, else gray
        }

        /// <summary>
        /// Raises the PlateSelectionChanged event with current selection
        /// </summary>
        private void RaisePlateSelectionChanged()
        {
            var selectedIds = _plateItems
                .Where(p => p.IsSelected)
                .Select(p => p.PlateId)
                .ToList();



            PlateSelectionChanged?.Invoke(this, new PlateSelectionChangedEventArgs
            {
                SelectedPlateIds = selectedIds
            });
        }

        /// <summary>
        /// Gets the currently selected plate IDs
        /// </summary>
        public List<int> GetSelectedPlateIds()
        {
            return _plateItems
                .Where(p => p.IsSelected)
                .Select(p => p.PlateId)
                .ToList();
        }

        /// <summary>
        /// Ticks or unticks one plate by name and raises the selection change, as clicking its button does. False when
        /// no plate has that name.
        /// </summary>
        internal bool SetPlateSelected(string plateName, bool selected)
        {
            var item = _plateItems.FirstOrDefault(p => string.Equals(p.PlateName, plateName, StringComparison.Ordinal));
            if (item == null)
                return false;
            item.IsSelected = selected;
            UpdateSummaryText();
            RaisePlateSelectionChanged();
            return true;
        }

    }

    /// <summary>
    /// Data item for each plate in the filter control
    /// </summary>
    public class PlateFilterItem : INotifyPropertyChanged
    {
        private bool _isSelected;
        private SolidColorBrush _plateColor;

        public int PlateId { get; set; }
        public string PlateName { get; set; }
        public int FileCount { get; set; }
        public PlateInfo PlateInfo { get; set; }

        public System.Windows.Media.SolidColorBrush PlateColor
        {
            get => _plateColor;
            set
            {
                if (_plateColor != value)
                {
                    _plateColor = value;
                    OnPropertyChanged(nameof(PlateColor));
                }
            }
        }

        public string FileCountText => FileCount == 1 ? "(1 file)" : $"({FileCount} files)";

        public string ToolTip
        {
            get
            {
                var lines = new List<string> { PlateName, $"{FileCount} raw {(FileCount == 1 ? "file" : "files")}: every run imported into this plate, from any report" };

                if (PlateInfo != null)
                {
                    if (!string.IsNullOrEmpty(PlateInfo.RunDate))
                        lines.Add($"Run Date: {PlateInfo.RunDate}");
                    if (!string.IsNullOrEmpty(PlateInfo.InstrumentName))
                        lines.Add($"Instrument: {PlateInfo.InstrumentName}");
                    if (!string.IsNullOrEmpty(PlateInfo.OperatorName))
                        lines.Add($"Operator: {PlateInfo.OperatorName}");
                    if (!string.IsNullOrEmpty(PlateInfo.Description))
                        lines.Add($"Description: {PlateInfo.Description}");
                }

                lines.Add("Click to toggle visibility");
                lines.Add("Right-click to change color");
                return string.Join("\n", lines);
            }
        }

        public bool IsSelected
        {
            get => _isSelected;
            set
            {
                if (_isSelected != value)
                {
                    _isSelected = value;
                    OnPropertyChanged(nameof(IsSelected));
                }
            }
        }

        public event PropertyChangedEventHandler PropertyChanged;

        protected void OnPropertyChanged(string propertyName)
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
        }
    }
}