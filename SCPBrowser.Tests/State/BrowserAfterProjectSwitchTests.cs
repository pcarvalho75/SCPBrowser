using System.Windows.Controls;
using SCPBrowser.Controls;
using SCPBrowser.Models;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;
using SCPBrowser.Tests.Load;

namespace SCPBrowser.Tests.State;

/// <summary>
/// The Project Browser lives as long as the window: after a switch to a project without a reference or data, none of its
/// tabs shows, or stores an edit of, the project before.
/// </summary>
public class BrowserAfterProjectSwitchTests
{
    [Fact]
    public async Task AProjectWithoutAReferenceShowsNothingOfTheOneBefore()
    {
        string first = await LoadProject.CreateTwoPlateProjectAsync(TestData.NewScratchFolder("browserA"), referenceClasses: ["Astrocyte", "Microglia"]);
        await new MarkerClassificationService(first).SaveClassAsync(new MarkerClass { Name = "GliaPanel", Genes = ["GFAP", "AQP4"] });
        SqlitePools.Release(first);
        string second = Path.Combine(TestData.NewScratchFolder("browserB"), "project.db");
        await new ProjectDatabaseService(second).CreateProjectAsync("empty project", "");
        SqlitePools.Release(second);

        var (before, after, listed) = await Sta.RunAsync(async () =>
        {
            MainWindow window = ProjectWindow.Create();
            try
            {
                await ProjectWindow.OpenAsync(window, first);
                var browser = ProjectWindow.Field<ProjectBrowser2>(window, "ProjectBrowserDialog");
                await browser.ShowWithDatabaseAsync(first);
                var omic = ProjectWindow.Field<OmicBrowserControl>(browser, "OmicBrowser");
                var types = (ListBox)omic.FindName("CellTypeListBox");
                types.SelectedIndex = 0;
                var markers = ProjectWindow.Field<MarkerClassesControl>(browser, "MarkerClassesBrowser");
                ((ListBox)markers.FindName("ClassList")).SelectedIndex = 0;
                var shown = ScreenText.Of(browser);

                await ProjectWindow.OpenAsync(window, second);
                await browser.ShowWithDatabaseAsync(second);
                return (shown, ScreenText.Of(browser), types.Items.Count);
            }
            finally { window.Close(); }
        });
        SqlitePools.Release(first, second);

        string[] ofTheFirst = ["Astrocyte", "Microglia", "GliaPanel", "GFAP", "Plate 1", LoadProject.SecondPlate];
        Assert.All(["Astrocyte", "GliaPanel"], name => Assert.Contains(before, text => text.Contains(name)));   // the first project was on screen
        Assert.Equal(0, listed);
        Assert.All(ofTheFirst, name => Assert.DoesNotContain(after, text => text.Contains(name)));
    }

    [Fact]
    public async Task ReloadingAReferenceThatIsGoneEmptiesTheList()
    {
        string with = await Classification.TestProjects.CreateWithReferenceAsync(Classification.TestProjects.Reference(["G1", "G2", "G3"]));
        string without = Path.Combine(TestData.NewScratchFolder("noreference"), "project.db");
        await new ProjectDatabaseService(without).CreateProjectAsync("no reference", "");

        var (first, second) = await Sta.RunAsync(async () =>
        {
            var browser = new OmicBrowserControl();
            var list = (ListBox)browser.FindName("CellTypeListBox");
            await browser.LoadDataAsync(with);
            int before = list.Items.Count;
            await browser.LoadDataAsync(without);
            return (before, list.Items.Count);
        });
        SqlitePools.Release(with, without);

        Assert.True(first > 0);
        Assert.Equal(0, second);
    }
}
