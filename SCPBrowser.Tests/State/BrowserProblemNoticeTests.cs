using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Data.Sqlite;
using SCPBrowser.Models;
using SCPBrowser.Services;
using SCPBrowser.Tests.Classification;
using SCPBrowser.Tests.Infrastructure;
using SCPBrowser.Tests.Views;

namespace SCPBrowser.Tests.State;

/// <summary>
/// What the Project Browser and the export panel could not read or store is said on screen: a setting that is not in the
/// project, excluded runs that count as included, data that is there but could not be read.
/// </summary>
public class BrowserProblemNoticeTests
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

    /// <summary>A path no database can be opened or made at.</summary>
    private static string Unreachable() => Path.Combine(TestData.NewScratchFolder("unreachable"), "missing", "project.db");

    private static string Notice(ProjectBrowser2 browser) =>
        browser.FindName("NoticeBar") is Border { Visibility: Visibility.Visible } ? ((TextBlock)browser.FindName("NoticeText")).Text : "";

    [Fact]
    public async Task AKeyMarkerOrPriorWeightThatIsNotStoredIsSaid()
    {
        string notice = await Sta.RunAsync(async () =>
        {
            var browser = new ProjectBrowser2();
            typeof(ProjectBrowser2).GetField("_projectDbService", Private)!.SetValue(browser, new ProjectDatabaseService(Unreachable()));
            void Raise(string handler, EventArgs change) => typeof(ProjectBrowser2).GetMethod(handler, Private)!.Invoke(browser, [browser, change]);
            Raise("OmicBrowser_KeyMarkersChanged", new KeyMarkersChangedEventArgs { CellType = "Neuron", Markers = ["GFAP"] });
            Raise("OmicBrowser_PriorWeightsChanged", new PriorWeightsChangedEventArgs { CellType = "Glia", Weight = 2 });
            for (int i = 0; i < 500 && Notice(browser).Split('\n').Length < 2; i++)
                await Task.Delay(10);
            return Notice(browser);
        });

        Assert.Contains("The key markers of Neuron could not be stored in the project", notice);
        Assert.Contains("The prior weight of Glia could not be stored in the project", notice);
    }

    [Fact]
    public async Task AnExclusionOfACellTypeThatIsNotStoredIsSaid()
    {
        string project = await TestProjects.CreateWithReferenceAsync(TestProjects.Reference(["G1", "G2"]));
        string notice = await Sta.RunAsync(async () =>
        {
            var host = new ProjectBrowser2();
            var browser = ProjectWindow.Field<OmicBrowserControl>(host, "OmicBrowser");
            await browser.LoadDataAsync(project);
            typeof(OmicBrowserControl).GetField("_databasePath", Private)!.SetValue(browser, Unreachable());
            var type = ((ListBox)browser.FindName("CellTypeListBox")).Items[0];
            typeof(OmicBrowserControl).GetMethod("CellTypeEnabled_Changed", Private)!
                .Invoke(browser, [new CheckBox { DataContext = type, IsChecked = false }, new RoutedEventArgs()]);
            await browser.SettingsSaved;
            return Notice(host);
        });
        SqlitePools.Release(project);

        Assert.Contains("could not be stored in the project", notice);
    }

    [Fact]
    public async Task ExcludedRunsThatCannotBeReadAreSaidByBothPlots()
    {
        string project = Path.Combine(TestData.NewScratchFolder("excludednotread"), "project.db");
        await new ProjectDatabaseService(project).CreateProjectAsync("test project", "");
        int plate = await new PlateService(project).CreatePlateAsync(new PlateInfo { PlateName = "Plate 1" });
        await SyntheticReport.StoreImportAsync(project, "report.parquet", plate, new Dictionary<string, int> { ["r1"] = plate });
        using (var connection = new SqliteConnection($"Data Source={project};Pooling=False"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "DROP TABLE excluded_runs";
            command.ExecuteNonQuery();
        }
        SqlitePools.Release(project);

        string notice = await Sta.RunAsync(async () =>
        {
            var browser = new ProjectBrowser2();
            await browser.ShowWithDatabaseAsync(project);
            return Notice(browser);
        });
        SqlitePools.Release(project);

        Assert.Contains("plot of the Plate Data tab counts them as included", notice);
        Assert.Contains("the Conditions tab counts them as included", notice);
    }

    [Fact]
    public async Task ExportDataThatCannotBeReadIsNotCalledMissing()
    {
        var session = new ProjectSession(Path.Combine(TestData.NewScratchFolder("exportnotread"), "project.db"));
        var (status, message) = await Sta.RunAsync(async () =>
        {
            var panel = new ExportPLPControl();
            panel.FollowSession(session, () => throw new IOException("database is locked"));
            using var messages = TestMessages.Start();
            Assert.False(await panel.ExportPlpAsync(() => throw new InvalidOperationException("no path is asked without data")));
            return (((TextBlock)panel.FindName("StatusText")).Text, messages.Single().Text);
        });

        Assert.All([status, message], text =>
        {
            Assert.Contains("could not be read", text);
            Assert.Contains("database is locked", text);
            Assert.DoesNotContain("Import omic data first", text);
        });
    }
}
