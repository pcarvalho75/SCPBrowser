// OmicBrowserControl.xaml.cs
// Child control for browsing transcriptomic data (cell type profiles)
// Location: SCPBrowser/Controls/OmicBrowserControl.xaml.cs

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using SCPBrowser.Services;

namespace SCPBrowser
{
    public partial class OmicBrowserControl : UserControl
    {
        private ReferenceDataService _referenceService;
        private TranscriptomicDatabase _transcriptomicData;
        
        // Key markers per cell type (persisted to database in Step 3)
        private Dictionary<string, HashSet<string>> _keyMarkers = new Dictionary<string, HashSet<string>>();
        private string _currentCellType;
        private CellTypeProfile _currentProfile;
        private TextBox _searchBox;
        private StackPanel _markersListPanel;
        private StackPanel _markerCheckPanel;
        private Dictionary<string, int> _typesExpressing;   // in how many cell types of the reference each gene is expressed
        
        // Excluded cell types (not considered in classification)
        private HashSet<string> _excludedCellTypes = new HashSet<string>();

        // Prior weights per cell type
        private Dictionary<string, double> _priorWeights = new Dictionary<string, double>();

        // The project whose settings this browser shows (set by LoadDataAsync), and whether its key markers are applied.
        // The flag is kept here because the key-markers panel, its check box included, is rebuilt for every cell type.
        private string _databasePath;
        private bool _applyKeyMarkers = true;
        // The strength and direction set for key markers, by cell type and gene (a marker not listed: Normal, expected high).
        private Dictionary<string, Dictionary<string, MarkerDeclaration>> _markerOptions = new();
        private Task _settingsSaves = Task.CompletedTask;

        // Event to notify when markers change
        public event EventHandler<KeyMarkersChangedEventArgs> KeyMarkersChanged;
        
        // Event to request reclassification with current key markers
        public event EventHandler<ReclassifyRequestedEventArgs> ReclassifyRequested;
        
        // Event to notify when cell type exclusions change
        public event EventHandler<CellTypeExclusionsChangedEventArgs> ExclusionsChanged;

        // Event to notify when prior weights change
        public event EventHandler<PriorWeightsChangedEventArgs> PriorWeightsChanged;

        public OmicBrowserControl()
        {
            InitializeComponent();
            _referenceService = new ReferenceDataService();

        }

        /// <summary>
        /// Gets the current key markers for all cell types
        /// </summary>
        public Dictionary<string, HashSet<string>> GetKeyMarkers() => _keyMarkers;

        /// <summary>
        /// Sets key markers (called when loading from database)
        /// </summary>
        public void SetKeyMarkers(Dictionary<string, HashSet<string>> markers)
        {
            _keyMarkers = markers ?? new Dictionary<string, HashSet<string>>();
        }

        /// <summary>
        /// Gets the set of excluded cell types
        /// </summary>

        /// <summary>Whether the key markers adjust the scores of the next classification.</summary>
        public bool ApplyKeyMarkers => _applyKeyMarkers;

        /// <summary>True when this browser shows the settings of the project at <paramref name="projectDbPath"/>.</summary>
        public bool Holds(string projectDbPath) =>
            !string.IsNullOrEmpty(_databasePath) && !string.IsNullOrEmpty(projectDbPath)
            && string.Equals(System.IO.Path.GetFullPath(_databasePath), System.IO.Path.GetFullPath(projectDbPath), StringComparison.OrdinalIgnoreCase);

        /// <summary>A copy of the settings shown: key markers, prior weights, excluded cell types and the apply flag.</summary>
        public ClassificationSettings CurrentSettings() => new ClassificationSettings
        {
            KeyMarkers = _keyMarkers.ToDictionary(kv => kv.Key, kv => new HashSet<string>(kv.Value, kv.Value.Comparer)),
            PriorWeights = new Dictionary<string, double>(_priorWeights),
            ExcludedCellTypes = new HashSet<string>(_excludedCellTypes),
            ApplyKeyMarkers = _applyKeyMarkers,
            MarkerOptions = _markerOptions.ToDictionary(kv => kv.Key,
                kv => new Dictionary<string, MarkerDeclaration>(kv.Value, GeneNameUtility.Comparer)),
        };

        /// <summary>The strength and direction of a key marker of <paramref name="cellType"/>: as set, or Normal and expected high.</summary>
        public MarkerDeclaration MarkerOption(string cellType, string gene) =>
            _markerOptions.TryGetValue(cellType, out var genes) && genes.TryGetValue(gene, out var set)
                ? set : new MarkerDeclaration(gene, cellType);

        /// <summary>Sets the strength and direction of a key marker of the cell type shown, stores it and refreshes its check.</summary>
        private void SetMarkerOption(string gene, MarkerStrength strength, MarkerDirection direction)
        {
            if (_currentCellType == null) return;
            var option = new MarkerDeclaration(gene, _currentCellType, direction, strength);
            if (MarkerOption(_currentCellType, gene) == option) return;
            if (!_markerOptions.TryGetValue(_currentCellType, out var genes))
                _markerOptions[_currentCellType] = genes = new Dictionary<string, MarkerDeclaration>(GeneNameUtility.Comparer);
            genes[gene] = option;
            SaveSetting(path => ClassificationSettingsStore.SaveMarkerOptionAsync(path, option));
            RefreshMarkerCheck();
        }

        /// <summary>Completes when every change of the excluded cell types or of the apply flag made so far is stored.</summary>
        public Task SettingsSaved => _settingsSaves;

        /// <summary>Raised with a sentence for the user when a change made here could not be stored in the project.</summary>
        public event EventHandler<string> ProblemFound;

        /// <summary>The sentence for a change that is on screen but not in the project.</summary>
        internal static string NotStored(string change, Exception error) =>
            $"{change} could not be stored in the project ({error.Message.TrimEnd('.')}). It is used until the project is closed; make it again to store it.";

        /// <summary>Stores a settings change after the ones before it, so the project ends with the last one.</summary>
        private void SaveSetting(Func<string, Task> save)
        {
            string path = _databasePath;
            if (string.IsNullOrEmpty(path)) return;
            _settingsSaves = _settingsSaves.ContinueWith(async _ =>
            {
                try { await save(path); }
                catch (Exception ex)
                {
                    await Dispatcher.InvokeAsync(() => ProblemFound?.Invoke(this, NotStored("This change of the classification settings", ex)));
                }
            }, TaskScheduler.Default).Unwrap();
        }

        /// <summary>Gives each listed cell type the state of its check box from the excluded set.</summary>
        private void MarkIncluded(IEnumerable<CellTypeMetadata> items)
        {
            foreach (var item in items ?? Enumerable.Empty<CellTypeMetadata>())
                item.IsIncluded = !_excludedCellTypes.Contains(item.CellType);
        }

        /// <summary>
        /// Gets the current prior weights for all cell types
        /// </summary>
        public Dictionary<string, double> GetPriorWeights() => new Dictionary<string, double>(_priorWeights);

        /// <summary>
        /// Sets prior weights (called when loading from database)
        /// </summary>
        public void SetPriorWeights(Dictionary<string, double> weights)
        {
            _priorWeights = weights ?? new Dictionary<string, double>();
        }

        /// <summary>
        /// Event handler for cell type enable/disable checkbox
        /// </summary>
        private void CellTypeEnabled_Changed(object sender, RoutedEventArgs e)
        {
            if (sender is CheckBox checkBox && checkBox.DataContext is CellTypeMetadata item && item.CellType is string cellType)
            {
                bool isEnabled = checkBox.IsChecked == true;
                item.IsIncluded = isEnabled;

                // A recycled row taking on another cell type shows that type's own state: not an edit.
                bool changed = isEnabled ? _excludedCellTypes.Remove(cellType) : _excludedCellTypes.Add(cellType);
                if (!changed)
                    return;

                var excluded = new HashSet<string>(_excludedCellTypes);
                SaveSetting(path => ClassificationSettingsStore.SaveExcludedCellTypesAsync(path, excluded));

                // Fire event to notify listeners
                ExclusionsChanged?.Invoke(this, new CellTypeExclusionsChangedEventArgs
                {
                    ExcludedCellTypes = new HashSet<string>(_excludedCellTypes)
                });
            }
        }

