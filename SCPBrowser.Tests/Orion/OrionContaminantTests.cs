using System.Reflection;
using SCPBrowser.Controls;
using SCPBrowser.Models;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;
using SCPBrowser.Tests.Load;

namespace SCPBrowser.Tests.Orion;

/// <summary>
/// Contaminants in an Orion project: the bundled list marks the fixture's KRT1 by its gene, although its accession is
/// made up, and once applied KRT1 is out of the one input that live classification and Evaluate Classifier read (the
/// Q1 and Q15 rules) and its signal counts in the contaminant ratio. The list's other entries keep matching by
/// accession only, so a human protein that shares a gene name with a bovine entry is not marked.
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

        // Its signal counts as contaminant: each run's ratio is KRT1's value over the run's total.
        foreach (string run in data.RawFileNames)
        {
            double krt1 = data.ProteinQuantMatrix[OrnFixture.GroupK].GetValueOrDefault(run);
            Assert.Equal(krt1 / data.TotalIonCurrentPerFile[run], ratios[run], 12);
        }
        Assert.Contains(ratios.Values, ratio => ratio > 0);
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
