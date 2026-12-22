using System.Globalization;
using SCPBrowser.Tests.Infrastructure;
using TransmutationLearning;

namespace SCPBrowser.Tests.Transmutation;

/// <summary>How TransmutationLearning reads the SingleR file: the same numbers on every Windows, one row per run.</summary>
public class ClassificationFileTests
{
    private const string Header = "Run\tscores.T cell\tscores.B cell\tlabels\tdelta.next\tpruned.labels\n";

    private static ClassificationFile Parse(string text, string culture = "en-US")
    {
        string path = Path.Combine(TestData.NewScratchFolder("singler"), "singler.tsv");
        File.WriteAllText(path, text);
        var saved = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = new CultureInfo(culture);
        try { return ClassificationMetadataParser.Parse(path); }
        finally { CultureInfo.CurrentCulture = saved; }
    }

    [Theory]
    [InlineData("en-US")]
    [InlineData("pt-BR")]
    [InlineData("de-DE")]
    public void NumbersAreReadWithADecimalPointOnEveryWindows(string culture)
    {
        var cells = Parse(Header + "r1\t0.512\t0.301\tT cell\t0.1234\tT cell\nr2\t0.402\t4e-1\tT cell\t0.05\tNA\n", culture).Cells;

        Assert.Equal(new[] { 0.1234, 0.05 }, cells.Select(c => c.DeltaNext));
        Assert.Equal(new[] { 0.512, 0.301 }, new[] { cells[0].Scores["T cell"], cells[0].Scores["B cell"] });
        Assert.Equal(0.4, cells[1].Scores["B cell"]);
        Assert.Equal("B cell", cells[0].SecondLabel);
    }

    [Theory]
    [InlineData("0.512", "0,1234", "\"0,1234\"", "delta.next")]
    [InlineData("0,512", "0.1234", "\"0,512\"", "scores.T cell")]
    [InlineData("0.512", "high", "\"high\"", "delta.next")]
    public void ANumberThatCannotBeReadIsRefusedWithItsPlace(string score, string delta, string shown, string column)
    {
        var ex = Assert.Throws<InvalidDataException>(() =>
            Parse(Header + "r1\t0.5\t0.3\tT cell\t0.1\tT cell\n" + $"r2\t{score}\t0.3\tT cell\t{delta}\tT cell\n", "pt-BR"));

        Assert.Contains("Line 3 (run r2)", ex.Message);
        Assert.Contains(shown, ex.Message);
        Assert.Contains(column, ex.Message);
    }

    [Fact]
    public void AValueRLeftOutIsNoError()
    {
        var cell = Assert.Single(Parse(Header + "r1\tNA\t0.3\tT cell\tNA\tNA\n").Cells);

        Assert.Equal(0, cell.DeltaNext);
        Assert.Equal(new[] { "B cell" }, cell.Scores.Keys);
    }

    [Fact]
    public void ARunListedTwiceIsRefusedByName()
    {
        var ex = Assert.Throws<InvalidDataException>(() =>
            Parse(Header + "r1\t0.5\t0.3\tT cell\t0.1\tT cell\nr2\t0.5\t0.3\tT cell\t0.1\tT cell\nr1\t0.2\t0.3\tB cell\t0.1\tB cell\n"));

        Assert.Contains("1 run more than once", ex.Message);
        Assert.Contains("r1 (T cell and B cell)", ex.Message);
    }

    [Fact]
    public void ShortRowsAreCountedAndBlankLinesAreNot()
    {
        var file = Parse(Header + "r1\t0.5\t0.3\tT cell\t0.1\tT cell\nr2\t0.5\n\n");

        Assert.Equal("r1", Assert.Single(file.Cells).Run);
        Assert.Equal(1, file.SkippedRows);
    }

    [Fact]
    public void AFileWrittenByRWithRowNamesAndQuotesIsRead()
    {
        var file = Parse("\"T cell\"\t\"B cell\"\t\"labels\"\t\"delta.next\"\t\"pruned.labels\"\n\"r1\"\t0.5\t0.3\t\"T cell\"\t0.2\t\"T cell\"\n", "pt-BR");

        var cell = Assert.Single(file.Cells);
        Assert.Equal(("r1", "T cell", 0.2, 0.5), (cell.Run, cell.Labels, cell.DeltaNext, cell.Scores["T cell"]));
    }
}
