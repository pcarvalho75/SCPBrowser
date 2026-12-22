using System;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using SCPBrowser.Services;

namespace SCPBrowser
{
    /// <summary>
    /// The sets of cell-type calls later classifications replaced (<see cref="EarlierCallsService"/>): bring one back, write
    /// it beside the present calls, or delete it.
    /// </summary>
    public partial class EarlierCallsDialog : Window
    {
        private readonly EarlierCallsService _service;

        /// <summary>True once a set was brought back: the caller shows the project's calls again.</summary>
        public bool Restored { get; private set; }

        public EarlierCallsDialog(EarlierCallsService service)
        {
            InitializeComponent();
            _service = service ?? throw new ArgumentNullException(nameof(service));
        }

        private EarlierCallSet Selected => SetsGrid.SelectedItem as EarlierCallSet;

        /// <summary>Reads the kept sets into the list.</summary>
        public async Task LoadAsync()
        {
            var sets = await _service.ListAsync();
            SetsGrid.ItemsSource = sets;
            if (sets.Count == 0)
                StatusText.Text = "No calls have been replaced in this project.";
        }

        private void SetsGrid_SelectionChanged(object sender, SelectionChangedEventArgs e) =>
            RestoreButton.IsEnabled = ExportButton.IsEnabled = DeleteButton.IsEnabled = Selected != null;

        private async void Restore_Click(object sender, RoutedEventArgs e) => await RunAsync(async set =>
        {
            await _service.RestoreAsync(set.Id);
            Restored = true;
            return $"The calls made on {set.MadeOn} are the project's calls again.";
        });

        private async void Export_Click(object sender, RoutedEventArgs e)
        {
            var dialog = new SaveFileDialog { Filter = "Tab-separated values (*.tsv)|*.tsv", FileName = "CellTypeCalls_Comparison.tsv", Title = "Export comparison" };
            if (Selected == null || !FilePicker.Show(dialog)) return;
            await RunAsync(async set =>
            {
                await _service.ExportComparisonAsync(set.Id, dialog.FileName);
                return "Exported.";
            });
        }

        private async void Delete_Click(object sender, RoutedEventArgs e)
        {
            if (Selected is not { } chosen || MessageBox.Show($"Delete the {chosen.Calls} earlier calls made on {chosen.MadeOn} for good?",
                    "Earlier Cell Type Calls", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
                return;
            await RunAsync(async set =>
            {
                await _service.DeleteAsync(set.Id);
                return "Deleted.";
            });
        }

        /// <summary>Runs one action on the selected set, with the buttons off meanwhile, then reads the list again.</summary>
        private async Task RunAsync(Func<EarlierCallSet, Task<string>> action)
        {
            if (Selected is not { } set) return;
            IsEnabled = false;
            try
            {
                string done = await action(set);
                await LoadAsync();
                StatusText.Text = done;
            }
            catch (Exception ex)
            {
                MessageBox.Show(ex.Message, "Earlier Cell Type Calls", MessageBoxButton.OK, MessageBoxImage.Error);
            }
            finally { IsEnabled = true; }
        }
    }
}
