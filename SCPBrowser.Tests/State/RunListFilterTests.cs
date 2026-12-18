using System.Diagnostics;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using SCPBrowser.Models;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;
using SCPBrowser.Tests.Load;
using SCPBrowser.Tests.Views;
using Xunit.Abstractions;

namespace SCPBrowser.Tests.State;

/// <summary>
/// The import dialogs filter their run lists by one rule and assign to the rows shown directly: the Parquet import's
/// Apply to Filtered (condition and plate) and the reference dialog's cell-type assignment set exactly the runs the
/// filter shows, on the full list's own rows. The dialogs are built on the shared STA thread, never shown; their boxes
/// are answered by the test. A never-shown window attaches its bindings (the combos' lists) in a dispatcher pass below
/// Normal priority, which a busy shared thread can hold back behind the tests' own work, so each test lets an idle pass
/// run before it uses a bound combo, as a shown dialog has before anyone can click it.
/// </summary>
public sealed class RunListFilterTests(ITestOutputHelper output) : IDisposable
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
    private readonly string _folder = TestData.NewScratchFolder("runlistfilter");

    public void Dispose()
    {
        try { Directory.Delete(_folder, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private sealed record Row(string Name, string? Condition);

    [Theory]
    [InlineData("ctrl", "Plate1_CTRL_A3", true)]        // a part, ignoring case
    [InlineData("ctrl", "Plate1_Treated", false)]
    [InlineData("*_a3", "Plate1_CTRL_A3", true)]        // a wildcard runs over the whole value
    [InlineData("ctrl*", "Plate1_CTRL_A3", false)]
    [InlineData("a.3", "Plate1_CTRL_A3", false)]        // characters of a regular expression are literal
    [InlineData("a.3", "run_a.3", true)]
    [InlineData("(1)*", "(1)_run", true)]
    [InlineData("ctrl", "", false)]                     // an empty value never matches
    public void AValueMatchesAsTheDialogsHaveAlwaysMatchedIt(string filter, string value, bool matches) =>
        Assert.Equal(matches, new RunListFilter(filter).Matches(value));

    [Fact]
    public void TheRowsShownAreTheListsOwnRowsAndTheStatusSaysHowMany()
    {
        var rows = new List<Row> { new("r1", "CTRL"), new("r2", null), new("x3", "ctrl"), new("r4", "Treated") };

        var shown = new RunListFilter(" ctrl ").Apply(rows, r => r.Name, r => r.Condition);
        var all = new RunListFilter("").Apply(rows, r => r.Name, r => r.Condition);

        Assert.Equal([rows[0], rows[2]], shown);
        Assert.Same(rows[2], shown[1]);
        Assert.Equal(rows, all);
        Assert.Equal("2 of 4 runs shown", RunListFilter.Status(shown.Count, rows.Count, "runs"));
        Assert.Equal("All 4 runs shown", RunListFilter.Status(all.Count, rows.Count, "runs"));
    }

    private static string Run(int i) => $"run{i:D4}";

    [Fact]
    public async Task ApplyToFilteredInTheImportDialogSetsExactlyTheRunsShown()
    {
        const int Runs = 3000;
        string project = Path.Combine(_folder, "project.db");
        string imports = Directory.CreateDirectory(Path.Combine(_folder, "imports")).FullName;
        string report = Path.Combine(imports, "report.parquet");
        await SyntheticReport.WriteAsync(report, Enumerable.Range(0, Runs).Select(i => new ReportRow(Run(i), "P1", "PEPTIDEA", 10 + i)).ToList());
        await new ProjectDatabaseService(project).CreateProjectAsync("filter", "");
        await new PlateService(project).CreatePlateAsync(new PlateInfo { PlateName = "Plate 1" });
        await new PlateService(project).CreatePlateAsync(new PlateInfo { PlateName = "Plate 2" });
        SqlitePools.Release(project);

        var result = await Sta.RunAsync(async () =>
        {
            var captions = new List<string>();
            var dialog = new ImportParquetDialog(new ParquetDataService(project), new PlateService(project), _folder)
            {
                // Yes to the batch previews, No to clearing the filter after them.
                ShowMessage = (_, caption, buttons, _) =>
                {
                    captions.Add(caption);
                    return buttons == MessageBoxButton.YesNo && caption != "Clear Filter" ? MessageBoxResult.Yes : MessageBoxResult.No;
                },
            };
            try
            {
                Assert.True(await LoadProject.UntilAsync(() => dialog.SelectedPlate != null), "The import dialog's plates did not load.");
                await (Task)typeof(ImportParquetDialog).GetMethod("ValidateAndLoadParquetFileAsync", Private)!.Invoke(dialog, [report])!;
                Assert.Equal(Runs, dialog.RawFiles.Count);
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);   // the combos' lists bound

                ((TextBox)dialog.FindName("FilterTextBox")).Text = "*5";   // the runs ending in 5: one in ten
                dialog.ConditionNames.Add("Treated");
                ((ComboBox)dialog.FindName("BatchConditionComboBox")).SelectedItem = "Treated";
                var plate2 = ((IEnumerable<PlateInfo>)((ComboBox)dialog.FindName("BatchPlateComboBox")).ItemsSource).Single(p => p.PlateName == "Plate 2");
                ((ComboBox)dialog.FindName("BatchPlateComboBox")).SelectedItem = plate2;

                var clock = Stopwatch.StartNew();
                typeof(ImportParquetDialog).GetMethod("ApplyBatchAssignment_Click", Private)!.Invoke(dialog, [dialog, new RoutedEventArgs()]);
                long conditionMs = clock.ElapsedMilliseconds;
                clock.Restart();
                typeof(ImportParquetDialog).GetMethod("ApplyBatchPlate_Click", Private)!.Invoke(dialog, [dialog, new RoutedEventArgs()]);
                long plateMs = clock.ElapsedMilliseconds;
                var treated = dialog.RawFiles.Where(r => r.BiologicalCondition == "Treated").Select(r => r.RawFileName).ToList();
                var onPlate2 = dialog.RawFiles.Where(r => r.PlateId == plate2.PlateId).Select(r => r.RawFileName).ToList();
                string status = ((TextBlock)dialog.FindName("FilterStatusText")).Text;

                // Every run shown: all of them take the condition.
                ((TextBox)dialog.FindName("FilterTextBox")).Text = "";
                dialog.ConditionNames.Add("Control");
                ((ComboBox)dialog.FindName("BatchConditionComboBox")).SelectedItem = "Control";
                clock.Restart();
                typeof(ImportParquetDialog).GetMethod("ApplyBatchAssignment_Click", Private)!.Invoke(dialog, [dialog, new RoutedEventArgs()]);
                long allMs = clock.ElapsedMilliseconds;

                return (Treated: treated, OnPlate2: onPlate2, Status: status, captions, conditionMs, plateMs, allMs,
                        Control: dialog.RawFiles.Count(r => r.BiologicalCondition == "Control"));
            }
            finally
            {
                dialog.Close();
            }
        });
        SqlitePools.Release(project);
        output.WriteLine($"Apply to Filtered over {Runs} runs ({result.Treated.Count} shown): condition {result.conditionMs} ms, " +
                         $"plate {result.plateMs} ms; condition to all {Runs}: {result.allMs} ms.");

        var expected = Enumerable.Range(0, Runs).Where(i => i % 10 == 5).Select(Run).ToList();
        Assert.Equal(expected, result.Treated);
        Assert.Equal(expected, result.OnPlate2);
        Assert.Equal($"300 of {Runs} raw files shown", result.Status);
        Assert.Equal(["Preview Batch Assignment", "Clear Filter", "Preview Batch Assignment", "Preview Batch Assignment"], result.captions);
        Assert.Equal(Runs, result.Control);
    }

    [Fact]
    public async Task TheReferenceDialogAssignsItsLabelToExactlyTheRunsShown()
    {
        string report = Path.Combine(_folder, "reference.parquet");
        string[] runs = ["a1", "b1", "a2", "b2", "b3", "c1"];
        await SyntheticReport.WriteAsync(report, runs.Select((r, i) => new ReportRow(r, "P1", "PEPTIDEA", 10 + i)).ToList());

        var (labelled, status, shown, selected, captions) = await Sta.RunAsync(async () =>
        {
            var dialog = new ParquetReferenceLabelDialog(report);
            var seen = new List<string>();
            void OnMessage(AppMessage message) => seen.Add($"{message.Caption}: {message.Answer}");
            try
            {
                // The read the dialog starts when it is built: once it ends, every run is listed. Then an idle pass, after
                // which the label combo's list is bound.
                await dialog.Loading;
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                ((TextBox)dialog.FindName("FilterTextBox")).Text = "B";
                dialog.CellTypeLabels.Add("T cell");
                var labels = (ComboBox)dialog.FindName("CellTypeLabelComboBox");
                labels.SelectedItem = "T cell";
                string shownStatus = ((TextBlock)dialog.FindName("FilterStatusText")).Text;
                int shownRuns = dialog.FilteredRuns.Count;
                object? selectedLabel = labels.SelectedItem;

                // Its boxes are the program's own (recorded, unattended): Yes to the preview, and Yes to clearing the
                // filter. They are raised on this thread while the handler runs, so these are the handler's alone.
                AppMessageBox.Recorded += OnMessage;
                try
                {
                    typeof(ParquetReferenceLabelDialog).GetMethod("ApplyBatchAssignment_Click", Private)!.Invoke(dialog, [dialog, new RoutedEventArgs()]);
                }
                finally
                {
                    AppMessageBox.Recorded -= OnMessage;
                }
                return (dialog.AllRuns.Where(r => r.CellTypeLabel == "T cell").Select(r => r.RunName).ToList(), shownStatus,
                        shownRuns, selectedLabel, seen);
            }
            finally
            {
                dialog.Close();
            }
        });

        // Each step the assignment needs, in order, so a failure names the one that did not hold.
        Assert.Equal(3, shown);
        Assert.Equal("T cell", selected);
        Assert.Equal(["Confirm Batch Assignment: Yes", "Clear Filter: Yes"], captions);
        Assert.Equal(["b1", "b2", "b3"], labelled);
        Assert.Equal("3 of 6 runs shown", status);
    }
}
