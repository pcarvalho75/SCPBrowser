using SCPBrowser.Services;
using SCPBrowser.Tests.Classification;
using SCPBrowser.Tests.Infrastructure;

namespace SCPBrowser.Tests.State;

/// <summary>The cohort line of a report states the filter exactly as it is applied.</summary>
public sealed class CohortDescriptionTests : IDisposable
{
    private readonly string _folder = TestData.NewScratchFolder("cohort");

    public void Dispose()
    {
        try { Directory.Delete(_folder, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    [DataFact]
    public async Task ContaminantCutoffIsPrintedWithThePrecisionTheFilterCompares()
    {
        // Three GroundTruth2 runs (plate 1 of the copied project), all above the protein cutoff. The slider gives a
        // continuous cutoff: 50.4% keeps a run at 0.503, which "0.50 or less" would wrongly exclude.
        string project = ProjectWindow.CopyGroundTruth2(_folder);
        string[] runs = GroundTruth2.Data.RawFileNames.Take(3).ToArray();
        var data = new ProteomicsData();
        double[] ratios = [0.503, 0.505, 0.1];
        for (int i = 0; i < runs.Length; i++)
        {
            data.RawFileNames.Add(runs[i]);
            data.ProteinCountPerFile[runs[i]] = 1000;
            data.PeptideCountPerFile[runs[i]] = 1000;
            data.TargetProteinRatioPerFile[runs[i]] = ratios[i];
            data.ProteinQuantMatrix[$"P{i}"] = new() { [runs[i]] = 1.0 };
        }

        var filter = new DataFilterService { SelectedPlateIds = [1], ContaminantRatioCutoff = 0.504 };
        filter.SetOriginalData(data);
        await filter.ApplyFiltersAsync(new ParquetDataService(project));

        Assert.Equal([runs[0], runs[2]], filter.FilteredData.RawFileNames);
        Assert.Contains("contaminant ratio 0.504 or less (1 runs above it)", filter.DescribeCohort());
    }
}
