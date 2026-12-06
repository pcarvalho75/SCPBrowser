using System.Globalization;
using System.Reflection;
using Microsoft.Data.Sqlite;
using System.Windows;
using System.Windows.Controls;
using SCPBrowser.Services;
using SCPBrowser.Tests.Classification;
using SCPBrowser.Tests.Infrastructure;
using Xunit.Abstractions;
using static SCPBrowser.Tests.Model.MarkerEvidenceTests;

namespace SCPBrowser.Tests.Model;

/// <summary>
/// The evidence ledger of a Profile call: the profile margin of the call over the other leading class, each declared
/// marker's contribution toward the call, and the prior (none applied), adding up to the stored decision margin; read
/// from the stored result, written to the diagnostics export and shown on hover. It is shown as complete, with its sum,
/// only when its lines add up to the stored decision margin; otherwise it says what was not stored.
/// </summary>
public class EvidenceLedgerTests(ITestOutputHelper output)
{
    private static readonly MarkerEvidenceOptions Loud = new() { NormalFraction = 25 / 14.0, StrongFraction = 50 / 14.0 };

    [Fact]
    public void WithoutMarkersTheLedgerIsTheProfileMargin()
    {
        var result = new ProfileMethodClassifier(ToyReference()).PredictCellType(Cell(mk: 5000, lo: 4000), null, null, null);
        var ledger = EvidenceLedger.For(result)!;

        Assert.Equal("Alpha", ledger.Call);
        Assert.Equal("Beta", ledger.Other);
        Assert.Equal(result.DecisionMargin, ledger.ProfileMargin);
        Assert.Equal(result.DecisionMargin, ledger.DecisionMargin);
        Assert.Empty(ledger.Markers);
        Assert.False(ledger.PriorApplied);
        Assert.True(ledger.IsComplete);
        Assert.Equal(0.0, ledger.NotStored);
    }

    [Fact]
    public void WhenAMarkerTurnsTheCallEveryLineIsTowardTheNewCallAndTheyAddUpToItsMargin()
    {
        var markers = new Dictionary<string, HashSet<string>> { ["Beta"] = new(["LO"]), ["Gamma"] = new(["MK"]) };
        var result = new ProfileMethodClassifier(ToyReference(), Loud).PredictCellType(Cell(mk: 5000, lo: 4000), markers, null, null);
        var ledger = EvidenceLedger.For(result)!;

        Assert.Equal("Beta", ledger.Call);                         // the marker turned the call
        Assert.True(ledger.ProfileMargin < 0);                     // the profile alone favours Alpha
        var (lo, loValue) = ledger.Markers.Single(m => m.Term.Marker.Gene == "LO");
        var (mk, mkValue) = ledger.Markers.Single(m => m.Term.Marker.Gene == "MK");
        Assert.True(loValue > 0);
        Assert.Equal(MarkerOutcome.NotForTheLeadingClasses, mk.Outcome);
        Assert.Equal(0.0, mkValue);
        Assert.Equal(result.DecisionMargin, ledger.DecisionMargin);   // exactly, as the pass added them
        Assert.Equal(ledger.DecisionMargin, ledger.ProfileMargin + ledger.MarkerEvidence, 12);
        Assert.True(ledger.IsComplete);

        string line = ledger.OneLine();
        output.WriteLine(line);
        Assert.StartsWith("profile margin -", line);
        Assert.Contains("LO for Beta, Normal, expected high: +", line);
        Assert.Contains("MK for Gamma, Normal, expected high: not for the two leading classes", line);
        Assert.Contains("prior: not applied", line);
        Assert.EndsWith("decision margin +" + result.DecisionMargin.ToString("F6", CultureInfo.InvariantCulture), line);
    }

    [Fact]
    public void OnlyAProfileResultHasALedgerAndWithoutARunnerUpOnlyWhenMarkersWereDeclared()
    {
        var reference = ToyReference();
        var cell = Cell(mk: 5000, lo: 4000);
        Assert.Null(EvidenceLedger.For(ClassifierMethods.Create("Quantitative", reference).PredictCellType(cell, null, null, null)));
        Assert.Equal("", EvidenceLedger.Describe(ClassifierMethods.Create("Standard", reference).PredictCellType(cell, null, null, null)));
        var oneClass = new ProfileMethodClassifier(reference).PredictCellType(cell, null, new HashSet<string>(["Beta", "Gamma"]), null);
        Assert.Null(EvidenceLedger.For(oneClass));
        Assert.Null(EvidenceLedger.For(null!));
        Assert.Equal(["", "", "", ""], EvidenceLedger.ExportCells(oneClass));
    }

