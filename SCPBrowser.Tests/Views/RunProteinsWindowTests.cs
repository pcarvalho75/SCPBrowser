using System.Reflection;
using SCPBrowser.Controls;
using SCPBrowser.Models;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;

namespace SCPBrowser.Tests.Views;

/// <summary>
/// The window listing one run's proteins, opened from the Plate and Conditions tabs of the Project Browser, holds what
/// it was made from: once the applied background removal, the settings being edited, the data or the project change, it
/// says it is out of date and exports nothing. The windows are built and never shown; the export is called beneath its
/// file dialog.
/// </summary>
public class RunProteinsWindowTests
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

    /// <summary>Two blanks and three cells; P_ONE is in blank1 and in the cells high and low.</summary>
    private static ProteomicsData TwoBlanksThreeCells()
    {
        var data = new ProteomicsData();
        var quant = new Dictionary<string, Dictionary<string, double>>
        {
            ["P_BOTH"] = new() { ["blank1"] = 100, ["blank2"] = 60, ["high"] = 1000, ["low"] = 150, ["mid"] = 250 },
            ["P_ONE"] = new() { ["blank1"] = 100, ["high"] = 120, ["low"] = 500 },
            ["P_CELL"] = new() { ["high"] = 50, ["low"] = 50, ["mid"] = 50 },
        };
        foreach (var (run, condition) in new[] { ("blank1", "Blank"), ("blank2", "Blank"), ("high", "Cell"), ("low", "Cell"), ("mid", "Cell") })
        {
            data.RawFileNames.Add(run);
            data.BiologicalConditionPerFile[run] = condition;
            var proteins = quant.Where(kv => kv.Value.ContainsKey(run)).Select(kv => kv.Key).ToArray();
            data.ProteinsPerFile[run] = proteins;
            data.ProteinCountPerFile[run] = proteins.Length;
        }
        foreach (var (protein, row) in quant)
            data.ProteinQuantMatrix[protein] = row;
        data.TotalRawFiles = data.RawFileNames.Count;
        return data;
    }

    /// <summary>The frequency rule alone, the blanks marked and removal switched on, over the whole project.</summary>
    private static NegativeControlSettings FrequencyRule() => new()
    {
        Conditions = ["Blank"],
        RemovalEnabled = true,
        UseFrequency = true,
        MinFraction = 0.5,
        UseIntensity = false,
        PerPlate = false,
    };

    /// <summary>The CSV row of <paramref name="protein"/> as the window exports it with All chosen, or null when it writes nothing.</summary>
    private static string? Exported(RunProteinsWindow window, string protein)
    {
        ((System.Windows.Controls.RadioButton)typeof(RunProteinsWindow).GetField("_all", Private)!.GetValue(window)!).IsChecked = true;
        string path = Path.Combine(TestData.NewScratchFolder("runproteins"), "proteins.csv");
        if (!window.WriteCsv(path))
            return File.Exists(path) ? "written although refused" : null;
        return File.ReadLines(path).Single(l => l.Split(',')[1] == protein);
    }

    [Fact]
    public void AfterARemovalIsAppliedTheOldPlateWindowCannotExportAProteinAsKeptAndAClosedProjectsWindowExportsNothing()
    {
        var data = TwoBlanksThreeCells();
        var result = Sta.Run(() =>
        {
            ProteomicsData? loaded = data;
            BackgroundRemovalResult? applied = null;
            var plate = new PlateBrowserControl { LoadedDataSource = () => loaded, AppliedRemovalSource = () => applied };

            // Opened while no removal is applied: run low keeps P_ONE.
            var before = plate.CreateRunProteinsWindow("low", removedPart: false)!;
            string? rowBefore = Exported(before, "P_ONE");

            // A removal is applied that takes P_ONE out of run low.
            applied = BackgroundRemovalService.Apply(data, BackgroundRemovalService.BuildPlan(data, FrequencyRule(), null, null));
            bool stillCurrent = before.CheckStillCurrent();
            string? rowAfterApply = Exported(before, "P_ONE");
            string? rowOfANewWindow = Exported(plate.CreateRunProteinsWindow("low", removedPart: false)!, "P_ONE");

            // The project is closed: a window opened on it exports nothing.
            var openWhenClosed = plate.CreateRunProteinsWindow("low", removedPart: false)!;
            loaded = null;
            string? rowAfterClose = Exported(openWhenClosed, "P_ONE");
            return (rowBefore, stillCurrent, before.IsOutOfDate, rowAfterApply, rowOfANewWindow, rowAfterClose,
                    WindowWhenNoData: plate.CreateRunProteinsWindow("low", removedPart: false));
        });

        Assert.StartsWith("low,P_ONE,,no,", result.rowBefore);
        Assert.False(result.stillCurrent);
        Assert.True(result.IsOutOfDate);
        Assert.Null(result.rowAfterApply);
        Assert.StartsWith("low,P_ONE,,yes,", result.rowOfANewWindow);
        Assert.Null(result.rowAfterClose);
        Assert.Null(result.WindowWhenNoData);
    }

    [Fact]
    public void AConditionsWindowIsOutOfDateOnceTheSettingsBeingEditedOrTheAppliedRemovalChange()
    {
        var data = TwoBlanksThreeCells();
        var result = Sta.Run(() =>
        {
            var settings = FrequencyRule();
            BackgroundRemovalResult? applied = BackgroundRemovalService.Apply(data, BackgroundRemovalService.BuildPlan(data, settings, null, null));
            var conditions = new ConditionsBrowserControl { LoadedDataSource = () => data, AppliedRemovalSource = () => applied };
            typeof(ConditionsBrowserControl).GetField("_savedSettings", Private)!.SetValue(conditions, settings.Clone());
            var draft = settings.Clone();
            typeof(ConditionsBrowserControl).GetField("_draft", Private)!.SetValue(conditions, draft);
            typeof(ConditionsBrowserControl).GetField("_plan", Private)!.SetValue(conditions,
                BackgroundRemovalService.BuildPlan(data, settings, null, null));

            // As applied: run low has P_ONE removed.
            var window = conditions.CreateRunProteinsWindow("low", removedPart: true)!;
            string? rowAsApplied = Exported(window, "P_ONE");

            // The user edits a setting in the tab: the window no longer shows those settings.
            draft.MinFraction = 0.9;
            string? rowAfterEdit = Exported(window, "P_ONE");

            // Another window, then a new removal applied (same settings, new result): out of date as well.
            draft.MinFraction = 0.5;
            var second = conditions.CreateRunProteinsWindow("low", removedPart: true)!;
            bool secondCurrent = second.CheckStillCurrent();
            applied = BackgroundRemovalService.Apply(data, BackgroundRemovalService.BuildPlan(data, settings, null, null));
            return (rowAsApplied, rowAfterEdit, window.IsOutOfDate, secondCurrent, SecondAfterApply: second.CheckStillCurrent());
        });

        Assert.StartsWith("low,P_ONE,,yes,", result.rowAsApplied);
        Assert.Null(result.rowAfterEdit);
        Assert.True(result.IsOutOfDate);
        Assert.True(result.secondCurrent);
        Assert.False(result.SecondAfterApply);
    }
}
