using System.Globalization;
using ScottPlot.Plottables;
using ScottPlot.WPF;
using SCPBrowser.Controls;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;

namespace SCPBrowser.Tests.Views;

/// <summary>
/// The protein histogram marks every run the analyses leave out, including those the contaminant-ratio cutoff removes,
/// and its plate legend names only the plates it draws.
/// </summary>
public class HistogramExclusionTests
{
    /// <summary>Ten runs with 1000 to 1900 proteins; runs r5 to r9 have a contaminant ratio of 0.4, the rest 0.1.</summary>
    private static ProteomicsData TenRuns()
    {
        var data = new ProteomicsData();
        for (int i = 0; i < 10; i++)
        {
            string run = $"r{i}";
            data.RawFileNames.Add(run);
            data.ProteinCountPerFile[run] = 1000 + 100 * i;
            data.TargetProteinRatioPerFile[run] = i >= 5 ? 0.4 : 0.1;
        }
        return data;
    }

    /// <summary>Runs <paramref name="body"/> with the invariant culture on the calling thread and restores the culture after.</summary>
    private static T InvariantCulture<T>(Func<T> body)
    {
        var saved = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        try { return body(); }
        finally { CultureInfo.CurrentCulture = saved; }
    }

    private static List<ScottPlot.Bar> Bars(ProteinHistogramControl histogram) =>
        ((WpfPlot)histogram.FindName("ProteinChart")).Plot.GetPlottables().OfType<BarPlot>().Single().Bars.ToList();

    [Fact]
    public void TheStateDumpListsExactlyTheRunsDrawnGreyForTheContaminantCutoff()
    {
        var data = TenRuns();
        var plates = data.RawFileNames.ToDictionary(r => r, _ => 1);
        // A 30% contaminant cutoff takes out the runs whose ratio is above it.
        var overCutoff = data.RawFileNames.Where(r => data.TargetProteinRatioPerFile[r] > 0.30).ToList();

        var result = Sta.Run(() => InvariantCulture(() =>
        {
            var histogram = new ProteinHistogramControl();
            histogram.SetContaminantExclusions(overCutoff, 0.30);
            histogram.UpdateChart(data, cutoff: 0, rawFileToPlateId: plates, plateIdToName: new Dictionary<int, string> { [1] = "Plate 1" });
            var bars = Bars(histogram);
            var grey = Enumerable.Range(0, bars.Count)
                .Where(i => bars[i].FillColor == ProteinHistogramControl.CutoffExcludedGrey)
                .Select(i => histogram.DescribeBar(i).Split('\n')[0])
                .OrderBy(r => r, StringComparer.Ordinal).ToList();
            return (Grey: grey, State: histogram.DescribeState("Protein Groups"));
        }));

        Assert.Equal(new[] { "r5", "r6", "r7", "r8", "r9" }, result.Grey);
        Assert.Equal(result.Grey, result.State.RunsExcluded);
        Assert.Equal(result.Grey, result.State.RunSets["contaminantRatio"]);
        Assert.Equal(10, result.State.RunsShown.Count);
    }

    [Fact]
    public void TheStateDumpListsAsExcludedEveryRunNotDrawnInItsPlateColour()
    {
        // Each way a bar is left out: below the protein cutoff (r0, r1), excluded by hand (r2), over the contaminant
        // cutoff (r5 to r8), above the upper cutoff (r9, also over the contaminant cutoff).
        var data = TenRuns();
        var plates = data.RawFileNames.ToDictionary(r => r, _ => 1);
        var plateColour = System.Windows.Media.Color.FromRgb(147, 197, 253);

        var result = Sta.Run(() => InvariantCulture(() =>
        {
            var histogram = new ProteinHistogramControl();
            histogram.SetPlateColorMap(new Dictionary<int, System.Windows.Media.Color> { [1] = plateColour });
            histogram.SetExcludedRuns(new HashSet<string> { "r2" });
            histogram.SetContaminantExclusions(data.RawFileNames.Where(r => data.TargetProteinRatioPerFile[r] > 0.30), 0.30);
            histogram.UpdateChart(data, cutoff: 1200, rawFileToPlateId: plates,
                plateIdToName: new Dictionary<int, string> { [1] = "Plate 1" }, upperCutoff: 1800);
            var bars = Bars(histogram);
            var leftOut = Enumerable.Range(0, bars.Count)
                .Where(i => bars[i].FillColor != new ScottPlot.Color(plateColour.R, plateColour.G, plateColour.B))
                .Select(i => histogram.DescribeBar(i).Split('\n')[0])
                .OrderBy(r => r, StringComparer.Ordinal).ToList();
            return (LeftOut: leftOut, State: histogram.DescribeState("Protein Groups"));
        }));

        Assert.Equal(new[] { "r0", "r1", "r2", "r5", "r6", "r7", "r8", "r9" }, result.LeftOut);
        Assert.Equal(result.LeftOut, result.State.RunsExcluded);
    }

