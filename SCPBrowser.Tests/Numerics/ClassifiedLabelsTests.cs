using SCPBrowser.Models;
using SCPBrowser.Services;
using SCPBrowser.Tests.Plot;

namespace SCPBrowser.Tests.Numerics;

/// <summary>
/// With the new-project setting, the two readers of cell-type labels in the embedding, the guided embedding's class
/// columns and the label purity, read only classified labels: a cell called Undetermined or Unassigned is unlabelled
/// there, not a class of its own. A stored project, which has the setting off, reads labels as before.
/// </summary>
[Collection(UmapCollection.Name)]
public class ClassifiedLabelsTests
{
    private const int PerGroup = 20;

    // 60 cells in three groups of 20 with distinct profiles over 40 proteins, every value measured.
    private static ProteomicsData ThreeGroups()
    {
        var rng = new Random(2121);
        var data = new ProteomicsData();
        for (int i = 0; i < 3 * PerGroup; i++)
        {
            string run = Run(i);
            data.RawFileNames.Add(run);
            data.ProteinCountPerFile[run] = 40;
            data.PeptideCountPerFile[run] = 400;
            data.TotalIonCurrentPerFile[run] = 1e8;
            data.TargetProteinRatioPerFile[run] = 0.01;
        }
        for (int p = 0; p < 40; p++)
        {
            var row = new Dictionary<string, double>();
            for (int i = 0; i < 3 * PerGroup; i++)
                row[Run(i)] = Math.Exp(12 + (p % 3 == i / PerGroup ? 2.5 : 0) + rng.NextDouble());
            data.ProteinQuantMatrix[$"P{p:D2}"] = row;
        }
        data.TotalRawFiles = 3 * PerGroup;
        data.TotalProteinGroups = 40;
        return data;
    }

    private static string Run(int i) => $"cell{i:D2}";

    // Group 0 is A, group 1 is B; group 2 is C, or with the outcomes half Undetermined and half Unassigned. The confidence
    // falls with the cell's index in its group.
    private static Dictionary<string, CellTypePredictionResult> Labels(bool outcomes) =>
        Enumerable.Range(0, 3 * PerGroup).ToDictionary(Run, i => new CellTypePredictionResult
        {
            TopCellType = (i / PerGroup) switch
            {
                0 => "A",
                1 => "B",
                _ => !outcomes ? "C" : i % 2 == 0 ? ConfidenceThresholdView.Undetermined : CellTypePredictionResult.Unassigned,
            },
            Confidence = 0.99 - 0.02 * (i % PerGroup),
        });

    private static DimensionReductionSettings Settings(bool newProject, bool guided)
    {
        var s = newProject ? DimensionReductionSettings.NewProjectDefaults() : DimensionReductionSettings.CreateDefaults();
        s.UseGuidedEmbedding = guided;
        s.UmapNeighbors = 10;
        return s;
    }

    private static EmbeddingEngine Embed(DimensionReductionSettings settings, Dictionary<string, CellTypePredictionResult> labels)
    {
        var engine = new EmbeddingEngine(new ScatterPlotOptions { DimRedSettings = settings, CellTypePredictions = labels }, null, false);
        var data = ThreeGroups();
        engine.ComputePca(data);
        engine.ComputeUmap(data);
        Assert.NotNull(engine.UmapResult);
        return engine;
    }

    [Fact]
    public void ThePredicateNamesOnlyClasses()
    {
        Assert.True(EmbeddingEngine.IsClassifiedLabel("HeLa"));
        Assert.False(EmbeddingEngine.IsClassifiedLabel(null!));
        Assert.False(EmbeddingEngine.IsClassifiedLabel(""));
        Assert.False(EmbeddingEngine.IsClassifiedLabel("Undetermined"));
        Assert.False(EmbeddingEngine.IsClassifiedLabel("unassigned"));
        Assert.False(EmbeddingEngine.IsClassifiedLabel("Ambiguous"));
        Assert.False(DimensionReductionSettings.CreateDefaults().ClassifiedLabelsOnly);
        Assert.True(DimensionReductionSettings.NewProjectDefaults().ClassifiedLabelsOnly);
        Assert.True(DimensionReductionSettings.NewProjectDefaults().Clone().ClassifiedLabelsOnly);
        Assert.True(DimensionReductionSettings.NewProjectDefaults().DiffersFrom(DimensionReductionSettings.NewProjectDefaults().Clone().With(s => s.ClassifiedLabelsOnly = false)));
    }

