using System.Collections;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using SCPBrowser.Controls;
using SCPBrowser.Models;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;

namespace SCPBrowser.Tests.Classification;

/// <summary>
/// What the program reports about its science is what it knows: a value a method did not compute is not shown, the reason
/// why biology is not protected in a batch correction is the true one, a PatternLab file counts and describes the proteins
/// it holds, a gene the reference does not know has no expression there, and a key marker the Profile method will not count
/// says so where it is declared.
/// </summary>
public sealed class ScienceReportTests
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

    // ---- the hover after a project is reopened ----

    private static CellTypeScore Stored(string method, double composite, double marker = double.NaN) => new()
    {
        CompositeScore = composite,
        SpearmanCorrelation = method == ClassifierMethods.Profile ? composite : double.NaN,
        SpecificityScore = double.NaN, HypergeometricPValue = double.NaN, MarkerCoverage = double.NaN,
        KeyMarkerAdjustment = marker, PriorAdjustment = double.NaN,
    };

    [Theory]
    [InlineData("Profile")]
    [InlineData("Marker")]
    public void TheHoverShowsNoValueTheMethodDidNotCompute(string method)
    {
        // As StoredResultTests finds them after loading: what the method does not compute is NaN.
        var prediction = new CellTypePredictionResult
        {
            TopCellType = "A", ScorerMethod = method, Confidence = 0.4, DecisionMargin = method == "Profile" ? 0.4 : double.NaN,
            Scores = new Dictionary<string, CellTypeScore>
            {
                ["A"] = Stored(method, 0.71, method == "Profile" ? 0.02 : double.NaN),
                ["B"] = Stored(method, 0.31, method == "Profile" ? 0.0 : double.NaN),
            },
        };
        prediction.TopScore = prediction.Scores["A"];
        var data = Plot.SyntheticProject.Create(6, 10, seed: 28);

        string text = Sta.Run(() =>
        {
            var plot = new ScatterPlotControl();
            plot.Measure(new Size(800, 600));
            plot.Arrange(new Rect(0, 0, 800, 600));
            plot.UpdateLayout();
            plot.UpdatePlot(data, new ScatterPlotOptions());
            var point = plot.DataPoints[2];
            point.PredictedCellType = "A";
            point.PredictionScore = prediction.TopScore;
            point.FullPrediction = prediction;
            typeof(ScatterPlotControl).GetMethod("ShowHoverEffectAndTooltip", Private)!.Invoke(plot, [point, new Point(point.XScreen, point.YScreen)]);
            return ((TextBlock)plot.FindName("TooltipText")).Text;
        });

        Assert.Contains("★ A: 0.71", text);
        Assert.DoesNotContain("NaN", text);
        Assert.DoesNotContain("(prior", text);   // the ledger may still say that no prior was applied
        Assert.Equal(method == "Profile", text.Contains("Spearman: 0.710"));
    }

    // ---- why biology is not protected ----

    [Theory]
    [InlineData("none", false, "no biological condition set")]
    [InlineData("none", true, "no biological condition set")]
    [InlineData("one missing", false, "1 of 40 cells has no biological condition")]
    [InlineData("one missing", true, "1 of 40 cells has no biological condition")]
    [InlineData("two missing", false, "2 of 40 cells have no biological condition")]
    [InlineData("one condition", false, "every cell has the same biological condition")]
    [InlineData("one condition", true, "every cell has the same biological condition")]
    [InlineData("both", false, null)]
    [InlineData("both", true, null)]
    public void TheWarningGivesTheReasonTheConditionIsNotProtected(string conditions, bool onMeasured, string? reason)
    {
        var data = Plot.SyntheticProject.Create(40, 60, seed: 30);
        var settings = DimensionReductionSettings.CreateDefaults();
        settings.CombatOnObservedValues = onMeasured;
        var perRun = new Dictionary<string, string>();
        for (int i = 0; i < 40; i++)
            perRun[data.RawFileNames[i]] = conditions switch
            {
                "none" => "",
                "one condition" => "treated",
                _ => i % 4 < 2 ? "treated" : "control",
            };
        if (conditions == "one missing" || conditions == "two missing") perRun[data.RawFileNames[7]] = "";
        if (conditions == "two missing") perRun.Remove(data.RawFileNames[9]);
        var engine = new EmbeddingEngine(new ScatterPlotOptions
        {
            DimRedSettings = settings, ApplyBatchCorrection = true, BioConditionPerFile = perRun,
            BatchLabelPerFile = data.RawFileNames.Select((run, i) => (run, i)).ToDictionary(x => x.run, x => 1 + x.i % 2),
        }, hvpProteinIds: null, hideUnselected: false);
        engine.PreparePcaInput(data, out _, out _);

        string warning = engine.BatchCorrectionWarning ?? "";
        if (reason == null)
        {
            Assert.DoesNotContain("plate only", warning);
            return;
        }
        Assert.Contains(reason, warning);
        Assert.Contains("corrected for plate only", warning);
        Assert.Equal(conditions == "none", warning.Contains("no biological condition set"));
    }

    // ---- the PatternLab file ----

    [Fact]
    public void ThePatternLabFileListsAndDescribesTheProteinsItHolds()
    {
        var data = new ProteomicsData();
        foreach (var (run, condition) in new[] { ("r1", "A"), ("r2", "B"), ("r3", "") })
        {
            data.RawFileNames.Add(run);
            data.BiologicalConditionPerFile[run] = condition;
        }
        data.ProteinQuantMatrix["P1;P2"] = new() { ["r1"] = 10, ["r2"] = 20 };
        data.ProteinQuantMatrix["Q9;P2"] = new() { ["r2"] = 5 };
        data.ProteinQuantMatrix["P3"] = new() { ["r3"] = 7 };            // only in the run left out for want of a label
        data.ProteinQuantMatrix["P4"] = new() { ["r1"] = 0, ["r2"] = double.NaN };   // listed, without a value
        data.ProteinQuantMatrix["P5"] = new() { ["r1"] = 3 };
        var annotations = new Dictionary<string, FastaParserService.ProteinAnnotation>
        {
            ["P1"] = new() { ProteinName = "First protein" }, ["P2"] = new() { ProteinName = "Second protein" }, ["P3"] = new() { ProteinName = "Third protein" },
        };
        var options = new PLPExportOptions { PrimaryLabelMode = PLPLabelMode.BioCondition, SecondaryLabelMode = PLPLabelMode.Plate };
        var plates = new Dictionary<string, int> { ["r1"] = 1, ["r2"] = 1, ["r3"] = 1 };
        var names = new Dictionary<int, string> { [1] = "Plate" };
        List<string> runs = ["r1", "r2", "r3"];

        // PatternLab's types are not referenced here, so its index is read by reflection.
        object plp = typeof(PLPExportService).GetMethod(nameof(PLPExportService.Build))!.Invoke(null, [runs, data, options, null, plates, names, annotations, null])!;
        var listed = new List<(string Name, string Description)>();
        object index = plp.GetType().GetProperties().Select(p => p.GetValue(plp)).Single(v => v?.GetType().Name == "SparseMatrixIndexParserV2")!;
        foreach (object entry in index.GetType().GetProperties().Where(p => p.GetIndexParameters().Length == 0).Select(p => p.GetValue(index)).OfType<IEnumerable>()
                     .First(list => list.Cast<object>().FirstOrDefault()?.GetType().Name == "Index"))
            listed.Add(((string)entry.GetType().GetProperty("Name")!.GetValue(entry)!, (string)entry.GetType().GetProperty("Description")!.GetValue(entry)!));

        Assert.Equal([("P1;P2", "First protein"), ("P5", ""), ("Q9;P2", "Second protein")], listed.OrderBy(p => p.Name, StringComparer.Ordinal));
        var summary = PLPExportService.GetExportSummary(runs, data, options, null, plates, names);
        Assert.Equal((2, 1, 3), (summary.TotalRuns, summary.SkippedRuns, summary.TotalProteins));
    }

    // ---- gene presence ----

    [Fact]
    public async Task AGeneOrClassTheReferenceDoesNotHoldHasNoExpressionThere()
    {
        var genes = Enumerable.Range(0, 30).Select(TestProjects.Gene).ToList();
        var reference = TestProjects.Reference(genes, ["A", "B"]);
        // Gene 2 is not in the reference at all; gene 3 only in class A.
        foreach (var profile in reference.CellTypeProfiles.Values) profile.MedianExpression.Remove(genes[2]);
        reference.CellTypeProfiles["B"].MedianExpression.Remove(genes[3]);
        string path = await TestProjects.CreateWithReferenceAsync(reference);
        var data = TestProjects.GeneData(6, 30);
        await TestProjects.AddRunsAsync(path, data.RawFileNames, "Standard");
        var manager = new CellTypeClassificationManager();
        await manager.LoadDatabaseAsync(path);
        string[] labels = ["A", "B", "Imported"];   // the last is no class of the reference
        var predictions = data.RawFileNames.Select((run, i) => (run, i)).ToDictionary(x => x.run,
            x => new CellTypePredictionResult { TopCellType = labels[x.i % 3], Scores = new Dictionary<string, CellTypeScore>() });
        string file = Path.Combine(TestData.NewScratchFolder("genepresence"), "presence.tsv");
        await manager.ExportGenePresenceByCellTypeAsync(file, predictions, data, null, path);
        SqlitePools.Release(path);

        var rows = File.ReadAllLines(file).Select(l => l.Split('\t')).ToDictionary(c => c[0], c => c);
        int At(string column) => Array.IndexOf(rows["Gene"], column);
        Assert.NotEqual("0.0000", rows[genes[1]][At("Transcr_A")]);
        Assert.Equal(("", ""), (rows[genes[2]][At("Transcr_A")], rows[genes[2]][At("Transcr_B")]));
        Assert.NotEqual("", rows[genes[3]][At("Transcr_A")]);
        Assert.Equal("0.0000", rows[genes[3]][At("Transcr_B")]);   // known, and not expressed in B
        Assert.All(rows.Where(r => r.Key != "Gene"), r => Assert.Equal("", r.Value[At("Transcr_Imported")]));
        Assert.Equal("1.0000", rows[genes[1]][At("Prot_Imported")]);
    }

    // ---- key markers the Profile method will not count ----

    /// <summary>For every gene, direction and pair of classes, the browser's answer is what the classification does with the marker.</summary>
    [Fact]
    public void TheReferenceBrowserAndTheClassificationUseOneRule()
    {
        var random = new Random(27);
        var genes = Enumerable.Range(0, 40).Select(TestProjects.Gene).ToList();
        string[] classes = ["C0", "C1", "C2"];
        var reference = TestProjects.Reference(genes, classes);
        foreach (var profile in reference.CellTypeProfiles.Values)
            foreach (string gene in genes)
                if (random.NextDouble() < 0.15) profile.MedianExpression.Remove(gene);
                else profile.MedianExpression[gene] = Math.Round(random.NextDouble() * 12) / 2;   // ties and zeros too
        var classifier = new ProfileClassifier(reference);
        var cell = genes.ToDictionary(g => g, _ => 1 + random.NextDouble() * 1000);
        var scored = classifier.Score(cell);
        Assert.Equal(3, scored.Classes.Count(c => c.IsScored));

        string leader = scored.Classes[0].Class, runnerUp = scored.Classes[1].Class;
        int counted = 0, refused = 0;
        foreach (var (own, other) in new[] { (leader, runnerUp), (runnerUp, leader) })
        {
            var pair = new MarkerEvidence.ProfilePair(classifier.ProfileOf(own), classifier.ProfileOf(other));
            foreach (string gene in genes.Append("NOTAGENE"))
                foreach (var direction in new[] { MarkerDirection.High, MarkerDirection.Low })
                {
                    var term = MarkerEvidence.Evaluate(classifier, scored, cell, [new MarkerDeclaration(gene, own, direction)]).Markers.Single();
                    bool counts = term.Outcome is MarkerOutcome.Counted or MarkerOutcome.NotDetected;
                    Assert.True(counts == pair.Counts(gene, direction), $"{gene} {direction} in {own} against {other}: {term.Outcome}");
                    if (counts) counted++; else refused++;
                }
        }
        Assert.True(counted > 20 && refused > 20, $"{counted} counted, {refused} refused");
    }

    [Fact]
    public async Task AMarkerTheProfileMethodWillNotCountSaysSoWhereItIsDeclared()
    {
        // GENE0000 is higher in X than in Y and Z by its level. Among the genes of each profile it is near the bottom in X
        // and in Z, and at the top in Y, and the Profile method compares those places.
        var reference = new TranscriptomicDatabase();
        foreach (var (name, own, others) in new[] { ("X", 5.0, 9.0), ("Y", 4.0, 1.0), ("Z", 0.5, 2.0) })
        {
            var profile = new CellTypeProfile { CellType = name, CellCount = 10 };
            for (int g = 0; g < 20; g++)
            {
                double level = g == 0 ? own : others + g * 0.01;
                profile.MedianExpression[TestProjects.Gene(g)] = profile.MeanExpression[TestProjects.Gene(g)] = level;
                profile.PercentExpressing[TestProjects.Gene(g)] = 100;
            }
            reference.CellTypeProfiles[name] = profile;
            reference.CellTypeMetadata[name] = new CellTypeMetadata { CellType = name, CellCount = 10, GenesExpressed = 20 };
        }
        string path = await TestProjects.CreateWithReferenceAsync(reference);
        await new ProjectDatabaseService(path).SaveKeyMarkersAsync("X", [TestProjects.Gene(0), TestProjects.Gene(19)]);

        var (profileText, qscoreText, backText) = await Sta.RunAsync(async () =>
        {
            var browser = new OmicBrowserControl();
            browser.Measure(new Size(1000, 900));
            browser.Arrange(new Rect(0, 0, 1000, 900));
            browser.SetKeyMarkers(await new ProjectDatabaseService(path).LoadAllKeyMarkersAsync());
            browser.SetSelectedClassificationMethod(ClassifierMethods.Profile);
            await browser.LoadDataAsync(path);
            var list = (ListBox)browser.FindName("CellTypeListBox");
            list.SelectedItem = ((IEnumerable<CellTypeMetadata>)list.ItemsSource).Single(m => m.CellType == "X");
            var panel = (StackPanel)browser.FindName("CellTypeDetailsPanel");
            string Shown()
            {
                panel.UpdateLayout();
                return string.Join("\n", ScreenText.Of(panel).Where(t => t.Contains("Profile method")));
            }
            string first = Shown();
            Renders.Save(browser, "marker_check_profile", 1000, 900);
            browser.SetSelectedClassificationMethod(ClassifierMethods.QScore);
            string second = Shown();
            browser.SetSelectedClassificationMethod(ClassifierMethods.Profile);
            return (first, second, Shown());
        });
        SqlitePools.Release(path);

        // GENE0000 as said above. GENE0019 is above all others in X and in Z, a tie there, and second to GENE0000 in Y.
        Assert.Equal(["Y, Z", "Z"], Regex.Matches(profileText, "The Profile method does not count it against ([^:]+):").Select(m => m.Groups[1].Value));
        Assert.Equal("", qscoreText);
        Assert.Equal(profileText, backText);
    }
}
