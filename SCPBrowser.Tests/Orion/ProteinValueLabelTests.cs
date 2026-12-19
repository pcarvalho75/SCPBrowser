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
/// status line, the window listing one run's proteins (from both Plate Browser and Conditions Browser), and the PLP
/// export summary. A DIA-NN project's screens keep their wording, and switching or clearing runs never leaves an Orion
/// label behind. The controls are built and drawn to pictures (Renders), never shown.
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

    private static void InitializeExport(ExportPLPControl export, ProteomicsData data, List<string>? selectedRuns = null)
    {
        foreach (string run in data.RawFileNames)
            data.BiologicalConditionPerFile[run] = "A";
        export.Initialize(data, new HashSet<string>(), new Dictionary<string, CellTypePredictionResult>(),
            new Dictionary<string, int>(), new Dictionary<int, string>(), new Dictionary<string, FastaParserService.ProteinAnnotation>(),
            selectedRunNames: selectedRuns);
    }

    private static (string Text, Visibility Visibility) ExportCaption(ExportPLPControl export)
    {
        var block = (TextBlock)export.FindName("ProteinValuesText");
        return (block.Text, block.Visibility);
    }

    private sealed record Shown(string Status, TextWrapping StatusWrapping, string PlateRunNote, string ConditionRunNote,
        string ExportText, Visibility ExportVisibility);

    /// <summary>The matrix status, both run-window notes and the PLP export summary for <paramref name="data"/>, drawn as <paramref name="name"/>.</summary>
    private static Task<Shown> ShownAsync(ProteomicsData data, string name) => Sta.RunAsync(async () =>
    {
        var matrix = new ProteinMatrixControl();
        matrix.UpdateMatrix(data);
        var table = typeof(ProteinMatrixControl).GetField("_fullDataTable", Private)!;
        Assert.True(await LoadProject.UntilAsync(() => table.GetValue(matrix) != null), "The matrix was not built.");
        var statusBlock = (TextBlock)matrix.FindName("StatusText");
        string status = statusBlock.Text;
        TextWrapping wrapping = statusBlock.TextWrapping;
        await Renders.SaveAsync(matrix, $"protein-values-matrix-{name}", 1100, 420);

        var plates = new PlateBrowserControl { LoadedDataSource = () => data };
        string plateNote;
        var plateWindow = plates.CreateRunProteinsWindow(data.RawFileNames[0], removedPart: false)!;
        try
        {
            plateNote = string.Join("\n", ScreenText.Of(plateWindow).Where(text => text.Contains("protein groups", StringComparison.Ordinal)));
            await Renders.SaveAsync(Renders.TakeContent(plateWindow), $"protein-values-run-window-{name}", 980, 420);
        }
        finally
        {
            plateWindow.Close();
        }

        var conditions = new ConditionsBrowserControl { LoadedDataSource = () => data };
        string conditionNote;
        var conditionWindow = conditions.CreateRunProteinsWindow(data.RawFileNames[0], removedPart: false)!;
        try
        {
            conditionNote = string.Join("\n", ScreenText.Of(conditionWindow).Where(text => text.Contains("protein groups", StringComparison.Ordinal)));
        }
        finally
        {
            conditionWindow.Close();
        }

        var export = new ExportPLPControl();
        InitializeExport(export, data);
        var (exportText, exportVisibility) = ExportCaption(export);
        await Renders.SaveAsync(export, $"protein-values-export-{name}", 900, 560);

        return new Shown(status, wrapping, plateNote, conditionNote, exportText, exportVisibility);
    });

    [Fact]
    public async Task AnOrionProjectSaysWhatItsProteinValuesAre()
    {
        var data = Orion();
        Assert.StartsWith("Orion protein-group quantity: ", data.ProteinQuantityLabel);

        var shown = await ShownAsync(data, "orion");

        Assert.Contains($" | Protein values: {data.ProteinQuantityLabel}", shown.Status);
        Assert.Equal(TextWrapping.Wrap, shown.StatusWrapping);
        Assert.EndsWith($" Intensity: {data.ProteinQuantityLabel}.", shown.PlateRunNote);
        Assert.EndsWith($" Intensity: {data.ProteinQuantityLabel}.", shown.ConditionRunNote);
        Assert.Equal($"Protein values: {data.ProteinQuantityLabel}", shown.ExportText);
        Assert.Equal(Visibility.Visible, shown.ExportVisibility);
    }

    [Fact]
    public async Task ADiannProjectKeepsItsWording()
    {
        var data = await DiannAsync();
        Assert.Equal("", data.ProteinQuantityLabel);

        var shown = await ShownAsync(data, "diann");

        Assert.DoesNotContain("Protein values", shown.Status);
        Assert.StartsWith("Displaying ", shown.Status);
        Assert.DoesNotContain("Intensity:", shown.PlateRunNote);
        Assert.EndsWith("No negative control is applied.", shown.PlateRunNote);
        Assert.DoesNotContain("Intensity:", shown.ConditionRunNote);
        Assert.EndsWith("No negative control is marked.", shown.ConditionRunNote);
        Assert.Equal("", shown.ExportText);
        Assert.Equal(Visibility.Collapsed, shown.ExportVisibility);
    }

    [Fact]
    public async Task ExportPanelClearsAndUpdatesProteinValuesAcrossEmptyAndProjectSwitchTransitions()
    {
        var orion = Orion();
        var diann = await DiannAsync();
        string expected = $"Protein values: {orion.ProteinQuantityLabel}";

        await Sta.RunAsync(async () =>
        {
            var export = new ExportPLPControl();

            // Orion with runs selected shows its label.
            InitializeExport(export, orion);
            Assert.Equal((expected, Visibility.Visible), ExportCaption(export));

            // Switching to DIA-NN with zero runs selected must not keep the stale Orion label.
            InitializeExport(export, diann, selectedRuns: []);
            Assert.Equal(("", Visibility.Collapsed), ExportCaption(export));

            // Orion with zero runs selected still reflects its own protein-values label.
            InitializeExport(export, orion, selectedRuns: []);
            Assert.Equal((expected, Visibility.Visible), ExportCaption(export));

            // Project switch reset clears the label.
            export.ResetForProjectSwitch();
            Assert.Equal(("", Visibility.Collapsed), ExportCaption(export));

            // Rebuilding from a session whose content becomes null clears an earlier Orion label.
            InitializeExport(export, orion);
            Assert.Equal((expected, Visibility.Visible), ExportCaption(export));
            var session = new ProjectSession(Path.Combine(TestData.NewScratchFolder("values-session"), "project.db"));
            export.FollowSession(session, () => Task.FromResult<ExportPanelContent>(null!));
            Assert.False(await export.RebuildNowAsync());
            Assert.Equal(("", Visibility.Collapsed), ExportCaption(export));
        });
    }
}
