using System.Reflection;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using SCPBrowser.Models;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;

namespace SCPBrowser.Tests.State;

/// <summary>
/// An unattended run puts nothing on the desktop and ends by itself: messages are recorded instead of shown, the main
/// window is created hidden, an action the program reports a problem for fails, and a run that hangs is ended at its
/// time limit.
/// </summary>
[Collection(TimingLogCollection.Name)] // serial with the other tests that create the main window
public sealed class ScriptSafetyTests : IDisposable
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
    private readonly string _folder = TestData.NewScratchFolder("scriptsafety");

    public void Dispose()
    {
        try { Directory.Delete(_folder, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    // ---- the message service -----------------------------------------------------------------------------------

    [Fact]
    public void UnattendedMessagesAreRecordedAndAnsweredWithTheDefaultButton()
    {
        // The test process records every message from its start (UnattendedMessages); nothing here turns that off.
        Assert.True(AppMessageBox.Unattended);
        AppMessageBox.ClearRecorded();
        var seen = new List<AppMessage>();
        void OnRecorded(AppMessage m) => seen.Add(m);
        AppMessageBox.Recorded += OnRecorded;
        try
        {
            Assert.Equal(MessageBoxResult.OK, AppMessageBox.Show("plain"));
            Assert.Equal(MessageBoxResult.Yes, AppMessageBox.Show("go on?", "Q", MessageBoxButton.YesNo, MessageBoxImage.Question));
            Assert.Equal(MessageBoxResult.No, AppMessageBox.Show("close anyway?", "Q", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No));
            Assert.Equal(MessageBoxResult.OK, AppMessageBox.Show("failed", "Error", MessageBoxButton.OKCancel, MessageBoxImage.Error));
        }
        finally
        {
            AppMessageBox.Recorded -= OnRecorded;
        }

        Assert.Equal(4, seen.Count);
        Assert.Equal(["plain", "go on?", "close anyway?", "failed"], AppMessageBox.RecordedMessages.Select(m => m.Text).ToArray());
        Assert.Equal([false, false, true, true], seen.Select(m => m.IsProblem).ToArray());
        Assert.Equal(0, ProjectWindow.VisibleWindowsOfThisProcess());
    }

    [Fact]
    public void DefaultAnswerIsTheGivenDefaultWhenOfferedElseTheFirstButton()
    {
        Assert.Equal(MessageBoxResult.OK, AppMessageBox.DefaultAnswer(MessageBoxButton.OK, MessageBoxResult.None));
        Assert.Equal(MessageBoxResult.Cancel, AppMessageBox.DefaultAnswer(MessageBoxButton.OKCancel, MessageBoxResult.Cancel));
        Assert.Equal(MessageBoxResult.Yes, AppMessageBox.DefaultAnswer(MessageBoxButton.YesNo, MessageBoxResult.Cancel));
        Assert.Equal(MessageBoxResult.No, AppMessageBox.DefaultAnswer(MessageBoxButton.YesNoCancel, MessageBoxResult.No));
    }

    // ---- the hidden window ----------------------------------------------------------------------------------------

    [Fact]
    public void HiddenMainWindowLaysOutWithoutAppearing()
    {
        var (visibility, width, height, visibleWindows) = Sta.Run(() =>
        {
            MainWindow window = ProjectWindow.Create();
            try
            {
                var root = (FrameworkElement)window.Content;
                return (window.Visibility, root.ActualWidth, root.ActualHeight, ProjectWindow.VisibleWindowsOfThisProcess());
            }
            finally
            {
                window.Close();
            }
        });
        Assert.Equal(Visibility.Hidden, visibility);
        Assert.Equal(1400, width);
        Assert.Equal(900, height);
        Assert.Equal(0, visibleWindows);
    }

    /// <summary>
    /// The dialog that reached the desktop during a scripted run: showing BioTessera when the filters leave no run. The
    /// message must be recorded, and nothing shown.
    /// </summary>
    [DataFact]
    public async Task BioTesseraWithNoRunsLeftRecordsItsMessageAndShowsNothing()
    {
        string project = ProjectWindow.CopyGroundTruth2(_folder);
        AppMessageBox.ClearRecorded();
        int visibleWindows = -1;
        await Sta.RunAsync(async () =>
        {
            MainWindow window = ProjectWindow.Create();
            try
            {
                await ProjectWindow.RunActionAsync(window, new ScriptAction { Do = "open", Project = project });
                await ProjectWindow.RunActionAsync(window, new ScriptAction { Do = "untickPlate", Plate = "diann_result" });
                await (Task)typeof(MainWindow).GetMethod("UpdateBioTesseraTabAsync", Private)!.Invoke(window, null)!;
                visibleWindows = ProjectWindow.VisibleWindowsOfThisProcess();
            }
            finally
            {
                window.Close();
            }
        });

        AppMessage message = Assert.Single(AppMessageBox.RecordedMessages, m => m.Caption == "BioTessera");
        Assert.StartsWith("The current filters leave no proteins to map", message.Text);
        Assert.Equal(0, visibleWindows);
    }

    // ---- the runner, with stand-in hosts ---------------------------------------------------------------------------

    private sealed class StandInHost(Func<ScriptAction, Task> act) : IScriptHost
    {
        public List<string> Done { get; } = new();
        public bool Closed { get; private set; }
        public void BeginScript() { }
        public async Task RunActionAsync(ScriptAction action)
        {
            await act(action);
            Done.Add(action.Do!);
        }
        public IReadOnlyList<ViewState> DescribeViews() => [new ViewState { View = "Stand-in" }];
        public IEnumerable<(string Name, Func<Task<FrameworkElement?>> Show)> Pictures() => [];
        public void Close() => Closed = true;
        public string DescribeWork() => "the stand-in action";
    }

    private string WriteScript(object script)
    {
        string path = Path.Combine(_folder, $"script-{Guid.NewGuid():N}.json");
        File.WriteAllText(path, JsonSerializer.Serialize(script));
        return path;
    }

    [Fact]
    public async Task AnActionTheProgramReportsAWarningForFailsAndStopsTheRun()
    {
        // As the reclassify handler does on a project without imports: it reports, returns, and leaves nothing running.
        var host = new StandInHost(action =>
        {
            if (action.Do == "reclassify")
                AppMessageBox.Show("No import data found.", "Error", MessageBoxButton.OK, MessageBoxImage.Warning);
            return Task.CompletedTask;
        });
        string script = WriteScript(new { actions = new object[] { new { @do = "open" }, new { @do = "reclassify" }, new { @do = "showTab" } } });
        string dump = Path.Combine(_folder, "out", "state.json");

        int code = await ScriptRunner.RunAsync(host, script, dump, endProcess: _ => Assert.Fail("The run was ended by its time limit."));

        Assert.Equal(1, code);
        Assert.Equal(["open", "reclassify"], host.Done);   // the run stopped at the failed action
        Assert.True(host.Closed);
        using var report = JsonDocument.Parse(File.ReadAllText(dump));
        JsonElement[] steps = report.RootElement.GetProperty("steps").EnumerateArray().ToArray();
        Assert.Equal(2, steps.Length);
        Assert.True(steps[0].GetProperty("ok").GetBoolean());
        Assert.False(steps[1].GetProperty("ok").GetBoolean());
        Assert.Contains("No import data found.", steps[1].GetProperty("error").GetString());
        JsonElement box = Assert.Single(report.RootElement.GetProperty("messageBoxes").EnumerateArray());
        Assert.Equal(1, box.GetProperty("step").GetInt32());
        Assert.Equal("Warning", box.GetProperty("icon").GetString());
    }

    /// <summary>A host that throws where no action runs: when it is prepared, described or closed.</summary>
    private sealed class BreakingHost(string breaksAt) : IScriptHost
    {
        private int _described;
        public int CloseCalls { get; private set; }
        private void Break(string at) { if (at == breaksAt) throw new InvalidOperationException($"broken at {at}"); }
        public void BeginScript() => Break("begin");
        public Task RunActionAsync(ScriptAction action) => Task.CompletedTask;
        public IReadOnlyList<ViewState> DescribeViews()
        {
            if (++_described == 1) Break("describe");
            return [new ViewState { View = "Stand-in" }];
        }
        public IEnumerable<(string Name, Func<Task<FrameworkElement?>> Show)> Pictures() => [];
        public void Close() { CloseCalls++; Break("close"); }
        public string DescribeWork() => "nothing";
    }

    [Theory]
    [InlineData("begin", "preparing the window", 0)]
    [InlineData("describe", "describing the views", 1)]
    [InlineData("close", "closing", 1)]
    public async Task ARunThatBreaksOffOutsideAnActionStillWritesItsDump(string breaksAt, string doing, int stepsDone)
    {
        var host = new BreakingHost(breaksAt);
        string script = WriteScript(new { actions = new object[] { new { @do = "open" } } });
        string dump = Path.Combine(_folder, "broken-" + breaksAt, "state.json");

        int code = await ScriptRunner.RunAsync(host, script, dump, endProcess: _ => Assert.Fail("The run was ended by its time limit."));

        Assert.Equal(ScriptRunner.ExitBrokeOff, code);
        using var report = JsonDocument.Parse(File.ReadAllText(dump));   // the exception reached the caller and no dump was written, before
        Assert.Equal(ScriptRunner.ExitBrokeOff, report.RootElement.GetProperty("exitCode").GetInt32());
        Assert.Contains($"broken at {breaksAt}", report.RootElement.GetProperty("error").GetString());
        Assert.Equal(doing, report.RootElement.GetProperty("doing").GetString());
        Assert.Equal(stepsDone, report.RootElement.GetProperty("steps").GetArrayLength());
        Assert.True(host.CloseCalls > 0);
    }

    [Fact]
    public void ARunWhoseWindowCannotBeMadeHasADumpToo()
    {
        string dump = Path.Combine(_folder, "nostart", "state.json");

        Assert.Equal(3, ScriptRunner.ReportNoStart(Path.Combine(_folder, "script.json"), dump, new InvalidOperationException("no window")));

        using var report = JsonDocument.Parse(File.ReadAllText(dump));
        Assert.Equal(3, report.RootElement.GetProperty("exitCode").GetInt32());
        Assert.Contains("no window", report.RootElement.GetProperty("error").GetString());
    }

    [Fact]
    public async Task InformationMessagesAreRecordedButDoNotFailTheAction()
    {
        var host = new StandInHost(_ =>
        {
            AppMessageBox.Show("The current filters leave no proteins to map.", "BioTessera", MessageBoxButton.OK, MessageBoxImage.Information);
            return Task.CompletedTask;
        });
        string script = WriteScript(new { actions = new object[] { new { @do = "showTab" } } });
        string dump = Path.Combine(_folder, "info", "state.json");

        Assert.Equal(0, await ScriptRunner.RunAsync(host, script, dump, endProcess: _ => Assert.Fail("ended")));
        using var report = JsonDocument.Parse(File.ReadAllText(dump));
        Assert.Single(report.RootElement.GetProperty("messageBoxes").EnumerateArray());
    }

    [Fact]
    public async Task AHungActionIsEndedAtTheTimeLimitWithTheDumpWritten()
    {
        var release = new TaskCompletionSource();
        var host = new StandInHost(action => action.Do == "hang" ? release.Task : Task.CompletedTask);
        string script = WriteScript(new { actions = new object[] { new { @do = "open" }, new { @do = "hang" } } });
        string dump = Path.Combine(_folder, "hung", "state.json");
        var ended = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);

        Task<int> run = ScriptRunner.RunAsync(host, script, dump, endProcess: code => ended.TrySetResult(code),
            timeLimit: TimeSpan.FromSeconds(2));

        Task first = await Task.WhenAny(ended.Task, Task.Delay(TimeSpan.FromMinutes(5)));   // ends a hang only
        release.TrySetResult();   // let the stand-in finish either way, so nothing is left running
        Assert.True(first == ended.Task, "The time limit did not end the run.");
        Assert.Equal(ScriptRunner.ExitTimeLimit, ended.Task.Result);

        using (var report = JsonDocument.Parse(File.ReadAllText(dump)))
        {
            Assert.Equal(ScriptRunner.ExitTimeLimit, report.RootElement.GetProperty("exitCode").GetInt32());
            Assert.Contains("did not finish within", report.RootElement.GetProperty("error").GetString());
            Assert.Contains("the stand-in action", report.RootElement.GetProperty("error").GetString());
            Assert.Equal("step 1: hang", report.RootElement.GetProperty("doing").GetString());
        }
        Assert.Equal(ScriptRunner.ExitTimeLimit, await run);   // the run that returns late does not overwrite the dump
        using var after = JsonDocument.Parse(File.ReadAllText(dump));
        Assert.Equal(ScriptRunner.ExitTimeLimit, after.RootElement.GetProperty("exitCode").GetInt32());
    }

    // ---- the Explorer grid exclusion -------------------------------------------------------------------------------

    [DataFact]
    public async Task ExplorerExclusionGoesThroughTheSelectedPointsRow()
    {
        string project = ProjectWindow.CopyGroundTruth2(_folder);
        const string run = "20230929_yzc_A549_1.raw.dia";
        bool rowIncluded = true;
        string? notListedError = null;
        await Sta.RunAsync(async () =>
        {
            MainWindow window = ProjectWindow.Create();
            try
            {
                await ProjectWindow.RunActionAsync(window, new ScriptAction { Do = "open", Project = project });
                await ProjectWindow.RunActionAsync(window, new ScriptAction { Do = "showTab", Tab = "Explorer" });
                await ProjectWindow.RunActionAsync(window, new ScriptAction { Do = "excludeRun", Run = run, From = "explorer" });

                var explorer = ProjectWindow.Field<PeptideTicControl>(window, "PeptideTicTab");
                var grid = ProjectWindow.Field<DataGrid>(ProjectWindow.Field<object>(explorer, "SelectedPointsGridPanel"), "SelectedPointsGrid");
                var rows = grid.Items.OfType<SelectedPointData>().ToList();
                var row = rows.FirstOrDefault(d => d.RunName == run);
                Assert.True(row != null, $"{rows.Count} rows, e.g. {string.Join(", ", rows.Take(3).Select(r => r.RunName))}");
                rowIncluded = row!.IsIncluded;

                try
                {
                    // Only the five benchmark conditions are ticked in the saved legend; a run of the other two is not
                    // selected, so it is not listed.
                    var data = Classification.GroundTruth2.Data;
                    var ticked = new HashSet<string>(Classification.GroundTruth2.Classes, StringComparer.OrdinalIgnoreCase);
                    string unlisted = data.RawFileNames.First(r => !ticked.Contains(data.BiologicalConditionPerFile.GetValueOrDefault(r) ?? ""));
                    await ProjectWindow.RunActionAsync(window, new ScriptAction { Do = "excludeRun", Run = unlisted, From = "explorer" });
                }
                catch (ScriptException ex)
                {
                    notListedError = ex.Message;
                }
            }
            finally
            {
                window.Close();
            }
        });

        Assert.False(rowIncluded, "The run's row in Selected Points is still ticked.");
        Assert.Contains(run, ExcludedRunsInDatabase(project));
        Assert.NotNull(notListedError);
        Assert.Contains("not listed", notListedError);
    }

    private static List<string> ExcludedRunsInDatabase(string project)
    {
        using var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={project};Mode=ReadOnly;Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT rf.raw_file_name FROM excluded_runs er JOIN raw_files rf ON rf.raw_file_id = er.raw_file_id";
        using var reader = command.ExecuteReader();
        var runs = new List<string>();
        while (reader.Read())
            runs.Add(reader.GetString(0));
        return runs;
    }

    // ---- the child process helper, with stand-in children -------------------------------------------------------

    [Fact]
    public void AChildThatDoesNotEndIsKilledAtTheTimeout()
    {
        string cmd = Path.Combine(Environment.SystemDirectory, "cmd.exe");
        // The child would run an hour; ended at the limit, the call returns long before that. The ceiling only has to
        // tell a kill from a child that ran its course, so no load can reach it (starting, killing and draining a child
        // on a saturated machine has taken more than a minute).
        var result = ChildProcess.Run(cmd, ["/c", "ping -n 3600 127.0.0.1 >nul"], TimeSpan.FromSeconds(2));
        Assert.True(result.TimedOut);
        Assert.False(result.WindowSeen);
        Assert.True(result.Elapsed < TimeSpan.FromMinutes(10), $"took {result.Elapsed}");
    }

    [Fact]
    public void AChildWritingMuchToBothStreamsIsDrainedAndEnds()
    {
        string cmd = Path.Combine(Environment.SystemDirectory, "cmd.exe");
        // The limit only ends a child that hangs on a full pipe; a healthy one ends in seconds, but on a saturated
        // machine it has taken more than a minute, so the limit is far above that.
        var result = ChildProcess.Run(cmd, ["/c", "for /l %i in (1,1,3000) do @(echo out %i & echo err %i 1>&2)"], TimeSpan.FromMinutes(10));
        Assert.False(result.TimedOut);
        Assert.Equal(0, result.ExitCode);
        Assert.Contains("out 3000", result.Output);
        Assert.Contains("err 3000", result.Errors);
    }
}
