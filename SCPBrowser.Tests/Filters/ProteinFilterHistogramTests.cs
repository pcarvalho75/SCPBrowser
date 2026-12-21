using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using SCPBrowser.Controls;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;

namespace SCPBrowser.Tests.Filters;

public sealed class ProteinFilterHistogramTests
{
    [Fact]
    public void PeptideBarsHaveTheSuppliedSplitAndTheThresholdMoves()
    {
        Sta.Run(() =>
        {
            var plot = new ProteinFilterHistogram();
            PeptideBin[] bins =
            [
                new(0, 0, 2), new(1, 8, 4), new(2, 7, 0),
                .. Enumerable.Range(3, 13).Select(count => new PeptideBin(count, 0, 0)),
                new(ProteinGroupFilter.OverflowBin, 3, 0), new(null, 2, 1),
            ];
            plot.ShowPeptideCounts(bins, 1);
            string png = Renders.Save(plot, "protein-filter-peptide-histogram-planted", 854, 242);
            Assert.True(File.Exists(png));
            Assert.True(plot.HasData);

            var slots = plot.Children.OfType<Rectangle>().Where(rectangle => rectangle.ToolTip != null).ToArray();
            Assert.Equal(18, slots.Length);
            double baseline = Canvas.GetTop(slots[0]) + slots[0].Height - 22;
            var labels = plot.Children.OfType<TextBlock>()
                .Where(label => Canvas.GetTop(label) > baseline).Select(label => label.Text);
            Assert.Equal(Enumerable.Range(0, 16).Select(n => n.ToString()).Append("16+").Append("unavailable"),
                labels);
            Assert.Equal("1 distinct peptide: 8 kept, 4 removed", slots[1].ToolTip);

            double left = Canvas.GetLeft(slots[1]);
            var stack = plot.Children.OfType<Rectangle>()
                .Where(bar => bar.ToolTip == null && Canvas.GetLeft(bar) >= left && Canvas.GetLeft(bar) < left + slots[1].Width)
                .OrderByDescending(Canvas.GetTop).ToArray();
            Assert.Equal(2, stack.Length);
            Assert.Equal(Color.FromRgb(0x25, 0x63, 0xeb), ((SolidColorBrush)stack[0].Fill).Color);
            Assert.Equal(Color.FromRgb(0x9a, 0x9a, 0x9a), ((SolidColorBrush)stack[1].Fill).Color);
            Assert.Equal(2 * stack[1].Height, stack[0].Height, 8);
            Assert.Equal(Canvas.GetTop(stack[0]), Canvas.GetTop(stack[1]) + stack[1].Height, 8);

            var marker = Marker(plot);
            Assert.Equal(left, marker.X1);
            plot.ShowPeptideCounts(bins, 2);
            Assert.Equal(Canvas.GetLeft(slots[2]), Marker(plot).X1);
            Assert.Contains(plot.Children.OfType<TextBlock>(), label => label.Text == "Minimum 2");
            plot.ShowPeptideCounts(bins, 50);
            Assert.Equal(Canvas.GetLeft(slots[16]), Marker(plot).X1);
            Assert.Contains(plot.Children.OfType<TextBlock>(), label => label.Text == "Minimum 50");

            plot.ShowPeptideCounts([], 1);
            Assert.False(plot.HasData);
            Assert.Empty(plot.Children);
        });
    }

    [Fact]
    public void TheHistogramDrawsTheBinsProvidedByTheGroupFilter()
    {
        Sta.Run(() =>
        {
            var filter = new ProteinGroupFilter("Global.PG.Q.Value", hasPeptideLists: true);
            filter.Record("run", "P1", "PEPTIDEA", 0.001);
            filter.Record("run", "P2", "PEPTIDEB", 0.02);
            filter.Record("run", "P2", "PEPTIDEC", 0.02);
            var values = ProteinFilterValues.NewImportDefaults;
            ProteinFilterSummary summary = filter.Summarize(values, runMinimum: 1);
            var plot = new ProteinFilterHistogram();
            plot.ShowPeptideCounts(summary.PeptideBins, values.MinimumPeptides);
            Renders.Save(plot, "protein-filter-peptide-histogram-summary", 854, 242);

            var slots = plot.Children.OfType<Rectangle>().Where(rectangle => rectangle.ToolTip != null).ToArray();
            Assert.Equal(16, slots.Length);
            Assert.Equal("1 distinct peptide: 1 kept, 0 removed", slots[0].ToolTip);
            Assert.Equal("2 distinct peptides: 0 kept, 1 removed", slots[1].ToolTip);
        });
    }

    private static Line Marker(ProteinFilterHistogram plot) =>
        Assert.Single(plot.Children.OfType<Line>(), line => line.StrokeDashArray is { Count: > 0 });
}
