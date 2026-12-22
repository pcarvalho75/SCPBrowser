// RunProteinsWindow.cs
// The proteins of one run, kept or removed by the negative-control background removal, opened by clicking a bar.
// Location: SCPBrowser/Controls/RunProteinsWindow.cs

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using SCPBrowser.Services;

namespace SCPBrowser
{
    /// <summary>
    /// Lists a run's proteins with what background removal does to each (kept, or removed and by which rule) and its
    /// intensity against the blank level. Opens on the part of the bar that was clicked: the removed proteins or the
    /// kept ones.
    /// </summary>
    public sealed class RunProteinsWindow : Window
    {
        private readonly List<RunProteinRow> _rows;
        private readonly DataGrid _grid;
        private readonly TextBox _filter;
        private readonly RadioButton _all, _removed, _kept;
        private readonly TextBlock _shown;
        private readonly string _run;
        private readonly Func<bool>? _stillCurrent;
        private readonly TextBlock _outOfDate;
        private readonly Button _export;

        private const string OutOfDateText =
            "Out of date: the negative-control settings, the data or the project changed since this list was made, so it " +
            "is no longer what it says. Open it again from the plot.";

        /// <summary>The search engines of the project's imports, for the suggested name of the CSV export; none when null.</summary>
        public Func<Task<string>>? SearchEnginesSource { get; init; }

        /// <param name="stillCurrent">
        /// Whether what the list was made from (the data, the negative-control settings, the applied removal) is still in
        /// force; when it is not, the window says it is out of date and exports nothing. Null: always current.
        /// </param>
        public RunProteinsWindow(string run, List<RunProteinRow> rows, bool showRemoved, string scopeNote, Func<bool>? stillCurrent = null)
        {
            _run = run;
            _rows = rows;
            _stillCurrent = stillCurrent;
            Title = "Proteins of " + run;
            Width = 980;
            Height = 620;
            MinWidth = 560;
            MinHeight = 320;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            Background = Brushes.White;
            FontSize = 12;

            int removed = rows.Count(r => r.Removed);
            var root = new DockPanel { Margin = new Thickness(14) };

            var header = new StackPanel { Margin = new Thickness(0, 0, 0, 10) };
            DockPanel.SetDock(header, Dock.Top);
            header.Children.Add(new TextBlock { Text = run, FontSize = 14, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis });
            header.Children.Add(new TextBlock
            {
                Text = removed > 0
                    ? $"{rows.Count - removed:N0} protein groups kept and {removed:N0} removed as background, of {rows.Count:N0} identified. {scopeNote}"
                    : $"{rows.Count:N0} protein groups identified; none removed. {scopeNote}",
                Foreground = new SolidColorBrush(Color.FromRgb(0x47, 0x55, 0x69)),
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 3, 0, 0)
            });
            _outOfDate = new TextBlock
            {
                Text = OutOfDateText,
                Foreground = new SolidColorBrush(Color.FromRgb(0xb9, 0x1c, 0x1c)),
                FontWeight = FontWeights.SemiBold,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 6, 0, 0),
                Visibility = Visibility.Collapsed
            };
            header.Children.Add(_outOfDate);
            root.Children.Add(header);

            var bar = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
            DockPanel.SetDock(bar, Dock.Top);
            var export = new Button
            {
                Content = "Export shown as CSV...", Padding = new Thickness(12, 4, 12, 4), Margin = new Thickness(8, 0, 0, 0),
                ToolTip = "Writes the proteins listed below, in this order. For every protein of the run, choose All and clear the filter."
            };
            export.Click += (s, e) => ExportCsv();
            _export = export;
            DockPanel.SetDock(export, Dock.Right);
            bar.Children.Add(export);
            _filter = new TextBox { Width = 180, Padding = new Thickness(3, 1, 3, 1), VerticalAlignment = VerticalAlignment.Center, ToolTip = "Filter by protein or gene" };
            _filter.TextChanged += (s, e) => Refresh();
            DockPanel.SetDock(_filter, Dock.Right);
            bar.Children.Add(_filter);
            var radios = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            _removed = new RadioButton { Content = $"Removed ({removed:N0})", GroupName = "show", Margin = new Thickness(0, 0, 14, 0), IsEnabled = removed > 0 };
            _kept = new RadioButton { Content = $"Kept ({rows.Count - removed:N0})", GroupName = "show", Margin = new Thickness(0, 0, 14, 0) };
            _all = new RadioButton { Content = $"All ({rows.Count:N0})", GroupName = "show", Margin = new Thickness(0, 0, 14, 0) };
            foreach (var r in new[] { _removed, _kept, _all })
            {
                r.Checked += (s, e) => Refresh();
                radios.Children.Add(r);
            }
            _shown = new TextBlock { Foreground = new SolidColorBrush(Color.FromRgb(0x94, 0xa3, 0xb8)), VerticalAlignment = VerticalAlignment.Center };
            radios.Children.Add(_shown);
            bar.Children.Add(radios);
            root.Children.Add(bar);

