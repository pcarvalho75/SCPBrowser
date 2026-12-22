using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Input;
using Microsoft.Win32;
using SCPBrowser.Models;
using SCPBrowser.Services;

namespace SCPBrowser
{
    /// <summary>
    /// Imports a gene × sample .xlsx matrix (DIA-NN gene/pg matrix exported to Excel). Parses it into ProteomicsData,
    /// auto-derives the biological condition (cell type) from each sample's folder path, and persists it through the
    /// same tables the parquet importer uses so the reopen/analysis path works unchanged.
    /// </summary>
    public partial class ImportGeneMatrixDialog : Window
    {
        private readonly ParquetDataService _parquetService;
        private readonly PlateService _plateService;
        private readonly string _projectDirectory;

        private string _selectedFilePath;
        private ProteomicsData _parsedData;
        private bool _importing;

        private readonly ObservableCollection<RawFileInfo> _rawFiles = new();
        private readonly ObservableCollection<PlateInfo> _plates = new();


        public ImportGeneMatrixDialog(ParquetDataService parquetService, PlateService plateService, string projectDirectory)
        {
            InitializeComponent();
            _parquetService = parquetService;
            _plateService = plateService;
            _projectDirectory = projectDirectory;

            RawFilesDataGrid.ItemsSource = _rawFiles;
            PlateComboBox.ItemsSource = _plates;

            Loaded += async (_, __) => await LoadPlatesAsync();
        }

        private async System.Threading.Tasks.Task LoadPlatesAsync()
        {
            try
            {
                var plates = await _plateService.GetPlatesAsync();
                _plates.Clear();
                foreach (var p in plates) _plates.Add(p);
                if (_plates.Count > 0) PlateComboBox.SelectedIndex = 0;
            }
            catch { /* plate list is optional — a plate is auto-created on import if none is chosen */ }
        }

        private void BrowseFile_Click(object sender, RoutedEventArgs e)
        {
            if (_importing)
                return;

            var dlg = new OpenFileDialog
            {
                Filter = "Excel gene matrix (*.xlsx)|*.xlsx",
                Title = "Select a DIA-NN gene matrix (.xlsx)"
            };
            if (FilePicker.Show(dlg))
                PickFile(dlg.FileName);
        }

