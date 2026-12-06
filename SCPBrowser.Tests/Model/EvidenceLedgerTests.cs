using System.Globalization;
using System.Reflection;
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
/// from the stored result, written to the diagnostics export and shown on hover.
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

        string line = ledger.OneLine();
        output.WriteLine(line);
        Assert.StartsWith("profile margin -", line);
        Assert.Contains("LO for Beta, Normal, expected high: +", line);
        Assert.Contains("MK for Gamma, Normal, expected high: not for the two leading classes", line);
        Assert.Contains("prior: not applied", line);
        Assert.EndsWith("decision margin +" + result.DecisionMargin.ToString("F6", CultureInfo.InvariantCulture), line);
    }

    [Fact]
    public void OnlyAProfileCallWithTwoStoredClassesHasALedger()
    {
        var reference = ToyReference();
        var cell = Cell(mk: 5000, lo: 4000);
        Assert.Null(EvidenceLedger.For(ClassifierMethods.Create("Quantitative", reference).PredictCellType(cell, null, null, null)));
        Assert.Equal("", EvidenceLedger.Describe(ClassifierMethods.Create("Standard", reference).PredictCellType(cell, null, null, null)));
        var oneClass = new ProfileMethodClassifier(reference).PredictCellType(cell, null, new HashSet<string>(["Beta", "Gamma"]), null);
        Assert.Null(EvidenceLedger.For(oneClass));
        Assert.Null(EvidenceLedger.For(null!));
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