    /// <summary>
    /// A Profile result stored before marker lines were kept: call Beta at 0.8 against Alpha at 0.9, its stored margin
    /// +0.05 (a marker turned it), no marker lines. The lines (profile margin -0.10) do not add up to the stored margin,
    /// so the ledger prints no sum, says +0.15 of the margin is evidence not stored with the result and how to see it,
    /// and the export leaves the marker evidence blank. With no margin stored it says that instead.
    /// </summary>
    [Fact]
    public void AResultStoredWithoutItsMarkerLinesShowsNoSumAndSaysWhatIsMissing()
    {
        var legacy = new CellTypePredictionResult { ScorerMethod = ClassifierMethods.Profile, TopCellType = "Beta", DecisionMargin = 0.05, Confidence = 0.05 };
        legacy.Scores["Beta"] = new CellTypeScore { CompositeScore = 0.8, SpearmanCorrelation = 0.8 };
        legacy.Scores["Alpha"] = new CellTypeScore { CompositeScore = 0.9, SpearmanCorrelation = 0.9 };
        legacy.TopScore = legacy.Scores["Beta"];

        var ledger = EvidenceLedger.For(legacy)!;
        Assert.False(ledger.IsComplete);
        Assert.Equal(-0.1, ledger.ProfileMargin, 12);
        Assert.True(double.IsNaN(ledger.MarkerEvidence));
        Assert.Equal(0.05, ledger.StoredDecisionMargin);
        Assert.Equal(0.15, ledger.NotStored, 12);
        Assert.Equal("profile margin -0.100000 against Alpha; prior: not applied; incomplete: the stored decision margin is +0.050000; "
            + "evidence not stored with this result accounts for +0.150000 of it; a result saved before marker lines were kept shows them "
            + "once the run is reclassified", ledger.OneLine());

        var cells = EvidenceLedger.ExportCells(legacy);
        Assert.Equal(-0.1, double.Parse(cells[0], CultureInfo.InvariantCulture), 12);
        Assert.Equal("", cells[1]);
        Assert.Equal("", cells[2]);
        Assert.Equal(ledger.OneLine(), cells[3]);

        string hover = EvidenceLedger.Describe(legacy);
        output.WriteLine(hover);
        Assert.StartsWith("\nEvidence for Beta:\n   profile margin -0.1000 against Alpha", hover);
        Assert.Contains("\n   incomplete: the stored decision margin is +0.0500;", hover);
        Assert.DoesNotContain("\n   decision margin", hover);

        legacy.DecisionMargin = double.NaN;   // stored before the margin itself was
        var unknown = EvidenceLedger.For(legacy)!;
        Assert.False(unknown.IsComplete);
        Assert.EndsWith("; prior: not applied; incomplete: no decision margin was stored with this result; reclassify the run to see it", unknown.OneLine());
    }

    /// <summary>
    /// A cell with one scorable class (the others excluded) and a declared marker: the ledger shows the marker as not
    /// applied and why, with no runner-up, no profile margin and no sum; the export has no numbers. A cell that detects no
    /// gene shows its declared marker the same way, with no call.
    /// </summary>
    [Fact]
    public void WithOneScoredClassTheLedgerShowsTheDeclaredMarkersAsNotAppliedAndNoRunnerUp()
    {
        var markers = new Dictionary<string, HashSet<string>> { ["Alpha"] = new(["LO"]) };
        var classifier = new ProfileMethodClassifier(ToyReference());
        var result = classifier.PredictCellType(Cell(mk: 5000, lo: 4000), markers, new HashSet<string>(["Beta", "Gamma"]), null);
        Assert.Equal("Alpha", result.TopCellType);
        Assert.Single(result.Scores);

        var ledger = EvidenceLedger.For(result)!;
        Assert.Equal("Alpha", ledger.Call);
        Assert.Null(ledger.Other);
        Assert.True(double.IsNaN(ledger.ProfileMargin));
        Assert.False(ledger.IsComplete);
        var (term, _) = Assert.Single(ledger.Markers);
        Assert.Equal(MarkerOutcome.NotAppliedNoRunnerUp, term.Outcome);
        Assert.Equal("no runner-up stored, so no profile margin; LO for Alpha, Normal, expected high: not applied, fewer than two classes scored; "
            + "prior: not applied", ledger.OneLine());
        Assert.Equal(["", "", "", ledger.OneLine()], EvidenceLedger.ExportCells(result));

        string hover = EvidenceLedger.Describe(result);
        output.WriteLine(hover);
        Assert.StartsWith("\nEvidence for Alpha:\n   no runner-up stored, so no profile margin", hover);
        Assert.Contains("LO for Alpha, Normal, expected high: not applied, fewer than two classes scored", hover);
        Assert.DoesNotContain(" against ", hover);
        Assert.DoesNotContain("decision margin", hover);

        var none = classifier.PredictCellType(new Dictionary<string, double>(), markers, null, null);
        Assert.Null(none.TopCellType);
        string noCall = EvidenceLedger.Describe(none);
        Assert.StartsWith("\nEvidence:\n   no runner-up stored, so no profile margin", noCall);
        Assert.Contains("not applied, fewer than two classes scored", noCall);
    }

