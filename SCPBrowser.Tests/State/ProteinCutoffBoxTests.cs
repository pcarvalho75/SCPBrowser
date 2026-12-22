using System.Reflection;
using System.Windows.Controls;
using SCPBrowser.Controls;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;
using SCPBrowser.Tests.Load;

namespace SCPBrowser.Tests.State;

/// <summary>
/// The protein cutoff boxes keep the value in force when a number out of range is typed, the lower cutoff can be set as high as the
/// Settings page allows, and the analysis report prints the cutoffs that filtered its data.
/// </summary>
public class ProteinCutoffBoxTests
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

    [Fact]
    public void ATypedCutoffOutOfRangeIsRefused_AndNoLimitIsShownAsInfinity()
    {
        Sta.Run(() =>
        {
            var main = new MainControl();
            var upper = (NumberBox)main.FindName("MaxProteinCutoffControl");
            var text = (TextBox)upper.FindName("ValueTextBox");
            Assert.Equal((800, 99999, "\u221E"), (main.ProteinCutoff, main.MaxProteinCutoff, text.Text));

            upper.Value = 3000;
            text.Text = "100000";
            Assert.False(upper.Commit());
            Assert.Equal((3000, "Type a whole number from 0 to 99999 (no limit). Still in use: 3000."), (main.MaxProteinCutoff, upper.Problem));

            // The arrows go between no limit and the most protein groups a run has.
            var data = new ProteomicsData();
            data.ProteinCountPerFile["run1"] = 1234;
            main.UpdateChart(data);
            void Click(string arrow) => ((System.Windows.Controls.Primitives.RepeatButton)upper.FindName(arrow)).RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            upper.Value = 1200;
            Click("UpButton");
            Assert.Equal((99999, "\u221E"), (main.MaxProteinCutoff, text.Text));
            Click("DownButton");
            Assert.Equal((1234, "1234"), (main.MaxProteinCutoff, text.Text));
        });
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
