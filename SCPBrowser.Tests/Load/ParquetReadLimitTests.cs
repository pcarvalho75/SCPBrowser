using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;
using SCPBrowser.Tests.Views;

namespace SCPBrowser.Tests.Load;

/// <summary>
/// Many reports loaded together share one read limit: the readers open at once never exceed the stated number, and the
/// data loaded is what reading the reports one at a time gives.
/// </summary>
public sealed class ParquetReadLimitTests : IDisposable
{
    private readonly string _folder = TestData.NewScratchFolder("parquetreadlimit");

    public void Dispose()
    {
        try { Directory.Delete(_folder, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    [Fact]
    public async Task ManyReportsAtOnceNeverOpenMoreReadersThanTheLimit()
    {
        const int reports = 3 * 8;
        var paths = new List<string>();
        for (int f = 0; f < reports; f++)
        {
            var rows = new List<ReportRow>();
            for (int r = 0; r < 3; r++)
                for (int p = 0; p < 30; p++)
                    rows.Add(new ReportRow($"f{f:D2}run{r}", $"P{p:D3}", $"PEP{p:D3}K", 10.0 + f + r + p));
            string path = Path.Combine(_folder, $"report{f:D2}.parquet");
            await SyntheticReport.WriteAsync(path, rows);
            paths.Add(path);
        }

        ParquetReadLimit.ResetMostOpen();
        var together = await new ParquetDataService().LoadMultipleParquetFilesAsync(paths, ColumnMapping.CreateDiannDefault());
        int mostOpen = ParquetReadLimit.MostOpenReaders;

        // The stated limit holds, whatever else this process read at the same time (the count is the program's).
        Assert.True(mostOpen <= ParquetReadLimit.MostReaders, $"{mostOpen} readers were open at once; the limit is {ParquetReadLimit.MostReaders}.");
        Assert.True(mostOpen >= 1);

        // The limit changes when files are read, not what is read.
        var service = new ParquetDataService();
        var alone = new List<ProteomicsData>();
        foreach (string path in paths)
            alone.Add(await service.LoadParquetFileAsync(path, ColumnMapping.CreateDiannDefault()));
        Assert.Equal(alone.SelectMany(d => d.RawFileNames).Order(StringComparer.Ordinal), together.RawFileNames.Order(StringComparer.Ordinal));
        foreach (var data in alone)
            foreach (var (protein, perRun) in data.ProteinQuantMatrix)
                foreach (var (run, value) in perRun)
                    Assert.Equal(value, together.ProteinQuantMatrix[protein][run]);
    }
}
