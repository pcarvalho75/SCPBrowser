// ProteinListDialog.xaml.cs
// Modal list of proteins with their genes and run counts: a title, a subtitle and the rows, so any view that wants to
// show "these proteins" can reuse it. Filter by protein or gene, sort by any column, copy the rows shown.
// Location: SCPBrowser/Dialogs/ProteinListDialog.xaml.cs

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Windows;
using System.Windows.Controls;

namespace SCPBrowser
{
    /// <summary>One row of the protein list.</summary>
    public sealed class ProteinListRow
    {
        public string Protein { get; init; } = string.Empty;
        public string Genes { get; init; } = string.Empty;

        /// <summary>Runs of the group in question that detect the protein, shown as "Runs of RunsTotal".</summary>
        public int Runs { get; init; }
        public int RunsTotal { get; init; }
        public string RunsText => $"{Runs:N0} of {RunsTotal:N0}";

        /// <summary>Other runs that detect the protein.</summary>
        public int OtherRuns { get; init; }
    }

    public partial class ProteinListDialog : Window
    {
        private readonly IReadOnlyList<ProteinListRow> _rows;
        // The rows as the grid shows them: one view for the dialog's life, so that a filter keeps the order the user sorted by.
        private readonly System.Windows.Data.ListCollectionView _view;
        private readonly string _noun;

        /// <param name="title">The heading line, for example "Control: 184 proteins lost if removed".</param>
        /// <param name="subtitle">What the rows are, in a sentence.</param>
        /// <param name="rows">The proteins, in their initial order.</param>
        /// <param name="runsHeader">Header of the "k of n" column.</param>
        /// <param name="otherRunsHeader">Header of the other runs column.</param>
        /// <param name="idHeader">Header of the identifier column ("Gene" for a gene matrix).</param>
        public ProteinListDialog(string title, string subtitle, IReadOnlyList<ProteinListRow> rows,
            string runsHeader = "Runs in condition", string otherRunsHeader = "Runs elsewhere", string idHeader = "Protein")
        {
            InitializeComponent();
            _rows = rows ?? Array.Empty<ProteinListRow>();
            _view = new System.Windows.Data.ListCollectionView(_rows.ToList());
            ProteinGrid.ItemsSource = _view;
            _noun = idHeader.Equals("Gene", StringComparison.OrdinalIgnoreCase) ? "genes" : "proteins";
            Title = title;
            TitleText.Text = title;
            SubtitleText.Text = subtitle;
            SubtitleText.Visibility = string.IsNullOrEmpty(subtitle) ? Visibility.Collapsed : Visibility.Visible;
            ProteinColumn.Header = idHeader;
            RunsColumn.Header = runsHeader;
            OtherRunsColumn.Header = otherRunsHeader;
            // A gene matrix maps each gene to itself; the column would only repeat the identifier.
            if (_rows.All(r => string.IsNullOrEmpty(r.Genes) || r.Genes == r.Protein))
                GenesColumn.Visibility = Visibility.Collapsed;
            ApplyFilter();
        }

        private void ApplyFilter()
        {
            string filter = FilterBox.Text.Trim();
            _view.Filter = filter.Length == 0
                ? null
                : item => item is ProteinListRow r && (r.Protein.Contains(filter, StringComparison.OrdinalIgnoreCase)
                                                      || r.Genes.Contains(filter, StringComparison.OrdinalIgnoreCase));
            CountText.Text = filter.Length == 0
                ? $"{_rows.Count:N0} {_noun}"
                : $"{_view.Count:N0} of {_rows.Count:N0} {_noun} shown";
            CopyStatusText.Text = string.Empty;
        }

        private void FilterBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (FilterWatermark != null)
                FilterWatermark.Visibility = FilterBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            if (_view != null)   // null while the dialog is built
                ApplyFilter();
        }

        private void CopyButton_Click(object sender, RoutedEventArgs e)
        {
            // The grid's view holds the rows shown, in the order the user sorted them.
            var shown = ProteinGrid.Items.OfType<ProteinListRow>().ToList();
            bool genes = GenesColumn.Visibility == Visibility.Visible;
            static string Clean(string s) => s.Replace('\t', ' ').Replace('\r', ' ').Replace('\n', ' ');

            var sb = new StringBuilder();
            sb.Append(Clean(ProteinColumn.Header?.ToString() ?? "Protein"));
            if (genes)
                sb.Append('\t').Append(Clean(GenesColumn.Header?.ToString() ?? "Genes"));
            sb.Append('\t').Append(Clean(RunsColumn.Header?.ToString() ?? ""))
              .Append('\t').Append(Clean(OtherRunsColumn.Header?.ToString() ?? "")).AppendLine();
            foreach (var r in shown)
            {
                sb.Append(Clean(r.Protein));
                if (genes)
                    sb.Append('\t').Append(Clean(r.Genes));
                sb.Append('\t').Append(r.RunsText).Append('\t').Append(r.OtherRuns.ToString(CultureInfo.InvariantCulture)).AppendLine();
            }

            try
            {
                Clipboard.SetText(sb.ToString());
                CopyStatusText.Text = $"Copied {shown.Count:N0} rows.";
            }
            catch (Exception ex)
            {
                // The clipboard can be held by another program for a moment.
                CopyStatusText.Text = $"Could not copy: {ex.Message}";
            }
        }

        private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();
    }
}
