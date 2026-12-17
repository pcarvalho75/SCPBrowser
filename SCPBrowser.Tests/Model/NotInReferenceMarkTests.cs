using System.Globalization;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using SCPBrowser.Models;
using SCPBrowser.Services;
using SCPBrowser.Tests.Classification;
using SCPBrowser.Tests.Infrastructure;
using Xunit.Abstractions;

namespace SCPBrowser.Tests.Model;

/// <summary>
/// A Profile cell unlike its reference's own cells (the not-in-reference rank) is stored as Unassigned with the class it
/// resembles most first in its scores. By default it is shown with that class and marked; a project setting, off by
/// default, shows it as Unassigned. What is stored is the same either way. Every reader of the shown label follows the
/// choice, and the hover, the diagnostics export, the state dump and the Explorer's header name the mark under either.
/// </summary>
public class NotInReferenceMarkTests(ITestOutputHelper output)
{
    private static readonly ConfidenceThresholds Defaults = ConfidenceThresholds.WithShare(0.1);

    /// <summary>A Profile result on its reference's scale, its classes in the order given, called as <paramref name="label"/>.</summary>
    private static CellTypePredictionResult Profile(string label, double percentile, params (string Class, double R)[] classes)
    {
        var scores = classes.ToDictionary(c => c.Class, c => new CellTypeScore { CompositeScore = c.R, SpearmanCorrelation = c.R });
        return new CellTypePredictionResult
        {
            ScorerMethod = ClassifierMethods.Profile,
            TopCellType = label,
            Scores = scores,
            TopScore = scores.Values.FirstOrDefault(),
            Confidence = percentile,
            MarginPercentile = percentile,
            DecisionMargin = classes.Length > 1 ? classes[0].R - classes[1].R : double.NaN,
        };
    }

    [Fact]
    public void ByDefaultAFlaggedProfileCellKeepsItsBestClassAndIsMarked()
    {
        var flagged = Profile(CellTypePredictionResult.Unassigned, 0.4, ("C1", 0.71), ("C0", 0.66));
        var plain = Profile("C0", 0.9, ("C0", 0.95), ("C1", 0.80));
        var stored = new Dictionary<string, CellTypePredictionResult> { ["out"] = flagged, ["in"] = plain };

        var shown = ConfidenceThresholdView.Apply(stored, Defaults)!;
        var mark = shown["out"];
        Assert.Equal("C1", mark.TopCellType);
        Assert.True(mark.NotInReference);
        Assert.True(ConfidenceThresholdView.IsMarked(mark));
        Assert.Same(flagged.Scores["C1"], mark.TopScore);
        Assert.Equal(flagged.DecisionMargin, mark.DecisionMargin);
        Assert.Equal(0.4, mark.MarginPercentile);
        Assert.Same(plain, shown["in"]);
        Assert.False(ConfidenceThresholdView.IsMarked(shown["in"]));
        // The stored result is left as it was.
        Assert.Equal(CellTypePredictionResult.Unassigned, flagged.TopCellType);
        Assert.False(flagged.NotInReference);

        // With the project setting on, as before: Unassigned, the stored result itself, marked all the same.
        var asBefore = ConfidenceThresholdView.Apply(stored, Defaults with { ShowUnassigned = true })!;
        Assert.Same(flagged, asBefore["out"]);
        Assert.Equal(CellTypePredictionResult.Unassigned, asBefore["out"].TopCellType);
        Assert.True(ConfidenceThresholdView.IsMarked(asBefore["out"]));
    }

    [Fact]
    public void TheThresholdActsOnAMarkedCellAndTheMarkStaysUnderUndetermined()
    {
        var stored = new Dictionary<string, CellTypePredictionResult>
        {
            ["out"] = Profile(CellTypePredictionResult.Unassigned, 0.3, ("C1", 0.71), ("C0", 0.66)),
        };
        var shown = ConfidenceThresholdView.Apply(stored, new ConfidenceThresholds(0.1, 0.5))!["out"];
        Assert.Equal(ConfidenceThresholdView.Undetermined, shown.TopCellType);
        Assert.True(shown.NotInReference);
        Assert.True(ConfidenceThresholdView.IsMarked(shown));
        Assert.Equal("C1", ClassifierMethods.BestClass(shown).Class);

        // With the setting on the threshold leaves an Unassigned cell as it is, as before.
        Assert.Equal(CellTypePredictionResult.Unassigned,
            ConfidenceThresholdView.Apply(stored, new ConfidenceThresholds(0.1, 0.5, ShowUnassigned: true))!["out"].TopCellType);
    }