        private const string PriorWeightToolTip = "Prior weight for this cell type (auto-normalized when reclassifying)";

        /// <summary>The weight of a cell type: as set, or 1.</summary>
        private double PriorWeightOf(string cellType) => _priorWeights.TryGetValue(cellType, out double weight) ? weight : 1.0;

        /// <summary>A weight as its box shows it: every digit that counts, since what the box holds is what is stored.</summary>
        private static string PriorWeightText(double weight) => weight.ToString("0.##########", System.Globalization.CultureInfo.CurrentCulture);

        // The box of the cell type shown and the text it was given: leaving it with that text is a look, not an edit.
        private TextBox _priorWeightBox;
        private string _priorWeightShown;

        /// <summary>
        /// Event handler for prior weight TextBox losing focus
        /// </summary>
        private void PriorWeight_LostFocus(object sender, RoutedEventArgs e)
        {
            if (sender is TextBox textBox && textBox.Tag is string cellType)
            {
                if (ReferenceEquals(textBox, _priorWeightBox) && textBox.Text == _priorWeightShown)
                {
                    textBox.ClearValue(Control.BorderBrushProperty);
                    textBox.ToolTip = PriorWeightToolTip;
                    return;
                }
                bool read = TypedNumber.TryRead(textBox.Text, System.Globalization.CultureInfo.CurrentCulture, out double weight, out string problem);
                if (!read && problem != null)
                {
                    // A weight that could be read two ways is not applied: the box keeps the text and says why.
                    textBox.BorderBrush = new SolidColorBrush(Color.FromRgb(220, 38, 38));
                    textBox.ToolTip = problem;
                    return;
                }
                if (read && weight >= 0)
                {
                    textBox.ClearValue(Control.BorderBrushProperty);
                    textBox.ToolTip = PriorWeightToolTip;
                    if (weight == PriorWeightOf(cellType))
                    {
                        // The weight it has, written another way.
                        if (ReferenceEquals(textBox, _priorWeightBox))
                            textBox.Text = _priorWeightShown = PriorWeightText(weight);
                        return;
                    }
                    _priorWeights[cellType] = weight;
                    if (ReferenceEquals(textBox, _priorWeightBox))
                        _priorWeightShown = textBox.Text;

                    // Update the card's displayed weight and re-sort
                    if (CellTypeListBox.ItemsSource is System.Collections.Generic.List<CellTypeMetadata> metaList)
                    {
                        var match = metaList.FirstOrDefault(m => m.CellType == cellType);
                        if (match != null)
                            match.PriorWeight = weight;

                        // Re-sort by descending prior weight
                        var sorted = metaList.OrderByDescending(m => m.PriorWeight).ThenBy(m => m.CellType).ToList();
                        MarkIncluded(sorted);
                        CellTypeListBox.ItemsSource = sorted;

                        // Re-select the current cell type
                        CellTypeListBox.SelectedItem = sorted.FirstOrDefault(m => m.CellType == cellType);
                    }

                    PriorWeightsChanged?.Invoke(this, new PriorWeightsChangedEventArgs
                    {
                        CellType = cellType,
                        Weight = weight
                    });
                }
                else
                {
                    // Revert to previous value or default
                    textBox.ClearValue(Control.BorderBrushProperty);
                    textBox.ToolTip = PriorWeightToolTip;
                    textBox.Text = PriorWeightText(PriorWeightOf(cellType));
                    if (ReferenceEquals(textBox, _priorWeightBox))
                        _priorWeightShown = textBox.Text;
                }
            }
        }

        /// <summary>
        /// Loads reference data from the database and populates the UI
        /// </summary>
        public async Task LoadDataAsync(string databasePath)
        {
            try
            {
                // Nothing on screen may refer to the data or marker store from before this load.
                ClearCellTypeDetails();

                // The project's stored exclusions, apply flag and marker options (its key markers and weights were set
                // just before). A change made here whose save is still queued is stored first, so the reload reads it
                // back instead of the value it replaced.
                await _settingsSaves;
                _databasePath = databasePath;
                var stored = await ClassificationSettingsStore.LoadAsync(databasePath, unreadable =>
                    MessageBox.Show($"{unreadable.Message}\n\nEvery cell type is ticked here. Untick the ones to leave out to store the list again.",
                        "Excluded Cell Types", MessageBoxButton.OK, MessageBoxImage.Warning));
                _excludedCellTypes = stored.ExcludedCellTypes;
                _applyKeyMarkers = stored.ApplyKeyMarkers;
                _markerOptions = stored.MarkerOptions;


                // Load reference data (returns null if no profiles imported yet)
                _transcriptomicData = await _referenceService.LoadTranscriptomicDataAsync(databasePath);
                _profiles = null;
                _pairsOfClass.Clear();

                if (_transcriptomicData == null)
                {

                    PopulateTranscriptomicUI();
                    return;
                }

                CountTypesExpressing();

                // Populate the UI
                PopulateTranscriptomicUI();


            }
            catch (Exception)
            {

                throw; // Let the parent handle the error display
            }
        }

        /// <summary>
        /// Counts, for each gene, the cell types of the reference that express it. The gene rows show that count itself: a
        /// score cut into high, medium and low meant another thing in a reference of three types than in one of thirty.
        /// </summary>
        private void CountTypesExpressing()
        {
            _typesExpressing = new Dictionary<string, int>(GeneNameUtility.Comparer);
            foreach (var profile in _transcriptomicData?.CellTypeProfiles.Values ?? Enumerable.Empty<CellTypeProfile>())
                foreach (var (gene, level) in profile.MedianExpression)
                    if (level > 0)
                        _typesExpressing[gene] = _typesExpressing.GetValueOrDefault(gene) + 1;
        }

        private void PopulateTranscriptomicUI()
        {
            if (_transcriptomicData == null || _transcriptomicData.TotalCellTypes == 0)
            {
                TotalCellTypesText.Text = "0";
                TotalCellsText.Text = "0";
                TotalGenesText.Text = "0";
                CellTypeListBox.ItemsSource = null;   // the cell types of the data shown before are not this project's
                return;
            }

            // Update summary statistics
            TotalCellTypesText.Text = _transcriptomicData.TotalCellTypes.ToString("N0");
            TotalCellsText.Text = _transcriptomicData.TotalCellsText;
            TotalGenesText.Text = _transcriptomicData.TotalGenes.ToString("N0");

            // Populate cell type list
            var cellTypeList = _transcriptomicData.CellTypeMetadata.Values.ToList();

            // Apply saved prior weights
            foreach (var meta in cellTypeList)
            {
                if (_priorWeights.TryGetValue(meta.CellType, out double w))
                    meta.PriorWeight = w;
            }

            // Sort by descending prior weight
            cellTypeList = cellTypeList.OrderByDescending(m => m.PriorWeight).ThenBy(m => m.CellType).ToList();

            MarkIncluded(cellTypeList);
            CellTypeListBox.ItemsSource = cellTypeList;
        }

        private void CellTypeListBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (CellTypeListBox.SelectedItem is CellTypeMetadata metadata)
            {
                ShowCellTypeDetails(metadata);
            }
        }

        /// <summary>
        /// Forgets the open project: its cell types, markers, weights, exclusions and classifier method, and what is on
        /// screen of them, so nothing of it is shown, edited or carried into the next project.
        /// </summary>
        public void ResetForProjectSwitch()
        {
            ClearCellTypeDetails();
            _databasePath = null;
            _transcriptomicData = null;
            _typesExpressing = null;
            // New sets, never the old ones emptied: a classification under way may still read them.
            _keyMarkers = new Dictionary<string, HashSet<string>>();
            _priorWeights = new Dictionary<string, double>();
            _excludedCellTypes = new HashSet<string>();
            _markerOptions = new Dictionary<string, Dictionary<string, MarkerDeclaration>>();
            _applyKeyMarkers = true;
            _classificationMethod = ProjectClassificationMethod.Default;
            PopulateTranscriptomicUI();
        }

