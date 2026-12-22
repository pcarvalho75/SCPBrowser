using System.Reflection;
using System.Runtime.CompilerServices;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;
using SCPBrowser.Tests.Load;
using SCPBrowser.Tests.State;

namespace SCPBrowser.Tests.Scenarios;

/// <summary>
/// HeadlessEmbed makes the figure its command asks for or none: an option it does not know, one without its value and a
/// value it cannot read end the run with a sentence, and the cell types it writes are the ones the Explorer shows.
/// </summary>
[Collection(TimingLogCollection.Name)] // serial with the other tests that open the main window
public sealed class HeadlessArgumentsTests : IDisposable
{
    private readonly string _folder = TestData.NewScratchFolder("headless-arguments");

    public void Dispose()
    {
        try { Directory.Delete(_folder, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private static string Built(string file, [CallerFilePath] string source = "")
    {
        string root = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(source)!, "..", ".."));
        return Directory.GetFiles(Path.Combine(root, "HeadlessEmbed", "bin", "Release"), file, SearchOption.AllDirectories)
            .FirstOrDefault() ?? throw new FileNotFoundException($"{file} is not built (Release).");
    }

    private static object? Call(string method, params object[] arguments)
    {
        var program = Assembly.LoadFrom(Built("HeadlessEmbed.dll")).GetType("HeadlessEmbed.Program")!;
        var found = program.GetMethod(method, BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)
            ?? throw new MissingMethodException("HeadlessEmbed.Program", method);
        try { return found.Invoke(null, arguments); }
        catch (TargetInvocationException ex) { throw ex.InnerException!; }
    }

    [Theory]
    [InlineData("There is no option --min_dist.", "--min_dist", "0.5")]
    [InlineData("--min-dist needs a value: a number, with a decimal point.", "--min-dist")]
    [InlineData("--min-dist needs a value: a number, with a decimal point.", "--min-dist", "--sweep")]
    [InlineData("--min-dist 0,5: the value must be a number, with a decimal point.", "--min-dist", "0,5")]
    [InlineData("--engine umap: the value must be uwot or legacy.", "--engine", "umap")]
    [InlineData("--min-detect 120: the value must be a percentage from 0 to 100.", "--min-detect", "120")]
    [InlineData("--nn is given twice.", "--nn", "10", "--nn", "15")]
    [InlineData("\"extra\" is one path too many: give the project folder and the CSV to write.", "extra")]
    public void ACommandThatCannotBeFollowedIsRefusedWithTheReason(string reason, params string[] rest)
    {
        var refused = Assert.Throws<ArgumentException>(() => Call("CheckArguments", new object[] { new[] { "project", "out.csv" }.Concat(rest).ToArray() }));
        Assert.Contains(reason, refused.Message);
    }

    [Fact]
    public void ACommandThatCanBeFollowedGivesItsPathsWhereverTheyStand()
    {
        string[] args = ["--nn", "10", "project", "--guided", "OFF", "--min-dist", "0.05", "--sweep", "out.csv", "--min-detect", "20", "--smooth", "0"];
        Assert.Equal(["project", "out.csv"], (List<string>)Call("CheckArguments", new object[] { args })!);
        Assert.Empty((List<string>)Call("CheckArguments", new object[] { new[] { "--ui-roundtrip" } })!);
    }

    [Fact]
    public async Task TheCellTypesWrittenAreTheOnesTheExplorerShows()
    {
        // No reference: no classification at open, so the labels are the ones given below. Even runs are called A at
        // percentile 0.6, odd runs B at 0.2, below the project's threshold of 0.25.
        string project = await LoadProject.CreateTwoPlateProjectAsync(_folder, withReference: false);
        await new ProjectDatabaseService(project).SetSettingAsync(ConfidenceThresholds.PercentileKey, "0.25");
        IReadOnlyDictionary<string, string> none = null!, written = null!;
        await Sta.RunAsync(async () =>
        {
            MainWindow window = ProjectWindow.Create();
            try
            {
                await LoadProject.OpenAsync(window, project);
                none = (IReadOnlyDictionary<string, string>)Call("ShownCellTypes", window)!;
                var session = ProjectWindow.Field<ProjectSession>(window, "_session");
                var predictions = Enumerable.Range(0, LoadProject.Runs).ToDictionary(r => $"run{r:D2}", r => new CellTypePredictionResult
                {
                    TopCellType = r % 2 == 0 ? "A" : "B",
                    ScorerMethod = ClassifierMethods.Profile,
                    Confidence = r % 2 == 0 ? 0.6 : 0.2,
                    MarginPercentile = r % 2 == 0 ? 0.6 : 0.2,
                    DecisionMargin = 0.05,
                    Scores = new Dictionary<string, CellTypeScore> { [r % 2 == 0 ? "A" : "B"] = new() },
                });
                typeof(MainWindow).GetMethod("ShowPredictions", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .Invoke(window, [session, predictions, null, false]);
                written = (IReadOnlyDictionary<string, string>)Call("ShownCellTypes", window)!;
            }
            finally
            {
                window.Close();
            }
        });
        SqlitePools.Release(project);

        Assert.Empty(none);
        Assert.Equal(LoadProject.Runs, written.Count);
        Assert.All(written, kv => Assert.Equal(int.Parse(kv.Key[^2..]) % 2 == 0 ? "A" : ConfidenceThresholdView.Undetermined, kv.Value));
    }
}
