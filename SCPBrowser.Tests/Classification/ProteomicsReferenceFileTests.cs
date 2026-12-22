using System.Globalization;
using System.Reflection;
using System.Windows.Controls;
using SCPBrowser.Controls;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;

namespace SCPBrowser.Tests.Classification;

/// <summary>
/// A .pref reference is read by its own format or refused: a number with a decimal comma was read 100 to 10,000 times too
/// large, and text that is no number vanished. The file does not say how many cells each type has, so the program says
/// "not recorded" instead of splitting the total equally.
/// </summary>
public sealed class ProteomicsReferenceFileTests : IDisposable
{
    private readonly ScratchFolder _scratch = TestData.Scratch("pref");

    public void Dispose() => _scratch.Dispose();

    private string Write(string expression, string detection, string header = "Protein\tA\tB", string secondHeader = "Protein\tA\tB")
    {
        string path = Path.Combine(_scratch.Path, "reference.pref");
        File.WriteAllText(path, $"##PROTEOMICS_REFERENCE_FORMAT\n##TotalCellsRetained:101\n\n##SECTION:EXPRESSION\n{header}\n{expression}\n" +
                                $"\n##SECTION:DETECTION\n{secondHeader}\n{detection}\n" +
                                "\n##SECTION:MARKER_STATS\nProtein\tBestCellType\tIsRobust\nACTB\tA\tTRUE\n");
        return path;
    }

    private static Task<TranscriptomicDatabase> LoadAsync(string path) => new ReferenceDataService().LoadProteomicsReferenceAsync(path);

    [Theory]
    [InlineData("ACTB\t12,53\t11.02\nGAPDH\t9.5\t8.1", "ACTB\t0.95\t0.5\nGAPDH\t0.4\t0.3", "line 6, ACTB in A: \"12,53\"", "holds 1 value(s)")]
    [InlineData("ACTB\t12.53\t11.02\nGAPDH\t9.5\tn/a", "ACTB\t0,95\t0,5\nGAPDH\t0.4\t0.3", "line 7, GAPDH in B: \"n/a\"; line 11, ACTB in A: \"0,95\"; line 11, ACTB in B: \"0,5\"", "holds 3 value(s)")]
    [InlineData("ACTB\t12.53\t11.02\nGAPDH\t9.5\t8.1", "ACTB\t95\t50\nGAPDH\t40\t-1", "line 11, ACTB in A: \"95\"", "holds 4 value(s)")]
    [InlineData("ACTB\t1,253.0\tNaN\nGAPDH\t9.5\t8.1", "ACTB\t0.95\t0.5\nGAPDH\t0.4\t0.3", "line 6, ACTB in A: \"1,253.0\"; line 6, ACTB in B: \"NaN\"", "holds 2 value(s)")]
    public async Task AFileWithAValueThatIsNotOneOfItsNumbersIsRefusedWithTheFirstNamed(string expression, string detection, string named, string count)
    {
        var refused = await Assert.ThrowsAsync<InvalidDataException>(() => LoadAsync(Write(expression, detection)));

        Assert.Contains(named, refused.Message);
        Assert.Contains(count, refused.Message);
        Assert.Contains("Nothing was imported", refused.Message);
    }

    /// <summary>
    /// The exporter writes 0.0000 where a protein has no value in a cell type: such a protein is not expressed there, in the
    /// panel and in the project as in the profile's own count.
    /// </summary>
    [Fact]
    public async Task AZeroIsNotAnExpressedGene()
    {
        string path = Write("ACTB\t12.53\t11.02\nGAPDH\t9.5\t0.0000\nVIM\t0.0000\t0.0000", "ACTB\t0.95\t0.5\nGAPDH\t0.4\t0\nVIM\t0\t0");
        string project = await TestProjects.CreateWithReferenceAsync(TestProjects.Reference(["G1", "G2"]));

        var read = await LoadAsync(path);
        await new ReferenceDataService().WriteProteomicsReferenceAsync(project, path);
        var stored = await new ReferenceDataService().LoadTranscriptomicDataAsync(project);
        SqlitePools.Release(project);

        foreach (var reference in new[] { read, stored! })
        {
            Assert.Equal((2, 1), (reference.CellTypeMetadata["A"].GenesExpressed, reference.CellTypeMetadata["B"].GenesExpressed));
            Assert.All(reference.CellTypeProfiles, type => Assert.Equal(type.Value.TotalGenesExpressed, reference.CellTypeMetadata[type.Key].GenesExpressed));
        }
        Assert.Equal(0, read.CellTypeProfiles["B"].MedianExpression["VIM"]);   // the values themselves stay as the file has them
    }