    [Fact]
    public void TheGuidedClassesOfANewProjectNeverHoldTheTwoOutcomes()
    {
        Assert.Equal(["A", "B"], Embed(Settings(newProject: true, guided: true), Labels(outcomes: true)).GuidedClasses);

        // A stored project gives what it gave: both outcomes are classes of the guided step.
        Assert.Equal(["A", "B", "Unassigned", "Undetermined"],
            Embed(Settings(newProject: false, guided: true), Labels(outcomes: true)).GuidedClasses);
    }

    [Fact]
    public void WithNeitherOutcomeTheEmbeddingIsTheSameWithTheSettingOnOrOff()
    {
        var on = Embed(Settings(newProject: true, guided: true), Labels(outcomes: false));
        var offSettings = Settings(newProject: true, guided: true);
        offSettings.ClassifiedLabelsOnly = false;
        var off = Embed(offSettings, Labels(outcomes: false));

        Assert.Equal(["A", "B", "C"], on.GuidedClasses);
        Assert.Equal(on.GuidedClasses, off.GuidedClasses);
        for (int i = 0; i < on.UmapResult.Length; i++)
            for (int d = 0; d < 2; d++)
                Assert.Equal(BitConverter.SingleToInt32Bits(off.UmapResult[i][d]), BitConverter.SingleToInt32Bits(on.UmapResult[i][d]));
        Assert.Equal(off.LabelPurity, on.LabelPurity);
    }

    [Fact]
    public void RaisingTheThresholdKeepsTheNewlyUndeterminedCellsWithoutANewGuidanceClass()
    {
        var shown = ConfidenceThresholdView.Apply(Labels(outcomes: false), 0.8)!;
        int undetermined = shown.Values.Count(r => r.TopCellType == ConfidenceThresholdView.Undetermined);
        Assert.InRange(undetermined, 10, 40);

        var engine = Embed(Settings(newProject: true, guided: true), shown);
        Assert.Equal(["A", "B", "C"], engine.GuidedClasses);
        Assert.Equal(3 * PerGroup, engine.DimRedRawFiles.Count);
    }

    [Fact]
    public void TheLabelPurityDoesNotCountEitherOutcomeAsACellType()
    {
        // Purity with the outcomes read as unlabelled equals the purity of the same cells with those labels removed, at
        // the UMAP step and when asked again for other labels.
        var withOutcomes = Labels(outcomes: true);
        var withoutThem = withOutcomes.Where(kv => EmbeddingEngine.IsClassifiedLabel(kv.Value.TopCellType))
            .ToDictionary(kv => kv.Key, kv => kv.Value);
        var on = Embed(Settings(newProject: true, guided: false), withOutcomes);
        var removedSettings = Settings(newProject: true, guided: false);
        removedSettings.ClassifiedLabelsOnly = false;
        var removed = Embed(removedSettings, withoutThem);

        Assert.NotNull(on.LabelPurity);
        Assert.Equal(removed.LabelPurity, on.LabelPurity);
        // Asked for other labels (the threshold makes some cells Undetermined), the same rule holds.
        var shown = ConfidenceThresholdView.Apply(Labels(outcomes: false), 0.8)!;
        var shownClassified = shown.Where(kv => EmbeddingEngine.IsClassifiedLabel(kv.Value.TopCellType))
            .ToDictionary(kv => kv.Key, kv => kv.Value);
        Assert.True(shownClassified.Count < shown.Count);
        Assert.Equal(removed.LabelPurityFor(shownClassified), on.LabelPurityFor(shown));

        // On a stored project the outcomes count as cell types, as before, and the number differs.
        var storedSettings = Settings(newProject: true, guided: false);
        storedSettings.ClassifiedLabelsOnly = false;
        Assert.NotEqual(on.LabelPurity, Embed(storedSettings, withOutcomes).LabelPurity);
    }
}

internal static class SettingsTestExtensions
{
    public static DimensionReductionSettings With(this DimensionReductionSettings s, Action<DimensionReductionSettings> change)
    {
        change(s);
        return s;
    }
}
