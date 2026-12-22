using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using SCPBrowser.Services;
using GeneNameExtractor = BioTessera.Utilities.GeneNameExtractor;

namespace SCPBrowser
{
    public partial class PcaLoadingsDialog : Window
    {
        private readonly List<string> _proteinNames;
        private readonly double[,] _loadings;
        private readonly double[] _varianceExplained;
        private readonly UniProtService _uniProtService;
        private Dictionary<string, UniProtEntry> _proteinInfo = new();

        // Cancelled when the dialog closes, so no lookup goes on for a window that is gone.
        private readonly System.Threading.CancellationTokenSource _closing = new();

        // The lookup of the proteins shown now; another number of proteins ends it. Its outcome stays on screen for two
        // seconds after it, unless another lookup began.
        private System.Threading.CancellationTokenSource _fetching;
        private readonly System.Windows.Threading.DispatcherTimer _hideStatus = new() { Interval = TimeSpan.FromSeconds(2) };

        /// <summary>
        /// Shows the loadings and looks their proteins up in UniProt, through <paramref name="uniProt"/> when given (a test
        /// gives one that answers without the network).
        /// </summary>
        public PcaLoadingsDialog(List<string> proteinNames, double[,] loadings, double[] varianceExplained, UniProtService uniProt = null)
        {
            InitializeComponent();

            _proteinNames = proteinNames;
            _loadings = loadings;
            _varianceExplained = varianceExplained;
            _uniProtService = uniProt ?? new UniProtService();
            Closed += (_, _) =>
            {
                _closing.Cancel();
                _closing.Dispose();
                _hideStatus.Stop();
            };
            _hideStatus.Tick += (_, _) =>
            {
                _hideStatus.Stop();
                FetchStatusText.Visibility = Visibility.Collapsed;
            };

            // Display variance explained
            VarianceText.Text = VarianceLine(varianceExplained, Components(loadings, varianceExplained));
            Pc1Header.Text = $"PC1 Loadings ({varianceExplained[0]:P1})";
            Pc2Header.Text = Components(loadings, varianceExplained) >= 2
                ? $"PC2 Loadings ({varianceExplained[1]:P1})"
                : NoSecondComponent;

            UpdateLoadingsDisplay(10);
        }

        private async void TopNComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (TopNComboBox.SelectedItem is ComboBoxItem item && int.TryParse(item.Content.ToString(), out int topN))
            {
                try
                {
                    await UpdateLoadingsDisplay(topN);
                }
                catch (Exception)
                {
                    // The lookup has already put its failure on screen; Fetching stays faulted for any caller to observe.
                }
            }
        }

        /// <summary>The UniProt lookup of the proteins shown last; it ends once its outcome is shown.</summary>
        public Task Fetching { get; private set; } = Task.CompletedTask;

        /// <summary>Said in place of the PC2 loadings when the PCA has one component (two proteins give one).</summary>
        public const string NoSecondComponent = "No PC2: the PCA has one component";

        /// <summary>The components the loadings can show: as many as both the loadings and the variances hold.</summary>
        public static int Components(double[,] loadings, double[] varianceExplained) =>
            Math.Min(loadings?.GetLength(1) ?? 0, varianceExplained?.Length ?? 0);

        /// <summary>
        /// The variance explained by PC1 and PC2, or by PC1 alone when there is no second component, written for
        /// <paramref name="culture"/> (the user's when none is given).
        /// </summary>
        public static string VarianceLine(double[] varianceExplained, int components, IFormatProvider culture = null)
        {
            culture ??= System.Globalization.CultureInfo.CurrentCulture;
            return components >= 2
                ? string.Create(culture, $"Variance explained: PC1 = {varianceExplained[0]:P1}, PC2 = {varianceExplained[1]:P1}")
                : string.Create(culture, $"Variance explained: PC1 = {varianceExplained[0]:P1}; no PC2 (the PCA has one component)");
        }

