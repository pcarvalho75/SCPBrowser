using System.Reflection;
using SCPBrowser.Controls;
using SCPBrowser.Models;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;
using SCPBrowser.Tests.Load;
using SCPBrowser.Tests.Views;

namespace SCPBrowser.Tests.Orion;

/// <summary>
/// Contaminants in an Orion project: the bundled list marks the fixture's KRT1 by its gene, although its accession is
/// made up, and once applied KRT1 is out of the one input that live classification and Evaluate Classifier read (the
/// Q1 and Q15 rules) and its signal counts in the contaminant ratio, which is a share of the run's signal for either
/// engine: both parts are summed precursor quantities. The list's other entries keep matching by accession only, so a
/// human protein that shares a gene name with a bovine entry is not marked.
/// </summary>
public sealed class OrionContaminantTests
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

    [Fact]
    public async Task TheBundledListMarksKrt1ByItsGeneAndTheAppliedSetLeavesItOutOfTheClassifierInput()
    {
        string folder = TestData.NewScratchFolder("orion-contaminants");
        string orn = Path.Combine(folder, "cells.orn");
        OrnFixture.Write(orn);
        var data = OrionResultReader.Read(orn);
        string project = Path.Combine(folder, "project.db");
        await new ProjectDatabaseService(project).CreateProjectAsync("contaminants", "");
        SqlitePools.Release(project);
        Assert.Equal("KRT1", data.ProteinToGeneMap[OrnFixture.GroupK]);

        using var messages = TestMessages.Start();
        var (marked, applied, ratios) = await Sta.RunAsync(async () =>
        {
            var window = new MainWindow();
            try
            {
                var matrix = (ProteinMatrixControl)typeof(MainWindow).GetField("ProteinMatrixTab", Private)!.GetValue(window)!;
                await matrix.LoadProteinAnnotationsAsync(project);
                matrix.UpdateMatrix(data);
                var table = typeof(ProteinMatrixControl).GetField("_fullDataTable", Private)!;
                Assert.True(await LoadProject.UntilAsync(() => table.GetValue(matrix) != null), "The matrix was not built.");

                // The grid's "Mark bundled contaminants (cRAP subset)..." action; its question is answered Yes.
                typeof(ProteinMatrixControl).GetMethod("MarkBundledContaminants_Click", Private)!
                    .Invoke(matrix, [matrix, new System.Windows.RoutedEventArgs()]);
                var marked = new HashSet<string>((HashSet<string>)typeof(ProteinMatrixControl)
                    .GetField("_draftContaminantIds", Private)!.GetValue(matrix)!);
                await matrix.ApplyContaminantsAsync();

                // The contaminant ratio of each run, as the window sets it from the applied contaminants.
                typeof(MainWindow).GetMethod("SetContaminantRatios", Private)!.Invoke(window, [data]);
                return (marked, matrix.ContaminantIds.ToHashSet(), new Dictionary<string, double>(data.TargetProteinRatioPerFile));
            }
            finally
            {
                window.Close();
            }
        });

        Assert.Equal([OrnFixture.GroupK], marked);
        var question = Assert.Single(messages, m => m.Caption == "Mark Contaminants");
        Assert.Contains($"  {OrnFixture.GroupK}  (KRT1)", question.Text);
        Assert.Equal([OrnFixture.GroupK], applied);

        // Saved in the project, and out of the input every classifier reads (live classification and Evaluate Classifier).
        var stored = await new CellTypeClassificationService(project).GetAppliedContaminantsAsync();
        SqlitePools.Release(project);
        Assert.Equal([OrnFixture.GroupK], stored);
        var input = CellTypeClassificationManager.WithoutProteinGroups(data, stored);
        Assert.DoesNotContain(OrnFixture.GroupK, input.ProteinQuantMatrix.Keys);
        Assert.Contains(OrnFixture.GroupK, data.ProteinQuantMatrix.Keys);
        Assert.Equal(data.ProteinQuantMatrix.Count - 1, input.ProteinQuantMatrix.Count);

        // Its signal counts as contaminant: each run's ratio is KRT1's summed precursor quantity over that of the run's
        // protein groups. In Cell_02 a precursor without a protein group (300), and in Cell_03 group B, whose group q
        // fails there (3800), are in neither part. In Cell_03 Orion gives KRT1 no protein quantity, but its signal is there.
        Assert.Equal(800.0 / (1000 + 2000 + 3000 + 800), ratios[OrnFixture.Run1], 12);
        Assert.Equal(900.0 / (1100 + 900 + 2500 + 700 + 900), ratios[OrnFixture.Run2], 12);
        Assert.Equal(700.0 / (1200 + 700), ratios[OrnFixture.Run3], 12);
    }

    /// <summary>The ratio of each run as the window computes it, with <paramref name="contaminants"/> applied.</summary>
    internal static Dictionary<string, double> RatiosOf(ProteomicsData data, IEnumerable<string> contaminants) => Sta.Run(() =>
    {
        var window = MainWindow.CreateHidden();
        try
        {
            var matrix = typeof(MainWindow).GetField("ProteinMatrixTab", Private)!.GetValue(window)!;
            typeof(ProteinMatrixControl).GetField("_contaminantIds", Private)!
                .SetValue(matrix, new HashSet<string>(contaminants, StringComparer.OrdinalIgnoreCase));
            typeof(MainWindow).GetMethod("SetContaminantRatios", Private)!.Invoke(window, [data]);
            return new Dictionary<string, double>(data.TargetProteinRatioPerFile);
        }
        finally
        {
            window.Close();
        }
    });

    [Fact]
    public async Task EveryProteinMarkedGivesOneForBothEngines()
    {
        using var scratch = TestData.Scratch("every-protein-marked");
        string orn = Path.Combine(scratch.Path, "cells.orn"), report = Path.Combine(scratch.Path, "report.parquet");
        OrnFixture.Write(orn);
        await SyntheticReport.WriteAsync(report,
        [
            new("run1", "P1", "PEPTIDEAK", 1000), new("run1", "P1", "PEPTIDECK", 250), new("run1", "P2", "PEPTIDEDK", 4000),
            new("run2", "P2", "PEPTIDEDK", 3000), new("run2", "P1", "PEPTIDEAK", 9999, ProteinQValue: 0.5f),
        ]);
        foreach (var data in new[]
                 {
                     OrionResultReader.Read(orn),
                     await new ParquetDataService().LoadParquetFileAsync(report, ColumnMapping.CreateDiannDefault()),
                 })
        {
            var ratios = RatiosOf(data, data.ProteinQuantMatrix.Keys);
            Assert.Equal(data.RawFileNames.Order(), ratios.Keys.Order());
            Assert.All(ratios.Values, ratio => Assert.Equal(1.0, ratio, 12));
        }
    }

    [Fact]
    public void ADiannRatioIsTheContaminantsMatrixValuesOverTheRunTotal()
    {
        // The rule of a DIA-NN project, to the last bit: its matrix holds the summed precursor quantities.
        var data = new ProteomicsData
        {
            RawFileNames = ["run1", "run2"],
            ProteinQuantMatrix = new()
            {
                ["P1"] = new() { ["run1"] = 0.1, ["run2"] = 7.3 },
                ["P2"] = new() { ["run1"] = 0.2 },
                ["P3"] = new() { ["run1"] = 5.5, ["run2"] = 11 },
            },
            TotalIonCurrentPerFile = new() { ["run1"] = 6.1, ["run2"] = 0 },   // run1 holds 0.3 without a protein group
        };
        var ratios = RatiosOf(data, ["p1", "P2"]);
        Assert.Equal((0.1 + 0.2) / 6.1, ratios["run1"]);
        Assert.Equal(0, ratios["run2"]);
    }

    [Fact]
    public void BackgroundRemovalTakesTheRemovedProteinsSignalFromAnOrionRunsTotal()
    {
        using var scratch = TestData.Scratch("orion-removed-signal");
        string orn = Path.Combine(scratch.Path, "cells.orn");
        OrnFixture.Write(orn);
        var data = OrionResultReader.Read(orn);
        data.BiologicalConditionPerFile = new() { [OrnFixture.Run1] = "cell", [OrnFixture.Run2] = "cell", [OrnFixture.Run3] = "blank" };
        var settings = new NegativeControlSettings { RemovalEnabled = true, UseFrequency = true, UseIntensity = false, MinFraction = 0.5, PerPlate = false };
        settings.Conditions.Add("blank");
        var plan = BackgroundRemovalService.BuildPlan(data, settings, null, null);

        var cleaned = BackgroundRemovalService.Apply(data, plan).Cleaned!;

        // The blank holds groups A and KRT1. What stays in Cell_01 is group B; in Cell_02 groups B and C and the
        // precursor without a protein group.
        Assert.Equal(3000, cleaned.TotalIonCurrentPerFile[OrnFixture.Run1], 9);
        Assert.Equal(2500 + 700 + 300, cleaned.TotalIonCurrentPerFile[OrnFixture.Run2], 9);
        // The cleaned data still says what each protein's part is, for the proteins it keeps only.
        Assert.False(cleaned.TryGetProteinSignal(OrnFixture.Run1, OrnFixture.GroupA, out _));
        Assert.True(cleaned.TryGetProteinSignal(OrnFixture.Run1, OrnFixture.GroupB, out double left));
        Assert.Equal(3000, left, 9);
    }

    [Fact]
    public void TheSignalPerProteinGoesWithTheRunsThroughFiltersAndDeletedRuns()
    {
        using var scratch = TestData.Scratch("orion-signal-copies");
        string orn = Path.Combine(scratch.Path, "cells.orn");
        OrnFixture.Write(orn);
        var data = OrionResultReader.Read(orn);

        var subset = new DataFilterService().SubsetRuns(data, [OrnFixture.Run1]);
        Assert.Equal([OrnFixture.Run1], subset.ProteinSignalPerFile.Keys);
        RegisteredRuns.KeepOnly(data, new HashSet<string> { OrnFixture.Run2, OrnFixture.Run3 });
        Assert.Equal([OrnFixture.Run2, OrnFixture.Run3], data.ProteinSignalPerFile.Keys.Order());
        // The protein's signal, not Orion's protein quantity (1600 for group A).
        Assert.True(data.TryGetProteinSignal(OrnFixture.Run2, OrnFixture.GroupA, out double signal));
        Assert.Equal(1100 + 900, signal, 9);
    }

    [Fact]
    public void TheListsHumanProteinsMatchByGeneAndTheOthersByAccessionOnly()
    {
        Assert.True(BundledContaminants.Matches("Q9FX04", ["KRT1"]));
        Assert.True(BundledContaminants.Matches("A0A0B4J2D5", ["KRT10;KRT9"]));
        Assert.True(BundledContaminants.Matches("P02768-2", [null]));
        Assert.True(BundledContaminants.Matches("sp|P00921|CAH2_BOVIN", [null]));
        // CA2 is the gene of the bovine entry P00921 and of human carbonic anhydrase 2, which is real biology.
        Assert.False(BundledContaminants.Matches("P00918", ["CA2"]));
        Assert.False(BundledContaminants.Matches("Q9FX01", ["FXGA"]));
        Assert.Equal(16, BundledContaminants.HumanGenes.Count);
        Assert.Equal(BundledContaminants.Entries.Count, BundledContaminants.Accessions.Count);
    }
}