    [Fact]
    public void OnlyTheProfileOutcomeIsMarked()
    {
        var panel = new CellTypePredictionResult
        {
            ScorerMethod = MarkerClassificationService.MarkerScorerMethod,
            TopCellType = CellTypePredictionResult.Unassigned,
            Scores = new Dictionary<string, CellTypeScore> { ["T cell"] = new CellTypeScore { CompositeScore = 0.2 } },
            Confidence = 0.2,
        };
        var bare = Profile(CellTypePredictionResult.Unassigned, 0.2);   // no class kept
        var named = Profile(CellTypePredictionResult.Unassigned, 0.2, (CellTypePredictionResult.Unassigned, 0.5));
        var stored = new Dictionary<string, CellTypePredictionResult> { ["panel"] = panel, ["bare"] = bare, ["named"] = named };

        var shown = ConfidenceThresholdView.Apply(stored, Defaults)!;
        Assert.Same(panel, shown["panel"]);                 // no panel matched: not the not-in-reference outcome
        Assert.False(ConfidenceThresholdView.IsMarked(panel));
        Assert.Same(bare, shown["bare"]);                   // nothing to show instead: stays Unassigned, still marked
        Assert.True(ConfidenceThresholdView.IsMarked(bare));
        Assert.Same(named, shown["named"]);                 // an outcome is never taken for a class
    }