        /// <summary>
        /// The top loadings as Copy puts them on the clipboard: tab-separated, with a decimal point on every Windows, so a
        /// spreadsheet, R or Python reads the same numbers everywhere.
        /// </summary>
        public static string CopyText(List<string> proteinNames, double[,] loadings, double[] varianceExplained, int topN,
            IReadOnlyDictionary<string, UniProtEntry> proteinInfo)
        {
            var inv = System.Globalization.CultureInfo.InvariantCulture;
            int components = Components(loadings, varianceExplained);
            var lines = new List<string>
            {
                $"PCA Loadings Analysis - Top {topN} proteins",
                VarianceLine(varianceExplained, components, inv),
                "",
            };
            for (int component = 0; component < 2; component++)
            {
                if (component > 0)
                    lines.Add("");
                lines.Add(component < Math.Max(1, components) ? $"PC{component + 1} Loadings:" : NoSecondComponent);
                lines.Add("Protein\tGene\tLoading\tDescription");
                if (component > 0 && components < 2)
                    continue;
                foreach (var (protein, loading) in TopLoadings(proteinNames, loadings, component, topN))
                {
                    proteinInfo.TryGetValue(protein, out var info);
                    lines.Add(string.Create(inv, $"{protein}\t{info?.GeneName}\t{loading:F4}\t{info?.ProteinName}"));
                }
            }
            return string.Join("\n", lines);
        }

        /// <summary>
        /// The <paramref name="topN"/> proteins with the largest absolute loading on <paramref name="component"/> (0 for
        /// PC1), largest first; empty when the loadings have no such component.
        /// </summary>
        public static List<(string Protein, double Loading)> TopLoadings(
            List<string> proteinNames, double[,] loadings, int component, int topN)
        {
            if (loadings == null || proteinNames == null || component >= loadings.GetLength(1))
                return new List<(string Protein, double Loading)>();
            var all = new List<(string Protein, double Loading)>();
            for (int i = 0; i < loadings.GetLength(0); i++)
                all.Add((proteinNames[i], loadings[i, component]));
            return all.OrderByDescending(x => Math.Abs(x.Loading)).Take(topN).ToList();
        }

        /// <summary>Shows the top <paramref name="topN"/> loadings and looks their proteins up; the task is that lookup (<see cref="Fetching"/>).</summary>
        private Task UpdateLoadingsDisplay(int topN)
        {
            if (_loadings == null || _proteinNames == null)
                return Task.CompletedTask;

            // The top N of PC1 and of PC2 by absolute loading (none for PC2 when the PCA has one component).
            var topPc1 = TopLoadings(_proteinNames, _loadings, 0, topN);
            var topPc2 = Components(_loadings, _varianceExplained) >= 2
                ? TopLoadings(_proteinNames, _loadings, 1, topN)
                : new List<(string Protein, double Loading)>();

            // Find max absolute loading for scaling bars
            double maxPc1 = topPc1.Count > 0 ? topPc1.Max(x => Math.Abs(x.Loading)) : 1;
            double maxPc2 = topPc2.Count > 0 ? topPc2.Max(x => Math.Abs(x.Loading)) : 1;

            // Convert to display items
            var pc1Items = topPc1.Select(x => new LoadingDisplayItem(x.Protein, x.Loading, maxPc1, _proteinInfo)).ToList();
            var pc2Items = topPc2.Select(x => new LoadingDisplayItem(x.Protein, x.Loading, maxPc2, _proteinInfo)).ToList();

            Pc1LoadingsList.ItemsSource = pc1Items;
            Pc2LoadingsList.ItemsSource = pc2Items;

            // Fetch UniProt info for displayed proteins
            var allProteins = topPc1.Select(x => x.Protein).Union(topPc2.Select(x => x.Protein)).Distinct().ToList();
            _hideStatus.Stop();
            _fetching?.Cancel();
            _fetching = System.Threading.CancellationTokenSource.CreateLinkedTokenSource(_closing.Token);
            Fetching = FetchProteinInfoAsync(allProteins, pc1Items, pc2Items, _fetching);
            // Its failure is shown by the lookup itself; nobody has to wait for it to have it observed.
            Fetching.ContinueWith(fetch => _ = fetch.Exception, TaskContinuationOptions.OnlyOnFaulted);
            return Fetching;
        }

