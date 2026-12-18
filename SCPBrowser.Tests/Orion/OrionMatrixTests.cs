using OrionMS.OrnReading;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;
using SCPBrowser.Tests.Views;

namespace SCPBrowser.Tests.Orion;

/// <summary>
/// The protein matrix of an Orion result is Orion's own protein-group quantity, one value per group and run, a cell
/// filled only by the package's protein cell rule (OrnMatrix.ProteinCell: run q and group q at the limit, state
/// Available), with the method the file records as its label; a DIA-NN report keeps the sum of its precursor quantities.
/// </summary>
public sealed class OrionMatrixTests : IDisposable
{
    private readonly ScratchFolder _scratch = TestData.Scratch("orionmatrix");

    public void Dispose() => _scratch.Dispose();

    private const string A = OrnFixture.GroupA, B = OrnFixture.GroupB, C = OrnFixture.GroupC, K = OrnFixture.GroupK;

    private static string Cells(ProteomicsData data, string group) =>
        string.Join(",", data.ProteinQuantMatrix[group].OrderBy(c => c.Key, StringComparer.Ordinal).Select(c => $"{c.Key}={c.Value}"));

    [Fact]
    public void EachCellIsOrionsProteinGroupQuantityWhereThePackageFillsIt()
    {
        string path = Path.Combine(_scratch.Path, "cells.orn");
        OrnFixture.Write(path);

        var data = OrionResultReader.Read(path);

        Assert.Equal([A, B, C, K], data.ProteinQuantMatrix.Keys.Order());
        Assert.Equal($"{OrnFixture.Run1}=1500,{OrnFixture.Run2}=1600,{OrnFixture.Run3}=1200", Cells(data, A));
        // B in run 3 has group_q 0.02: no cell there.
        Assert.Equal($"{OrnFixture.Run1}=5000,{OrnFixture.Run2}=5200", Cells(data, B));
        // C's only evidence is NoIdentifiedPrecursor: the group counts in run 2 and has no cell.
        Assert.Equal("", Cells(data, C));
        Assert.Contains(C, data.ProteinsPerFile[OrnFixture.Run2]);
        // KRT1 in run 3 is DisconnectedComponentNotPrimary: counted, no cell.
        Assert.Equal($"{OrnFixture.Run1}=800,{OrnFixture.Run2}=900", Cells(data, K));
        Assert.Contains(K, data.ProteinsPerFile[OrnFixture.Run3]);
    }

    [Fact]
    public void TheMatrixIsLabelledWithTheMethodTheFileRecordsAndTheDescriptionSaysSo()
    {
        string path = Path.Combine(_scratch.Path, "cells.orn");
        OrnFixture.Write(path);
        string? recorded;
        using (var orn = OrnFile.Open(path))
            recorded = orn.ProteinQuantityLabel;

        var data = OrionResultReader.Read(path);

        Assert.Equal("median rollup within this run", recorded);
        Assert.Equal("Orion protein-group quantity: median rollup within this run", data.ProteinQuantityLabel);
        Assert.EndsWith("; protein values: Orion protein-group quantity: median rollup within this run", data.DescribeIdentifications());
        // Read twice, the same label once.
        var twice = new ParquetDataService().LoadMultipleParquetFilesAsync([path], ColumnMapping.CreateDiannDefault()).GetAwaiter().GetResult();
        Assert.Equal(data.ProteinQuantityLabel, twice.ProteinQuantityLabel);
    }

    [Fact]
    public async Task ADiannReportKeepsTheSumOfItsPrecursorQuantitiesAndNoOrionLabel()
    {
        string report = Path.Combine(_scratch.Path, "report.parquet");
        await SyntheticReport.WriteAsync(report, [new("r1", "P1", "PEPA", 100), new("r1", "P1", "PEPB", 250), new("r2", "P1", "PEPA", 40)]);

        var data = await new ParquetDataService().LoadParquetFileAsync(report, ColumnMapping.CreateDiannDefault());

        Assert.Equal("r1=350,r2=40", Cells(data, "P1"));
        Assert.Equal("", data.ProteinQuantityLabel);
        Assert.Equal("1% FDR: precursor and protein-group q-values at or below 0.01", data.DescribeIdentifications());
    }
}