    /// <summary>
    /// A Profile classifier set to count one separating gene again: the second look adds that gene's share before the
    /// markers, and the result does not keep it. The ledger's lines then miss exactly that share, so it prints no sum and
    /// gives the share as evidence not stored with the result; with the default settings the same cell's ledger is complete.
    /// </summary>
    [Fact]
    public void ASeparatingGenesShareTheResultDoesNotKeepIsGivenAsMissingAndNotSummed()
    {
        var options = new MarkerEvidenceOptions { SeparatingGenes = 1 };
        var markers = new Dictionary<string, HashSet<string>> { ["Gamma"] = new(["MK"]) };
        var cell = Cell(mk: 5000, lo: 4000);
        var result = new ProfileMethodClassifier(ToyReference(), options).PredictCellType(cell, markers, null, null);
        var profile = new ProfileClassifier(ToyReference());
        var look = MarkerEvidence.Evaluate(profile, profile.Score(cell), cell, [new MarkerDeclaration("MK", "Gamma")], options)!;
        Assert.NotEqual(0.0, look.ReferenceContribution);

        var ledger = EvidenceLedger.For(result)!;
        Assert.False(ledger.IsComplete);
        double towardCall = look.Call == look.Leader ? look.ReferenceContribution : -look.ReferenceContribution;
        Assert.Equal(towardCall, ledger.NotStored, 12);
        string line = ledger.OneLine();
        output.WriteLine(line);
        Assert.DoesNotContain("; decision margin ", line);
        Assert.Contains("; incomplete: the stored decision margin is +", line);
        Assert.Contains("; evidence not stored with this result accounts for ", line);
        Assert.DoesNotContain("reclassified", line);   // its marker lines were kept

        var plain = new ProfileMethodClassifier(ToyReference()).PredictCellType(cell, markers, null, null);
        Assert.True(EvidenceLedger.For(plain)!.IsComplete);
    }

