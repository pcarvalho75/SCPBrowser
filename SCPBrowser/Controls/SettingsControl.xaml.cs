using System;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using SCPBrowser.Services;

namespace SCPBrowser
{
    public partial class SettingsControl : UserControl
    {
        // Must match MainWindow's SETTING_PROTEIN_CUTOFF: the Explorer spinner and this page edit the same
        // per-project value, and MainWindow reads it back when the project is opened.
        private const string SettingKeyProteinCutoff = "ProteinCutoff";

        public event EventHandler SettingsSaved;

        /// <summary>
        /// Raised with the new value when the minimum-proteins-per-cell QC gate is changed here, so the host can
        /// re-filter the OPEN session. Without this the setting only took effect on the next project open, which
        /// silently moved cell counts between sessions.
        /// </summary>
        public event EventHandler<int> ProteinCutoffSaved;

        private ProjectDatabaseService _databaseService;

        // The cutoff as it stood when the page was loaded, so Save can tell the user when it actually changed.
        private int _loadedProteinCutoff = DataFilterService.DefaultProteinCutoff;

        public SettingsControl()
        {
            InitializeComponent();
            IsVisibleChanged += SettingsControl_IsVisibleChanged;
            LoadSettingsFromGlobal();
        }

        public void SetDatabaseService(ProjectDatabaseService db)
        {
            _databaseService = db;
            _loads++;   // a read of the project before, still running, is dropped
            if (IsVisible)
                _ = LoadSettingsAsync();
        }

        private void LoadSettingsFromGlobal()
        {
            ConfidenceThresholdUpDown.Value = Settings.Default.ClassificationConfidenceThreshold;

            // The protein cutoff is stored per project, not globally, so with no project open all we can show
            // is the factory default.
            _loadedProteinCutoff = DataFilterService.DefaultProteinCutoff;
            ProteinCutoffUpDown.Value = _loadedProteinCutoff;
        }

        /// <summary>Counts the loads of the page: only the last one started may fill it.</summary>
        private int _loads;

        /// <summary>How a project's setting is read; a test replaces it on its own page to hold a read back.</summary>
        private Func<ProjectDatabaseService, string, System.Threading.Tasks.Task<string>> _readSetting = (db, key) => db.GetSettingAsync(key);

        /// <summary>
        /// Shows the settings of the project the page has now. Until they are read the page still shows other values, so
        /// Save is off; a read that ends after another load started, or the project changed, is dropped.
        /// </summary>
        private async System.Threading.Tasks.Task LoadSettingsAsync()
        {
            int load = ++_loads;
            var database = _databaseService;
            if (database == null)
            {
                LoadSettingsFromGlobal();
                SaveButton.IsEnabled = true;
                return;
            }

            SaveButton.IsEnabled = false;
            string confidence, proteinCutoff;
            try
            {
                confidence = await _readSetting(database, "ClassificationConfidenceThreshold");
                proteinCutoff = await _readSetting(database, SettingKeyProteinCutoff);
            }
            catch (Exception ex)
            {
                if (load == _loads)
                    ShowStatusMessage("The settings of this project could not be read: " + ex.Message, false);
                return;
            }
            if (load != _loads)
                return;

            ConfidenceThresholdUpDown.Value = confidence != null && PersistedNumber.TryRead(confidence, out double c)
                ? c : Settings.Default.ClassificationConfidenceThreshold;

            _loadedProteinCutoff = proteinCutoff != null && PersistedNumber.TryRead(proteinCutoff, out int pc)
                ? pc : DataFilterService.DefaultProteinCutoff;
            ProteinCutoffUpDown.Value = _loadedProteinCutoff;
            SaveButton.IsEnabled = true;
        }


        private async void SaveSettings_Click(object sender, RoutedEventArgs e)
        {
            if (!SaveButton.IsEnabled)
                return;
            // Everything saved here goes to the project whose values the page shows, also when another opens meanwhile.
            var database = _databaseService;

            // Validate confidence threshold
            if (!ConfidenceThresholdUpDown.Value.HasValue || ConfidenceThresholdUpDown.Value.Value < 0 || ConfidenceThresholdUpDown.Value.Value > 1)
            {
                MessageBox.Show("Confidence Threshold must be between 0 and 1", "Invalid Value",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            // Validate protein cutoff
            if (!ProteinCutoffUpDown.Value.HasValue || ProteinCutoffUpDown.Value.Value < 0)
            {
                MessageBox.Show("Min. Proteins per Cell must be zero or greater", "Invalid Value",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            double conf = ConfidenceThresholdUpDown.Value ?? 0.5;
            int proteinCutoff = ProteinCutoffUpDown.Value.Value;

            // Always save to global as fallback
            Settings.Default.ClassificationConfidenceThreshold = conf;
            Settings.Default.Save();

            // The cutoff lives on the project. With none open, leave the box on the value the page loaded and say so.
            // The confidence threshold above is the user setting, and that one was saved.
            if (database == null)
            {
                ProteinCutoffUpDown.Value = _loadedProteinCutoff;
                ShowStatusMessage("Confidence threshold saved. Min. Proteins per Cell is stored with a project, and no project is open, so that cutoff was not saved.", false);
                SettingsSaved?.Invoke(this, EventArgs.Empty);
                return;
            }

            // Save to the project the settings were edited for, written the same on every computer (PersistedNumber).
            await database.SetSettingAsync("ClassificationConfidenceThreshold", PersistedNumber.Write(conf));
            await database.SetSettingAsync(SettingKeyProteinCutoff, PersistedNumber.Write(proteinCutoff));
            if (!ReferenceEquals(database, _databaseService))
                return;

            ShowStatusMessage("✓ Settings saved successfully!", true);
            SettingsSaved?.Invoke(this, EventArgs.Empty);

            // The QC gate decides how many cells enter PCA, UMAP, classification and export, so a change made here
            // must take effect NOW. Previously it was only read when a project was opened, which meant the user
            // changed it, saw nothing happen, and found the cell count had moved on some later open - a silent
            // change to a reported number. Hand it to the host so the live session re-filters immediately.
            if (database != null && proteinCutoff != _loadedProteinCutoff)
            {
                _loadedProteinCutoff = proteinCutoff;
                ProteinCutoffSaved?.Invoke(this, proteinCutoff);
            }
        }

        private void ResetDefaults_Click(object sender, RoutedEventArgs e)
        {
            var result = MessageBox.Show(
                "Reset all settings to default values?",
                "Reset Settings",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question);

            if (result == MessageBoxResult.Yes)
            {
                ConfidenceThresholdUpDown.Value = 0.1;
                ProteinCutoffUpDown.Value = DataFilterService.DefaultProteinCutoff;

                ShowStatusMessage("Settings reset to defaults (click Save to apply)", false);
            }
        }

        private void Close_Click(object sender, RoutedEventArgs e)
        {
            this.Visibility = Visibility.Collapsed;
        }

        private void SettingsControl_IsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
        {
            if (Visibility == Visibility.Visible)
                _ = LoadSettingsAsync();
        }

        private void ShowStatusMessage(string message, bool isSuccess)
        {
            SaveStatusText.Text = message;
            SaveStatusText.Foreground = isSuccess
                ? (System.Windows.Media.Brush)Application.Current.Resources["SuccessBrush"]
                : (System.Windows.Media.Brush)Application.Current.Resources["WarningBrush"];

            var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
            timer.Tick += (s, args) =>
            {
                SaveStatusText.Text = string.Empty;
                timer.Stop();
            };
            timer.Start();
        }
    }
}
