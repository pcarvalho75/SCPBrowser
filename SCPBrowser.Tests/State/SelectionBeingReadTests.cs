using System.Reflection;
using System.Windows.Controls;
using System.Windows.Documents;
using SCPBrowser.Models;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;
using SCPBrowser.Tests.Views;

namespace SCPBrowser.Tests.State;

/// <summary>
/// While the numbers of a condition or a plate just selected are read, its panel shows its own name and no number of the
/// one selected before, and a condition cannot be deleted under another one's name.
/// </summary>
public class SelectionBeingReadTests
{
    private const string BeingRead = "\u2026";
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

    private static async Task<string> ProjectAsync()
    {
        string project = Path.Combine(TestData.NewScratchFolder("beingread"), "project.db");
        await new ProjectDatabaseService(project).CreateProjectAsync("test project", "");
        var plates = new PlateService(project);
        int one = await plates.CreatePlateAsync(new PlateInfo { PlateName = "Plate 1" }), two = await plates.CreatePlateAsync(new PlateInfo { PlateName = "Plate 2" });
        await SyntheticReport.StoreImportAsync(project, "report.parquet", one, new Dictionary<string, int> { ["r1"] = one, ["r2"] = one, ["r3"] = one, ["r4"] = two });
        using (var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={project};Pooling=False"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "UPDATE raw_files SET biological_condition = CASE raw_file_name WHEN 'r4' THEN 'Treated' ELSE 'Control' END";
            command.ExecuteNonQuery();
        }
        SqlitePools.Release(project);
        return project;
    }

    /// <summary>The project's four runs as loaded: r1 to r3 share one protein, r4 has two of its own.</summary>
    private static ProteomicsData Loaded()
    {
        var data = new ProteomicsData { RawFileNames = ["r1", "r2", "r3", "r4"] };
        foreach (string run in data.RawFileNames)
        {
            data.ProteinsPerFile[run] = run == "r4" ? ["P2", "P3"] : ["P1"];
            data.PeptidesPerFile[run] = [];
        }
        return data;
    }

    private static async Task<string> ReadAsync(Func<string> number)
    {
        for (int i = 0; i < 2000 && (number() is BeingRead or "0"); i++)
            await Task.Delay(10);
        return number();
    }

    [Fact]
    public async Task AConditionJustSelectedShowsNoNumberOfTheOneBefore()
    {
        string project = await ProjectAsync();
        var data = Loaded();
        var (first, header, numbers, delete, later, deleteLater) = await Sta.RunAsync(async () =>
        {
            var tab = new ConditionsBrowserControl { LoadedDataSource = () => data };
            await tab.LoadDataAsync(project);
            var list = (ListBox)tab.FindName("ConditionsListBox");
            string Text(string name) => ((TextBlock)tab.FindName(name)).Text;
            var delete = (Button)tab.FindName("DeleteConditionButton");
            object? Field(string name) => typeof(ConditionsBrowserControl).GetField(name, Private)!.GetValue(tab);
            void Set(string name, object? value) => typeof(ConditionsBrowserControl).GetField(name, Private)!.SetValue(tab, value);

            list.SelectedIndex = 0;
            string control = await ReadAsync(() => Text("StatRawFilesText"));

            // The proteins of every condition are still being counted when the second one is selected.
            var counted = Field("_overlapTask");
            var counting = new TaskCompletionSource<ConditionProteinOverlap>();
            Set("_overlapTask", counting.Task);
            Set("_overlapData", data);
            Set("_overlapRawFiles", Field("_allRawFiles"));
            list.SelectedIndex = 1;
            var now = (Text("ConditionHeaderText"), new[] { Text("StatRawFilesText"), Text("StatProteinsAfterText") }, delete.IsEnabled);
            counting.SetResult(await (Task<ConditionProteinOverlap>)counted!);
            string treated = await ReadAsync(() => Text("StatRawFilesText"));
            return (control, now.Item1, now.Item2, now.Item3, treated, delete.IsEnabled);
        });
        SqlitePools.Release(project);

        Assert.Equal("3", first);
        Assert.Equal("Condition: Treated", header);
        Assert.Equal([BeingRead, BeingRead], numbers);
        Assert.False(delete);
        Assert.Equal(("1", true), (later, deleteLater));
    }

    [Fact]
    public async Task APlateJustSelectedShowsNoNumberOfTheOneBefore()
    {
        string project = await ProjectAsync();
        var data = Loaded();
        var (first, header, number, later) = await Sta.RunAsync(async () =>
        {
            var tab = new PlateBrowserControl { LoadedDataSource = () => data };
            await tab.LoadDataAsync(project);
            var list = (ListBox)tab.FindName("PlateListBox");
            string Number(string name) => ((Run)tab.FindName(name)).Text;
            list.SelectedIndex = 0;
            await ReadAsync(() => Number("SelectedPlateProteinsText"));
            var one = (Number("SelectedPlateRawFilesText"), Number("SelectedPlateProteinsText"));
            list.SelectedIndex = 1;   // its distinct proteins are counted off this thread: not there before it is given back
            var now = (((TextBlock)tab.FindName("RawFilesHeaderText")).Text, Number("SelectedPlateProteinsText"));
            return (one, now.Item1, now.Item2, await ReadAsync(() => Number("SelectedPlateProteinsText")));
        });
        SqlitePools.Release(project);

        Assert.Equal(("3", "1"), first);
        Assert.Equal("Plate: Plate 2", header);
        Assert.Equal(BeingRead, number);
        Assert.Equal("2", later);
    }
}
