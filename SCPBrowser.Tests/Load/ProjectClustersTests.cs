using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using Microsoft.Data.Sqlite;
using SCPBrowser.Controls;
using SCPBrowser.Models;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;
using SCPBrowser.Tests.Plot;
using SCPBrowser.Tests.State;

namespace SCPBrowser.Tests.Load;

/// <summary>
/// A project keeps its own k-means clusters: only a clustering the user asks for (K-means chosen, another k, other axes)
/// replaces the stored ones, and k comes back with them. Opening a project, or drawing it again for any other reason,
/// shows the stored clusters and writes nothing, whatever project was open before it.
/// </summary>
[Collection(TimingLogCollection.Name)] // serial with the other tests that open the main window
public sealed class ProjectClustersTests : IDisposable
{
    private readonly string _folder = TestData.NewScratchFolder("projectclusters");

    public void Dispose()
    {
        SqlitePools.ReleaseFolder(_folder);
        try { Directory.Delete(_folder, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private Task<string> ProjectAsync(string name) =>
        LoadProject.CreateTwoPlateProjectAsync(Directory.CreateDirectory(Path.Combine(_folder, name)).FullName, withReference: false);

    /// <summary>The clusters the project holds: "run cluster k basis" per run, sorted.</summary>
    private static List<string> Stored(string project)
    {
        using var connection = new SqliteConnection($"Data Source={project};Mode=ReadOnly;Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT run_name || ' ' || cluster_label || ' ' || k || ' ' || basis FROM kmeans_clusters ORDER BY run_name";
        var rows = new List<string>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
            rows.Add(reader.GetString(0));
        return rows;
    }

    /// <summary>Stores clusters as an earlier session did, in an order no fit gives: run i in cluster i mod k.</summary>
    private static async Task StoreAsync(string project, int k)
    {
        await new ProjectDatabaseService(project).SaveKMeansAssignmentsAsync(
            Enumerable.Range(0, LoadProject.Runs).ToDictionary(i => $"run{i:D2}", i => i % k), k, $"UMAP axes, k={k}");
        SqlitePools.Release(project);
    }

    private static PeptideTicControl Explorer(MainWindow window) => ProjectWindow.Field<PeptideTicControl>(window, "PeptideTicTab");

    private static Xceed.Wpf.Toolkit.IntegerUpDown KBox(PeptideTicControl explorer) => (Xceed.Wpf.Toolkit.IntegerUpDown)explorer.FindName("KValueBox");

    private static string Tag(PeptideTicControl explorer, string combo) => (string)((ComboBoxItem)((ComboBox)explorer.FindName(combo)).SelectedItem).Tag;

    private static List<(string Run, string? Cluster)> Drawn(PeptideTicControl explorer) =>
        ((ScatterPlotControl)explorer.FindName("ScatterPlot")).DataPoints.Select(p => (p.RunName, (string?)p.ClusterLabel)).OrderBy(p => p.RunName, StringComparer.Ordinal).ToList();

    private static async Task OnWindowAsync(Func<MainWindow, Task> body) => await Sta.RunAsync(async () =>
    {
        MainWindow window = ProjectWindow.Create();
        try
        {
            await body(window);
        }
        finally
        {
            window.Close();
            await System.Windows.Threading.Dispatcher.CurrentDispatcher.InvokeAsync(static () => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
        }
    });

    private static async Task OpenAsync(MainWindow window, string project)
    {
        await LoadProject.OpenAsync(window, project);
        await ProjectWindow.RunActionAsync(window, new ScriptAction { Do = "showTab", Tab = "Explorer" });
        await Explorer(window).WhenChartIdleAsync();
    }

    [Fact]
    public async Task ClustersMadeWithAnotherK_ComeBackAsTheyWereLeft()
    {
        string project = await ProjectAsync("a");
        List<string> made = [], drawnThen = [];
        await OnWindowAsync(async window =>
        {
            await OpenAsync(window, project);
            var explorer = Explorer(window);
            await ProjectWindow.RunActionAsync(window, new ScriptAction { Do = "setColour", Mode = "KMeans" });
            KBox(explorer).Value = 8;
            Assert.True(await LoadProject.UntilAsync(() => Stored(project).Count == LoadProject.Runs && Stored(project)[0].Contains("k=8")), "k=8 was not stored");
            await explorer.WhenChartIdleAsync();
            made = Stored(project);
            drawnThen = Drawn(explorer).Select(p => $"{p.Run} {p.Cluster}").ToList();
        });
        Assert.Equal(8, made.Select(row => row.Split(' ')[2]).Distinct().Count());

        for (int reopen = 0; reopen < 2; reopen++)
        {
            int? k = 0;
            string colour = "";
            List<string> drawn = [];
            await OnWindowAsync(async window =>
            {
                await OpenAsync(window, project);
                (k, colour, drawn) = (KBox(Explorer(window)).Value, Tag(Explorer(window), "ColorModeComboBox"), Drawn(Explorer(window)).Select(p => $"{p.Run} {p.Cluster}").ToList());
            });
            Assert.Equal((8, "KMeans"), (k, colour));
            Assert.Equal(drawnThen, drawn);
            Assert.Equal(made, Stored(project));
        }
    }

    [Fact]
    public async Task OpeningAProjectAfterAnother_LeavesItsClustersAndShowsItsOwnView()
    {
        string a = await ProjectAsync("a"), b = await ProjectAsync("b");
        await StoreAsync(b, 3);
        var db = new ProjectDatabaseService(b);
        await db.SetSettingAsync("ColorMode", "BioCondition");
        var before = Stored(b);
        (int? K, string View, string Colour, bool? HideGrey, bool? LogLog) shown = default;

        await OnWindowAsync(async window =>
        {
            await OpenAsync(window, a);
            var explorer = Explorer(window);
            await ProjectWindow.RunActionAsync(window, new ScriptAction { Do = "setView", Mode = "UMAP" });
            await ProjectWindow.RunActionAsync(window, new ScriptAction { Do = "setColour", Mode = "KMeans" });
            KBox(explorer).Value = 8;
            Assert.True(await LoadProject.UntilAsync(() => Stored(a).Count > 0 && Stored(a)[0].Contains("k=8")), "k=8 was not stored in A");
            ((CheckBox)explorer.FindName("HideGreyDotsCheckBox")).IsChecked = true;
            ((CheckBox)explorer.FindName("LogLogCheckBox")).IsChecked = false;
            await explorer.WhenChartIdleAsync();

            await OpenAsync(window, b);
            shown = (KBox(explorer).Value, Tag(explorer, "ViewModeComboBox"), Tag(explorer, "ColorModeComboBox"),
                ((CheckBox)explorer.FindName("HideGreyDotsCheckBox")).IsChecked, ((CheckBox)explorer.FindName("LogLogCheckBox")).IsChecked);
        });

        Assert.Equal(before, Stored(b));
        Assert.Equal((3, "PeptideTic", "BioCondition", false, true), shown);
    }

    [Fact]
    public async Task AProjectSavedWithoutK_OpensOnItsStoredClustersAndTheirK()
    {
        string project = await ProjectAsync("old");
        await StoreAsync(project, 6);
        await new ProjectDatabaseService(project).SetSettingAsync("ColorMode", "KMeans");
        var before = Stored(project);
        int? k = null;
        string label = "";
        List<(string Run, string? Cluster)> drawn = [];

        await OnWindowAsync(async window =>
        {
            await OpenAsync(window, project);
            (k, label, drawn) = (KBox(Explorer(window)).Value, ((TextBlock)Explorer(window).FindName("KMeansStatusLabel")).Text, Drawn(Explorer(window)));
        });

        Assert.Equal(before, Stored(project));
        Assert.Equal(6, k);
        Assert.Equal("UMAP axes, k=6", label);
        Assert.Equal(Enumerable.Range(0, LoadProject.Runs).Select(i => ($"run{i:D2}", (string?)$"Cluster {i % 6 + 1}")), drawn);
    }

    /// <summary>An Explorer in K-means with clusters of its project on screen, stored in an order no fit gives.</summary>
    private async Task<(PeptideTicControl Control, ProteomicsData Data, string Project)> ExplorerAsync(string view = "PeptideTic")
    {
        string project = Path.Combine(_folder, "project.db");
        var db = new ProjectDatabaseService(project);
        await db.CreateProjectAsync("clusters", "");
        var data = SyntheticProject.Create(24, 30, seed: 481);
        for (int i = 0; i < 24; i++)
            data.BiologicalConditionPerFile[data.RawFileNames[i]] = i < 12 ? "A" : "B";
        await StoreAsync(project, 4);
        var control = await Sta.RunAsync(async () =>
        {
            var c = new PeptideTicControl();
            c.Measure(new Size(1400, 900));
            c.Arrange(new Rect(0, 0, 1400, 900));
            c.UpdateLayout();
            c.EnableBioConditionClassification(true);
            await c.SetDatabaseService(db);
            c.RestoreViewState(view, "KMeans");
            c.UpdateChart(data);
            await c.WhenChartIdleAsync();
            return c;
        });
        Sta.WaitForIdle();
        return (control, data, project);
    }

    private static async Task IdleAsync(PeptideTicControl control)
    {
        await Sta.RunAsync(() => control.WhenChartIdleAsync());
        Sta.WaitForIdle();
        await Sta.RunAsync(() => control.WhenChartIdleAsync());
    }

    [Fact]
    public async Task DrawingAgainShowsTheStoredClustersAndWritesNothing()
    {
        var (control, data, project) = await ExplorerAsync();
        var before = Stored(project);
        var expected = Enumerable.Range(0, 24).Select(i => ($"run{i:D2}", (string?)$"Cluster {i % 4 + 1}")).ToList();
        Assert.Equal(expected, Sta.Run(() => Drawn(control)));

        // A run left out by hand, then a filter pass that leaves two runs out, then all of them again.
        Sta.Run(() => { control.SetExcludedRuns(["run03"]); control.UpdateChart(data, clearSelections: false); });
        await IdleAsync(control);
        Assert.Equal(expected, Sta.Run(() => Drawn(control)));
        var fewer = SyntheticProject.Create(22, 30, seed: 481);
        Sta.Run(() => control.UpdateChart(fewer, clearSelections: false));
        await IdleAsync(control);
        Assert.Equal(expected.Take(22), Sta.Run(() => Drawn(control)));
        Sta.Run(() => control.UpdateChart(data, clearSelections: false));
        await IdleAsync(control);
        Assert.Equal(expected, Sta.Run(() => Drawn(control)));

        Assert.Equal(before, Stored(project));
    }

    /// <summary>
    /// Hiding grey dots rebuilds a PCA or UMAP from the cells that remain. The clusters were made on the axes before
    /// that, so they are made again; leaving the stored ones would paint another embedding's clusters on these axes.
    /// </summary>
    [Fact]
    public async Task HidingGreyDotsOnAnEmbeddingMakesTheClustersAgain()
    {
        var (control, _, project) = await ExplorerAsync("UMAP");
        var before = Stored(project);
        Assert.Equal(LoadProject.Runs, before.Count);
        Assert.Contains("Cluster 1", before[0]);

        Sta.Run(() => ((CheckBox)control.FindName("HideGreyDotsCheckBox")).IsChecked = true);
        await IdleAsync(control);

        var after = Stored(project);
        Assert.Equal(LoadProject.Runs, after.Count);
        Assert.All(after, row => Assert.EndsWith("UMAP axes, k=4", row));
        Assert.NotEqual(before, after);
    }

    [Theory]
    [InlineData("k")]
    [InlineData("view")]
    [InlineData("log-log")]
    [InlineData("mode")]
    public async Task AClusteringTheUserAsksFor_IsStoredWithItsK(string asked)
    {
        var (control, _, project) = await ExplorerAsync();
        void Pick(string combo, string tag)
        {
            var box = (ComboBox)control.FindName(combo);
            box.SelectedItem = box.Items.OfType<ComboBoxItem>().First(i => (string)i.Tag == tag);
        }

        if (asked == "mode")
        {
            Sta.Run(() => Pick("ColorModeComboBox", "BioCondition"));
            await IdleAsync(control);
        }
        Sta.Run(() =>
        {
            switch (asked)
            {
                case "k": KBox(control).Value = 3; break;
                case "view": Pick("ViewModeComboBox", "PCA"); break;
                case "log-log": ((CheckBox)control.FindName("LogLogCheckBox")).IsChecked = false; break;
                default: Pick("ColorModeComboBox", "KMeans"); break;
            }
        });

        string basis = asked switch { "k" => "Peptide/TIC axes (log10), k=3", "view" => "PCA axes, k=4", "log-log" => "Peptide/TIC axes, k=4", _ => "Peptide/TIC axes (log10), k=4" };
        Assert.True(await LoadProject.UntilAsync(() => Stored(project).All(row => row.EndsWith(basis, StringComparison.Ordinal))),
            $"stored {Stored(project)[0]}, not {basis}");
        await IdleAsync(control);
        Assert.Equal(Stored(project).Select(row => string.Join(' ', row.Split(' ').Take(3))), Sta.Run(() => Drawn(control).Select(p => $"{p.Run} {p.Cluster}").ToList()));
        Assert.Equal(asked == "k" ? "3" : "4", await new ProjectDatabaseService(project).GetSettingAsync("KMeansK"));
    }

    [Fact]
    public async Task AFitThatEndsAfterAnotherColourWasChosen_DoesNotColourThePoints()
    {
        var (control, _, project) = await ExplorerAsync();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Sta.Run(() =>
        {
            typeof(PeptideTicControl).GetField("_kmeansFitGate", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(control, new Func<Task>(() => { reached.TrySetResult(); return release.Task; }));
            KBox(control).Value = 3;
        });
        Assert.Same(reached.Task, await Task.WhenAny(reached.Task, Task.Delay(LoadProject.Ceiling)));
        var before = Stored(project);
        Sta.Run(() => ((ComboBox)control.FindName("ColorModeComboBox")).SelectedItem = control.FindName("ColorByBioConditionItem"));
        await IdleAsync(control);   // the points in the condition colours
        release.SetResult();
        var running = typeof(PeptideTicControl).GetField("_kmeansRunning", BindingFlags.Instance | BindingFlags.NonPublic)!;
        Assert.True(await LoadProject.UntilAsync(() => Sta.Run(() => !(bool)running.GetValue(control)!)), "the fit did not end");
        await IdleAsync(control);

        var (colours, expected) = Sta.Run(() =>
        {
            var map = control.GetBioConditionColorMap();
            return (((ScatterPlotControl)control.FindName("ScatterPlot")).DataPoints.Select(p => (p.RunName, p.BaseColor)).ToList(),
                Enumerable.Range(0, 24).Select(i => ($"run{i:D2}", map[i < 12 ? "A" : "B"])).ToList());
        });
        Assert.Equal(expected, colours);
        Assert.Equal(before, Stored(project));
    }

    [Fact]
    public async Task TheResetPutsTheViewBackAndDrawsNothingOfTheOldProject()
    {
        var (control, _, _) = await ExplorerAsync();
        Sta.Run(() =>
        {
            ((CheckBox)control.FindName("BatchCorrectionCheckBox")).IsChecked = true;
            ((CheckBox)control.FindName("HideGreyDotsCheckBox")).IsChecked = true;
            ((CheckBox)control.FindName("LogLogCheckBox")).IsChecked = false;
        });
        await IdleAsync(control);

        var plot = Sta.Run(() => (ScatterPlotControl)control.FindName("ScatterPlot"));
        int redraws = Sta.Run(() => { int before = plot.RedrawCount; control.ResetForNewProject(); return before; });
        await IdleAsync(control);

        Assert.Equal(redraws, Sta.Run(() => plot.RedrawCount));
        Assert.Equal(("PeptideTic", "BioCondition", 5, false, true), Sta.Run(() => (Tag(control, "ViewModeComboBox"), Tag(control, "ColorModeComboBox"),
            KBox(control).Value, ((CheckBox)control.FindName("HideGreyDotsCheckBox")).IsChecked, ((CheckBox)control.FindName("LogLogCheckBox")).IsChecked)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AClearedSelectionIsSaved_LikeSelectAll(bool withTheButton)
    {
        var (control, _, project) = await ExplorerAsync();
        Sta.Run(() =>
        {
            if (withTheButton)
                ((Button)control.FindName("ClearSelectionButton")).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            else
                ((ScatterPlotControl)control.FindName("ScatterPlot")).ClearSelection();   // a click on blank plot area
        });
        Sta.WaitForIdle();
        Assert.Equal("A,B", await new ProjectDatabaseService(project).GetSettingAsync(PeptideTicControl.UntickedBioConditionsKey));

        Sta.Run(() => ((Button)control.FindName("SelectAllButton")).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent)));
        Sta.WaitForIdle();
        Assert.Equal("", await new ProjectDatabaseService(project).GetSettingAsync(PeptideTicControl.UntickedBioConditionsKey));
    }

    [Fact]
    public void AClickOnRawIsForgottenWithTheProject()
    {
        var overlay = new NegativeControlOverlay { Removal = new Dictionary<string, RunRemovalSummary>() };
        var (afterClick, afterSwitch) = Sta.Run(() =>
        {
            var browser = new ProjectBrowser2();
            var panels = new[] { "ConditionsBrowser", "PlateBrowser" }
                .Select(tab => (IdentificationsPanel)((UserControl)browser.FindName(tab)).FindName("IdentificationsPlot")).ToList();
            bool[] AfterRemoval() => panels.Select(p => ((RadioButton)p.FindName("AfterRemovalRadio")).IsChecked == true).ToArray();
            void Show() { foreach (var p in panels) p.SetNegativeControls(overlay, rebuild: false, preferAfterRemoval: true); }

            Show();
            foreach (var p in panels)
                ((RadioButton)p.FindName("RawValuesRadio")).IsChecked = true;   // the user's click
            Show();
            var kept = AfterRemoval();
            browser.ResetForProjectSwitch();
            Show();   // the next project, whose analyses use the removal
            return (kept, AfterRemoval());
        });

        Assert.Equal(new[] { false, false }, afterClick);
        Assert.Equal(new[] { true, true }, afterSwitch);
    }
}
