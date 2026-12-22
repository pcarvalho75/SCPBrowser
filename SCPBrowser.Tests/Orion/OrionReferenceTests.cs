using OrionMS.OrnReading;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;

namespace SCPBrowser.Tests.Orion;

/// <summary>
/// A reference from a labelled Orion result: the reference dialog reads an .orn through the detector and the Orion reader,
/// and the profiles built from its runs are log2(value + 1) of Orion's protein-group quantities per gene, the median over
/// each class's runs; a file that is neither engine's result is refused with what the detector says.
/// </summary>
public sealed class OrionReferenceTests : IDisposable
{
    private readonly ScratchFolder _scratch = TestData.Scratch("orionreference");

    public void Dispose() => _scratch.Dispose();

    private static double L(double value) => Math.Log2(value + 1);

    [Fact]
    public async Task AReferenceFromTheLabelledFixtureHasTheExpectedClassVectors()
    {
        string orn = Path.Combine(_scratch.Path, "cells.orn");
        OrnFixture.Write(orn);

        var (runs, data) = await Sta.RunAsync(async () =>
        {
            var dialog = new ParquetReferenceLabelDialog(orn);
            try
            {
                await dialog.Loading;
                return (dialog.AllRuns.Select(r => (r.RunName, r.ProteinCount)).ToArray(), dialog.LoadedData);
            }
            finally
            {
                dialog.Close();
            }
        });
        var labels = new Dictionary<string, string> { [OrnFixture.Run1] = "X", [OrnFixture.Run2] = "X", [OrnFixture.Run3] = "Y" };
        var reference = new ReferenceDataService().BuildProteomicReferenceWithScale(data, labels);

        Assert.Equal([(OrnFixture.Run1, 3), (OrnFixture.Run2, 4), (OrnFixture.Run3, 2)], runs);
        var x = reference.CellTypeProfiles.Single(p => p.CellType == "X");
        var y = reference.CellTypeProfiles.Single(p => p.CellType == "Y");
        // Class X (runs 1 and 2): A 1500 and 1600, B 5000 and 5200, KRT1 800 and 900; C has no value in either run.
        Assert.Equal((L(1500) + L(1600)) / 2, x.MedianExpression["FXGA"], 12);
        Assert.Equal((L(5000) + L(5200)) / 2, x.MedianExpression["FXGB"], 12);
        Assert.Equal((L(800) + L(900)) / 2, x.MedianExpression["KRT1"], 12);
        Assert.False(x.MedianExpression.ContainsKey("FXGC"));
        Assert.Equal(100, x.PercentExpressing["FXGA"]);
        // Class Y (run 3): only A has a value (B's group q fails, KRT1's cell is DisconnectedComponentNotPrimary).
        Assert.Equal(["FXGA"], y.MedianExpression.Keys);
        Assert.Equal(L(1200), y.MedianExpression["FXGA"], 12);
        Assert.Equal((2, 1), (x.CellCount, y.CellCount));
    }

    [Fact]
    public async Task AFileTheDetectorRefusesIsNotRead()
    {
        string refused = Path.Combine(_scratch.Path, "other-format.orn");
        OrnFixture.WriteRefused(refused);
        string package;
        try { OrnFile.Open(refused).Dispose(); package = ""; }
        catch (Exception ex) { package = ex.Message; }

        string? message = await Sta.RunAsync(async () =>
        {
            using var messages = TestMessages.Start();
            var dialog = new ParquetReferenceLabelDialog(refused);
            try
            {
                await Assert.ThrowsAsync<InvalidDataException>(() => dialog.Loading);
                return messages.LastOrDefault(m => m.Caption == "Load Error")?.Text;
            }
            finally
            {
                dialog.Close();
            }
        });

        Assert.Equal($"The search results could not be read:\n\n{refused}: {package}", message);
    }
}
