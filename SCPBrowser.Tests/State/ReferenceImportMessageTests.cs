using System.Reflection;
using SCPBrowser.Services;
using SCPBrowser.Tests.Classification;
using SCPBrowser.Tests.Infrastructure;
using SCPBrowser.Tests.Load;

namespace SCPBrowser.Tests.State;

/// <summary>
/// What the window says after a reference import: a count table that meets no cell of its metadata is an error and leaves
/// the old reference and its labels, one that meets some says how many were left out, and a reference built from runs is
/// described with the proteins of all its cell types.
/// </summary>
[Collection(TimingLogCollection.Name)] // serial with the other tests that open the main window
public sealed class ReferenceImportMessageTests : IDisposable
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.Static | BindingFlags.NonPublic;
    private readonly string _folder = TestData.NewScratchFolder("referencemessage");

    public void Dispose()
    {
        SqlitePools.ReleaseFolder(_folder);
        try { Directory.Delete(_folder, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    /// <summary>A table of ten cells over the project's genes, and its metadata with the cells named by <paramref name="name"/>.</summary>
    private (string Matrix, string Metadata) CountTable(Func<int, string> name)
    {
        string matrix = Path.Combine(_folder, "matrix.tsv"), metadata = Path.Combine(_folder, "metadata.tsv");
        File.WriteAllLines(matrix, [
            "gene\t" + string.Join('\t', Enumerable.Range(1, 10).Select(i => $"cell-{i}")),
            .. Enumerable.Range(0, LoadProject.Genes).Select(g => TestProjects.Gene(g) + "\t" + string.Join('\t', Enumerable.Range(1, 10).Select(i => 1 + (g + i) % 7)))]);
        File.WriteAllLines(metadata, [
            "CellID\tAge\tSex\tBatch\tCellType",
            .. Enumerable.Range(1, 10).Select(i => $"{name(i)}\tNA\tNA\tb1\t{(i <= 5 ? "C" : "D")}")]);
        return (matrix, metadata);
    }

    /// <summary>Imports the table into a labelled project and returns the messages, the types of the reference then stored and the labels.</summary>
    private async Task<(List<AppMessage> Messages, string[] Types, long Labels)> ImportAsync(Func<int, string> name)
    {
        string project = await LoadProject.CreateTwoPlateProjectAsync(Directory.CreateDirectory(Path.Combine(_folder, "p")).FullName);
        await LoadProject.StoreMarkerLabelsAsync(project);
        var (matrix, metadata) = CountTable(name);
        List<AppMessage> said = [];
        await Sta.RunAsync(async () =>
        {
            MainWindow window = ProjectWindow.Create();
            try
            {
                await LoadProject.OpenAsync(window, project);
                typeof(MainWindow).GetField("_reclassifyOfferAnswerForTest", Private)!.SetValue(window, new Func<bool>(() => false));
                using var messages = TestMessages.Start();
                await (Task)typeof(MainWindow).GetMethod("ImportCountTableAsync", Private)!.Invoke(window, [matrix, metadata])!;
                said = messages.ToList();
            }
            finally
            {
                window.Close();
            }
        });
        SqlitePools.Release(project);
        var stored = await new ReferenceDataService().LoadTranscriptomicDataAsync(project);
        return (said, stored?.CellTypeProfiles.Keys.Order().ToArray() ?? [], ProjectWindow.StoredLabelCount(project));
    }

    [Fact]
    public async Task ACountTableThatMeetsNoCellIsAnErrorAndTheOldReferenceStays()
    {
        var (messages, types, labels) = await ImportAsync(i => $"cell.{i}");

        var message = Assert.Single(messages);
        Assert.Equal("Import Error", message.Caption);
        Assert.Contains("None of the 10 cells", message.Text);
        Assert.Contains("unchanged", message.Text);
        Assert.Equal(["A", "B"], types);
        Assert.Equal(LoadProject.Runs, labels);
    }

    [Fact]
    public async Task ACountTableThatMeetsHalfTheCellsIsImportedWithAWarningThatNamesTheOthers()
    {
        var (messages, types, _) = await ImportAsync(i => i % 2 == 0 ? $"cell.{i}" : $"cell-{i}");

        var message = messages.First();
        Assert.Equal("Import Complete", message.Caption);
        Assert.True(message.IsProblem);
        Assert.Contains("Total Cells: 5", message.Text);
        Assert.Contains("5 of the 10 cells", message.Text);
        Assert.Contains("'cell.2', 'cell.4', 'cell.6'", message.Text);
        Assert.Equal(["C", "D"], types);
    }

    [Fact]
    public void AReferenceBuiltFromRunsIsDescribedWithTheProteinsOfAllItsTypes()
    {
        // Type A detects the first 20 proteins only, type B all 60.
        var data = TestProjects.GeneData(runs: 12, genes: 60);
        for (int g = 20; g < 60; g++)
            foreach (string run in data.RawFileNames.Where(r => data.BiologicalConditionPerFile[r] == "A"))
                data.ProteinQuantMatrix[$"P{g:D4}"].Remove(run);
        var reference = new ReferenceDataService().BuildProteomicReference(data, new Dictionary<string, string>(data.BiologicalConditionPerFile));

        var text = (string)typeof(MainWindow).GetMethod("ReferenceBuiltMessage", Private)!.Invoke(null, [reference, 12, "", "C:/p/project.db"])!;

        Assert.Equal(20, reference.CellTypeProfiles[0].MedianExpression.Count);
        Assert.Contains("Proteins: 60\n", text);   // 20, the first type's, before
        Assert.Contains("Total Runs: 12\n", text);
    }
}
