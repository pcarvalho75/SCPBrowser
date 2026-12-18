namespace SCPBrowser.Tests.Infrastructure;

/// <summary>
/// The real Orion sample files in the data folder's <c>orion</c> folder (listed with their SHA-256 in the data
/// folder's README): three Orion results and the DIA-NN 2.5.1 reports of two of the same RAW files. They never enter
/// this repository. Tests on them are opt-in: mark them <see cref="OrionDataFactAttribute"/> or
/// <see cref="OrionDataTheoryAttribute"/>, which skip with a message unless <c>SCPBROWSER_DATA</c> names the data
/// folder and <c>SCPBROWSER_BENCHMARK</c> is 1, and reach a file through <see cref="PathOf"/>, which fails with the
/// path when the file is missing. Read the files in place, read only; copy one into a scratch folder before anything
/// could write beside it.
/// </summary>
public static class OrionData
{
    public const string Folder = "orion";

    /// <summary>timsTOF, 250 pg HeLa, one run.</summary>
    public const string Hela = "r90-12743.orn";

    /// <summary>Waters Xevo, 500 ng K562, one run.</summary>
    public const string K562 = "r90-f1.orn";

    /// <summary>Parallax, 30 single MCF-7 cells spiked with yeast and E. coli (the spike, 1Y2E or 2Y1E, is in each run's name).</summary>
    public const string ThirtyCells = "r89-p669-balanced-a-30cells.orn";

    /// <summary>DIA-NN's report of the RAW file of <see cref="Hela"/>.</summary>
    public const string HelaDiaNn = "diann-12743-report.parquet";

    /// <summary>DIA-NN's report of the RAW file of <see cref="K562"/>.</summary>
    public const string K562DiaNn = "diann-f1-report.parquet";

    /// <summary>The five files with their sizes in bytes, as the data folder's README lists them.</summary>
    public static readonly IReadOnlyDictionary<string, long> Sizes = new Dictionary<string, long>
    {
        [Hela] = 32_390_249,
        [K562] = 349_200_975,
        [ThirtyCells] = 125_863_738,
        [HelaDiaNn] = 833_752,
        [K562DiaNn] = 11_142_661,
    };

    /// <summary>Full path of one of the files; a missing file fails the test with its path.</summary>
    public static string PathOf(string file) => TestData.RequireFile(Folder, file);

    /// <summary>Why the opt-in tests skip in this process, or null when they run.</summary>
    public static string? SkipReason =>
        SkipReasonFor(TestData.SkipReason, Environment.GetEnvironmentVariable(BenchmarkFactAttribute.VariableName));

    /// <summary>
    /// Why the opt-in tests skip, given why data tests skip (<see cref="TestData.SkipReason"/>, null when the data
    /// folder is there) and the value of <c>SCPBROWSER_BENCHMARK</c>; null when they run.
    /// </summary>
    public static string? SkipReasonFor(string? dataSkipReason, string? benchmark)
    {
        if (dataSkipReason != null)
            return dataSkipReason + " The real Orion files are in its orion folder.";
        if (benchmark != "1")
            return $"Skipped: a test on the real Orion files; set {BenchmarkFactAttribute.VariableName}=1 to run it.";
        return null;
    }
}

/// <summary>An opt-in test on the real Orion files (<see cref="OrionData"/>): skipped with a message unless they are reachable and asked for.</summary>
public sealed class OrionDataFactAttribute : FactAttribute
{
    public OrionDataFactAttribute()
    {
        if (OrionData.SkipReason is string reason)
            Skip = reason;
    }
}

/// <summary>The theory form of <see cref="OrionDataFactAttribute"/>.</summary>
public sealed class OrionDataTheoryAttribute : TheoryAttribute
{
    public OrionDataTheoryAttribute()
    {
        if (OrionData.SkipReason is string reason)
            Skip = reason;
    }
}