    [Fact]
    public async Task ARefusedFileLeavesTheProjectsReference()
    {
        string project = await TestProjects.CreateWithReferenceAsync(TestProjects.Reference(["G1", "G2"]));
        string path = Write("ACTB\t12,53\t11,02", "ACTB\t0,95\t0,5");

        await Assert.ThrowsAsync<InvalidDataException>(() => new ReferenceDataService().WriteProteomicsReferenceAsync(project, path));

        var kept = await new ReferenceDataService().LoadTranscriptomicDataAsync(project);
        SqlitePools.Release(project);
        Assert.Contains("G1", kept.CellTypeProfiles.Values.First().MedianExpression.Keys);
    }

    [Theory]
    [InlineData("Protein\tA\tB", "Protein\tB\tA", false)]          // the second section in another order
    [InlineData("Protein\tA\tB\t\t", "Protein\tA\tB\t\t", true)]   // lines padded by a spreadsheet
    public async Task TheSectionsMustListTheSameCellTypes(string header, string secondHeader, bool read)
    {
        string path = Write("ACTB\t12.53\t11.02\nGAPDH\t\t8.1", "ACTB\t0.95\t0.5\nGAPDH\t\t0.3", header, secondHeader);
        if (!read)
        {
            Assert.Contains("DETECTION section", (await Assert.ThrowsAsync<InvalidDataException>(() => LoadAsync(path))).Message);
            return;
        }
        var reference = await LoadAsync(path);
        Assert.Equal(["A", "B"], reference.CellTypeProfiles.Keys.Order());
        Assert.Equal(["ACTB"], reference.CellTypeProfiles["A"].MedianExpression.Keys);   // an empty value is no value
        Assert.Equal((12.53, 95.0), (reference.CellTypeProfiles["A"].MedianExpression["ACTB"], reference.CellTypeProfiles["A"].PercentExpressing["ACTB"]));
        Assert.Equal((8.1, 30.0), (reference.CellTypeProfiles["B"].MedianExpression["GAPDH"], reference.CellTypeProfiles["B"].PercentExpressing["GAPDH"]));
    }

    [Fact]
    public async Task TheCellsOfEachTypeAreNotRecordedAndTheTotalIsTheFiles()
    {
        string project = await TestProjects.CreateWithReferenceAsync(TestProjects.Reference(["G1", "G2"]));
        await new ReferenceDataService().WriteProteomicsReferenceAsync(project, Write("ACTB\t12.53\t11.02", "ACTB\t0.95\t0.5"));
        var reference = await new ReferenceDataService().LoadTranscriptomicDataAsync(project);

        Assert.Equal(["not recorded", "not recorded"], reference.CellTypeMetadata.Values.Select(m => m.CellCountText));
        Assert.Equal(101, reference.TotalCells);

        // As the reference browser shows them: the list, the box of the selected type, and the card with the total.
        var shown = await Sta.RunAsync(async () =>
        {
            var browser = new OmicBrowserControl();
            await browser.LoadDataAsync(project);
            var list = (ListBox)browser.FindName("CellTypeListBox");
            list.SelectedIndex = 0;
            await Renders.SaveAsync(browser, "reference-browser-not-recorded", 1100, 700);
            return (List: string.Join("|", ScreenText.Of(list)), Details: string.Join("|", ScreenText.Of((Panel)browser.FindName("CellTypeDetailsPanel"))),
                Total: ((TextBlock)browser.FindName("TotalCellsText")).Text);
        });

        // A reference from a count table, which knows its cells, keeps its numbers and forgets the file's total.
        await new ReferenceDataService().WriteTranscriptomicDataAsync(project, new ParsedTranscriptomicData
        {
            CellTypeProfiles = TestProjects.Reference(["G1", "G2"]).CellTypeProfiles.Values.ToList(),
            CellTypeMetadata = [new() { CellType = "A", CellCount = 1200 }, new() { CellType = "B", CellCount = 34 }],
        });
        var counted = await new ReferenceDataService().LoadTranscriptomicDataAsync(project);
        SqlitePools.Release(project);

        Assert.Contains("cells not recorded", shown.List);
        Assert.DoesNotContain("50 cells", shown.List);
        Assert.Contains("not recorded", shown.Details);
        Assert.Equal("101", shown.Total);
        Assert.Equal(1234, counted.TotalCells);
        Assert.Equal(34.ToString("N0", CultureInfo.CurrentCulture), counted.CellTypeMetadata["B"].CellCountText);
    }
}