    [Fact]
    public void ACutoffThatExcludesFiveRunsGreysFiveBarsAndTheTooltipSaysWhy()
    {
        var data = TenRuns();
        var plates = data.RawFileNames.ToDictionary(r => r, _ => 1);
        var excluded = new HashSet<string> { "r5", "r6", "r7", "r8", "r9" };

        var result = Sta.Run(() => InvariantCulture(() =>
        {
            var histogram = new ProteinHistogramControl();
            histogram.SetPlateColorMap(new Dictionary<int, System.Windows.Media.Color> { [1] = System.Windows.Media.Color.FromRgb(147, 197, 253) });
            histogram.SetContaminantExclusions(excluded, 0.25);
            histogram.UpdateChart(data, cutoff: 0, rawFileToPlateId: plates, plateIdToName: new Dictionary<int, string> { [1] = "Plate 1" });

            // Bars are drawn by protein count, highest first, so r9 is bar 0.
            var bars = Bars(histogram);
            var labels = Enumerable.Range(0, bars.Count).Select(i => histogram.DescribeBar(i)).ToList();
            return (Fills: bars.Select(b => b.FillColor).ToList(), Labels: labels);
        }));

        var grey = ProteinHistogramControl.CutoffExcludedGrey;
        Assert.Equal(5, result.Fills.Count(c => c == grey));
        for (int i = 0; i < 10; i++)
        {
            string run = $"r{9 - i}";
            Assert.StartsWith(run + "\n", result.Labels[i]);
            if (excluded.Contains(run))
            {
                Assert.Equal(grey, result.Fills[i]);
                Assert.Contains("Left out of the analyses: contaminant ratio 0.40 is above the cutoff 0.25", result.Labels[i]);
            }
            else
            {
                Assert.NotEqual(grey, result.Fills[i]);
                Assert.DoesNotContain("contaminant", result.Labels[i]);
            }
        }
    }

    [Fact]
    public void TheTooltipPrintsTheRatioAndCutoffApartWhenTheyAreClose()
    {
        var data = TenRuns();
        data.TargetProteinRatioPerFile["r9"] = 0.2504;

        string label = Sta.Run(() => InvariantCulture(() =>
        {
            var histogram = new ProteinHistogramControl();
            histogram.SetContaminantExclusions(new[] { "r9" }, 0.2503);
            histogram.UpdateChart(data, cutoff: 0);
            return histogram.DescribeBar(0);
        }));

        Assert.Contains("contaminant ratio 0.2504 is above the cutoff 0.2503", label);
    }

    [Fact]
    public void TheLegendListsOnlyThePlatesItDraws()
    {
        // Plate 2 is unticked in the plate bar: its runs are not in the data drawn, but the run-to-plate map holds them.
        var data = TenRuns();
        var plates = data.RawFileNames.ToDictionary(r => r, _ => 1);
        plates["other1"] = 2;
        plates["other2"] = 2;
        var names = new Dictionary<int, string> { [1] = "Plate 1", [2] = "Plate 2" };

        var legend = Sta.Run(() =>
        {
            var histogram = new ProteinHistogramControl();
            histogram.UpdateChart(data, cutoff: 0, rawFileToPlateId: plates, plateIdToName: names);
            return ((WpfPlot)histogram.FindName("ProteinChart")).Plot.Legend.ManualItems.Select(i => i.LabelText).ToList();
        });

        Assert.Equal(new[] { "Plate 1" }, legend);
    }
}
