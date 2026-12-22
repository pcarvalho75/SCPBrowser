using System.Reflection;
using SCPBrowser.Controls;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;

namespace SCPBrowser.Tests.Load;

/// <summary>
/// The files of a project are put together by one rule, search results and Excel matrices alike: each run is of one file, and
/// a run found in two is refused with both names. Of two Excel matrices the last one used to win, in the genes it had only.
/// </summary>
public sealed class ProteomicsMergeTests : IDisposable
{
    private readonly ScratchFolder _scratch = TestData.Scratch("merge");

    public void Dispose() => _scratch.Dispose();

    /// <summary>The Excel files read and merged as a project load does.</summary>
    private ProteomicsData Load(params (string Name, object?[][] Rows)[] files)
    {
        var paths = files.Select(file =>
        {
            string path = Path.Combine(_scratch.Path, file.Name);
            GeneMatrixAnnotationTests.WriteMatrix(path, file.Rows);
            return path;
        }).ToList();
        var load = typeof(MainControl).GetMethod("LoadXlsxMatrices", BindingFlags.Static | BindingFlags.NonPublic)!;
        try
        {
            return (ProteomicsData)load.Invoke(null, [paths, new Dictionary<string, GeneMatrixReading>(), new List<string>(), new List<string>(), new List<string>()])!;
        }
        catch (TargetInvocationException ex) when (ex.InnerException != null)
        {
            throw ex.InnerException;
        }
    }

    [Fact]
    public void TwoMatricesOfDifferentRunsAreOneData()
    {
        var data = Load(
            ("b.xlsx", [["Genes", "run2", "run3"], ["ACTB", 20.0, 30.0], ["KRT1", 5.0, null]]),
            ("a.xlsx", [["Genes", "run1"], ["ACTB", 10.0], ["VIM", 1.0]]));

        Assert.Equal(["run1", "run2", "run3"], data.RawFileNames);
        Assert.Equal((3, 3, 3), (data.TotalRawFiles, data.TotalProteinGroups, data.TotalPeptides));
        Assert.Equal(new Dictionary<string, double> { ["run1"] = 10, ["run2"] = 20, ["run3"] = 30 }, data.ProteinQuantMatrix["ACTB"]);
        Assert.Equal((2, 2, 1), (data.ProteinCountPerFile["run1"], data.PeptideCountPerFile["run2"], data.ProteinCountPerFile["run3"]));
        Assert.Equal((11.0, 25.0), (data.TotalIonCurrentPerFile["run1"], data.TotalIonCurrentPerFile["run2"]));
        Assert.True(data.IsGeneMatrix);
    }

    [Fact]
    public void ARunOfTwoMatricesIsRefusedWithBothFiles()
    {
        var refused = Assert.Throws<InvalidOperationException>(() => Load(
            ("first.xlsx", [["Genes", "run1", "run2"], ["ACTB", 10.0, 20.0], ["KRT1", 7.0, 8.0]]),
            ("second.xlsx", [["Genes", "run2"], ["ACTB", 99.0]])));

        Assert.StartsWith("'second.xlsx' and 'first.xlsx' both contain 1 of the same run(s): run2.", refused.Message);
        Assert.Contains(ParquetDataService.DeleteImportPlace, refused.Message);
    }
}
