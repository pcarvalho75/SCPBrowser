using System.Windows.Controls;
using SCPBrowser.Models;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;

namespace SCPBrowser.Tests.Views;

/// <summary>
/// The identifications box plot and its bar chart count the same runs in n: excluded runs and blanks left out of the
/// background estimate are never counted, and in a plate's box the blank runs (negative controls) are drawn but kept
/// out of the box statistics.
/// </summary>
public class BoxAndBarCountTests
{
    /// <summary>
    /// One plate: five cells (r1 to r5, condition "cell"), one excluded cell (r6), a blank used for the background
    /// estimate (b1) and a blank left out of it (b2), both of condition "blank".
    /// </summary>
    private static (List<RawFileInfo> Runs, List<PlateInfo> Plates, ProteomicsData Data, HashSet<string> Excluded, NegativeControlOverlay Blanks) OnePlate()
    {
        var names = new[] { "r1", "r2", "r3", "r4", "r5", "r6", "b1", "b2" };
        var runs = names.Select((n, i) => new RawFileInfo
        {
            RawFileId = i + 1,
            ImportId = 1,
            PlateId = 1,
            RawFileName = n,
            BiologicalCondition = n.StartsWith('b') ? "blank" : "cell",
        }).ToList();
        var data = new ProteomicsData();
        for (int i = 0; i < names.Length; i++)
        {
            data.RawFileNames.Add(names[i]);
            data.ProteinCountPerFile[names[i]] = names[i].StartsWith('b') ? 40 + i : 1000 + 50 * i;
            data.PeptideCountPerFile[names[i]] = 4 * data.ProteinCountPerFile[names[i]];
        }
        var plates = new List<PlateInfo> { new() { PlateId = 1, PlateName = "Plate 1" } };
        var blanks = new NegativeControlOverlay
        {
            BlankRuns = new HashSet<string> { "b1", "b2" },
            LeftOutBlanks = new HashSet<string> { "b2" },
        };
        return (runs, plates, data, new HashSet<string> { "r6" }, blanks);
    }

    private static (List<(string Key, int Box)> Box, List<(string Key, int Bar)> Bar, string BoxCaption, string BarCaption) Counts(IdentificationGrouping grouping)
    {
        var (runs, plates, data, excluded, blanks) = OnePlate();
        return Sta.Run(() =>
        {
            var panel = new IdentificationsPanel { Grouping = grouping };
            panel.SetNegativeControls(blanks, rebuild: false);
            panel.SetData(runs, plates, data, excluded);
            var plot = (IdentificationBoxPlot)panel.FindName("Plot");
            var bars = (RunBarChart)panel.FindName("Bars");
            var caption = (TextBlock)panel.FindName("CaptionText");
            string boxCaption = caption.Text;
            ((RadioButton)panel.FindName("BarChartRadio")).IsChecked = true;
            string barCaption = caption.Text;
            return (plot.Categories.Select(c => (c.Key, c.Boxes.Sum(b => b.StatisticsCount))).ToList(),
                    bars.Groups.Select(g => (g.Key, g.StatisticsCount)).ToList(),
                    boxCaption, barCaption);
        });
    }

    [Fact]
    public void APlateShowsTheSameNInBoxAndBarViewsAndItsBlanksAreOutOfTheBox()
    {
        var counts = Counts(IdentificationGrouping.Plate);

        // r1 to r5: the excluded cell, the used blank and the left-out blank are not counted.
        Assert.Equal(new[] { ("1", 5) }, counts.Box);
        Assert.Equal(new[] { ("1", 5) }, counts.Bar);
        Assert.Contains("2 blank runs of the negative controls are left out of the plate boxes and n.", counts.BoxCaption);
        Assert.Contains("2 blank runs of the negative controls are drawn but not counted in n.", counts.BarCaption);
    }

    [Fact]
    public void ABlankConditionKeepsItsUsedBlanksInItsOwnBoxAndBothViewsAgree()
    {
        var counts = Counts(IdentificationGrouping.Condition);

        Assert.Equal(new[] { ("blank", 1), ("cell", 5) }, counts.Box.OrderBy(c => c.Key));
        Assert.Equal(counts.Box.OrderBy(c => c.Key), counts.Bar.Select(c => (c.Key, c.Bar)).OrderBy(c => c.Key));
        Assert.DoesNotContain("left out of the plate boxes", counts.BoxCaption);
    }
}
