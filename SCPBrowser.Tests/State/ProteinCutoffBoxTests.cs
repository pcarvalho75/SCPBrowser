using System.Reflection;
using System.Windows.Controls;
using SCPBrowser.Controls;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;
using SCPBrowser.Tests.Load;

namespace SCPBrowser.Tests.State;

/// <summary>
/// The protein cutoff boxes show the value in force whatever is typed, the lower cutoff can be set as high as the
/// Settings page allows, and the analysis report prints the cutoffs that filtered its data.
/// </summary>
public class ProteinCutoffBoxTests
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

    private static string Type(NumericUpDownControl box, string text)
    {
        var typed = (TextBox)box.FindName("ValueTextBox");
        typed.Text = text;
        typeof(NumericUpDownControl).GetMethod("ApplyTextBoxValue", Private)!.Invoke(box, null);
        return typed.Text;
    }

    [Fact]
    public void ATypedValueOutOfRangeShowsTheValueInForceEveryTime()
    {
        var (first, second, value, infinity, below) = Sta.Run(() =>
        {
            var box = new NumericUpDownControl { Maximum = 5000 };
            string once = Type(box, "6000"), twice = Type(box, "6000");
            var upper = new NumericUpDownControl { Maximum = 99999, ShowInfinityAtMax = true };
            upper.Value = 99999;
            string unlimited = Type(upper, "100000");
            var lower = new NumericUpDownControl { Minimum = 100 };
            Type(lower, "50");
            return (once, twice, box.Value, unlimited, Type(lower, "50"));
        });

        Assert.Equal(("5000", "5000", 5000), (first, second, value));
        Assert.Equal("\u221E", infinity);
        Assert.Equal("100", below);
    }

    [Fact]
    public async Task ACutoffAbove5000IsAppliedAndIsTheOneTheReportPrints()
    {
        string project = await LoadProject.CreateTwoPlateProjectAsync(TestData.NewScratchFolder("highcutoff"), withReference: false);
        await new ProjectDatabaseService(project).SetSettingAsync("ProteinCutoff", "6000");
        SqlitePools.Release(project);

        var (box, applied, report) = await Sta.RunAsync(async () =>
        {
            MainWindow window = ProjectWindow.Create();
            try
            {
                await ProjectWindow.OpenAsync(window, project);
                var filters = LoadProject.Filters(window);
                var main = ProjectWindow.Field<MainControl>(window, "MainControlTab");
                (int box, int applied) shown = (main.ProteinCutoff, filters.ProteinCutoff);

                // The stored setting and the filter in force can differ while a change waits to be saved: the report is
                // about the data, so it prints the filter's.
                await new ProjectDatabaseService(project).SetSettingAsync("ProteinCutoff", "123");
                var export = ProjectWindow.Field<ExportPLPControl>(window, "ExportPLPControl");
                await export.RebuildNowAsync();
                string text = await (Task<string>)typeof(ExportPLPControl).GetMethod("BuildAnalysisReportAsync", Private)!.Invoke(export, null)!;
                return (shown.box, shown.applied, text);
            }
            finally { window.Close(); }
        });
        SqlitePools.Release(project);

        Assert.Equal((6000, 6000), (box, applied));
        string Line(string label) => report.Split('\n').Single(line => line.StartsWith(label, StringComparison.Ordinal))[label.Length..].Trim();
        Assert.Equal("6000", Line("Min. proteins per cell"));
        Assert.Equal("none", Line("Max. proteins per cell"));
    }
}