    [Fact]
    public void TheHoverSaysTheCellIsUnlikeTheReferenceUnderEitherSetting()
    {
        var stored = new Dictionary<string, CellTypePredictionResult>
        {
            ["out"] = Profile(CellTypePredictionResult.Unassigned, 0.4, ("C1", 0.71), ("C0", 0.66)),
        };
        string Hover(CellTypePredictionResult result)
        {
            var data = SCPBrowser.Tests.Plot.SyntheticProject.Create(10, 10, seed: 223);
            return Sta.Run(() =>
            {
                var plot = new ScatterPlotControl();
                plot.Measure(new Size(800, 600));
                plot.Arrange(new Rect(0, 0, 800, 600));
                plot.UpdateLayout();
                plot.UpdatePlot(data, new ScatterPlotOptions());
                plot.UpdateLayout();
                var point = plot.DataPoints[3];
                point.PredictedCellType = result.TopCellType;
                point.PredictionScore = result.TopScore;
                point.FullPrediction = result;
                typeof(ScatterPlotControl).GetMethod("ShowHoverEffectAndTooltip", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .Invoke(plot, [point, new Point(point.XScreen, point.YScreen)]);
                return ((TextBlock)plot.FindName("TooltipText")).Text;
            });
        }

        stored["out"].UnlikeReferenceRank = 1;
        stored["out"].UnlikeReferenceOf = 10;
        string marked = Hover(ConfidenceThresholdView.Apply(stored, Defaults)!["out"]);
        output.WriteLine(marked);
        Assert.Contains("Cell Type: C1", marked);
        Assert.Contains("\nUnlike the reference: its correlation with C1 ranks 1 of 10 among the reference's own C1 cells", marked);

        string unassigned = Hover(ConfidenceThresholdView.Apply(stored, Defaults with { ShowUnassigned = true })!["out"]);
        Assert.Contains("Cell Type: Unassigned", unassigned);
        Assert.Contains("\nUnlike the reference: its correlation with C1 ranks 1 of 10 among the reference's own C1 cells", unassigned);

        // Without the reference's scale there is no rank: the line names the class only.
        stored["out"].UnlikeReferenceOf = 0;
        Assert.Equal("\nUnlike the reference: its correlation with C1 is at or below the reference's own C1 cells",
            EvidenceLedger.DescribeNotInReference(stored["out"]));

        Assert.Equal("", EvidenceLedger.DescribeNotInReference(Profile("C0", 0.9, ("C0", 0.95), ("C1", 0.8))));
    }

    /// <summary>
    /// The Explorer in Cell Type colours with eight Profile cells, two of them flagged. By default both show their best
    /// class: the state dump counts 2 flagged and 0 Unassigned, the header says "2 unlike the reference", and the drawn
    /// points (what the legend and the pie count) hold 4 C1 and no Unassigned. The project setting, set by its check
    /// box, shows them Unassigned: 2 flagged and 2 Unassigned, the header unchanged, 2 points Unassigned. Unchecking it
    /// gives the first view back.
    /// </summary>
    [Fact]
    public async Task TheStateDumpAndTheHeaderCountTheFlaggedCellsUnderEitherSetting()
    {
        var cells = SCPBrowser.Tests.Plot.SyntheticProject.Create(8, 30, seed: 101);
        var runs = cells.RawFileNames;
        var stored = new Dictionary<string, CellTypePredictionResult>();
        for (int i = 0; i < 8; i++)
            stored[runs[i]] = i is 2 or 7
                ? Profile(CellTypePredictionResult.Unassigned, 0.05, ("C1", 0.70), ("C0", 0.65))
                : Profile(i % 2 == 0 ? "C0" : "C1", 0.8, (i % 2 == 0 ? "C0" : "C1", 0.95), (i % 2 == 0 ? "C1" : "C0", 0.80));
        var colours = new Dictionary<string, Color>
        {
            ["C0"] = Colors.SteelBlue, ["C1"] = Colors.IndianRed,
            [CellTypePredictionResult.Unassigned] = Color.FromRgb(200, 200, 200), [ConfidenceThresholdView.Undetermined] = Colors.Gray,
        };

        var views = await Sta.RunAsync(async () =>
        {
            var control = new PeptideTicControl();
            control.Measure(new Size(1400, 900));
            control.Arrange(new Rect(0, 0, 1400, 900));
            control.UpdateLayout();
            control.UpdateChart(cells);
            control.SetCellTypePredictions(stored, colours, selectCellTypeMode: true);
            var box = (CheckBox)control.FindName("ShowUnassignedCheckBox");

            async Task<(string Flagged, string Unassigned, string Setting, string Header, string Points)> View()
            {
                await control.WhenChartIdleAsync();
                var state = control.DescribeState();
                var points = ((ScatterPlotControl)control.FindName("ScatterPlot")).DataPoints
                    .GroupBy(p => p.PredictedCellType).OrderBy(g => g.Key, StringComparer.Ordinal).Select(g => $"{g.Key} {g.Count()}");
                return (state.Facts["unlikeReference"], state.Facts["unassigned"], state.Facts["showUnassigned"],
                        ((TextBlock)control.FindName("PlotGroupBoxHeader")).Text, string.Join(", ", points));
            }

            var byDefault = await View();
            box.IsChecked = true;
            var on = await View();
            box.IsChecked = false;
            var off = await View();
            return (byDefault, on, off, control.ConfidenceThresholds);
        });

        output.WriteLine(views.byDefault.Header);
        Assert.Equal(("2", "0", "0"), (views.byDefault.Flagged, views.byDefault.Unassigned, views.byDefault.Setting));
        Assert.Contains("8 with cell type predictions, 2 unlike the reference)", views.byDefault.Header);
        Assert.Equal("C0 3, C1 5", views.byDefault.Points);
        Assert.Equal(("2", "2", "1"), (views.on.Flagged, views.on.Unassigned, views.on.Setting));
        Assert.Contains("2 unlike the reference)", views.on.Header);
        Assert.Equal("C0 3, C1 3, Unassigned 2", views.on.Points);
        Assert.Equal(views.byDefault, views.off);
        Assert.False(views.ConfidenceThresholds.ShowUnassigned);
    }

    /// <summary>
    /// The setting is the project's. A project that saved "1" opens with its box checked and its flagged cells shown
    /// Unassigned; unchecking saves "0", and the project opens again with them marked. A project that saved nothing
    /// reads as off. When the project's choice arrives after its labels are on screen, they are shown again under it.
    /// </summary>
    [Fact]
    public async Task TheSettingIsSavedWithTheProjectAndReadWhenItOpens()
    {
        string path = Path.Combine(TestData.NewScratchFolder("mark-setting"), "project.db");
        var db = new ProjectDatabaseService(path);
        await db.CreateProjectAsync("test project", "");
        Assert.False(await ConfidenceThresholds.ReadShowUnassignedAsync(db));
        await db.SetSettingAsync(ConfidenceThresholds.ShowUnassignedKey, "1");
        Assert.True(await ConfidenceThresholds.ReadShowUnassignedAsync(db));

        var cells = SCPBrowser.Tests.Plot.SyntheticProject.Create(4, 30, seed: 109);
        var runs = cells.RawFileNames;
        var stored = new Dictionary<string, CellTypePredictionResult>
        {
            [runs[0]] = Profile("C0", 0.8, ("C0", 0.95), ("C1", 0.80)),
            [runs[1]] = Profile(CellTypePredictionResult.Unassigned, 0.05, ("C1", 0.70), ("C0", 0.65)),
            [runs[2]] = Profile("C1", 0.8, ("C1", 0.95), ("C0", 0.80)),
            [runs[3]] = Profile("C0", 0.8, ("C0", 0.95), ("C1", 0.80)),
        };
        var colours = new Dictionary<string, Color> { ["C0"] = Colors.SteelBlue, ["C1"] = Colors.IndianRed };

        async Task<(string Setting, string Unassigned, bool Checked)> Open(bool uncheck, bool labelsFirst = false)
        {
            return await Sta.RunAsync(async () =>
            {
                var control = new PeptideTicControl();
                control.Measure(new Size(1400, 900));
                control.Arrange(new Rect(0, 0, 1400, 900));
                control.UpdateLayout();
                if (labelsFirst)
                {
                    control.UpdateChart(cells);
                    control.SetCellTypePredictions(stored, colours, selectCellTypeMode: true);
                    await control.WhenChartIdleAsync();
                }
                // The project's settings are read without being awaited, and its share and choice are installed together:
                // a saved share unlike the one the control shows now (the user's own) witnesses that read. The loop leaves
                // as soon as it is there; the ceiling is one a loaded machine cannot reach.
                string savedShare = control.DescribeState().Facts["confidenceThreshold"] == "0.35" ? "0.36" : "0.35";
                await db.SetSettingAsync(ConfidenceThresholds.ShareKey, savedShare);
                await control.SetDatabaseService(db);
                var limit = System.Diagnostics.Stopwatch.StartNew();
                while (control.DescribeState().Facts["confidenceThreshold"] != savedShare && limit.Elapsed < TimeSpan.FromMinutes(5))
                    await Task.Delay(20);
                Assert.Equal(savedShare, control.DescribeState().Facts["confidenceThreshold"]);
                if (!labelsFirst)
                {
                    control.UpdateChart(cells);
                    control.SetCellTypePredictions(stored, colours, selectCellTypeMode: true);
                }
                await control.WhenChartIdleAsync();
                var box = (CheckBox)control.FindName("ShowUnassignedCheckBox");
                var facts = control.DescribeState().Facts;
                var seen = (facts["showUnassigned"], facts["unassigned"], box.IsChecked == true);
                if (uncheck)
                {
                    box.IsChecked = false;
                    await control.WhenChartIdleAsync();
                }
                return seen;
            });
        }

        Assert.Equal(("1", "1", true), await Open(uncheck: true));
        // The box's save is not awaited by the control: wait on the stored value itself, under the same ceiling.
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        while (await db.GetSettingAsync(ConfidenceThresholds.ShowUnassignedKey) != "0" && stopwatch.Elapsed < TimeSpan.FromMinutes(5))
            await Task.Delay(20);
        Assert.Equal("0", await db.GetSettingAsync(ConfidenceThresholds.ShowUnassignedKey));
        Assert.Equal(("0", "0", false), await Open(uncheck: false));
        await db.SetSettingAsync(ConfidenceThresholds.ShowUnassignedKey, "1");
        Assert.Equal(("1", "1", true), await Open(uncheck: false, labelsFirst: true));
        SqlitePools.Release(path);
    }

    /// <summary>
    /// The guided embedding and the label purity read the shown labels: by default the flagged cells of the third group
    /// carry their best class, C, as a guidance class and in the purity, the same as cells called C; with the setting on
    /// they are Unassigned, which a new project's guided step leaves out.
    /// </summary>
    [Fact]
    public void TheGuidedEmbeddingAndTheLabelPurityFollowTheShownLabel()
    {
        const int perGroup = 20;
        var rng = new Random(2121);
        var data = new ProteomicsData();
        string Run(int i) => $"cell{i:D2}";
        for (int i = 0; i < 3 * perGroup; i++)
        {
            data.RawFileNames.Add(Run(i));
            data.ProteinCountPerFile[Run(i)] = 40;
            data.PeptideCountPerFile[Run(i)] = 400;
            data.TotalIonCurrentPerFile[Run(i)] = 1e8;
            data.TargetProteinRatioPerFile[Run(i)] = 0.01;
        }
        for (int p = 0; p < 40; p++)
        {
            var row = new Dictionary<string, double>();
            for (int i = 0; i < 3 * perGroup; i++)
                row[Run(i)] = Math.Exp(12 + (p % 3 == i / perGroup ? 2.5 : 0) + rng.NextDouble());
            data.ProteinQuantMatrix[$"P{p:D2}"] = row;
        }
        data.TotalRawFiles = 3 * perGroup;
        data.TotalProteinGroups = 40;

        string[] names = ["A", "B", "C"];
        Dictionary<string, CellTypePredictionResult> Stored(bool flagged) => Enumerable.Range(0, 3 * perGroup).ToDictionary(Run, i =>
            Profile(flagged && i / perGroup == 2 ? CellTypePredictionResult.Unassigned : names[i / perGroup], 0.6,
                (names[i / perGroup], 0.9), (names[(i / perGroup + 1) % 3], 0.7)));
        EmbeddingEngine Embed(Dictionary<string, CellTypePredictionResult> labels)
        {
            var settings = DimensionReductionSettings.NewProjectDefaults();
            settings.UseGuidedEmbedding = true;
            settings.UmapNeighbors = 10;
            var engine = new EmbeddingEngine(new ScatterPlotOptions { DimRedSettings = settings, CellTypePredictions = labels }, null, false);
            engine.ComputePca(data);
            engine.ComputeUmap(data);
            Assert.NotNull(engine.UmapResult);
            return engine;
        }

        var byDefault = Embed(ConfidenceThresholdView.Apply(Stored(flagged: true), Defaults)!);
        var called = Embed(ConfidenceThresholdView.Apply(Stored(flagged: false), Defaults)!);
        var asUnassigned = Embed(ConfidenceThresholdView.Apply(Stored(flagged: true), Defaults with { ShowUnassigned = true })!);

        Assert.Equal(["A", "B", "C"], byDefault.GuidedClasses);
        Assert.Equal(called.GuidedClasses, byDefault.GuidedClasses);
        Assert.Equal(called.LabelPurity, byDefault.LabelPurity);
        Assert.Equal(["A", "B"], asUnassigned.GuidedClasses);
        Assert.NotNull(byDefault.LabelPurity);
    }

    /// <summary>
    /// GroundTruth2 as a new project: its reference and scale built from the 90 benchmark cells as the import from
    /// labelled runs builds them, all 113 runs classified by the Profile method through the manager, stored and reopened.
    /// At the defaults every cell is shown with its best class and none is Unassigned; the flagged cells are the stored
    /// Unassigned ones, the 17 L02 cells among them, and the diagnostics export says so. With the setting on, the
    /// Unassigned cells are the 22 the program showed as Unassigned before: the 17 L02 cells and hand cells 1, 3, 4, 5 and 6. Showing
    /// either way writes nothing: the project reopens as it was stored.
    /// </summary>
    [DataFact]
    public async Task OnGroundTruth2EveryCellKeepsItsBestClassByDefaultAndTheSettingGivesTheUnassignedCellsOfBefore()
    {
        var data = GroundTruth2.Data;
        var labels = data.BiologicalConditionPerFile.Where(kv => GroundTruth2.Classes.Contains(kv.Value)).ToDictionary(kv => kv.Key, kv => kv.Value);
        string path = Path.Combine(TestData.NewScratchFolder("project"), "project.db");
        await new ProjectDatabaseService(path).CreateProjectAsync("test project", "");
        await new ReferenceDataService().WriteTranscriptomicDataAsync(path, new ReferenceDataService().BuildProteomicReferenceWithScale(data, labels));
        SqlitePools.Release(path);
        await TestProjects.AddRunsAsync(path, data.RawFileNames, "Profile");
        await Task.Run(async () =>
        {
            var manager = new CellTypeClassificationManager();
            await manager.LoadDatabaseAsync(path);
            await manager.GetOrComputePredictionsAsync(data, path, importId: 1, forceRecompute: true);
        });
        SqlitePools.Release(path);
        var stored = await new CellTypeClassificationService(path).LoadCellTypeClassificationsAsync();
        SqlitePools.Release(path);
        Assert.Equal(113, stored.Count);

        var shown = ConfidenceThresholdView.Apply(stored, Defaults)!;
        Assert.All(shown, kv => Assert.Equal(ClassifierMethods.BestClass(stored[kv.Key]).Class, kv.Value.TopCellType));
        Assert.DoesNotContain(shown.Values, r => r.TopCellType is CellTypePredictionResult.Unassigned or ConfidenceThresholdView.Undetermined);
        var flagged = shown.Where(kv => ConfidenceThresholdView.IsMarked(kv.Value)).Select(kv => kv.Key).ToHashSet();
        var storedUnassigned = stored.Where(kv => kv.Value.TopCellType == CellTypePredictionResult.Unassigned).Select(kv => kv.Key).ToHashSet();
        Assert.Equal(storedUnassigned, flagged);
        var l02 = data.RawFileNames.Where(r => data.BiologicalConditionPerFile[r] == "L02").ToList();
        Assert.Equal(17, l02.Count);
        Assert.Subset(flagged, l02.ToHashSet());

        var asBefore = l02.Concat(new[] { 1, 3, 4, 5, 6 }.Select(i => $"20230929_yzc_hand_{i}.raw.dia")).ToHashSet();
        var asUnassigned = ConfidenceThresholdView.Apply(stored, Defaults with { ShowUnassigned = true })!;
        Assert.Equal(asBefore, asUnassigned.Where(kv => kv.Value.TopCellType == CellTypePredictionResult.Unassigned).Select(kv => kv.Key).ToHashSet());
        Assert.Equal(asBefore, flagged);

        string export = Path.Combine(Path.GetDirectoryName(path)!, "diagnostics.tsv");
        await Task.Run(async () =>
        {
            var manager = new CellTypeClassificationManager();
            await manager.LoadDatabaseAsync(path);
            await manager.ExportClassificationDiagnosticsAsync(export, shown, data);
        });
        SqlitePools.Release(path);
        var lines = File.ReadAllLines(export);
        var header = lines[0].Split('\t');
        int predicted = Array.IndexOf(header, "PredictedCellType"), mark = Array.IndexOf(header, "UnlikeReference");
        Assert.Equal(["MarginPercentile", "UnlikeReference", "BestClass"], header[(mark - 1)..(mark + 2)]);
        Assert.True(mark > 0);
        foreach (var row in lines.Skip(1).Select(l => l.Split('\t')))
        {
            Assert.Equal(flagged.Contains(row[0]) ? "yes" : "", row[mark]);
            Assert.Equal(shown[row[0]].TopCellType, row[predicted]);
        }

        var reopened = await new CellTypeClassificationService(path).LoadCellTypeClassificationsAsync();
        SqlitePools.Release(path);
        Assert.All(stored, kv => Assert.Equal(kv.Value.TopCellType, reopened[kv.Key].TopCellType));

        // The project opened again: the manager serves the stored results with each flagged cell's rank among its best
        // class's 18 reference cells, 1 of 19, and the hover says so.
        var served = await Task.Run(async () =>
        {
            var manager = new CellTypeClassificationManager();
            await manager.LoadDatabaseAsync(path);
            return await manager.GetOrComputePredictionsAsync(data, path, importId: 1);
        });
        SqlitePools.Release(path);
        Assert.All(flagged, run => Assert.Equal((1, 19), (served[run].UnlikeReferenceRank, served[run].UnlikeReferenceOf)));
        string l02Line = EvidenceLedger.DescribeNotInReference(ConfidenceThresholdView.Apply(served, Defaults)![l02[0]]);
        output.WriteLine(l02Line);
        Assert.Matches(@"^\nUnlike the reference: its correlation with (A549|H1975|Hela|HepG2|R67) ranks 1 of 19 among the reference's own \1 cells$", l02Line);
        output.WriteLine($"{flagged.Count} of {stored.Count} flagged; every cell shown with its best class by default");
    }

    /// <summary>
    /// The depth split of GroundTruth2: the reference and its scale from the 9 deepest cells of each class (most proteins
    /// quantified), the 9 shallowest scored through the manager. 24 of the 45 are flagged, as measured with the program's
    /// code; by default every one of them is shown with its best class, which is its own class.
    /// </summary>
    [DataFact]
    public async Task OnTheDepthSplitTheFlaggedCellsKeepTheirClassByDefault()
    {
        var data = GroundTruth2.Data;
        var depth = data.RawFileNames.ToDictionary(run => run,
            run => data.ProteinQuantMatrix.Count(kv => kv.Value.TryGetValue(run, out double v) && v > 0 && !double.IsNaN(v)), StringComparer.Ordinal);
        var deep = new Dictionary<string, string>();
        var shallow = new List<string>();
        foreach (var group in data.RawFileNames.Where(r => GroundTruth2.Classes.Contains(data.BiologicalConditionPerFile[r]))
                     .GroupBy(r => data.BiologicalConditionPerFile[r]))
        {
            var ordered = group.OrderByDescending(r => depth[r]).ThenBy(r => r, StringComparer.Ordinal).ToList();
            foreach (string run in ordered.Take(9)) deep[run] = group.Key;
            shallow.AddRange(ordered.Skip(9));
        }
        string path = Path.Combine(TestData.NewScratchFolder("project"), "project.db");
        await new ProjectDatabaseService(path).CreateProjectAsync("test project", "");
        await new ReferenceDataService().WriteTranscriptomicDataAsync(path, new ReferenceDataService().BuildProteomicReferenceWithScale(data, deep));
        SqlitePools.Release(path);
        await TestProjects.AddRunsAsync(path, shallow, "Profile");
        var classified = await Task.Run(async () =>
        {
            var manager = new CellTypeClassificationManager();
            await manager.LoadDatabaseAsync(path);
            return await manager.GetOrComputePredictionsAsync(data, path, importId: 1, forceRecompute: true);
        });
        SqlitePools.Release(path);
        var stored = shallow.ToDictionary(run => run, run => classified[run]);

        var shown = ConfidenceThresholdView.Apply(stored, Defaults)!;
        var flagged = shallow.Where(run => ConfidenceThresholdView.IsMarked(shown[run])).ToList();
        output.WriteLine($"{flagged.Count} of {shallow.Count} shallow cells flagged");
        Assert.Equal(45, shallow.Count);
        Assert.Equal(24, flagged.Count);
        Assert.All(shallow, run => Assert.Equal(data.BiologicalConditionPerFile[run], shown[run].TopCellType));
        Assert.Equal(24, ConfidenceThresholdView.Apply(stored, Defaults with { ShowUnassigned = true })!.Values
            .Count(r => r.TopCellType == CellTypePredictionResult.Unassigned));
    }
}
