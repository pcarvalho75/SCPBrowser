using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;

namespace SCPBrowser.Tests.Classification;

/// <summary>
/// Per-run gene abundances are built in one pass over the matrix with each protein group's gene names resolved once,
/// and they equal, key order and value for value, what the per-run extraction gave.
/// </summary>
public class ExtractionTests
{
    /// <summary>The per-run extraction as it was: every protein group looked up for the run, names parsed each time.</summary>
    private static Dictionary<string, double> PerRunReference(ProteomicsData data, string run, Func<double, double> transform)
    {
        var abundances = new Dictionary<string, double>(GeneNameUtility.Comparer);
        foreach (var group in data.ProteinQuantMatrix.Keys)
        {
            if (!data.ProteinQuantMatrix[group].TryGetValue(run, out double value) || !(value > 0)) continue;
            double v = transform(value);
            foreach (var gene in GeneNameUtility.ExtractGeneNames(data, group))
                abundances[gene] = abundances.TryGetValue(gene, out double current) ? Math.Max(current, v) : v;
        }
        return abundances;
    }

    private static void AssertSame(Dictionary<string, double> expected, Dictionary<string, double> actual, string run)
    {
        Assert.True(expected.Keys.SequenceEqual(actual.Keys), $"{run}: genes differ in content or order");
        foreach (var (gene, value) in expected)
            Assert.True(value.Equals(actual[gene]), $"{run} {gene}: {value:R} against {actual[gene]:R}");
    }

    [DataFact]
    public void OnePassEqualsPerRunExtractionOnEveryGroundTruth2Run()
    {
        var data = GroundTruth2.Data;
        var raw = CellTypeClassificationManager.ExtractGeneAbundances(data, data.RawFileNames);
        var log = CellTypeClassificationManager.ExtractGeneAbundances(data, data.RawFileNames, v => Math.Log2(v + 1));

        Assert.Equal(data.RawFileNames.Count, raw.Count);
        foreach (var run in data.RawFileNames)
        {
            AssertSame(PerRunReference(data, run, v => v), raw[run], run);
            AssertSame(PerRunReference(data, run, v => Math.Log2(v + 1)), log[run], run);
            AssertSame(raw[run], CellTypeClassificationManager.ExtractProteinAbundances(data, run), run);
        }
    }

    [Fact]
    public void NamesResolvedOnceGiveTheSameAbundancesAndNonPositiveValuesAreSkipped()
    {
        var data = new ProteomicsData();
        data.ProteinQuantMatrix["P1;P2"] = new() { ["r1"] = 5, ["r2"] = 0, ["r3"] = double.NaN };
        data.ProteinQuantMatrix["P3"] = new() { ["r1"] = 7, ["r2"] = -1, ["r3"] = 2 };
        data.ProteinQuantMatrix["P4"] = new() { ["r2"] = 3 };
        data.ProteinToGeneMap["P1;P2"] = "VIM;ACTB";
        data.ProteinToGeneMap["P3"] = "vim";
        data.ProteinToGeneMap["P4"] = "GAPDH";
        var names = CellTypeClassificationManager.ResolveGeneNames(data);

        var all = CellTypeClassificationManager.ExtractGeneAbundances(data, ["r1", "r2", "r3", "missing"], geneNames: names);

        Assert.Equal(["VIM", "ACTB"], all["r1"].Keys);
        Assert.Equal(7, all["r1"]["VIM"]);                  // the larger of the two groups giving VIM
        Assert.Equal(["GAPDH"], all["r2"].Keys);            // 0 and -1 are not detections
        Assert.Equal(["vim"], all["r3"].Keys);              // NaN is not a detection
        Assert.Empty(all["missing"]);
        foreach (var run in new[] { "r1", "r2", "r3" })
            AssertSame(PerRunReference(data, run, v => v), all[run], run);
    }
}