        private async Task FetchProteinInfoAsync(List<string> proteinIds, List<LoadingDisplayItem> pc1Items, List<LoadingDisplayItem> pc2Items,
            System.Threading.CancellationTokenSource fetching)
        {
            var cancel = fetching.Token;
            FetchStatusText.Text = "Fetching protein information from UniProt...";
            FetchStatusText.Visibility = Visibility.Visible;

            try
            {
                var progress = new Progress<(int Current, int Total, string ProteinId)>(p =>
                {
                    // A report reaches the screen a little later: one of a lookup that has ended would replace its outcome.
                    if (ReferenceEquals(_fetching, fetching))
                        FetchStatusText.Text = $"Fetching protein info: {p.Current}/{p.Total}...";
                });

                var results = await _uniProtService.GetProteinInfoBatchAsync(proteinIds, progress, cancel).ConfigureAwait(true);
                cancel.ThrowIfCancellationRequested();

                // Update cache
                foreach (var kvp in results.Found)
                {
                    _proteinInfo[kvp.Key] = kvp.Value;
                }

                // Update display items with fetched info
                foreach (var item in pc1Items.Concat(pc2Items))
                {
                    if (_proteinInfo.TryGetValue(item.ProteinId, out var entry))
                    {
                        item.UpdateFromUniProt(entry);
                    }
                    else
                    {
                        item.UpdateWithoutUniProt(results.Failed.ContainsKey(item.ProteinId));
                    }
                }

                // Refresh the ItemsSource to update tooltips
                Pc1LoadingsList.Items.Refresh();
                Pc2LoadingsList.Items.Refresh();

                // A failed lookup is said apart from a protein UniProt does not have.
                FetchStatusText.Text = results.Describe();
                if (results.Failed.Count > 0)
                    throw new InvalidOperationException(results.Describe());

                _hideStatus.Start();
            }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested)
            {
                // The dialog closed, or another lookup took its place.
            }
            catch (Exception ex)
            {
                FetchStatusText.Text = $"Error fetching protein info: {ex.Message}";
                throw;
            }
            finally
            {
                if (ReferenceEquals(_fetching, fetching))
                    _fetching = null;
                fetching.Dispose();
            }
        }

        private void ProteinName_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
        {
            if (sender is TextBlock textBlock && textBlock.DataContext is LoadingDisplayItem item)
            {
                if (!string.IsNullOrEmpty(item.UniProtUrl))
                {
                    AppShell.Open(item.UniProtUrl);
                }
            }
        }

        private void CopyButton_Click(object sender, RoutedEventArgs e)
        {
            if (TopNComboBox.SelectedItem is ComboBoxItem item && int.TryParse(item.Content.ToString(), out int topN))
            {
                try
                {
                    Clipboard.SetText(CopyText(_proteinNames, _loadings, _varianceExplained, topN, _proteinInfo));
                }
                catch (Exception ex)
                {
                    // The clipboard can be held by another program for a moment.
                    MessageBox.Show($"The loadings could not be copied:\n\n{ex.Message}", "Copy", MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }

                MessageBox.Show("Loadings copied to clipboard!", "Copied", MessageBoxButton.OK, MessageBoxImage.Information);
            }
        }

        private void CloseButton_Click(object sender, RoutedEventArgs e)
        {
            Close();
        }
    }

    public class LoadingDisplayItem
    {
        public string ProteinId { get; set; }
        public string ProteinName { get; set; }
        public string GeneName { get; set; }
        public double Loading { get; set; }
        public string LoadingText { get; set; }
        public double BarWidth { get; set; }
        public Brush BarColor { get; set; }
        public HorizontalAlignment BarAlignment { get; set; }
        public string Tooltip { get; set; }
        public string UniProtUrl { get; set; }

        public LoadingDisplayItem(string protein, double loading, double maxAbsLoading, Dictionary<string, UniProtEntry> proteinInfo)
        {
            ProteinId = protein;
            Loading = loading;
            LoadingText = loading.ToString("F3");

            // Try to get cached info
            if (proteinInfo.TryGetValue(protein, out var entry))
            {
                UpdateFromUniProt(entry);
            }
            else
            {
                // Default display until UniProt info is fetched
                ProteinName = GeneNameExtractor.Extract(protein) ?? protein;
                GeneName = null;
                Tooltip = $"{protein}\nLoading: {loading:F4}\n\nLooking it up in UniProt...";
                UniProtUrl = null;
            }

            // Scale bar width (max 150 pixels)
            double normalizedWidth = maxAbsLoading > 0 ? Math.Abs(loading) / maxAbsLoading * 150 : 0;
            BarWidth = Math.Max(2, normalizedWidth);

            // Color: positive = blue, negative = red
            if (loading >= 0)
            {
                BarColor = new SolidColorBrush(Color.FromRgb(59, 130, 246)); // Blue
                BarAlignment = HorizontalAlignment.Left;
            }
            else
            {
                BarColor = new SolidColorBrush(Color.FromRgb(239, 68, 68)); // Red
                BarAlignment = HorizontalAlignment.Right;
            }
        }

        /// <summary>Says that there is no UniProt page to open: UniProt does not have the protein, or did not answer.</summary>
        public void UpdateWithoutUniProt(bool failed) =>
            Tooltip = $"{ProteinId}\nLoading: {Loading:F4}\n\n" + (failed ? "UniProt could not be asked for it." : "UniProt has no entry for it.");

        public void UpdateFromUniProt(UniProtEntry entry)
        {
            if (entry == null) return;

            GeneName = entry.GeneName;
            ProteinName = entry.GeneName ?? GeneNameExtractor.Extract(ProteinId) ?? ProteinId;
            UniProtUrl = entry.UniProtUrl;

            // Build rich tooltip
            var tooltipLines = new List<string>
            {
                $"═══ {entry.GeneName ?? ProteinId} ═══",
                ""
            };

            if (!string.IsNullOrEmpty(entry.ProteinName))
                tooltipLines.Add($"📌 {entry.ProteinName}");

            tooltipLines.Add($"🔢 Loading: {Loading:F4}");
            tooltipLines.Add("");

            if (!string.IsNullOrEmpty(entry.AccessionId))
                tooltipLines.Add($"🔑 UniProt: {entry.AccessionId}");

            if (!string.IsNullOrEmpty(entry.Organism))
                tooltipLines.Add($"🧬 Organism: {entry.Organism}");

            if (entry.SequenceLength.HasValue)
                tooltipLines.Add($"📏 Length: {entry.SequenceLength} aa");

            if (entry.MolecularWeight.HasValue)
                tooltipLines.Add($"⚖️ Mass: {entry.MolecularWeightFormatted}");

            if (entry.SubcellularLocations.Count > 0)
            {
                tooltipLines.Add("");
                tooltipLines.Add($"📍 Location: {string.Join(", ", entry.SubcellularLocations.Take(3))}");
            }

            if (!string.IsNullOrEmpty(entry.Function))
            {
                tooltipLines.Add("");
                var funcShort = entry.Function.Length > 200 ? entry.Function.Substring(0, 197) + "..." : entry.Function;
                tooltipLines.Add($"⚙️ Function: {funcShort}");
            }

            if (entry.PdbIds.Count > 0)
            {
                tooltipLines.Add("");
                tooltipLines.Add($"🔬 Structures: {string.Join(", ", entry.PdbIds.Take(5))}");
            }

            tooltipLines.Add("");
            tooltipLines.Add("─────────────────────────");
            tooltipLines.Add("Click protein name to open UniProt page");

            Tooltip = string.Join("\n", tooltipLines);
        }

    }
}