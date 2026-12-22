using SCPBrowser.Models;

namespace SCPBrowser.Tests;

/// <summary>
/// Compares the settings of two embeddings, for the tests of saving, cloning and defaults. The program does not decide by this
/// whether to compute an embedding again: the scatter plot does, from the input it was handed.
/// </summary>
internal static class SettingsComparison
{
    /// <summary>Whether a setting that changes the embedding differs.</summary>
    public static bool DiffersFrom(this DimensionReductionSettings settings, DimensionReductionSettings? other)
    {
        if (other == null) return true;
        return settings.ZScoreScale != other.ZScoreScale
            || Math.Abs(settings.ClipMaxValue - other.ClipMaxValue) > 1e-9
            || settings.ScaleOnObservedValues != other.ScaleOnObservedValues
            || settings.CombatOnObservedValues != other.CombatOnObservedValues
            || settings.AllStepsOnMeasuredValues != other.AllStepsOnMeasuredValues
            || settings.ClassifiedLabelsOnly != other.ClassifiedLabelsOnly
            || settings.FastPca != other.FastPca
            || settings.NumPcaComponents != other.NumPcaComponents
            || settings.NumPcsForUmap != other.NumPcsForUmap
            || settings.UmapNeighbors != other.UmapNeighbors
            || settings.UmapSeed != other.UmapSeed
            || settings.UseGuidedEmbedding != other.UseGuidedEmbedding
            || Math.Abs(settings.GuidedWeight - other.GuidedWeight) > 1e-9
            || settings.UseHvpFilter != other.UseHvpFilter
            || settings.HvpCount != other.HvpCount
            // Both change the matrix that PCA/UMAP consumes, so the embedding must be recomputed.
            || settings.Normalization != other.Normalization
            || settings.MissingValues != other.MissingValues
            || Math.Abs(settings.MinDetectionRate - other.MinDetectionRate) > 1e-9
            || settings.RegressDepth != other.RegressDepth
            || settings.SmoothingNeighbors != other.SmoothingNeighbors
            || settings.SmoothingSteps != other.SmoothingSteps
            || settings.UmapEngine != other.UmapEngine
            || Math.Abs(settings.UmapMinDist - other.UmapMinDist) > 1e-9
            || Math.Abs(settings.UmapSpread - other.UmapSpread) > 1e-9;
    }
}
