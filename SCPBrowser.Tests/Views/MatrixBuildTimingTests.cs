using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;
using Xunit.Abstractions;

namespace SCPBrowser.Tests.Views;

/// <summary>
/// Opt-in timings of the Protein Matrix on a large synthetic data set: building it (data to a laid-out grid) and typing a
/// search one character at a time. Each run writes the matrix's CSV to the output folder named by
/// SCPBROWSER_MATRIX_OUT, so the content of two builds can be compared byte for byte.
/// </summary>
public class MatrixBuildTimingTests(ITestOutputHelper output)
{
    private const int Proteins = 3000;

    /// <summary><paramref name="runs"/> runs in four conditions; protein p is seen in run r unless (p + r) % 7 == 0.</summary>
    internal static ProteomicsData Data(int runs)
    {
        var data = new ProteomicsData();
        for (int r = 0; r < runs; r++)
        {
            string run = $"run{r:D4}";
            data.RawFileNames.Add(run);
            data.BiologicalConditionPerFile[run] = $"Condition {r % 4}";
            data.ProteinCountPerFile[run] = Proteins;
        }
        for (int p = 0; p < Proteins; p++)
        {
            var perRun = new Dictionary<string, double>();
            for (int r = 0; r < runs; r++)
                if ((p + r) % 7 != 0)
                    perRun[$"run{r:D4}"] = 1000.0 + p * 0.37 + r * 1.13;
            data.ProteinQuantMatrix[$"P{p:D5}"] = perRun;
        }
        return data;
    }

    private static void LayOut(FrameworkElement element)
    {
        element.Measure(new Size(1600, 800));
        element.Arrange(new Rect(0, 0, 1600, 800));
        element.UpdateLayout();
    }

    [BenchmarkFact]
    public async Task BuildAndSearchTimes()
    {
        string? outFolder = Environment.GetEnvironmentVariable("SCPBROWSER_MATRIX_OUT");
        foreach (int runs in new[] { 100, 1000 })
        {
            var data = Data(runs);
            var line = await Sta.RunAsync(async () =>
            {
                var matrix = new ProteinMatrixControl();
                LayOut(matrix);
                var watch = Stopwatch.StartNew();
                matrix.UpdateMatrix(data);
                LayOut(matrix);
                Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                double buildMs = watch.Elapsed.TotalMilliseconds;
                if (outFolder != null)
                    matrix.WriteCsv(Path.Combine(outFolder, $"matrix_{runs}.csv"));

                // A rebuild as after a filter pass: how long the UI thread is held, and until the new table is shown.
                var session = new ProjectSession(Path.Combine(TestData.NewScratchFolder("matrixtiming"), "project.db"));
                matrix.FollowSession(session, () => (data, null));
                watch.Restart();
                matrix.RebuildFromSession();
                double heldMs = watch.Elapsed.TotalMilliseconds;
                // Read by name, so the same timing also runs against a build of the matrix without it (built in place).
                if (typeof(ProteinMatrixControl).GetProperty("WhenBuilt")?.GetValue(matrix) is Task built)
                    await built;
                LayOut(matrix);
                double rebuiltMs = watch.Elapsed.TotalMilliseconds;
                if (outFolder != null)
                    matrix.WriteCsv(Path.Combine(outFolder, $"matrix_{runs}_rebuilt.csv"));

                // Typing a search: the slowest keystroke, and from the last keystroke to the filtered grid.
                var search = (TextBox)matrix.FindName("SearchTextBox");
                var keys = new List<double>();
                foreach (char c in "P0123")
                {
                    var key = Stopwatch.StartNew();
                    search.Text += c;
                    keys.Add(key.Elapsed.TotalMilliseconds);
                }
                watch.Restart();
                var grid = (DataGrid)matrix.FindName("ProteinMatrixGrid");
                while (grid.Items.Count == Proteins && watch.ElapsedMilliseconds < 5000)
                    await Task.Delay(5);
                LayOut(matrix);
                double filteredMs = watch.Elapsed.TotalMilliseconds;
                return $"{Proteins} proteins x {runs} runs: build {buildMs:F0} ms; rebuild after a filter pass holds the UI thread {heldMs:F1} ms, shown after {rebuiltMs:F0} ms; search: slowest keystroke {keys.Max():F1} ms, last keystroke to filtered grid {filteredMs:F0} ms ({grid.Items.Count} rows)";
            });
            output.WriteLine(line);
        }
    }
}
