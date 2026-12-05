using System.Globalization;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;

namespace SCPBrowser.Tests.Classification;

/// <summary>
/// A count-table reference (gene by cell matrix plus cell metadata) is read with the invariant culture: decimals are
/// imported, and every value that is not a non-negative number is counted and described instead of vanishing.
/// </summary>
public class CountTableReferenceTests
{
    private static (string matrix, string metadata) WriteFiles()
    {
        string folder = TestData.NewScratchFolder("count-table");
        string matrix = Path.Combine(folder, "matrix.tsv");
        string metadata = Path.Combine(folder, "metadata.tsv");
        File.WriteAllLines(matrix,
        [
            "gene\tcell1\tcell2\tcell3",
            "VIM\t2.5\t0\t3",
            "ACTB\tNA\t1e3\t4.75",
            "GAPDH\t7\t8\t-1",
        ]);
        File.WriteAllLines(metadata,
        [
            "CellID\tAge\tSex\tBatch\tCellType",
            "cell1\tNA\tNA\tb1\tA",
            "cell2\tNA\tNA\tb1\tA",
            "cell3\tNA\tNA\tb1\tB",
        ]);
        return (matrix, metadata);
    }

    private static T UnderCulture<T>(string culture, Func<T> body)
    {
        var saved = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = new CultureInfo(culture);
        try { return body(); }
        finally { CultureInfo.CurrentCulture = saved; }
    }

    [Fact]
    public async Task DecimalsAreImportedAndOtherValuesAreCountedUnderAnyCulture()
    {
        var (matrix, metadata) = WriteFiles();

        var parsed = UnderCulture("pt-BR", () =>
            new TranscriptomicTsvParser().ParseTranscriptomicDataAsync(matrix, metadata).GetAwaiter().GetResult());

        var a = parsed.CellTypeProfiles.Single(p => p.CellType == "A");
        var b = parsed.CellTypeProfiles.Single(p => p.CellType == "B");
        Assert.Equal(2.5, a.MedianExpression["VIM"]);        // today "2.5" is dropped without a word
        Assert.Equal(50.0, a.PercentExpressing["VIM"] * 100); // cell2 holds 0: not detected
        Assert.Equal(1000.0, a.MedianExpression["ACTB"]);     // "NA" skipped, "1e3" read as 1000
        Assert.Equal(4.75, b.MedianExpression["ACTB"]);
        Assert.False(b.MedianExpression.ContainsKey("GAPDH"));

        Assert.Equal(2, parsed.SkippedValues);                // "NA" and "-1"
        Assert.Contains(parsed.SkippedValueExamples, e => e.Contains("ACTB") && e.Contains("cell1") && e.Contains("'NA'"));
        Assert.Contains(parsed.SkippedValueExamples, e => e.Contains("GAPDH") && e.Contains("cell3") && e.Contains("'-1'"));
        await Task.CompletedTask;
    }

    [Fact]
    public async Task TheImportStoresTheDecimalAndReportsWhatWasSkipped()
    {
        var (matrix, metadata) = WriteFiles();
        string output = Path.Combine(TestData.NewScratchFolder("count-table-db"), "reference.db");
        var messages = new List<string>();

        var summary = await TranscriptomicConverterUtility.ConvertTsvToSqliteAsync(matrix, metadata, output, new Recorder(messages));
        var loaded = await new ReferenceDataService().LoadTranscriptomicDataAsync(output);

        Assert.Equal(2.5, loaded!.CellTypeProfiles["A"].MedianExpression["VIM"]);
        Assert.Equal(2, summary.SkippedValues);
        Assert.Contains("2 values", summary.Describe());
        Assert.Contains(messages, m => m.Contains("2 values"));
    }

    [Fact]
    public async Task AFileWithOnlyNumbersHasNothingToReport()
    {
        string folder = TestData.NewScratchFolder("count-table-clean");
        string matrix = Path.Combine(folder, "matrix.tsv"), metadata = Path.Combine(folder, "metadata.tsv");
        File.WriteAllLines(matrix, ["gene\tcell1\tcell2", "VIM\t1\t2", "ACTB\t0\t3.5"]);
        File.WriteAllLines(metadata, ["CellID\tAge\tSex\tBatch\tCellType", "cell1\tNA\tNA\tb1\tA", "cell2\tNA\tNA\tb1\tA"]);

        var summary = await TranscriptomicConverterUtility.ConvertTsvToSqliteAsync(matrix, metadata, Path.Combine(folder, "reference.db"));

        Assert.Equal(0, summary.SkippedValues);
        Assert.Null(summary.Describe());
    }

    private sealed class Recorder(List<string> messages) : IProgressReporter
    {
        public void ReportMessage(string message) => messages.Add(message);
        public void ReportProgress(string progress) => messages.Add(progress);
    }
}