    /// <summary>
    /// A project whose results were stored before marker lines were kept (the table of them absent): a call whose stored
    /// margin a counted marker moved reopens with no marker lines, and its export row and hover print no sum, leave the
    /// marker evidence blank and say the rest was not stored; as classified, every call's ledger was complete.
    /// </summary>
    [Fact]
    public async Task AProjectStoredBeforeMarkerLinesWereKeptShowsNoSumForAnAdjustedCall()
    {
        var data = TestProjects.ClassData(classes: 2, cellsPerClass: 4, genes: 80, seed: 109);
        var labels = data.BiologicalConditionPerFile.ToDictionary(kv => kv.Key, kv => kv.Value);
        var reference = TranscriptomicDatabase.FromParsed(new ReferenceDataService().BuildProteomicReference(data, labels));
        string path = await TestProjects.CreateWithReferenceAsync(reference);
        await TestProjects.AddRunsAsync(path, data.RawFileNames, "Profile");
        string gene = TestProjects.Gene(0);
        var markers = new Dictionary<string, HashSet<string>> { ["C0"] = new([gene]) };
        var options = new Dictionary<string, Dictionary<string, MarkerDeclaration>>
        {
            ["C0"] = new() { [gene] = new MarkerDeclaration(gene, "C0", MarkerDirection.High, MarkerStrength.Strong) },
        };
        string export = Path.Combine(Path.GetDirectoryName(path)!, "diagnostics.tsv");

        var classified = await Task.Run(async () =>
        {
            var manager = new CellTypeClassificationManager();
            await manager.LoadDatabaseAsync(path);
            return await manager.GetOrComputePredictionsAsync(data, path, importId: 1, keyMarkers: markers, forceRecompute: true, markerOptions: options);
        });
        SqlitePools.Release(path);
        Assert.All(classified.Values, r => Assert.True(EvidenceLedger.For(r)!.IsComplete));
        var adjusted = classified.Where(kv => kv.Value.MarkerTerms!.Any(t => t.Contribution != 0.0)).Select(kv => kv.Key).ToList();
        Assert.NotEmpty(adjusted);

        using (var connection = new SqliteConnection($"Data Source={path}"))
        {
            await connection.OpenAsync();
            using var command = connection.CreateCommand();
            command.CommandText = $"DROP TABLE {CellTypeClassificationService.MarkerTermsTable}";
            await command.ExecuteNonQueryAsync();
        }
        SqlitePools.Release(path);
        var reopened = await new CellTypeClassificationService(path).LoadCellTypeClassificationsAsync();
        SqlitePools.Release(path);
        await Task.Run(async () =>
        {
            var manager = new CellTypeClassificationManager();
            await manager.LoadDatabaseAsync(path);
            await manager.ExportClassificationDiagnosticsAsync(export, reopened, data);
        });
        SqlitePools.Release(path);

        var lines = File.ReadAllLines(export);
        var header = lines[0].Split('\t');
        int profile = Array.IndexOf(header, "ProfileMargin"), marker = Array.IndexOf(header, "MarkerEvidence"), ledgerColumn = Array.IndexOf(header, "Ledger");
        var rows = lines.Skip(1).Select(l => l.Split('\t')).ToDictionary(r => r[0], r => r);
        foreach (string run in adjusted)
        {
            var stored = reopened[run];
            Assert.Null(stored.MarkerTerms);
            Assert.Equal(classified[run].DecisionMargin, stored.DecisionMargin);
            var ledger = EvidenceLedger.For(stored)!;
            Assert.False(ledger.IsComplete);
            Assert.Equal(EvidenceLedger.For(classified[run])!.MarkerEvidence, ledger.NotStored, 9);   // what the marker lines held

            var row = rows[run];
            Assert.Equal(EvidenceLedger.For(classified[run])!.ProfileMargin, double.Parse(row[profile], CultureInfo.InvariantCulture), 12);
            Assert.Equal("", row[marker]);
            Assert.Contains("incomplete: the stored decision margin is ", row[ledgerColumn]);
            Assert.Contains("once the run is reclassified", row[ledgerColumn]);
            Assert.DoesNotContain("; decision margin ", row[ledgerColumn]);
            string hover = EvidenceLedger.Describe(stored);
            Assert.Contains("\n   incomplete: ", hover);
            Assert.DoesNotContain("\n   decision margin", hover);
        }
        output.WriteLine($"{adjusted.Count} of {classified.Count} calls moved by the marker; e.g. {rows[adjusted[0]][ledgerColumn]}");
    }