            _grid = new DataGrid
            {
                AutoGenerateColumns = false,
                IsReadOnly = true,
                HeadersVisibility = DataGridHeadersVisibility.Column,
                GridLinesVisibility = DataGridGridLinesVisibility.Horizontal,
                HorizontalGridLinesBrush = new SolidColorBrush(Color.FromRgb(0xee, 0xf0, 0xf3)),
                RowHeight = 22,
                CanUserReorderColumns = false,
                SelectionMode = DataGridSelectionMode.Extended
            };
            _grid.Columns.Add(Column("Protein", nameof(RunProteinRow.Protein), 160));
            _grid.Columns.Add(Column("Genes", nameof(RunProteinRow.Genes), 110));
            _grid.Columns.Add(Column("Status", nameof(RunProteinRow.Status), 260));
            _grid.Columns.Add(Column("Intensity", nameof(RunProteinRow.Intensity), 85, "{0:0.##E+0}"));
            _grid.Columns.Add(Column("Blank level", nameof(RunProteinRow.BlankLevel), 85, "{0:0.##E+0}"));
            _grid.Columns.Add(Column("Run / blank", nameof(RunProteinRow.RunToBlank), 80, "{0:G3}"));
            _grid.Columns.Add(new DataGridTextColumn
            {
                Header = "Blanks",
                Binding = new MultiBinding
                {
                    StringFormat = "{0}/{1}",
                    Bindings = { new Binding(nameof(RunProteinRow.BlankDetections)), new Binding(nameof(RunProteinRow.SelectedBlanks)) }
                },
                SortMemberPath = nameof(RunProteinRow.BlankDetections),
                Width = 60
            });
            root.Children.Add(_grid);
            Content = root;

            (showRemoved && removed > 0 ? _removed : removed > 0 ? _kept : _all).IsChecked = true;
            Refresh();

            // The window stays open beside the Project Browser: it checks each second, and whenever it is activated,
            // that what it lists is still in force, and says so at once when it is not.
            var check = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(1) };
            check.Tick += (s, e) => CheckStillCurrent();
            Loaded += (s, e) => check.Start();
            Closed += (s, e) => check.Stop();
            Activated += (s, e) => CheckStillCurrent();
        }

        /// <summary>True once what the list was made from is no longer in force (it stays so).</summary>
        public bool IsOutOfDate { get; private set; }

        /// <summary>
        /// True while what the list was made from is still in force; otherwise marks the window out of date (a red line,
        /// Export disabled) and returns false.
        /// </summary>
        public bool CheckStillCurrent()
        {
            if (IsOutOfDate)
                return false;
            if (_stillCurrent == null || _stillCurrent())
                return true;
            IsOutOfDate = true;
            _outOfDate.Visibility = Visibility.Visible;
            _export.IsEnabled = false;
            return false;
        }

        private static DataGridTextColumn Column(string header, string path, double width, string? format = null) => new()
        {
            Header = header,
            Binding = new Binding(path) { StringFormat = format },
            Width = width
        };

        private IEnumerable<RunProteinRow> Visible()
        {
            string filter = _filter.Text.Trim();
            var rows = _rows.Where(r => _all.IsChecked == true || (_removed.IsChecked == true ? r.Removed : !r.Removed));
            if (filter.Length > 0)
                rows = rows.Where(r => r.Protein.Contains(filter, StringComparison.OrdinalIgnoreCase)
                                       || r.Genes.Contains(filter, StringComparison.OrdinalIgnoreCase));
            // Removed first by how far below the blank they sit; kept by intensity.
            return rows.OrderBy(r => r.Removed ? 0 : 1).ThenBy(r => r.Removed ? r.RunToBlank ?? 0 : -(r.Intensity ?? 0));
        }

        private void Refresh()
        {
            if (_grid == null || _shown == null)
                return;
            var rows = Visible().ToList();
            _grid.ItemsSource = rows;
            _shown.Text = $"{rows.Count:N0} shown";
        }

        private async void ExportCsv()
        {
            if (!CheckStillCurrent())
            {
                MessageBox.Show(this, OutOfDateText, "Export", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            string engines = SearchEnginesSource == null ? "" : await SearchEnginesSource();
            var dialog = new SaveFileDialog
            {
                Filter = "CSV file|*.csv",
                FileName = SearchEngines.SuggestedFileName($"{string.Concat(_run.Split(Path.GetInvalidFileNameChars()))}_proteins{ShownPart()}.csv", engines)
            };
            if (!FilePicker.Show(dialog, this))
                return;
            try
            {
                // The source can change while the dialog is open: checked again before anything is written.
                if (!WriteCsv(dialog.FileName))
                    MessageBox.Show(this, OutOfDateText + " Nothing was written.", "Export", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, $"Could not write the file:\n\n{ex.Message}", "Export", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        /// <summary>The part of the list on screen, for the file name; empty when every protein is shown.</summary>
        private string ShownPart() =>
            (_removed.IsChecked == true ? "_removed" : _kept.IsChecked == true ? "_kept" : "") + (_filter.Text.Trim().Length > 0 ? "_filtered" : "");

        /// <summary>
        /// Writes the rows shown (the part chosen, the filter, the order of the grid) to a CSV file, if what the list was
        /// made from is still in force; writes nothing and returns false otherwise.
        /// </summary>
        public bool WriteCsv(string path)
        {
            if (!CheckStillCurrent())
                return false;
            var inv = CultureInfo.InvariantCulture;
            string N(double? v) => v.HasValue ? v.Value.ToString("R", inv) : "";
            var sb = new StringBuilder();
            sb.AppendLine("run,protein,genes,removed,status,intensity,blank_level,run_to_blank,blank_detections,selected_blanks");
            foreach (var r in _grid.Items.OfType<RunProteinRow>())
                sb.AppendLine(string.Join(",", TextEscape.CsvField(_run), TextEscape.CsvField(r.Protein), TextEscape.CsvField(r.Genes), r.Removed ? "yes" : "no", TextEscape.CsvField(r.Status),
                    N(r.Intensity), N(r.BlankLevel), N(r.RunToBlank), r.BlankDetections.ToString(inv), r.SelectedBlanks.ToString(inv)));
            File.WriteAllText(path, sb.ToString(), new UTF8Encoding(false));
            return true;
        }
    }
}
