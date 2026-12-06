using System.Diagnostics;
using System.Text.Json;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;
using Xunit.Abstractions;

namespace SCPBrowser.Tests.State;

public sealed class ScriptRunnerTests(ITestOutputHelper output) : IDisposable
{
    private readonly string _folder = TestData.NewScratchFolder("script");

    public void Dispose()
    {
        try { Directory.Delete(_folder, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    [Fact]
    public void ScriptAndDumpPathsAreTheArgumentsAfterTheirOptions()
    {
        Assert.Equal((null, null), ScriptRunner.RequestedPaths(null));
        Assert.Equal((null, null), ScriptRunner.RequestedPaths(["--perf", "p.log"]));
        Assert.Equal(("a.json", @"C:\out\s.json"), ScriptRunner.RequestedPaths(["--SCRIPT", "a.json", "--dump", @"C:\out\s.json"]));

        var (script, dump) = ScriptRunner.RequestedPaths(["--script", @"C:\run\a.json"]);
        Assert.Equal(@"C:\run\a.json", script);
        Assert.Equal(@"C:\run\state.json", dump);
    }

    [Fact]
    public void ScriptFileIsReadWhateverTheCaseOfItsNamesAndAllowsComments()
    {
        string path = Path.Combine(_folder, "a.json");
        File.WriteAllText(path, """
            { // a comment
              "Actions": [ { "DO": "open", "project": "p.db" }, { "do": "setProteinCutoff", "value": 1500, }, ]
            }
            """);
        ScriptFile script = ScriptRunner.ReadScript(path);
        Assert.Equal(2, script.Actions.Count);
        Assert.Equal("open", script.Actions[0].Do);
        Assert.Equal("p.db", script.Actions[0].Project);
        Assert.Equal(1500, script.Actions[1].Value);

        File.WriteAllText(path, """{ "actions": [] }""");
        Assert.Throws<ScriptException>(() => ScriptRunner.ReadScript(path));
    }

    /// <summary>
    /// The program itself, started as a script starts it: five actions on a copy of GroundTruth2, then the dump and one
    /// picture per tab, and the process ends with no window left. Its window is hidden throughout.
    /// </summary>
    [BenchmarkFact]   // about a minute on a loaded machine; opt-in, as every test over 10 s
    [Trait(TestCategory.Name, TestCategory.Slow)]
    public void FiveActionScriptWritesTheDumpAndSixPicturesAndLeavesNoWindow()
    {
        string project = ProjectWindow.CopyGroundTruth2(Path.Combine(_folder, "gt2"));
        string scriptPath = Path.Combine(_folder, "five.json");
        File.WriteAllText(scriptPath, JsonSerializer.Serialize(new
        {
            timeLimitMinutes = 10,
            actions = new object[]
            {
                new { @do = "open", project },
                new { @do = "setProteinCutoff", value = 1500 },
                new { @do = "dump", label = "after the protein cutoff" },
                new { @do = "excludeRun", run = "20230929_yzc_A549_1.raw.dia", from = "histogram" },
                new { @do = "showTab", tab = "Explorer" },
                new { @do = "setView", mode = "UMAP" },
            },
        }));
        string dump = Path.Combine(_folder, "out", "state.json");

        // Hidden window, no console, messages recorded: nothing of this run reaches the desktop. Its own time limit ends
        // it within the limit set in the script; the helper kills it, whole tree, if even that fails.
        ChildProcess.Result result = ChildProcess.Run(Path.Combine(AppContext.BaseDirectory, "SCPBrowser.exe"),
            ["--script", scriptPath, "--dump", dump, "--perf", Path.Combine(_folder, "perf.log")], TimeSpan.FromMinutes(12));
        if (File.Exists(Path.Combine(_folder, "perf.log")))
            output.WriteLine(File.ReadAllText(Path.Combine(_folder, "perf.log")));
        output.WriteLine(result.Output);
        output.WriteLine(result.Errors);
        Assert.False(result.WindowSeen, "The scripted run showed a window on the desktop (it was killed at once).");
        Assert.False(result.TimedOut, "The scripted run did not end within 5 minutes.");

        Assert.True(File.Exists(dump), "No dump was written.");
        using var report = JsonDocument.Parse(File.ReadAllText(dump));
        JsonElement root = report.RootElement;
        foreach (string part in new[] { "exitCode", "error", "doing", "pictures", "pictureErrors", "messageBoxes", "windowsLeftOpen", "finished" })
            if (root.TryGetProperty(part, out JsonElement value))
                output.WriteLine($"{part}: {value}");

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(0, root.GetProperty("exitCode").GetInt32());
        Assert.Equal(0, root.GetProperty("windowsLeftOpen").GetInt32());
        Assert.All(root.GetProperty("steps").EnumerateArray(), s => Assert.True(s.GetProperty("ok").GetBoolean(), s.ToString()));
        Assert.Equal(6, root.GetProperty("steps").GetArrayLength());
        Assert.Single(root.GetProperty("dumps").EnumerateArray());
        Assert.Equal(6, root.GetProperty("final").GetArrayLength());

        string[] pictures = root.GetProperty("pictures").EnumerateArray().Select(p => p.GetString()!).ToArray();
        Assert.Equal(6, pictures.Length);
        Assert.All(pictures, p => Assert.True(new FileInfo(p).Length > 1000, p));
        Assert.Empty(root.GetProperty("pictureErrors").EnumerateArray());

        // The run went through the app: the cutoff reached the Explorer, and the hand exclusion the histogram.
        JsonElement explorer = root.GetProperty("final").EnumerateArray().First(v => v.GetProperty("view").GetString() == "Explorer");
        Assert.Equal("UMAP", explorer.GetProperty("facts").GetProperty("viewMode").GetString());
        JsonElement groups = root.GetProperty("final").EnumerateArray().First(v => v.GetProperty("view").GetString() == "Protein Groups");
        Assert.Equal("1500", groups.GetProperty("facts").GetProperty("proteinCutoff").GetString());
        Assert.Contains("20230929_yzc_A549_1.raw.dia",
            groups.GetProperty("runSets").GetProperty("excludedByHand").EnumerateArray().Select(r => r.GetString()));
    }
}
