using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Windows;
using SCPBrowser.Models;
using SCPBrowser.Services;

namespace SCPBrowser
{
    public partial class NewPlateDialog : Window
    {
        public PlateInfo PlateInfo { get; private set; }

        /// <summary>
        /// If the user attached a cellenONE isolation run, the resolved .Run folder; otherwise null.
        /// The caller persists the plate first, then imports this run against the new plate_id.
        /// </summary>
        public string? CellenOneRunDir { get; private set; }

        /// <summary>Number of isolated cells found in the attached cellenONE run (0 if none attached).</summary>
        public int CellenOneCellCount { get; private set; }

        private IReadOnlyCollection<string> _existingPlateNames = Array.Empty<string>();

        /// <summary>
        /// Names of the plates the project already holds. A name among them (ignoring case and surrounding spaces) is
        /// refused: plates are told apart by name in the plate bar, the legends and the saved plate colours.
        /// </summary>
        public IReadOnlyCollection<string> ExistingPlateNames
        {
            get => _existingPlateNames;
            set
            {
                _existingPlateNames = value ?? Array.Empty<string>();
                ValidateInputs();
            }
        }

        public NewPlateDialog()
        {
            InitializeComponent();
        }

        /// <summary>True when <paramref name="name"/> repeats one of <paramref name="existingNames"/>, ignoring case and surrounding spaces.</summary>
        public static bool IsNameTaken(string name, IEnumerable<string> existingNames)
        {
            string trimmed = (name ?? string.Empty).Trim();
            return trimmed.Length > 0 && existingNames != null &&
                   existingNames.Any(n => string.Equals((n ?? string.Empty).Trim(), trimmed, StringComparison.OrdinalIgnoreCase));
        }

        private void Input_Changed(object sender, System.Windows.Controls.TextChangedEventArgs e)
        {
            ValidateInputs();
        }

        private void ValidateInputs()
        {
            if (PlateNameTextBox == null || CreateButton == null || PlateNameMessage == null)
                return;

            string name = PlateNameTextBox.Text.Trim();
            bool taken = IsNameTaken(name, _existingPlateNames);
            PlateNameMessage.Text = taken
                ? $"This project already has a plate named \"{name}\". Choose another name."
                : string.Empty;
            PlateNameMessage.Visibility = taken ? Visibility.Visible : Visibility.Collapsed;
            CreateButton.IsEnabled = name.Length > 0 && !taken;
        }

        private async void ImportCellenOne_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new Microsoft.Win32.OpenFolderDialog
            {
                Title = "Select a cellenONE isolation .Run folder"
            };
            if (!FilePicker.Show(dlg))
                return;

            string folder = dlg.FolderName;
            ImportCellenOneButton.IsEnabled = false;
            try
            {
                // Off the screen's thread: a run folder can hold hundreds of files on a slow disk.
                var run = await System.Threading.Tasks.Task.Run(() => CellenOneParser.IsIsolationRun(folder) ? CellenOneParser.ParseRun(folder) : null);
                if (_closed)
                    return;
                if (run == null)
                {
                    MessageBox.Show(
                        "That folder doesn't look like a cellenONE isolation run (no *_isolated.xls found).\n\n" +
                        "Pick the '.Run' folder that contains the isolated cells.",
                        "No isolated cells",
                        MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }

                if (run.Cells.Count == 0)
                {
                    MessageBox.Show("No isolated cells were found in that run.", "Nothing to import",
                        MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }

                CellenOneRunDir = folder;
                CellenOneCellCount = run.Cells.Count;

                // Auto-fill empty fields only (never overwrite what the user already typed).
                if (string.IsNullOrWhiteSpace(PlateNameTextBox.Text))
                    PlateNameTextBox.Text = run.RunUid ?? Path.GetFileName(folder.TrimEnd('\\', '/'));
                // The run date the cellenONE reader gives in the round-trip form; any other text is left for the user.
                if (RunDatePicker.SelectedDate == null && MachineText.TryParseRoundTripDate(run.RunDate, out var dt))
                    RunDatePicker.SelectedDate = dt;
                if (string.IsNullOrWhiteSpace(InstrumentNameTextBox.Text) && !string.IsNullOrWhiteSpace(run.Instrument))
                    InstrumentNameTextBox.Text = run.Instrument;
                if (string.IsNullOrWhiteSpace(OperatorNameTextBox.Text) && !string.IsNullOrWhiteSpace(run.OperatorName))
                    OperatorNameTextBox.Text = run.OperatorName;

                CellenOneStatusText.Text = $"✓ {run.Cells.Count} cells from {Path.GetFileName(folder.TrimEnd('\\', '/'))}";
                ValidateInputs();
            }
            catch (Exception ex) when (!_closed)
            {
                MessageBox.Show($"Failed to read cellenONE run:\n\n{ex.Message}", "Import error",
                    MessageBoxButton.OK, MessageBoxImage.Error);
            }
            catch (Exception)
            {
                // The dialog was closed during the read: nobody asks any more.
            }
            finally
            {
                ImportCellenOneButton.IsEnabled = true;
            }
        }

        private bool _closed;

        protected override void OnClosed(EventArgs e)
        {
            _closed = true;
            base.OnClosed(e);
        }

        private void Create_Click(object sender, RoutedEventArgs e)
        {
            if (string.IsNullOrWhiteSpace(PlateNameTextBox.Text) || IsNameTaken(PlateNameTextBox.Text, _existingPlateNames))
            {
                ValidateInputs();
                return;
            }

            PlateInfo = new PlateInfo
            {
                PlateName = PlateNameTextBox.Text.Trim(),
                RunDate = RunDatePicker.SelectedDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "",
                InstrumentName = InstrumentNameTextBox.Text.Trim(),
                OperatorName = OperatorNameTextBox.Text.Trim(),
                Description = DescriptionTextBox.Text.Trim()
            };

            DialogResult = true;
        }

        private void Cancel_Click(object sender, RoutedEventArgs e)
        {
            DialogResult = false;
        }
    }
}