        /// <summary>
        /// Forgets the cell type shown in the details panel and puts the prompt back, so that after a reload no gene
        /// row, search box or marker list on screen refers to the previous data or marker store.
        /// </summary>
        private void ClearCellTypeDetails()
        {
            _currentCellType = null;
            _currentProfile = null;
            _markersListPanel = null;
            _markerCheckPanel = null;
            _searchBox = null;
            _priorWeightBox = null;
            _priorWeightNote = null;
            _keyMarkersInfo = null;
            _markersCountText = null;
            _methodSelector = null;
            CellTypeDetailsPanel.Children.Clear();
            CellTypeDetailsPanel.Children.Add(new TextBlock
            {
                Text = "Select a cell type to view details",
                FontSize = 13,
                Foreground = new SolidColorBrush(Color.FromRgb(0x64, 0x74, 0x8b)),
                FontStyle = FontStyles.Italic,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 50, 0, 0)
            });
        }

        /// <summary>
        /// The key-marker set of the cell type shown in the details panel, created when missing (the store can be
        /// replaced by <see cref="SetKeyMarkers"/> while the panel is open), or an empty set when no type is shown.
        /// </summary>
        private HashSet<string> CurrentMarkers()
        {
            if (_currentCellType == null)
                return new HashSet<string>(GeneNameUtility.Comparer);
            if (!_keyMarkers.TryGetValue(_currentCellType, out var markers))
                _keyMarkers[_currentCellType] = markers = new HashSet<string>(GeneNameUtility.Comparer);
            return markers;
        }

        private void ShowCellTypeDetails(CellTypeMetadata metadata)
        {
            _currentCellType = metadata.CellType;
            CellTypeDetailsPanel.Children.Clear();

            // Ensure markers set exists for this cell type
            CurrentMarkers();

            // Cell type name
            var nameBlock = new TextBlock
            {
                Text = metadata.CellType,
                FontSize = 18,
                FontWeight = FontWeights.SemiBold,
                Margin = new Thickness(0, 0, 0, 15)
            };
            CellTypeDetailsPanel.Children.Add(nameBlock);

            // Statistics grid
            var statsGrid = new Grid { Margin = new Thickness(0, 0, 0, 20) };
            statsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            statsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            statsGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            statsGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            // Cell count stat
            var cellCountBorder = CreateStatBox("Number of Cells", metadata.CellCountText, "#2563eb");
            Grid.SetColumn(cellCountBorder, 0);
            Grid.SetRow(cellCountBorder, 0);
            statsGrid.Children.Add(cellCountBorder);

            // Genes expressed stat
            var genesExpressedBorder = CreateStatBox("Genes Expressed", metadata.GenesExpressed.ToString("N0"), "#10b981");
            Grid.SetColumn(genesExpressedBorder, 1);
            Grid.SetRow(genesExpressedBorder, 0);
            statsGrid.Children.Add(genesExpressedBorder);

            // Age range stat (if available)
            if (!string.IsNullOrEmpty(metadata.AgeRange))
            {
                var ageRangeBorder = CreateStatBox("Age Range", metadata.AgeRange, "#f59e0b");
                Grid.SetColumn(ageRangeBorder, 0);
                Grid.SetRow(ageRangeBorder, 1);
                statsGrid.Children.Add(ageRangeBorder);
            }

            CellTypeDetailsPanel.Children.Add(statsGrid);

            // Prior weight editor
            var priorPanel = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 15) };
            priorPanel.Children.Add(new TextBlock
            {
                Text = "Prior Weight:",
                FontSize = 12,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 8, 0)
            });

            var priorTextBox = new TextBox
            {
                Text = PriorWeightText(PriorWeightOf(_currentCellType)),
                MinWidth = 60,
                Height = 28,
                FontSize = 13,
                Padding = new Thickness(2, 1, 2, 1),
                HorizontalContentAlignment = HorizontalAlignment.Center,
                VerticalContentAlignment = VerticalAlignment.Center,
                BorderBrush = new SolidColorBrush(Color.FromRgb(148, 163, 184)),
                BorderThickness = new Thickness(1),
                Tag = _currentCellType,
                ToolTip = PriorWeightToolTip
            };
            (_priorWeightBox, _priorWeightShown) = (priorTextBox, priorTextBox.Text);
            priorTextBox.LostFocus += PriorWeight_LostFocus;
            priorPanel.Children.Add(priorTextBox);

            _priorWeightNote = new TextBlock
            {
                FontSize = 11,
                Foreground = new SolidColorBrush(Color.FromRgb(100, 116, 139)),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(8, 0, 0, 0)
            };
            priorPanel.Children.Add(_priorWeightNote);
            CellTypeDetailsPanel.Children.Add(priorPanel);
            DescribeUseByMethod();

            // Get profile and show key markers section + top expressed genes
            if (_transcriptomicData.CellTypeProfiles.TryGetValue(metadata.CellType, out var profile))
            {
                _currentProfile = profile;
                ShowKeyMarkersSection(profile);
                ShowTopExpressedGenes(profile);
            }
        }

        // Texts of the details panel that depend on the classifier method chosen (DescribeUseByMethod).
        private TextBlock _priorWeightNote;
        private TextBlock _keyMarkersInfo;

        private TextBlock _markersCountText;

        /// <summary>The box under a hint shown while it is empty. The hint is no text of the box, so no reader of it has to tell the two apart.</summary>
        private static Grid WithHint(TextBox box, string hint)
        {
            var text = new TextBlock
            {
                Text = hint,
                FontSize = box.FontSize,
                Foreground = new SolidColorBrush(Color.FromRgb(100, 116, 139)), // slate-500
                Margin = new Thickness(box.Padding.Left + box.BorderThickness.Left + 2, box.Padding.Top + box.BorderThickness.Top, 4, 0),
                VerticalAlignment = box.VerticalAlignment == VerticalAlignment.Center ? VerticalAlignment.Center : VerticalAlignment.Top,
                TextTrimming = TextTrimming.CharacterEllipsis,
                IsHitTestVisible = false
            };
            if (text.VerticalAlignment == VerticalAlignment.Center)
                text.Margin = new Thickness(text.Margin.Left, 0, 4, 0);
            text.SetBinding(TextBlock.FontFamilyProperty, new System.Windows.Data.Binding(nameof(box.FontFamily)) { Source = box });
            void ShowWhenEmpty() => text.Visibility = box.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            box.TextChanged += (_, _) => ShowWhenEmpty();
            ShowWhenEmpty();
            var both = new Grid();
            both.Children.Add(box);
            both.Children.Add(text);
            return both;
        }

        /// <summary>Says beside the prior weight and the key markers what the chosen method does with them.</summary>
        private void DescribeUseByMethod()
        {
            bool priors = ClassifierMethods.AppliesPriors(SelectedClassificationMethod);
            if (_priorWeightNote != null)
                _priorWeightNote.Text = priors ? "(auto-normalized)" : "not used by Profile correlation, the method chosen below";
            if (_keyMarkersInfo != null)
                _keyMarkersInfo.ToolTip = "Click on genes below to mark them as key markers.\n" + (priors
                    ? "Key markers boost classification when present with high abundance,\nand penalize classification when absent or low."
                    : "Profile correlation first finds the two closest cell types of a cell,\nthen counts their key markers again, which can change the call between the two.");
        }

        private void ShowKeyMarkersSection(CellTypeProfile profile)
        {
            // Main container with gradient background
            var mainBorder = new Border
            {
                Background = new LinearGradientBrush(
                    Color.FromRgb(254, 243, 199),  // amber-100
                    Color.FromRgb(253, 230, 138),  // amber-200
                    45),
                BorderBrush = new SolidColorBrush(Color.FromRgb(251, 191, 36)), // amber-400
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(15),
                Margin = new Thickness(0, 0, 0, 20)
            };

            var mainStack = new StackPanel();

            // Header with icon and title
            var headerStack = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 10) };
            
            // Star icon
            var starIcon = new TextBlock
            {
                Text = "⭐",
                FontSize = 16,
                Margin = new Thickness(0, 0, 8, 0),
                VerticalAlignment = VerticalAlignment.Center
            };
            headerStack.Children.Add(starIcon);

            var headerText = new TextBlock
            {
                Text = "Key Markers for Classification",
                FontSize = 14,
                FontWeight = FontWeights.SemiBold,
                Foreground = new SolidColorBrush(Color.FromRgb(146, 64, 14)), // amber-800
                VerticalAlignment = VerticalAlignment.Center
            };
            headerStack.Children.Add(headerText);

            // Info tooltip
            var infoText = new TextBlock
            {
                Text = " (?)",
                FontSize = 12,
                Foreground = new SolidColorBrush(Color.FromRgb(180, 83, 9)), // amber-700
                VerticalAlignment = VerticalAlignment.Center,
                Cursor = Cursors.Help
            };
            _keyMarkersInfo = infoText;
            headerStack.Children.Add(infoText);

            mainStack.Children.Add(headerStack);

            // Selected markers count
            _markersCountText = new TextBlock
            {
                FontSize = 11,
                Foreground = new SolidColorBrush(Color.FromRgb(180, 83, 9)),
                Margin = new Thickness(0, 0, 0, 10)
            };
            RefreshMarkersCountText();
            mainStack.Children.Add(_markersCountText);

            // Each key marker held against the loaded reference: its level and detection per class, flagged when the
            // reference does not place it highest in this type or does not hold it.
            _markerCheckPanel = new StackPanel { Margin = new Thickness(0, 0, 0, 10) };
            mainStack.Children.Add(_markerCheckPanel);
            RefreshMarkerCheck();

            // Search box
            var searchBorder = new Border
            {
                Background = new SolidColorBrush(Colors.White),
                BorderBrush = new SolidColorBrush(Color.FromRgb(251, 191, 36)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(4),
                Margin = new Thickness(0, 0, 0, 10)
            };

            var searchGrid = new Grid();
            searchGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            searchGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var searchIcon = new TextBlock
            {
                Text = "🔍",
                FontSize = 12,
                Margin = new Thickness(8, 0, 5, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Opacity = 0.6
            };
            Grid.SetColumn(searchIcon, 0);
            searchGrid.Children.Add(searchIcon);

            _searchBox = new TextBox
            {
                BorderThickness = new Thickness(0),
                Background = Brushes.Transparent,
                Padding = new Thickness(5),
                FontSize = 12,
                VerticalAlignment = VerticalAlignment.Center
            };
            _searchBox.TextChanged += SearchBox_TextChanged;
            
            var searchField = WithHint(_searchBox, "Search genes (e.g., GFAP, MAP2, IBA1...)");
            Grid.SetColumn(searchField, 1);
            searchGrid.Children.Add(searchField);

            searchBorder.Child = searchGrid;
            mainStack.Children.Add(searchBorder);

            // Paste List section (collapsible)
            var pasteSection = CreatePasteListSection();
            mainStack.Children.Add(pasteSection);

            // Markers list (scrollable)
            var listBorder = new Border
            {
                Background = new SolidColorBrush(Colors.White),
                BorderBrush = new SolidColorBrush(Color.FromRgb(226, 232, 240)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(4),
                MaxHeight = 200
            };

            var scrollViewer = new ScrollViewer
            {
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
            };

            _markersListPanel = new StackPanel();
            PopulateMarkersList("");

            scrollViewer.Content = _markersListPanel;
            listBorder.Child = scrollViewer;
            mainStack.Children.Add(listBorder);

            // Checkbox for applying key markers
            _applyKeyMarkersCheckbox = new CheckBox
            {
                Content = "Apply key marker adjustments to scoring",
                IsChecked = _applyKeyMarkers,
                Margin = new Thickness(0, 10, 0, 5),
                FontSize = 11,
                Foreground = new SolidColorBrush(Color.FromRgb(100, 116, 139)) // slate-500
            };
            _applyKeyMarkersCheckbox.Checked += ApplyKeyMarkers_Changed;
            _applyKeyMarkersCheckbox.Unchecked += ApplyKeyMarkers_Changed;
            mainStack.Children.Add(_applyKeyMarkersCheckbox);

            // Classification-method selector. Quantitative = the redesigned scorer (margin specificity + rank
            // enrichment + detection likelihood); Standard = the shipped four-metric scorer. Key markers / priors /
            // exclusions work under both. The chosen method is applied on the next Reclassify.
            var methodLabel = new TextBlock
            {
                Text = "Classification method",
                FontSize = 11,
                FontWeight = FontWeights.SemiBold,
                Foreground = new SolidColorBrush(Color.FromRgb(100, 116, 139)),
                Margin = new Thickness(0, 8, 0, 2)
            };
            mainStack.Children.Add(methodLabel);

            _methodSelector = new ComboBox { FontSize = 11, Margin = new Thickness(0, 0, 0, 4) };
            _methodSelector.Items.Add(new ComboBoxItem { Content = "Profile correlation", Tag = "Profile" });
            _methodSelector.Items.Add(new ComboBoxItem { Content = "QScore classifier", Tag = "Quantitative" });
            _methodSelector.Items.Add(new ComboBoxItem { Content = "Standard (4-metric)", Tag = "Standard" });
            // Show the project's method, not a hardcoded first item — this panel is rebuilt on every cell-type
            // click, and a selector that keeps resetting to Quantitative is what the reclassify would apply.
            SetSelectedClassificationMethod(_classificationMethod);
            // Remember the user's own change so it survives the next rebuild too.
            _methodSelector.SelectionChanged += (s, e) =>
            {
                if (s is ComboBox combo && combo.SelectedItem is ComboBoxItem selected && selected.Tag is string tag)
                {
                    _classificationMethod = tag;
                    DescribeUseByMethod();
                    ShowSilentChannels();
                    RefreshMarkerCheck();   // each method has its own rule for a marker
                }
            };
            DescribeUseByMethod();
            _methodSelector.ToolTip = "Profile: the Spearman correlation of each cell with each class profile, then, for the two closest classes, your key markers counted again. Priors do not apply to it yet. It has a confidence threshold of its own, on the margin percentile (the Explorer's Min margin percentile slider), saved with the project and off (0) by default.\n" +
                                      "QScore: a quantitative classifier using margin-based specificity, rank enrichment (AUROC) and detection likelihood, fused as a product of experts.\n" +
                                      "Standard: Spearman + specificity + marker enrichment + coverage, averaged (what SCPBrowser has always shipped).\n" +
                                      "Key markers and exclusions apply to all three; priors to QScore and Standard. Click Reclassify to apply a change.";
            mainStack.Children.Add(_methodSelector);
            if (_transcriptomicData?.IsMarkerPanel == true)
                mainStack.Children.Add(new TextBlock
                {
                    Text = MarkerPanel.Recommendation,
                    TextWrapping = TextWrapping.Wrap,
                    FontSize = 11,
                    Foreground = new SolidColorBrush(Color.FromRgb(100, 116, 139)),
                    Margin = new Thickness(0, 0, 0, 4)
                });
            _silentChannelsText = new TextBlock
            {
                FontSize = 11,
                TextWrapping = TextWrapping.Wrap,
                Foreground = new SolidColorBrush(Color.FromRgb(180, 83, 9)),   // amber-700
                Margin = new Thickness(0, 0, 0, 4)
            };
            mainStack.Children.Add(_silentChannelsText);
            ShowSilentChannels();

            // Reclassify button (always visible, prominent green)
            var reclassifyButton = new Border
            {
                Background = new SolidColorBrush(Color.FromRgb(22, 163, 74)), // green-600
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(12, 8, 12, 8),
                Cursor = Cursors.Hand,
                Margin = new Thickness(0, 5, 0, 0),
                HorizontalAlignment = HorizontalAlignment.Center
            };
            var reclassifyButtonText = new TextBlock
            {
                Text = "🔄 Reclassify All Cells",
                FontSize = 12,
                FontWeight = FontWeights.SemiBold,
                Foreground = Brushes.White
            };
            reclassifyButton.Child = reclassifyButtonText;
            reclassifyButton.MouseLeftButtonUp += ReclassifyButton_Click;
            reclassifyButton.MouseEnter += (s, e) => reclassifyButton.Background = new SolidColorBrush(Color.FromRgb(21, 128, 61)); // green-700
            reclassifyButton.MouseLeave += (s, e) => reclassifyButton.Background = new SolidColorBrush(Color.FromRgb(22, 163, 74));
            mainStack.Children.Add(reclassifyButton);

            // Status text for reclassify feedback
            _reclassifyStatusText = new TextBlock
            {
                FontSize = 11,
                Margin = new Thickness(0, 5, 0, 0),
                TextWrapping = TextWrapping.Wrap,
                HorizontalAlignment = HorizontalAlignment.Center,
                Visibility = Visibility.Collapsed
            };
            mainStack.Children.Add(_reclassifyStatusText);

            mainBorder.Child = mainStack;
            CellTypeDetailsPanel.Children.Add(mainBorder);
        }

        private CheckBox _applyKeyMarkersCheckbox;
        private ComboBox _methodSelector;

        private TextBlock _reclassifyStatusText;
        private TextBlock _silentChannelsText;
        // The notes of the reference shown, by method: the panel is rebuilt at every click on a cell type.
        private readonly Dictionary<string, string> _silentChannelNotes = new();
        private TranscriptomicDatabase _silentChannelNotesOf;

        /// <summary>Says under the method selector which of the method's metrics the reference gives nothing to work with.</summary>
        private void ShowSilentChannels()
        {
            if (_silentChannelsText == null) return;
            if (!ReferenceEquals(_silentChannelNotesOf, _transcriptomicData))
                _silentChannelNotes.Clear();
            _silentChannelNotesOf = _transcriptomicData;
            if (!_silentChannelNotes.TryGetValue(_classificationMethod, out string note))
                _silentChannelNotes[_classificationMethod] = note = ClassifierMethods.SilentChannelsNote(_classificationMethod, _transcriptomicData);
            _silentChannelsText.Text = note;
            _silentChannelsText.Visibility = note.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        private TextBox _pasteTextBox;
        private TextBlock _pasteResultText;
        private Border _pasteExpanderContent;

        private UIElement CreatePasteListSection()
        {
            var container = new StackPanel { Margin = new Thickness(0, 0, 0, 10) };

            // Toggle button
            var toggleButton = new Border
            {
                Background = new SolidColorBrush(Color.FromRgb(254, 249, 195)), // amber-100
                BorderBrush = new SolidColorBrush(Color.FromRgb(251, 191, 36)), // amber-400
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(8, 5, 8, 5),
                Cursor = Cursors.Hand
            };

            var toggleContent = new StackPanel { Orientation = Orientation.Horizontal };
            var toggleIcon = new TextBlock
            {
                Text = "📋",
                FontSize = 12,
                Margin = new Thickness(0, 0, 5, 0),
                VerticalAlignment = VerticalAlignment.Center
            };
            toggleContent.Children.Add(toggleIcon);

            var toggleText = new TextBlock
            {
                Text = "Paste gene list (separated by commas, spaces or lines)",
                FontSize = 11,
                Foreground = new SolidColorBrush(Color.FromRgb(146, 64, 14)), // amber-800
                VerticalAlignment = VerticalAlignment.Center
            };
            toggleContent.Children.Add(toggleText);

            var toggleArrow = new TextBlock
            {
                Text = " ▼",
                FontSize = 9,
                Foreground = new SolidColorBrush(Color.FromRgb(180, 83, 9)),
                VerticalAlignment = VerticalAlignment.Center
            };
            toggleContent.Children.Add(toggleArrow);

            toggleButton.Child = toggleContent;

            // Expandable content (hidden by default)
            _pasteExpanderContent = new Border
            {
                Background = new SolidColorBrush(Colors.White),
                BorderBrush = new SolidColorBrush(Color.FromRgb(251, 191, 36)),
                BorderThickness = new Thickness(1, 0, 1, 1),
                CornerRadius = new CornerRadius(0, 0, 4, 4),
                Padding = new Thickness(10),
                Visibility = Visibility.Collapsed
            };

            var expanderStack = new StackPanel();

            // TextBox for pasting
            _pasteTextBox = new TextBox
            {
                Height = 60,
                TextWrapping = TextWrapping.Wrap,
                AcceptsReturn = true,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                FontSize = 11,
                FontFamily = new FontFamily("Consolas"),
                BorderBrush = new SolidColorBrush(Color.FromRgb(226, 232, 240)),
                Padding = new Thickness(5)
            };

            expanderStack.Children.Add(WithHint(_pasteTextBox, "Paste genes here: GFAP, S100B, AQP4, ALDH1L1, SLC1A3"));

            // Button row
            var buttonRow = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Margin = new Thickness(0, 8, 0, 0)
            };

            var addButton = new Border
            {
                Background = new SolidColorBrush(Color.FromRgb(245, 158, 11)), // amber-500
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(12, 6, 12, 6),
                Cursor = Cursors.Hand
            };
            var addButtonText = new TextBlock
            {
                Text = "Add Markers",
                FontSize = 11,
                FontWeight = FontWeights.SemiBold,
                Foreground = Brushes.White
            };
            addButton.Child = addButtonText;
            addButton.MouseLeftButtonUp += PasteAddButton_Click;
            addButton.MouseEnter += (s, e) => addButton.Background = new SolidColorBrush(Color.FromRgb(217, 119, 6)); // amber-600
            addButton.MouseLeave += (s, e) => addButton.Background = new SolidColorBrush(Color.FromRgb(245, 158, 11));

            buttonRow.Children.Add(addButton);

            // Clear button
            var clearButton = new Border
            {
                Background = Brushes.Transparent,
                Padding = new Thickness(12, 6, 12, 6),
                Cursor = Cursors.Hand,
                Margin = new Thickness(10, 0, 0, 0)
            };
            var clearButtonText = new TextBlock
            {
                Text = "Clear the markers of this cell type",
                FontSize = 11,
                Foreground = new SolidColorBrush(Color.FromRgb(180, 83, 9)),
                TextDecorations = TextDecorations.Underline
            };
            clearButton.Child = clearButtonText;
            clearButton.MouseLeftButtonUp += ClearMarkersOfType_Click;

            buttonRow.Children.Add(clearButton);
            expanderStack.Children.Add(buttonRow);

            // Result text
            _pasteResultText = new TextBlock
            {
                FontSize = 11,
                Margin = new Thickness(0, 8, 0, 0),
                TextWrapping = TextWrapping.Wrap,
                Visibility = Visibility.Collapsed
            };
            expanderStack.Children.Add(_pasteResultText);

            _pasteExpanderContent.Child = expanderStack;

            // Toggle click behavior
            toggleButton.MouseLeftButtonUp += (s, e) =>
            {
                if (_pasteExpanderContent.Visibility == Visibility.Collapsed)
                {
                    _pasteExpanderContent.Visibility = Visibility.Visible;
                    toggleArrow.Text = " ▲";
                    toggleButton.CornerRadius = new CornerRadius(4, 4, 0, 0);
                }
                else
                {
                    _pasteExpanderContent.Visibility = Visibility.Collapsed;
                    toggleArrow.Text = " ▼";
                    toggleButton.CornerRadius = new CornerRadius(4);
                }
            };

            container.Children.Add(toggleButton);
            container.Children.Add(_pasteExpanderContent);

            return container;
        }

        private void PasteAddButton_Click(object sender, MouseButtonEventArgs e)
        {
            var text = _pasteTextBox.Text;
            if (string.IsNullOrWhiteSpace(text))
            {
                _pasteResultText.Text = "Please paste a list of genes first.";
                _pasteResultText.Foreground = new SolidColorBrush(Color.FromRgb(220, 38, 38)); // red
                _pasteResultText.Visibility = Visibility.Visible;
                return;
            }

            // A gene name holds no space, so commas, semicolons, spaces, tabs and lines all part two genes
            var inputGenes = text
                .Split(new[] { ',', ';', '\n', '\r', '\t', ' ' }, StringSplitOptions.RemoveEmptyEntries)
                .Distinct(GeneNameUtility.Comparer)
                .ToList();

            if (inputGenes.Count == 0)
            {
                _pasteResultText.Text = "No valid genes found in input.";
                _pasteResultText.Foreground = new SolidColorBrush(Color.FromRgb(220, 38, 38));
                _pasteResultText.Visibility = Visibility.Visible;
                return;
            }

            // A gene is looked for in the whole reference, in this cell type first: a gene only other types express can be
            // a marker too, one expected low here. It is written as the reference writes it.
            string InReference(string gene) => new[] { _currentProfile }.Concat(_transcriptomicData.CellTypeProfiles.Values)
                .Select(profile => profile.MedianExpression.ContainsKey(gene)
                    ? profile.MedianExpression.Keys.First(name => GeneNameUtility.Comparer.Equals(name, gene)) : null)
                .FirstOrDefault(name => name != null);

            var foundGenes = new List<string>();
            var notExpressedHere = new List<string>();
            var notFoundGenes = new List<string>();
            foreach (var gene in inputGenes)
            {
                if (InReference(gene) is not string name)
                {
                    notFoundGenes.Add(gene);
                    continue;
                }
                foundGenes.Add(name);
                CurrentMarkers().Add(name);
                if (!(_currentProfile.MedianExpression.TryGetValue(name, out double level) && level > 0))
                    notExpressedHere.Add(name);
            }

            // Build result message
            var resultParts = new List<string>();
            if (foundGenes.Count > 0)
            {
                resultParts.Add($"✓ Added {foundGenes.Count}: {string.Join(", ", foundGenes)}");
            }
            if (notExpressedHere.Count > 0)
            {
                resultParts.Add($"Not expressed in {_currentCellType}: {string.Join(", ", notExpressedHere)}. Tick \"expected low\" for a gene that is a marker by its absence.");
            }
            if (notFoundGenes.Count > 0)
            {
                resultParts.Add($"✗ Not in the reference: {string.Join(", ", notFoundGenes)}");
            }

            _pasteResultText.Text = string.Join("\n", resultParts);
            _pasteResultText.Foreground = notFoundGenes.Count + notExpressedHere.Count > 0 
                ? new SolidColorBrush(Color.FromRgb(180, 83, 9)) // amber warning
                : new SolidColorBrush(Color.FromRgb(22, 163, 74)); // green success
            _pasteResultText.Visibility = Visibility.Visible;

            // Refresh the markers list
            PopulateMarkersList(_searchBox.Text);

            // Update count text and fire event
            RefreshMarkersCountText();

            // Fire event for each added marker
            if (foundGenes.Count > 0)
            {
                OnKeyMarkersChanged(new HashSet<string>(CurrentMarkers(), GeneNameUtility.Comparer));
            }

            // Clear the textbox
            _pasteTextBox.Text = "";
        }

        private void ClearMarkersOfType_Click(object sender, MouseButtonEventArgs e)
        {
            int count = CurrentMarkers().Count;
            if (count == 0)
                SayUnderPaste($"{_currentCellType} has no key markers.");
            else if (MessageBox.Show($"Clear the {CountText.Of(count, "key marker")} of {_currentCellType}?\n\nThe markers of the other cell types stay.",
                         "Clear Key Markers", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes)
                ClearMarkersOfType();
        }

        /// <summary>Clears the key markers of the cell type shown; those of the other types stay.</summary>
        private void ClearMarkersOfType()
        {
            var markers = CurrentMarkers();
            SayUnderPaste($"Cleared {CountText.Of(markers.Count, "marker")} of {_currentCellType}.");
            markers.Clear();
            PopulateMarkersList(_searchBox.Text);
            RefreshMarkersCountText();
            OnKeyMarkersChanged(new HashSet<string>());
        }

        private void SayUnderPaste(string text)
        {
            _pasteResultText.Text = text;
            _pasteResultText.Foreground = new SolidColorBrush(Color.FromRgb(100, 116, 139)); // slate
            _pasteResultText.Visibility = Visibility.Visible;
        }

        private void ApplyKeyMarkers_Changed(object sender, RoutedEventArgs e)
        {
            bool apply = (sender as CheckBox)?.IsChecked == true;
            if (apply == _applyKeyMarkers)
                return;
            _applyKeyMarkers = apply;
            SaveSetting(path => ClassificationSettingsStore.SaveApplyKeyMarkersAsync(path, apply));
        }

        private void ReclassifyButton_Click(object sender, MouseButtonEventArgs e)
        {
            bool applyMarkers = _applyKeyMarkers;
            
            // Distinct marker genes across all cell types (a gene marking two types is still one marker)
            int totalMarkers = _keyMarkers.Values.SelectMany(m => m).Distinct(StringComparer.OrdinalIgnoreCase).Count();
            
            // If checkbox is on but no markers defined, classify without markers
            if (applyMarkers && totalMarkers == 0)
                applyMarkers = false;

            if (applyMarkers)
            {
                _reclassifyStatusText.Text = $"Reclassifying with {CountText.Of(totalMarkers, "key marker")}...";
            }
            else
            {
                _reclassifyStatusText.Text = "Reclassifying (baseline - no marker adjustments)...";
            }
            _reclassifyStatusText.Foreground = new SolidColorBrush(Color.FromRgb(22, 163, 74)); // green
            _reclassifyStatusText.Visibility = Visibility.Visible;

            // Fire event to trigger reclassification
            ReclassifyRequested?.Invoke(this, new ReclassifyRequestedEventArgs
            {
                ApplyKeyMarkers = applyMarkers,
                ClassificationMethod = SelectedClassificationMethod
            });
        }

        /// <summary>
        /// The project's classifier method. Held outside the ComboBox because the whole key-markers panel —
        /// selector included — is rebuilt every time a cell type is picked; without this field the rebuilt
        /// selector reverts to "Quantitative" and the next reclassify silently switches a Standard project.
        /// </summary>
        private string _classificationMethod = ProjectClassificationMethod.Default;

        /// <summary>The classifier method currently selected ("Profile", "Quantitative" or "Standard").</summary>
        public string SelectedClassificationMethod =>
            (_methodSelector?.SelectedItem as ComboBoxItem)?.Tag as string ?? _classificationMethod;

        /// <summary>Reflects the project's saved method in the selector (called when the panel is populated).</summary>
        public void SetSelectedClassificationMethod(string method)
        {
            // Record it even when the selector does not exist yet: the panel is only built once a cell type
            // is clicked, which is normally after the host has told us what the project uses.
            _classificationMethod = ClassifierMethods.Normalize(method, ClassifierMethods.QScore);

            if (_methodSelector == null) return;
            foreach (var item in _methodSelector.Items)
                if (item is ComboBoxItem ci && (ci.Tag as string) == _classificationMethod) { _methodSelector.SelectedItem = ci; return; }
        }

        /// <summary>The check of each key marker of the cell type shown, by gene name.</summary>
        public IReadOnlyList<MarkerCheckResult> MarkerChecks() =>
            _currentCellType == null || _transcriptomicData == null
                ? Array.Empty<MarkerCheckResult>()
                : CurrentMarkers().OrderBy(g => g, StringComparer.OrdinalIgnoreCase)
                                  .Select(g => MarkerCheck.Check(_transcriptomicData, _currentCellType, g,
                                                                 MarkerOption(_currentCellType, g).Direction)).ToList();

        // The profiles of the loaded reference as the Profile method uses them, and the class shown beside each other one;
        // made when a check first needs them and dropped with the reference.
        private ProfileClassifier? _profiles;
        private readonly Dictionary<string, List<(string Other, MarkerEvidence.ProfilePair Pair)>> _pairsOfClass = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// The classes against which the Profile method does not count this marker, by the method's own rule: it compares the
        /// place of the gene among the genes of each profile, while the levels listed here are compared as they are, so a
        /// marker that is highest in its class can still be refused. Empty when it always counts.
        /// </summary>
        private List<string> NotCountedAgainst(MarkerCheckResult check)
        {
            if (_transcriptomicData.CellTypeProfiles.Count < 2)
                return new List<string>();
            if (!_pairsOfClass.TryGetValue(check.DeclaredClass, out var pairs))
            {
                _profiles ??= new ProfileClassifier(_transcriptomicData);
                var own = _profiles.ProfileOf(check.DeclaredClass);
                pairs = own == null ? new() : _profiles.Classes.Where(c => !string.Equals(c, check.DeclaredClass, StringComparison.OrdinalIgnoreCase))
                    .Select(c => (c, new MarkerEvidence.ProfilePair(own, _profiles.ProfileOf(c)))).ToList();
                _pairsOfClass[check.DeclaredClass] = pairs;
            }
            return pairs.Where(p => !p.Pair.Counts(check.Gene, check.Direction)).Select(p => p.Other).ToList();
        }

        /// <summary>Lists the check of each key marker of the cell type shown, under the marker count.</summary>
        private void RefreshMarkerCheck()
        {
            if (_markerCheckPanel == null)
                return;
            _markerCheckPanel.Children.Clear();
            var flagged = new SolidColorBrush(Color.FromRgb(185, 28, 28));   // red-700
            var agreed = new SolidColorBrush(Color.FromRgb(21, 128, 61));    // green-700
            var detail = new SolidColorBrush(Color.FromRgb(120, 53, 15));    // amber-900
            foreach (var check in MarkerChecks())
            {
                var line = new TextBlock { FontSize = 11, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 0), Tag = check };
                line.Inlines.Add(new System.Windows.Documents.Run(check.Gene) { FontWeight = FontWeights.SemiBold });
                line.Inlines.Add(new System.Windows.Documents.Run(": " + check.Summary) { Foreground = check.IsFlagged ? flagged : agreed });
                _markerCheckPanel.Children.Add(line);
                _markerCheckPanel.Children.Add(MarkerOptionControls(check.Gene));
                if (check.Outcome == MarkerCheckOutcome.AbsentFromReference)
                    continue;
                _markerCheckPanel.Children.Add(new TextBlock
                {
                    FontSize = 10,
                    TextWrapping = TextWrapping.Wrap,
                    Foreground = detail,
                    Margin = new Thickness(12, 0, 0, 0),
                    Text = string.Join("  ·  ", check.Classes.Select(c => $"{c.Class} {c.Level:0.##} ({c.Detection:P0} of cells)")),
                });
                if (_classificationMethod == ClassifierMethods.Profile && MarkerOption(_currentCellType, check.Gene).Strength != MarkerStrength.Off
                    && NotCountedAgainst(check) is { Count: > 0 } refusing)
                    _markerCheckPanel.Children.Add(new TextBlock
                    {
                        FontSize = 10,
                        TextWrapping = TextWrapping.Wrap,
                        Foreground = flagged,
                        Margin = new Thickness(12, 0, 0, 0),
                        Text = $"The Profile method does not count it against {string.Join(", ", refusing)}: among the genes of each class it does not rank {(check.Direction == MarkerDirection.Low ? "lower" : "higher")} here.",
                    });
            }
        }

        /// <summary>The weight (Off, Normal, Strong) and "expected low" controls of one key marker of the cell type shown.</summary>
        private StackPanel MarkerOptionControls(string gene)
        {
            var option = MarkerOption(_currentCellType, gene);
            var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(12, 2, 0, 0) };
            row.Children.Add(new TextBlock { Text = "Weight:", FontSize = 10, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 4, 0) });
            var weight = new ComboBox
            {
                ItemsSource = new[] { MarkerStrength.Off, MarkerStrength.Normal, MarkerStrength.Strong },
                SelectedItem = option.Strength,
                FontSize = 10,
                Width = 72,
                Tag = gene,
                ToolTip = "How much this marker counts: Off, Normal or Strong",
            };
            var low = new CheckBox
            {
                Content = "expected low",
                IsChecked = option.Direction == MarkerDirection.Low,
                FontSize = 10,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(8, 0, 0, 0),
                Tag = gene,
                ToolTip = "Tick when this gene is expected lower in this cell type than in the others",
            };
            void Changed() => SetMarkerOption(gene, weight.SelectedItem is MarkerStrength s ? s : MarkerStrength.Normal,
                                              low.IsChecked == true ? MarkerDirection.Low : MarkerDirection.High);
            weight.SelectionChanged += (_, _) => Changed();
            low.Checked += (_, _) => Changed();
            low.Unchecked += (_, _) => Changed();
            row.Children.Add(weight);
            row.Children.Add(low);
            return row;
        }

        /// <summary>Refreshes what depends on the key markers of the cell type shown and tells the listeners.</summary>
        private void OnKeyMarkersChanged(HashSet<string> markers)
        {
            RefreshMarkerCheck();
            KeyMarkersChanged?.Invoke(this, new KeyMarkersChangedEventArgs { CellType = _currentCellType, Markers = markers });
        }

        private void RefreshMarkersCountText()
        {
            int count = CurrentMarkers().Count;
            _markersCountText.Text = count == 0 ? "No markers selected - click genes below to add" : $"{CountText.Of(count, "marker")} selected";
            _markersCountText.FontStyle = count == 0 ? FontStyles.Italic : FontStyles.Normal;
        }

        private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            PopulateMarkersList(_searchBox.Text);
        }

        private void PopulateMarkersList(string searchFilter)
        {
            if (_markersListPanel == null || _currentProfile == null)
                return;

            _markersListPanel.Children.Clear();

            var selectedMarkers = CurrentMarkers();
            // The genes this type expresses, and its markers it does not express, which can only be taken back from here
            var allGenes = _currentProfile.MedianExpression
                .Where(g => g.Value > 0)
                .Concat(selectedMarkers.Where(m => !(_currentProfile.MedianExpression.TryGetValue(m, out double level) && level > 0))
                    .Select(m => new KeyValuePair<string, double>(m, 0)))
                .OrderByDescending(g => g.Value)
                .ToList();

            // Filter by search
            if (!string.IsNullOrWhiteSpace(searchFilter))
            {
                allGenes = allGenes
                    .Where(g => g.Key.IndexOf(searchFilter, StringComparison.OrdinalIgnoreCase) >= 0)
                    .ToList();
            }

            // Sort: selected markers first, then by expression
            var sortedGenes = allGenes
                .OrderByDescending(g => selectedMarkers.Contains(g.Key) ? 1 : 0)
                .ThenByDescending(g => g.Value)
                .Take(50) // Limit for performance
                .ToList();

            foreach (var gene in sortedGenes)
            {
                var isSelected = selectedMarkers.Contains(gene.Key);
                var geneRow = CreateGeneRow(gene.Key, gene.Value, isSelected);
                _markersListPanel.Children.Add(geneRow);
            }

            if (sortedGenes.Count == 0)
            {
                var noResultsText = new TextBlock
                {
                    Text = "No genes found matching your search",
                    FontStyle = FontStyles.Italic,
                    Foreground = Brushes.Gray,
                    Margin = new Thickness(10),
                    HorizontalAlignment = HorizontalAlignment.Center
                };
                _markersListPanel.Children.Add(noResultsText);
            }
        }

        private Border CreateGeneRow(string geneName, double medianExpression, bool isSelected)
        {
            var border = new Border
            {
                Background = isSelected 
                    ? new SolidColorBrush(Color.FromRgb(254, 249, 195)) // amber-100
                    : new SolidColorBrush(Colors.White),
                BorderBrush = isSelected
                    ? new SolidColorBrush(Color.FromRgb(251, 191, 36)) // amber-400
                    : new SolidColorBrush(Color.FromRgb(241, 245, 249)), // slate-100
                BorderThickness = new Thickness(0, 0, 0, 1),
                Padding = new Thickness(10, 8, 10, 8),
                Cursor = Cursors.Hand,
                Tag = geneName
            };

            // Hover effect
            border.MouseEnter += (s, e) =>
            {
                if (!isSelected)
                    border.Background = new SolidColorBrush(Color.FromRgb(248, 250, 252));
            };
            border.MouseLeave += (s, e) =>
            {
                if (!isSelected)
                    border.Background = new SolidColorBrush(Colors.White);
            };

            // Click to toggle
            border.MouseLeftButtonUp += GeneRow_Click;

            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto }); // Star icon
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) }); // Gene name
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto }); // Specificity
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto }); // Expression

            // Star icon (filled if selected)
            var starText = new TextBlock
            {
                Text = isSelected ? "★" : "☆",
                FontSize = 14,
                Foreground = isSelected 
                    ? new SolidColorBrush(Color.FromRgb(245, 158, 11)) // amber-500
                    : new SolidColorBrush(Color.FromRgb(203, 213, 225)), // slate-300
                Margin = new Thickness(0, 0, 8, 0),
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(starText, 0);
            grid.Children.Add(starText);

            // Gene name
            var nameText = new TextBlock
            {
                Text = geneName,
                FontSize = 12,
                FontFamily = new FontFamily("Consolas"),
                FontWeight = isSelected ? FontWeights.SemiBold : FontWeights.Normal,
                Foreground = isSelected
                    ? new SolidColorBrush(Color.FromRgb(146, 64, 14)) // amber-800
                    : new SolidColorBrush(Colors.Black),
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(nameText, 1);
            grid.Children.Add(nameText);

            // Specificity indicator
            int expressing = _typesExpressing?.GetValueOrDefault(geneName) ?? 0, types = _transcriptomicData?.CellTypeProfiles.Count ?? 0;
            string specLabel = $"{expressing} of {types} types";
            Color specColor = expressing == 1 && medianExpression > 0
                ? Color.FromRgb(22, 163, 74)   // green-600: this type alone
                : expressing * 2 <= types
                    ? Color.FromRgb(161, 98, 7)   // yellow-700: at most half of the types
                    : Color.FromRgb(100, 116, 139); // slate-500

            var specBorder = new Border
            {
                Background = new SolidColorBrush(Color.FromArgb(30, specColor.R, specColor.G, specColor.B)),
                BorderBrush = new SolidColorBrush(specColor),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(3),
                Padding = new Thickness(4, 1, 4, 1),
                Margin = new Thickness(0, 0, 10, 0),
                VerticalAlignment = VerticalAlignment.Center,
                ToolTip = expressing == 0 ? "No cell type of the reference expresses this gene"
                    : $"Expressed in {expressing} of the {types} cell types of the reference (median above zero).\nThe fewer, the better it tells a cell type apart."
            };
            var specText = new TextBlock
            {
                Text = specLabel,
                FontSize = 9,
                Foreground = new SolidColorBrush(specColor),
                FontWeight = FontWeights.SemiBold
            };
            specBorder.Child = specText;
            Grid.SetColumn(specBorder, 2);
            grid.Children.Add(specBorder);

            // Expression value
            var exprText = new TextBlock
            {
                Text = medianExpression.ToString("F1"),
                FontSize = 11,
                FontWeight = FontWeights.SemiBold,
                Foreground = new SolidColorBrush(Color.FromRgb(16, 185, 129)), // emerald-500
                VerticalAlignment = VerticalAlignment.Center,
                MinWidth = 50,
                TextAlignment = TextAlignment.Right,
                ToolTip = $"Median expression: {medianExpression:F2}"
            };
            Grid.SetColumn(exprText, 3);
            grid.Children.Add(exprText);

            border.Child = grid;
            return border;
        }

        private void GeneRow_Click(object sender, MouseButtonEventArgs e)
        {
            if (sender is Border border && border.Tag is string geneName && _currentCellType != null)
            {
                var selectedMarkers = CurrentMarkers();
                
                if (selectedMarkers.Contains(geneName))
                    selectedMarkers.Remove(geneName);
                else
                    selectedMarkers.Add(geneName);

                PopulateMarkersList(_searchBox.Text);
                RefreshMarkersCountText();

                // Raise event to notify listeners
                OnKeyMarkersChanged(new HashSet<string>(selectedMarkers, GeneNameUtility.Comparer));
            }
        }

        private void ShowTopExpressedGenes(CellTypeProfile profile)
        {
            // Top expressed genes
            var topGenes = profile.MedianExpression
                .OrderByDescending(g => g.Value)
                .Take(30);

            var topGenesTitle = new TextBlock
            {
                Text = "Top 30 Expressed Genes",
                FontSize = 14,
                FontWeight = FontWeights.SemiBold,
                Margin = new Thickness(0, 10, 0, 10)
            };
            CellTypeDetailsPanel.Children.Add(topGenesTitle);

            var genesStackPanel = new StackPanel();
            foreach (var gene in topGenes)
            {
                var geneBorder = new Border
                {
                    Background = new SolidColorBrush(Color.FromRgb(248, 250, 252)),
                    BorderBrush = new SolidColorBrush(Color.FromRgb(226, 232, 240)),
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(4),
                    Padding = new Thickness(10, 8, 10, 8),
                    Margin = new Thickness(0, 2, 0, 2)
                };

                var geneGrid = new Grid();
                geneGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                geneGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                var geneNameText = new TextBlock
                {
                    Text = gene.Key,
                    FontSize = 12,
                    FontFamily = new FontFamily("Consolas"),
                    VerticalAlignment = VerticalAlignment.Center
                };
                Grid.SetColumn(geneNameText, 0);
                geneGrid.Children.Add(geneNameText);

                var expressionText = new TextBlock
                {
                    Text = gene.Value.ToString("F2"),
                    FontSize = 11,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = new SolidColorBrush(Color.FromRgb(16, 185, 129)),
                    VerticalAlignment = VerticalAlignment.Center
                };
                Grid.SetColumn(expressionText, 1);
                geneGrid.Children.Add(expressionText);

                geneBorder.Child = geneGrid;
                genesStackPanel.Children.Add(geneBorder);
            }

            CellTypeDetailsPanel.Children.Add(genesStackPanel);
        }

        private Border CreateStatBox(string label, string value, string colorHex)
        {
            var color = (Color)ColorConverter.ConvertFromString(colorHex);

            var border = new Border
            {
                Background = new SolidColorBrush(Colors.White),
                BorderBrush = new SolidColorBrush(Color.FromRgb(226, 232, 240)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(15),
                Margin = new Thickness(0, 0, 10, 10)
            };

            var stack = new StackPanel();

            var labelBlock = new TextBlock
            {
                Text = label,
                FontSize = 11,
                Foreground = new SolidColorBrush(Color.FromRgb(100, 116, 139))
            };
            stack.Children.Add(labelBlock);

            var valueBlock = new TextBlock
            {
                Text = value,
                FontSize = 20,
                FontWeight = FontWeights.Bold,
                Foreground = new SolidColorBrush(color)
            };
            stack.Children.Add(valueBlock);

            border.Child = stack;
            return border;
        }
    }

    public class KeyMarkersChangedEventArgs : EventArgs
    {
        public string CellType { get; set; }
        public HashSet<string> Markers { get; set; }
    }

    public class ReclassifyRequestedEventArgs : EventArgs
    {
        public bool ApplyKeyMarkers { get; set; }
        /// <summary>
        /// Selected classifier method to persist and apply ("Profile", "Quantitative" or "Standard"); null keeps the
        /// project's own method (ProjectClassificationMethod).
        /// </summary>
        public string ClassificationMethod { get; set; }
    }

    public class CellTypeExclusionsChangedEventArgs : EventArgs
    {
        public HashSet<string> ExcludedCellTypes { get; set; }
    }

    public class PriorWeightsChangedEventArgs : EventArgs
    {
        public string CellType { get; set; }
        public double Weight { get; set; }
    }
}