    /// <summary>
    /// GroundTruth2 as a project, every cell classified by the Profile method with VIM declared Strong for R67 and HepG2's
    /// own marker declared expected low, through the manager and the diagnostics export: for every one of the 90 cells
    /// the ledger lines in the export add up to its decision margin (exactly against the stored value, and within the
    /// export's rounding against its DecisionMargin column), and the reopened project gives the same ledgers.
    /// </summary>
    [DataFact]
    public async Task OnGroundTruth2TheLedgerLinesAddUpToTheDecisionMarginForEveryCell()
    {
        var data = GroundTruth2.Data;
        var labels = data.BiologicalConditionPerFile.Where(kv => GroundTruth2.Classes.Contains(kv.Value)).ToDictionary(kv => kv.Key, kv => kv.Value);
        var reference = TranscriptomicDatabase.FromParsed(new ReferenceDataService().BuildProteomicReference(data, labels));
        string path = await TestProjects.CreateWithReferenceAsync(reference);
        await TestProjects.AddRunsAsync(path, data.RawFileNames, "Profile");
        var markers = new Dictionary<string, HashSet<string>> { ["R67"] = new(["VIM"]), ["HepG2"] = new(["VIM"]) };
        var options = new Dictionary<string, Dictionary<string, MarkerDeclaration>>
        {
            ["R67"] = new() { ["VIM"] = new MarkerDeclaration("VIM", "R67", MarkerDirection.High, MarkerStrength.Strong) },
            ["HepG2"] = new() { ["VIM"] = new MarkerDeclaration("VIM", "HepG2", MarkerDirection.Low) },
        };
        string export = Path.Combine(Path.GetDirectoryName(path)!, "diagnostics.tsv");

        var classified = await Task.Run(async () =>
        {
            var manager = new CellTypeClassificationManager();
            await manager.LoadDatabaseAsync(path);
            var predictions = await manager.GetOrComputePredictionsAsync(data, path, importId: 1, keyMarkers: markers, forceRecompute: true, markerOptions: options);
            await manager.ExportClassificationDiagnosticsAsync(export, predictions, data);
            return predictions;
        });
        SqlitePools.Release(path);
        var reopened = await new CellTypeClassificationService(path).LoadCellTypeClassificationsAsync();
        SqlitePools.Release(path);

        var lines = File.ReadAllLines(export);
        var header = lines[0].Split('\t');
        int margin = Array.IndexOf(header, "DecisionMargin"), profile = Array.IndexOf(header, "ProfileMargin"),
            marker = Array.IndexOf(header, "MarkerEvidence"), prior = Array.IndexOf(header, "PriorEvidence"), ledgerColumn = Array.IndexOf(header, "Ledger");
        Assert.Equal(["ProfileMargin", "MarkerEvidence", "PriorEvidence", "Ledger"], header[^4..]);   // last in the row
        var rows = lines.Skip(1).Select(l => l.Split('\t')).ToDictionary(r => r[0], r => r);
        int checkedCells = 0, counted = 0;
        foreach (string run in labels.Keys)
        {
            var row = rows[run];
            double sum = double.Parse(row[profile], CultureInfo.InvariantCulture) + double.Parse(row[marker], CultureInfo.InvariantCulture);
            Assert.Equal("", row[prior]);
            Assert.Equal(classified[run].DecisionMargin, sum, 12);
            Assert.Equal(double.Parse(row[margin], CultureInfo.InvariantCulture), sum, 4);
            Assert.Contains("prior: not applied", row[ledgerColumn]);
            Assert.True(EvidenceLedger.For(reopened[run])!.IsComplete);
            Assert.Equal(EvidenceLedger.For(classified[run])!.OneLine(), EvidenceLedger.For(reopened[run])!.OneLine());
            if (EvidenceLedger.For(classified[run])!.Markers.Any(m => m.Term.Outcome == MarkerOutcome.Counted)) counted++;
            checkedCells++;
        }
        output.WriteLine($"{checkedCells} cells checked; {counted} with a counted marker");
        Assert.Equal(90, checkedCells);
        Assert.True(counted > 0, "some cells have VIM between their two leading classes");
    }

    /// <summary>
    /// The Explorer's hover over a cell with a Profile result shows the decision margin with both raw correlations and
    /// the ledger block; the control is laid out on the shared STA thread and never shown.
    /// </summary>
    [Fact]
    public void TheHoverShowsTheMarginAndTheLedger()
    {
        var markers = new Dictionary<string, HashSet<string>> { ["Beta"] = new(["LO"]) };
        var result = new ProfileMethodClassifier(ToyReference(), Loud).PredictCellType(Cell(mk: 5000, lo: 4000), markers, null, null);
        var data = SCPBrowser.Tests.Plot.SyntheticProject.Create(10, 10, seed: 223);

        string text = Sta.Run(() =>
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
        output.WriteLine(text);

        Assert.Contains("decision margin " + result.DecisionMargin.ToString("F3", CultureInfo.InvariantCulture) + " (", text);
        Assert.Contains(" Beta against ", text);
        Assert.Contains("Evidence for Beta:", text);
        Assert.Contains("profile margin -", text);
        Assert.Contains("LO for Beta, Normal, expected high: +", text);
        Assert.Contains("prior: not applied", text);
        Assert.DoesNotContain("% confidence", text);
    }
}
