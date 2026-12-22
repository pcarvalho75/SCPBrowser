using System.ComponentModel;
using System.Diagnostics;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using SCPBrowser.Models;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;

namespace SCPBrowser.Tests.State;

/// <summary>
/// What is typed or picked in a dialog is used as it is shown, or refused aloud. Never shown.
/// </summary>
public sealed class DialogInputTests : IDisposable
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
    private readonly string _folder = TestData.NewScratchFolder("dialoginput");

    public void Dispose()
    {
        SqlitePools.ReleaseFolder(_folder);
        try { Directory.Delete(_folder, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private static T Named<T>(FrameworkElement owner, string name) where T : class => (T)owner.FindName(name);

    private static object? Call(object owner, string method, params object?[] arguments) =>
        owner.GetType().GetMethod(method, Private)!.Invoke(owner, arguments);

    [Fact]
    public void AFilterOfTheProteinListKeepsTheOrderTheUserSortedBy()
    {
        var (order, count) = Sta.Run(() =>
        {
            var rows = new[] { ("PA", 3), ("PB", 9), ("X", 7), ("PC", 5) }
                .Select(r => new ProteinListRow { Protein = r.Item1, Genes = "g" + r.Item1, Runs = r.Item2, RunsTotal = 9 }).ToList();
            var dialog = new ProteinListDialog("t", "s", rows);
            var grid = Named<DataGrid>(dialog, "ProteinGrid");
            grid.Items.SortDescriptions.Add(new SortDescription("Runs", ListSortDirection.Descending));
            Named<TextBox>(dialog, "FilterBox").Text = "P";
            var shown = string.Join(" ", grid.Items.OfType<ProteinListRow>().Select(r => r.Protein));
            string text = Named<TextBlock>(dialog, "CountText").Text;
            dialog.Close();
            return (shown, text);
        });

        Assert.Equal("PB PC PA", order);
        Assert.Equal("3 of 4 proteins shown", count);
    }

    [Fact]
    public async Task ANoToTheOverwriteOfAProjectLeavesItsFolderAsItWas()
    {
        string project = System.IO.Path.Combine(_folder, "project.db");
        await new ProjectDatabaseService(project).CreateProjectAsync("old", "");
        SqlitePools.Release(project);

        bool created = await Sta.RunAsync(async () =>
        {
            var dialog = new NewProjectDialog();
            Named<TextBox>(dialog, "ProjectNameTextBox").Text = "New";
            Named<TextBox>(dialog, "ProjectLocationTextBox").Text = _folder;
            Named<TextBox>(dialog, "DescriptionTextBox").Text = "x";
            typeof(NewProjectDialog).GetField("_confirmOverwriteForTest", Private)!.SetValue(dialog, () => false);
            bool result = await dialog.CreateProjectAsync();
            dialog.Close();
            return result;
        });

        Assert.False(created);
        Assert.False(Directory.Exists(System.IO.Path.Combine(_folder, "imports")), "an empty imports folder was left behind");
    }

    [Fact]
    public void BrowseForAProjectsFolderTakesTheFolderPicked()
    {
        var (kind, location, canCreate) = Sta.Run(() =>
        {
            string asked = "";
            using var answer = FilePicker.AnswerWith(request => { asked = request.Kind; return _folder; });
            var dialog = new NewProjectDialog();
            Named<TextBox>(dialog, "ProjectNameTextBox").Text = "New";
            Call(dialog, "BrowseLocation_Click", dialog, new RoutedEventArgs());
            var result = (asked, Named<TextBox>(dialog, "ProjectLocationTextBox").Text, Named<Button>(dialog, "CreateButton").IsEnabled);
            dialog.Close();
            return result;
        });

        Assert.Equal("folder", kind);
        Assert.Equal(_folder, location);
        Assert.True(canCreate, "a project without a description could not be created");
    }

    [Theory]
    [InlineData("FoldsBox", "1", "Folds")]
    [InlineData("RepeatsBox", "ten", "Repeats")]
    public async Task ANumberTheBenchmarkCannotUseIsSaidAndNothingRuns(string box, string typed, string named)
    {
        var (text, ran) = await Sta.RunAsync(async () =>
        {
            var data = new ProteomicsData { RawFileNames = Enumerable.Range(0, 12).Select(i => $"c{i}").ToList() };
            foreach (var run in data.RawFileNames)
                data.BiologicalConditionPerFile[run] = data.RawFileNames.IndexOf(run) % 2 == 0 ? "A" : "B";
            for (int g = 0; g < 30; g++)
                data.ProteinQuantMatrix[$"P{g}"] = data.RawFileNames.Select((run, i) => (run, i)).ToDictionary(r => r.run, r => 100.0 + g + (g % 2 == r.i % 2 ? 900 : 0));
            var dialog = new ClassifierEvaluationDialog(data);
            Named<TextBox>(dialog, box).Text = typed;
            await dialog.RunBenchmarkAsync();
            var result = (Named<TextBox>(dialog, "ResultsBox").Text,
                typeof(ClassifierEvaluationDialog).GetField("_report", Private)!.GetValue(dialog) != null);
            dialog.Close();
            return result;
        });

        Assert.False(ran);
        Assert.Contains(named, text);
        Assert.Contains(typed, text);
    }

    [Fact]
    public async Task APatternOfManyStarsIsMatchedAtOnce()
    {
        string name = new('a', 90);
        Task<bool> match = Task.Run(() => new RunListFilter("*a*a*a*a*a*a*b").Matches(name));
        var watch = Stopwatch.StartNew();
        bool ended = await Task.WhenAny(match, Task.Delay(TimeSpan.FromSeconds(2))) == match;

        Assert.True(ended, $"the pattern was still being matched after {watch.Elapsed.TotalSeconds:0.0} s");
        Assert.False(await match);
        Assert.True(new RunListFilter("*_1mo_*").Matches("plate_1MO_A1"));
        Assert.Equal("1 run shown", RunListFilter.Status(1, 1, "runs"));
        Assert.Equal("0 of 1 raw file shown", RunListFilter.Status(0, 1, "raw files"));
    }

    [Theory]
    [InlineData("  ")]
    [InlineData(";")]
    public void AProteinGroupWithABlankGeneEntryIsNamedByItsIds(string entry)
    {
        var data = new ProteomicsData();
        data.ProteinToGeneMap["sp|P04406|G3P_HUMAN"] = entry;
        Assert.Equal(["G3P"], GeneNameUtility.ExtractGeneNames(data, "sp|P04406|G3P_HUMAN"));
    }
}
