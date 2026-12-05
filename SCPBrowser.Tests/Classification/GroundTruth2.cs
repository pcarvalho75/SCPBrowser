using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;

namespace SCPBrowser.Tests.Classification;

/// <summary>
/// The GroundTruth2 benchmark: five cell lines (A549, H1975, R67, Hela, HepG2), 18 cells each, read from the frozen
/// copy of diann_result.xlsx in the data folder. The class of a cell is the folder name in its column header. The two
/// other folders of the file (L02 and hand) are not part of the benchmark. Parsing is done once per test run; the
/// parsed data must be treated as read-only by every test.
/// </summary>
public static class GroundTruth2
{
    public static readonly string[] Classes = ["A549", "H1975", "Hela", "HepG2", "R67"];
    public const int CellsPerClass = 18;

    private static readonly Lazy<ProteomicsData> Parsed = new(
        () => XlsxGeneMatrixParser.Parse(TestData.RequireFile("groundtruth2", "diann_result.xlsx")),
        LazyThreadSafetyMode.ExecutionAndPublication);

    /// <summary>The whole matrix (113 runs) as the app's gene-matrix import produces it, with no database and no window.</summary>
    public static ProteomicsData Data => Parsed.Value;

    /// <summary>Harness options that restrict the evaluation to the five benchmark classes and skip the extras.</summary>
    public static ClassifierEvaluationService.Options LeaveOneOutOptions(bool quantitative) => new()
    {
        IncludeConditions = new HashSet<string>(Classes, StringComparer.OrdinalIgnoreCase),
        Folds = 5,
        Repeats = 1,
        RunLoocv = true,
        LearningCurveSizes = [],
        RunSubsetStability = false,
        UseQuantitativeScorer = quantitative,
        CalibrateQuantWeights = false,
    };
}