        /// <summary>Reads the picked matrix, shows its samples, and says what of it was not read as it stands in the file.</summary>
        private void PickFile(string path)
        {
            try
            {
                Mouse.OverrideCursor = Cursors.Wait;
                _selectedFilePath = path;
                FilePathTextBox.Text = _selectedFilePath;

                var notes = new GeneMatrixNotes();
                _parsedData = XlsxGeneMatrixParser.Parse(_selectedFilePath, notes);
                PopulateGrid(_parsedData);
                UpdateSummary();
                ImportButton.IsEnabled = _rawFiles.Count > 0;

                if (notes.Unread.Count > 0)
                    MessageBox.Show(GeneMatrixImport.UnreadCellsMessage(notes.Unread), "Cells Not Read", MessageBoxButton.OK, MessageBoxImage.Warning);
                if (notes.RepeatedGenes.Count > 0)
                    MessageBox.Show(MergedGenesMessage(notes.RepeatedGenes), "Import", MessageBoxButton.OK, MessageBoxImage.Warning);

                if (_rawFiles.Count == 0)
                    MessageBox.Show(
                        "No samples with detected genes were found. Make sure this is a DIA-NN gene matrix " +
                        "(gene symbols as rows, samples as columns, intensities in the cells).",
                        "Import", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            catch (Exception ex)
            {
                // Nothing of a file picked before stays under this one's name, and nothing can be imported.
                _parsedData = null;
                _selectedFilePath = null;
                _rawFiles.Clear();
                FilePathTextBox.Text = string.Empty;
                SummaryText.Text = string.Empty;
                ImportButton.IsEnabled = false;
                MessageBox.Show($"Could not read the Excel matrix:\n\n{ex.Message}", "Import",
                    MessageBoxButton.OK, MessageBoxImage.Error);
            }
            finally { Mouse.OverrideCursor = null; }
        }

        /// <summary>
        /// What the user is told when genes of the matrix have more than one row: which genes (the first 20, then a count),
        /// and that the values of their rows were added together.
        /// </summary>
        public static string MergedGenesMessage(IReadOnlyList<string> mergedGenes) =>
            $"{mergedGenes.Count} gene(s) have more than one row in this matrix. The values of their rows were added "
            + "together, in each sample's value and in its summed intensity alike:\n\n"
            + string.Join(", ", mergedGenes.Take(20))
            + (mergedGenes.Count > 20 ? $", and {mergedGenes.Count - 20} more." : ".");

        private void PopulateGrid(ProteomicsData data)
        {
            _rawFiles.Clear();
            foreach (var run in data.RawFileNames)
            {
                data.BiologicalConditionPerFile.TryGetValue(run, out var cond);
                _rawFiles.Add(new RawFileInfo
                {
                    RawFileName = run,
                    BiologicalCondition = cond ?? "",
                    ProteinCount = data.ProteinCountPerFile.TryGetValue(run, out var pc) ? pc : 0,
                    PeptideCount = data.PeptideCountPerFile.TryGetValue(run, out var pep) ? pep : 0,
                    TotalIonCurrent = data.TotalIonCurrentPerFile.TryGetValue(run, out var tic) ? tic : 0
                });
            }
        }

        private void UpdateSummary()
        {
            int conds = _rawFiles.Select(r => r.BiologicalCondition)
                                 .Where(c => !string.IsNullOrEmpty(c))
                                 .Distinct(StringComparer.OrdinalIgnoreCase).Count();
            long detected = _rawFiles.Sum(r => (long)r.ProteinCount);
            SummaryText.Text = $"{_rawFiles.Count} samples · {_parsedData.TotalProteinGroups:N0} genes · " +
                               $"{conds} condition(s) auto-detected from file paths · {detected:N0} detected values.";
        }

        private async void Import_Click(object sender, RoutedEventArgs e) =>
            await ImportAsync(() => DialogResult = true);

        private async System.Threading.Tasks.Task<bool> ImportAsync(Action? onSuccess)
        {
            if (_importing)
                return false;

            if (_parsedData == null || string.IsNullOrEmpty(_selectedFilePath) || _rawFiles.Count == 0)
            {
                MessageBox.Show("Select an Excel gene matrix first.", "Import",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
                return false;
            }

            string previousSummary = SummaryText.Text;
            try
            {
                _importing = true;
                ImportButton.IsEnabled = false;
                BrowseButton.IsEnabled = false;
                RawFilesDataGrid.IsEnabled = false;
                PlateComboBox.IsEnabled = false;
                CancelButton.IsEnabled = false;
                SummaryText.Text = "Importing the gene matrix. This window stays open until the import finishes.";
                Mouse.OverrideCursor = Cursors.Wait;

                // Reflect any edited conditions back into the parsed data (keeps the DB overlay consistent on reopen).
                foreach (var rf in _rawFiles)
                    if (!string.IsNullOrWhiteSpace(rf.BiologicalCondition))
                        _parsedData.BiologicalConditionPerFile[rf.RawFileName] = rf.BiologicalCondition.Trim();

                // The chosen plate, or a new one named after the file, made in the import's own transaction: a failed
                // import leaves neither a plate nor any row of its own, and no other import is touched.
                int? plateId = PlateComboBox.SelectedItem is PlateInfo sel ? sel.PlateId : null;
                await GeneMatrixImport.ImportAsync(_parquetService, _projectDirectory, _selectedFilePath, _parsedData,
                    _rawFiles.ToList(), plateId);
            }
            catch (Exception ex)
            {
                // Nothing of the failed import is in the project (one transaction) and its copied file is deleted.
                MessageBox.Show($"Import failed:\n\n{ex.Message}", "Import",
                    MessageBoxButton.OK, MessageBoxImage.Error);
                return false;
            }
            finally
            {
                Mouse.OverrideCursor = null;
                SummaryText.Text = previousSummary;
                BrowseButton.IsEnabled = true;
                RawFilesDataGrid.IsEnabled = true;
                PlateComboBox.IsEnabled = true;
                CancelButton.IsEnabled = true;
                ImportButton.IsEnabled = true;
                _importing = false;
            }

            onSuccess?.Invoke();
            return true;
        }

        private void Cancel_Click(object sender, RoutedEventArgs e)
        {
            if (!_importing)
                DialogResult = false;
        }

        protected override void OnClosing(CancelEventArgs e)
        {
            if (_importing)
            {
                e.Cancel = true;
                return;
            }

            base.OnClosing(e);
        }
    }
}
