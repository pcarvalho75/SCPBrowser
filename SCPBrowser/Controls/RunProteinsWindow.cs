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

        public RunProteinsWindow(string run, List<RunProteinRow> rows, bool showRemoved, string scopeNote)
        {
            _run = run;
            _rows = rows;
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
            root.Children.Add(header);

            var bar = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
            DockPanel.SetDock(bar, Dock.Top);
            var export = new Button { Content = "Export CSV...", Padding = new Thickness(12, 4, 12, 4), Margin = new Thickness(8, 0, 0, 0) };
            export.Click += (s, e) => ExportCsv();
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

        private void ExportCsv()
        {
            var dialog = new SaveFileDialog
            {
                Filter = "CSV file|*.csv",
                FileName = $"{string.Concat(_run.Split(Path.GetInvalidFileNameChars()))}_proteins.csv"
            };
            if (dialog.ShowDialog(this) != true)
                return;
            try
            {
                var inv = CultureInfo.InvariantCulture;
                string Q(string s) => s.IndexOfAny(new[] { ',', '"', '\n', '\r' }) >= 0 ? "\"" + s.Replace("\"", "\"\"") + "\"" : s;
                string N(double? v) => v.HasValue ? v.Value.ToString("R", inv) : "";
                var sb = new StringBuilder();
                sb.AppendLine("run,protein,genes,removed,status,intensity,blank_level,run_to_blank,blank_detections,selected_blanks");
                foreach (var r in _rows)
                    sb.AppendLine(string.Join(",", Q(_run), Q(r.Protein), Q(r.Genes), r.Removed ? "yes" : "no", Q(r.Status),
                        N(r.Intensity), N(r.BlankLevel), N(r.RunToBlank), r.BlankDetections.ToString(inv), r.SelectedBlanks.ToString(inv)));
                File.WriteAllText(dialog.FileName, sb.ToString(), new UTF8Encoding(false));
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, $"Could not write the file:\n\n{ex.Message}", "Export", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }
    }
}
