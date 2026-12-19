using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using SCPBrowser.Controls;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;
using SCPBrowser.Tests.Load;
using SCPBrowser.Tests.Views;

namespace SCPBrowser.Tests.Orion;

/// <summary>
/// Where protein values are shown, an Orion project says what they are, with the reader's label: the Protein Matrix's
/// status line and the window listing one run's proteins. A DIA-NN project's screens keep their wording. The controls
/// are built and drawn to pictures (Renders), never shown.
/// </summary>
public sealed class ProteinValueLabelTests
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

    private static ProteomicsData Orion()
    {
        string orn = Path.Combine(TestData.NewScratchFolder("values-orion"), "cells.orn");
        OrnFixture.Write(orn);
        return OrionResultReader.Read(orn);
    }

    private static async Task<ProteomicsData> DiannAsync()
    {
        string report = Path.Combine(TestData.NewScratchFolder("values-diann"), "report.parquet");
        await SyntheticReport.WriteAsync(report, [new("r1", "P1", "PEPTIDEA", 100), new("r1", "P2", "PEPTIDEB", 50), new("r2", "P1", "PEPTIDEA", 200)]);
        return await new ParquetDataService().LoadParquetFileAsync(report, ColumnMapping.CreateDiannDefault());
    }

    /// <summary>The matrix's status line and the run window's note for <paramref name="data"/>, drawn as <paramref name="name"/>.</summary>
    private static Task<(string Status, string RunNote)> ShownAsync(ProteomicsData data, string name) => Sta.RunAsync(async () =>
    {
        var matrix = new ProteinMatrixControl();
        matrix.UpdateMatrix(data);
        var table = typeof(ProteinMatrixControl).GetField("_fullDataTable", Private)!;
        Assert.True(await LoadProject.UntilAsync(() => table.GetValue(matrix) != null), "The matrix was not built.");
        string status = ((TextBlock)matrix.FindName("StatusText")).Text;
        await Renders.SaveAsync(matrix, $"protein-values-matrix-{name}", 1100, 420);

        var plates = new PlateBrowserControl { LoadedDataSource = () => data };
        var window = plates.CreateRunProteinsWindow(data.RawFileNames[0], removedPart: false)!;
        try
        {
            string note = string.Join("\n", ScreenText.Of(window).Where(text => text.Contains("protein groups", StringComparison.Ordinal)));
            await Renders.SaveAsync(Renders.TakeContent(window), $"protein-values-run-window-{name}", 980, 420);
            return (status, note);
        }
        finally
        {
            window.Close();
        }
    });

    [Fact]
    public async Task AnOrionProjectSaysWhatItsProteinValuesAre()
    {
        var data = Orion();
        Assert.StartsWith("Orion protein-group quantity: ", data.ProteinQuantityLabel);

        var (status, note) = await ShownAsync(data, "orion");

        Assert.Contains($" | Protein values: {data.ProteinQuantityLabel}", status);
        Assert.EndsWith($" Intensity: {data.ProteinQuantityLabel}.", note);
    }

    [Fact]
    public async Task ADiannProjectKeepsItsWording()
    {
        var data = await DiannAsync();
        Assert.Equal("", data.ProteinQuantityLabel);

        var (status, note) = await ShownAsync(data, "diann");

        Assert.DoesNotContain("Protein values", status);
        Assert.StartsWith("Displaying ", status);
        Assert.DoesNotContain("Intensity:", note);
        Assert.EndsWith("No negative control is applied.", note);
    }
}
